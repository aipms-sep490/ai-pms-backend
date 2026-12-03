-- BUG-16: Per-reviewer checklist item evaluations & decisions + widen aggregate reviewer_score to DECIMAL(4,2)
-- Fixes multi-reviewer re-save averaging corruption, SQL CHECK 547 crash on 0.75/0.25/0.33 averages, and veto overwrite.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRANSACTION;

-- 1. Drop legacy narrow CHECK constraint (0.0, 0.5, 1.0) and widen aggregate reviewer_score to DECIMAL(4,2)
IF EXISTS (
    SELECT 1
    FROM sys.check_constraints
    WHERE name = N'ck_pgci_rev_score'
      AND parent_object_id = OBJECT_ID(N'dbo.project_gate_checklist_items')
)
BEGIN
    ALTER TABLE dbo.project_gate_checklist_items DROP CONSTRAINT ck_pgci_rev_score;
END;

IF EXISTS (
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.project_gate_checklist_items')
      AND name = N'reviewer_score'
      AND (precision <> 4 OR scale <> 2)
)
BEGIN
    ALTER TABLE dbo.project_gate_checklist_items ALTER COLUMN reviewer_score DECIMAL(4,2) NULL;
END;

IF NOT EXISTS (
    SELECT 1
    FROM sys.check_constraints
    WHERE name = N'ck_pgci_rev_score_range'
      AND parent_object_id = OBJECT_ID(N'dbo.project_gate_checklist_items')
)
BEGIN
    ALTER TABLE dbo.project_gate_checklist_items
        ADD CONSTRAINT ck_pgci_rev_score_range
        CHECK (reviewer_score IS NULL OR (reviewer_score >= 0.00 AND reviewer_score <= 1.00));
END;

-- 2. Per-reviewer checklist item evaluations (source of truth for multi-reviewer scoring)
IF OBJECT_ID(N'dbo.project_gate_checklist_item_reviews', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_checklist_item_reviews (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_checklist_item_reviews PRIMARY KEY,
        checklist_item_id BIGINT NOT NULL,
        reviewer_assignment_id BIGINT NULL,
        reviewer_user_id BIGINT NOT NULL,
        score DECIMAL(3,2) NOT NULL,
        notes NVARCHAR(2000) NULL,
        evaluated_at DATETIME2(0) NOT NULL CONSTRAINT df_pgcir_evaluated_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_pgcir_updated_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_pgcir_item FOREIGN KEY (checklist_item_id) REFERENCES dbo.project_gate_checklist_items(id) ON DELETE CASCADE,
        CONSTRAINT fk_pgcir_assignment FOREIGN KEY (reviewer_assignment_id) REFERENCES dbo.review_gate_assignments(id),
        CONSTRAINT fk_pgcir_reviewer FOREIGN KEY (reviewer_user_id) REFERENCES dbo.users(id),
        CONSTRAINT ck_pgcir_score CHECK (score IN (0.00, 0.50, 1.00))
    );

    CREATE UNIQUE INDEX ux_pgcir_item_reviewer
        ON dbo.project_gate_checklist_item_reviews (checklist_item_id, reviewer_user_id);

    CREATE INDEX ix_pgcir_item
        ON dbo.project_gate_checklist_item_reviews (checklist_item_id);
END;

-- 3. Per-reviewer overall checklist recommendations (preserves NOT_RECOMMENDED veto regardless of save order)
IF OBJECT_ID(N'dbo.project_gate_checklist_reviewer_decisions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_checklist_reviewer_decisions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_checklist_reviewer_decisions PRIMARY KEY,
        checklist_id BIGINT NOT NULL,
        reviewer_user_id BIGINT NOT NULL,
        recommendation VARCHAR(30) NOT NULL CONSTRAINT df_pgcrd_rec DEFAULT 'PENDING',
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_pgcrd_updated_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_pgcrd_checklist FOREIGN KEY (checklist_id) REFERENCES dbo.project_gate_checklists(id) ON DELETE CASCADE,
        CONSTRAINT fk_pgcrd_reviewer FOREIGN KEY (reviewer_user_id) REFERENCES dbo.users(id),
        CONSTRAINT ck_pgcrd_rec CHECK (recommendation IN ('PENDING','RECOMMEND_DEFENSE','NOT_RECOMMENDED'))
    );

    CREATE UNIQUE INDEX ux_pgcrd_checklist_reviewer
        ON dbo.project_gate_checklist_reviewer_decisions (checklist_id, reviewer_user_id);
END;

-- 4. Idempotent backfill from legacy scalar columns for pre-existing single-reviewer evaluations
INSERT INTO dbo.project_gate_checklist_item_reviews (
    checklist_item_id,
    reviewer_assignment_id,
    reviewer_user_id,
    score,
    notes,
    evaluated_at,
    updated_at
)
SELECT
    i.id,
    NULL,
    i.reviewer_by,
    CAST(CASE
        WHEN i.reviewer_score >= 0.75 THEN 1.00
        WHEN i.reviewer_score >= 0.25 THEN 0.50
        ELSE 0.00
    END AS DECIMAL(3,2)),
    i.reviewer_notes,
    SYSUTCDATETIME(),
    SYSUTCDATETIME()
FROM dbo.project_gate_checklist_items i
WHERE i.reviewer_by IS NOT NULL
  AND i.reviewer_score IS NOT NULL
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.project_gate_checklist_item_reviews r
      WHERE r.checklist_item_id = i.id
        AND r.reviewer_user_id = i.reviewer_by
  );

COMMIT TRANSACTION;
GO
