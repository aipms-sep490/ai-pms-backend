-- Hybrid RAG columns on academic_knowledge_chunks + ai_eval_runs MLOps ledger (synced with db/schema.sql)
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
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
COMMIT;
GO
