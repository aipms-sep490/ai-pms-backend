-- Department-level reusable reporting cycle templates (shared weekly/biweekly/monthly schedule per execution period)
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.reporting_cycle_templates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.reporting_cycle_templates (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_reporting_cycle_templates PRIMARY KEY,
        project_period_id BIGINT NOT NULL CONSTRAINT fk_reporting_cycle_templates_period REFERENCES dbo.project_periods(id),
        department_id BIGINT NOT NULL CONSTRAINT fk_reporting_cycle_templates_dept REFERENCES dbo.departments(id),
        cadence NVARCHAR(20) NOT NULL CONSTRAINT df_reporting_cycle_templates_cadence DEFAULT (N'WEEKLY')
            CONSTRAINT ck_reporting_cycle_templates_cadence CHECK (cadence IN (N'WEEKLY', N'BIWEEKLY', N'MONTHLY')),
        report_day_of_week TINYINT NULL
            CONSTRAINT ck_reporting_cycle_templates_dow CHECK (report_day_of_week IS NULL OR (report_day_of_week >= 0 AND report_day_of_week <= 6)),
        deadline_time_vn NVARCHAR(5) NOT NULL CONSTRAINT df_reporting_cycle_templates_time DEFAULT (N'23:59'),
        late_policy NVARCHAR(20) NOT NULL CONSTRAINT df_reporting_cycle_templates_late_policy DEFAULT (N'FLAG')
            CONSTRAINT ck_reporting_cycle_templates_late_policy CHECK (late_policy IN (N'BLOCK', N'FLAG')),
        deadline_offset_days INT NOT NULL CONSTRAINT df_reporting_cycle_templates_offset DEFAULT (0)
            CONSTRAINT ck_reporting_cycle_templates_offset CHECK (deadline_offset_days >= 0 AND deadline_offset_days <= 14),
        adjust_for_holiday_or_weekend BIT NOT NULL CONSTRAINT df_reporting_cycle_templates_adjust DEFAULT (0),
        auto_apply_on_activation BIT NOT NULL CONSTRAINT df_reporting_cycle_templates_auto DEFAULT (1),
        is_active BIT NOT NULL CONSTRAINT df_reporting_cycle_templates_active DEFAULT (1),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_reporting_cycle_templates_token DEFAULT (NEWSEQUENTIALID()),
        created_by BIGINT NOT NULL CONSTRAINT fk_reporting_cycle_templates_creator REFERENCES dbo.users(id),
        updated_by BIGINT NOT NULL CONSTRAINT fk_reporting_cycle_templates_updater REFERENCES dbo.users(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_reporting_cycle_templates_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_reporting_cycle_templates_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT uq_reporting_cycle_templates_period_dept UNIQUE (project_period_id, department_id)
    );

    CREATE INDEX ix_reporting_cycle_templates_dept ON dbo.reporting_cycle_templates(department_id, is_active);
END;

COMMIT TRANSACTION;
GO
