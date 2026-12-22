-- Rollback for 20261225_v52_council_proposal_plans_and_exports.sql
-- Safe rollback: removes only additive objects introduced by T01; preserves legacy council proposal data.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.defense_council_proposal_projects') AND name = N'uq_dcpp_sem_round_project')
    DROP INDEX uq_dcpp_sem_round_project ON dbo.defense_council_proposal_projects;

IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_dcp_plan' AND parent_object_id = OBJECT_ID(N'dbo.defense_council_proposals'))
    ALTER TABLE dbo.defense_council_proposals DROP CONSTRAINT fk_dcp_plan;

IF COL_LENGTH(N'dbo.defense_council_proposal_projects', N'defense_round') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposal_projects DROP COLUMN defense_round;
IF COL_LENGTH(N'dbo.defense_council_proposal_projects', N'academic_semester_id') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposal_projects DROP COLUMN academic_semester_id;

IF COL_LENGTH(N'dbo.defense_council_proposals', N'lock_reason') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposals DROP COLUMN lock_reason;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'locked_at') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposals DROP COLUMN locked_at;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'locked_by') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposals DROP COLUMN locked_by;
IF EXISTS (SELECT 1 FROM sys.default_constraints WHERE name = N'df_dcp_is_locked')
    ALTER TABLE dbo.defense_council_proposals DROP CONSTRAINT df_dcp_is_locked;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'is_locked') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposals DROP COLUMN is_locked;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'plan_id') IS NOT NULL
    ALTER TABLE dbo.defense_council_proposals DROP COLUMN plan_id;

IF OBJECT_ID(N'dbo.council_proposal_idempotency_keys', N'U') IS NOT NULL
    DROP TABLE dbo.council_proposal_idempotency_keys;
IF OBJECT_ID(N'dbo.defense_council_export_versions', N'U') IS NOT NULL
    DROP TABLE dbo.defense_council_export_versions;
IF OBJECT_ID(N'dbo.second_defense_registrations', N'U') IS NOT NULL
    DROP TABLE dbo.second_defense_registrations;
IF OBJECT_ID(N'dbo.defense_council_plan_rooms', N'U') IS NOT NULL
    DROP TABLE dbo.defense_council_plan_rooms;
IF OBJECT_ID(N'dbo.defense_council_plan_nominations', N'U') IS NOT NULL
    DROP TABLE dbo.defense_council_plan_nominations;
IF OBJECT_ID(N'dbo.defense_council_plans', N'U') IS NOT NULL
    DROP TABLE dbo.defense_council_plans;

COMMIT TRANSACTION;
GO
