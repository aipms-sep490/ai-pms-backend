-- Rollback for 20261219_project_gate_checklist_item_reviews.sql
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.project_gate_checklist_reviewer_decisions', N'U') IS NOT NULL
    DROP TABLE dbo.project_gate_checklist_reviewer_decisions;

IF OBJECT_ID(N'dbo.project_gate_checklist_item_reviews', N'U') IS NOT NULL
    DROP TABLE dbo.project_gate_checklist_item_reviews;

IF EXISTS (
    SELECT 1
    FROM sys.check_constraints
    WHERE name = N'ck_pgci_rev_score_range'
      AND parent_object_id = OBJECT_ID(N'dbo.project_gate_checklist_items')
)
    ALTER TABLE dbo.project_gate_checklist_items DROP CONSTRAINT ck_pgci_rev_score_range;

COMMIT TRANSACTION;
GO
