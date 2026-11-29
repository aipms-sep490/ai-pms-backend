-- Idempotent migration: Hybrid RAG embeddings + AI Eval Runs + Risk History sync
-- Safe to run multiple times against AI_PMS.
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

-- 1. Hybrid RAG columns on dbo.academic_knowledge_chunks
IF OBJECT_ID(N'dbo.academic_knowledge_chunks', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.academic_knowledge_chunks', N'normalized_search_text') IS NULL
        ALTER TABLE dbo.academic_knowledge_chunks ADD normalized_search_text NVARCHAR(MAX) NULL;

    IF COL_LENGTH(N'dbo.academic_knowledge_chunks', N'embedding_json') IS NULL
        ALTER TABLE dbo.academic_knowledge_chunks ADD embedding_json NVARCHAR(MAX) NULL;

    IF COL_LENGTH(N'dbo.academic_knowledge_chunks', N'embedding_model') IS NULL
        ALTER TABLE dbo.academic_knowledge_chunks ADD embedding_model NVARCHAR(128) NULL;

    IF COL_LENGTH(N'dbo.academic_knowledge_chunks', N'embedding_dim') IS NULL
        ALTER TABLE dbo.academic_knowledge_chunks ADD embedding_dim INT NULL;
END;

-- 2. MLOps/LLMOps Evaluation Runs table
IF OBJECT_ID(N'dbo.ai_eval_runs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ai_eval_runs (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_ai_eval_runs PRIMARY KEY,
        eval_kind VARCHAR(48) NOT NULL,
        model_version NVARCHAR(128) NOT NULL,
        dataset_version NVARCHAR(64) NOT NULL,
        status VARCHAR(24) NOT NULL CONSTRAINT df_ai_eval_runs_status DEFAULT('PASSED'),
        primary_metric_name VARCHAR(64) NULL,
        primary_metric_value FLOAT NULL,
        baseline_metric_value FLOAT NULL,
        gain_over_baseline FLOAT NULL,
        metrics_json NVARCHAR(MAX) NOT NULL,
        created_at DATETIME2(7) NOT NULL CONSTRAINT df_ai_eval_runs_created_at DEFAULT(SYSUTCDATETIME())
    );
    CREATE INDEX ix_ai_eval_runs_kind_created ON dbo.ai_eval_runs (eval_kind, created_at DESC);
END;

-- 3. Ensure dbo.risk_history exists (synced from db/schema.sql)
IF OBJECT_ID(N'dbo.risk_history', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.risk_history (
        id BIGINT IDENTITY(1,1) NOT NULL,
        project_id BIGINT NOT NULL,
        risk_level NVARCHAR(50) NOT NULL,
        risk_score DECIMAL(5,2) NULL,
        overdue_tasks INT NOT NULL DEFAULT 0,
        blocked_tasks INT NOT NULL DEFAULT 0,
        unassigned_tasks INT NOT NULL DEFAULT 0,
        progress_percentage DECIMAL(5,2) NOT NULL DEFAULT 0,
        recorded_at DATETIME2 NOT NULL,
        CONSTRAINT pk_risk_history PRIMARY KEY (id),
        CONSTRAINT fk_risk_history_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id)
    );
    CREATE INDEX ix_risk_history_project_recorded ON dbo.risk_history (project_id, recorded_at DESC);
END;

COMMIT;
GO
