-- AI-PMS V5.2 Extended Council Proposal Plans, Nominations, 2nd Defense, Export Versions & Idempotency (T01)
-- 100% Additive, Idempotent, Zero DROP TABLE
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

-- 1. defense_council_plans
IF OBJECT_ID(N'dbo.defense_council_plans', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_plans (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_defense_council_plans PRIMARY KEY,
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_dcplan_sem REFERENCES dbo.academic_semesters(id),
        lead_department_id BIGINT NOT NULL CONSTRAINT fk_dcplan_dept REFERENCES dbo.departments(id),
        defense_round NVARCHAR(24) NOT NULL CONSTRAINT df_dcplan_round DEFAULT N'MAIN',
        version_number INT NOT NULL CONSTRAINT df_dcplan_ver DEFAULT 1,
        is_active BIT NOT NULL CONSTRAINT df_dcplan_active DEFAULT 1,
        status NVARCHAR(24) NOT NULL CONSTRAINT df_dcplan_status DEFAULT N'DRAFT',
        minutes_per_project INT NOT NULL CONSTRAINT df_dcplan_mins DEFAULT 45,
        room_switch_buffer_minutes INT NOT NULL CONSTRAINT df_dcplan_buf DEFAULT 15,
        allow_early_draft BIT NOT NULL CONSTRAINT df_dcplan_early DEFAULT 0,
        working_windows_json NVARCHAR(MAX) NULL,
        source_data_version INT NOT NULL CONSTRAINT df_dcplan_srcver DEFAULT 1,
        last_validated_at DATETIME2(0) NULL,
        last_validated_source_version INT NULL,
        created_by BIGINT NOT NULL CONSTRAINT fk_dcplan_created_by REFERENCES dbo.users(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_dcplan_created_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_dcplan_updated_at DEFAULT SYSUTCDATETIME(),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_dcplan_token DEFAULT NEWID(),
        CONSTRAINT ck_dcplan_round CHECK (defense_round IN (N'MAIN', N'SECOND_DEFENSE')),
        CONSTRAINT ck_dcplan_status CHECK (status IN (N'DRAFT', N'HAS_CONFLICTS', N'CONFLICT_FREE', N'EXPORTED')),
        CONSTRAINT ck_dcplan_mins CHECK (minutes_per_project BETWEEN 15 AND 180),
        CONSTRAINT ck_dcplan_buf CHECK (room_switch_buffer_minutes BETWEEN 15 AND 120),
        CONSTRAINT uq_dcplan_scope_ver UNIQUE (academic_semester_id, lead_department_id, defense_round, version_number)
    );
    CREATE UNIQUE INDEX uq_dcplan_active_scope
        ON dbo.defense_council_plans(academic_semester_id, lead_department_id, defense_round)
        WHERE is_active = 1;
END;

-- 2. defense_council_plan_nominations
IF OBJECT_ID(N'dbo.defense_council_plan_nominations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_plan_nominations (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_dcplan_nominations PRIMARY KEY,
        plan_id BIGINT NOT NULL CONSTRAINT fk_dcplan_nom_plan REFERENCES dbo.defense_council_plans(id),
        lecturer_user_id BIGINT NOT NULL CONSTRAINT fk_dcplan_nom_user REFERENCES dbo.users(id),
        department_id BIGINT NOT NULL CONSTRAINT fk_dcplan_nom_dept REFERENCES dbo.departments(id),
        major_id BIGINT NULL CONSTRAINT fk_dcplan_nom_major REFERENCES dbo.majors(id),
        allowed_roles_csv NVARCHAR(64) NOT NULL CONSTRAINT df_dcplan_nom_roles DEFAULT N'CHAIR,SECRETARY,MEMBER',
        max_councils INT NULL,
        status NVARCHAR(24) NOT NULL CONSTRAINT df_dcplan_nom_status DEFAULT N'ACTIVE',
        withdrawal_reason NVARCHAR(500) NULL,
        nominated_by BIGINT NOT NULL CONSTRAINT fk_dcplan_nom_by REFERENCES dbo.users(id),
        nominated_at DATETIME2(0) NOT NULL CONSTRAINT df_dcplan_nom_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_dcplan_nom_upd DEFAULT SYSUTCDATETIME(),
        CONSTRAINT ck_dcplan_nom_status CHECK (status IN (N'ACTIVE', N'WITHDRAWAL_REQUESTED', N'WITHDRAWN')),
        CONSTRAINT uq_dcplan_nom_plan_user UNIQUE (plan_id, lecturer_user_id)
    );
    CREATE INDEX ix_dcplan_nom_dept ON dbo.defense_council_plan_nominations(plan_id, department_id, status);
END;

-- 3. defense_council_plan_rooms
IF OBJECT_ID(N'dbo.defense_council_plan_rooms', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_plan_rooms (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_dcplan_rooms PRIMARY KEY,
        plan_id BIGINT NOT NULL CONSTRAINT fk_dcplan_room_plan REFERENCES dbo.defense_council_plans(id),
        room_id BIGINT NOT NULL,
        added_by BIGINT NOT NULL CONSTRAINT fk_dcplan_room_by REFERENCES dbo.users(id),
        added_at DATETIME2(0) NOT NULL CONSTRAINT df_dcplan_room_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_dcplan_room UNIQUE (plan_id, room_id)
    );
END;

-- 4. second_defense_registrations
IF OBJECT_ID(N'dbo.second_defense_registrations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.second_defense_registrations (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_second_defense_registrations PRIMARY KEY,
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_sdr_sem REFERENCES dbo.academic_semesters(id),
        project_id BIGINT NOT NULL CONSTRAINT fk_sdr_proj REFERENCES dbo.projects(id),
        registration_status NVARCHAR(24) NOT NULL CONSTRAINT df_sdr_status DEFAULT N'PENDING',
        first_defense_actual_date DATE NULL,
        first_council_member_count INT NULL,
        school_reference_code NVARCHAR(120) NULL,
        school_deadline_date DATE NULL,
        reason NVARCHAR(500) NULL,
        confirmed_by BIGINT NULL CONSTRAINT fk_sdr_conf_by REFERENCES dbo.users(id),
        confirmed_at DATETIME2(0) NULL,
        created_by BIGINT NOT NULL CONSTRAINT fk_sdr_created_by REFERENCES dbo.users(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_sdr_created_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_sdr_updated_at DEFAULT SYSUTCDATETIME(),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_sdr_token DEFAULT NEWID(),
        CONSTRAINT ck_sdr_status CHECK (registration_status IN (N'PENDING', N'CONFIRMED', N'REJECTED')),
        CONSTRAINT ck_sdr_member_count CHECK (first_council_member_count IS NULL OR first_council_member_count BETWEEN 3 AND 5),
        CONSTRAINT uq_sdr_sem_project UNIQUE (academic_semester_id, project_id)
    );
END;

-- 5. defense_council_export_versions
IF OBJECT_ID(N'dbo.defense_council_export_versions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_export_versions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_dc_export_versions PRIMARY KEY,
        plan_id BIGINT NOT NULL CONSTRAINT fk_dcev_plan REFERENCES dbo.defense_council_plans(id),
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_dcev_sem REFERENCES dbo.academic_semesters(id),
        lead_department_id BIGINT NOT NULL CONSTRAINT fk_dcev_dept REFERENCES dbo.departments(id),
        defense_round NVARCHAR(24) NOT NULL,
        export_version INT NOT NULL,
        file_name NVARCHAR(260) NOT NULL,
        content_sha256 NVARCHAR(64) NOT NULL,
        file_content VARBINARY(MAX) NOT NULL,
        snapshot_json NVARCHAR(MAX) NOT NULL,
        council_count INT NOT NULL,
        project_count INT NOT NULL,
        source_data_version INT NOT NULL,
        has_post_export_warning BIT NOT NULL CONSTRAINT df_dcev_warn DEFAULT 0,
        post_export_warning_note NVARCHAR(500) NULL,
        exported_by BIGINT NOT NULL CONSTRAINT fk_dcev_by REFERENCES dbo.users(id),
        exported_at DATETIME2(0) NOT NULL CONSTRAINT df_dcev_at DEFAULT SYSUTCDATETIME(),
        idempotency_key NVARCHAR(128) NULL,
        CONSTRAINT ck_dcev_round CHECK (defense_round IN (N'MAIN', N'SECOND_DEFENSE')),
        CONSTRAINT uq_dcev_plan_ver UNIQUE (plan_id, export_version)
    );
    CREATE INDEX ix_dcev_scope ON dbo.defense_council_export_versions(academic_semester_id, lead_department_id, defense_round, exported_at DESC);
END;

-- 6. council_proposal_idempotency_keys
IF OBJECT_ID(N'dbo.council_proposal_idempotency_keys', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.council_proposal_idempotency_keys (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_cp_idempotency_keys PRIMARY KEY,
        actor_user_id BIGINT NOT NULL CONSTRAINT fk_cpik_user REFERENCES dbo.users(id),
        operation NVARCHAR(64) NOT NULL,
        idempotency_key NVARCHAR(128) NOT NULL,
        request_hash NVARCHAR(64) NOT NULL,
        response_status INT NOT NULL,
        response_json NVARCHAR(MAX) NOT NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_cpik_created DEFAULT SYSUTCDATETIME(),
        expires_at DATETIME2(0) NOT NULL,
        CONSTRAINT uq_cpik_actor_op_key UNIQUE (actor_user_id, operation, idempotency_key)
    );
    CREATE INDEX ix_cpik_expires ON dbo.council_proposal_idempotency_keys(expires_at);
END;

-- 7. Additive columns on defense_council_proposals (plan link + lock metadata)
IF COL_LENGTH(N'dbo.defense_council_proposals', N'plan_id') IS NULL
    ALTER TABLE dbo.defense_council_proposals ADD plan_id BIGINT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_dcp_plan' AND parent_object_id = OBJECT_ID(N'dbo.defense_council_proposals'))
    EXEC(N'ALTER TABLE dbo.defense_council_proposals ADD CONSTRAINT fk_dcp_plan FOREIGN KEY (plan_id) REFERENCES dbo.defense_council_plans(id)');

IF COL_LENGTH(N'dbo.defense_council_proposals', N'is_locked') IS NULL
    ALTER TABLE dbo.defense_council_proposals ADD is_locked BIT NOT NULL CONSTRAINT df_dcp_is_locked DEFAULT 0;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'locked_by') IS NULL
    ALTER TABLE dbo.defense_council_proposals ADD locked_by BIGINT NULL;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'locked_at') IS NULL
    ALTER TABLE dbo.defense_council_proposals ADD locked_at DATETIME2(0) NULL;
IF COL_LENGTH(N'dbo.defense_council_proposals', N'lock_reason') IS NULL
    ALTER TABLE dbo.defense_council_proposals ADD lock_reason NVARCHAR(500) NULL;

-- 8. Additive scope columns on defense_council_proposal_projects for DB-level uniqueness per (semester, round, project)
IF COL_LENGTH(N'dbo.defense_council_proposal_projects', N'academic_semester_id') IS NULL
    ALTER TABLE dbo.defense_council_proposal_projects ADD academic_semester_id BIGINT NULL;
IF COL_LENGTH(N'dbo.defense_council_proposal_projects', N'defense_round') IS NULL
    ALTER TABLE dbo.defense_council_proposal_projects ADD defense_round NVARCHAR(24) NULL;

-- 9. Backfill legacy defense_council_proposals into active defense_council_plans
INSERT INTO dbo.defense_council_plans (academic_semester_id, lead_department_id, defense_round, version_number, is_active, status, created_by, created_at, updated_at)
SELECT DISTINCT
    p.academic_semester_id,
    p.lead_department_id,
    p.defense_round,
    1,
    1,
    N'DRAFT',
    MIN(p.created_by),
    MIN(p.created_at),
    SYSUTCDATETIME()
FROM dbo.defense_council_proposals p
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.defense_council_plans pl
    WHERE pl.academic_semester_id = p.academic_semester_id
      AND pl.lead_department_id = p.lead_department_id
      AND pl.defense_round = p.defense_round
      AND pl.is_active = 1
)
GROUP BY p.academic_semester_id, p.lead_department_id, p.defense_round;

EXEC(N'
UPDATE p
SET p.plan_id = pl.id
FROM dbo.defense_council_proposals p
JOIN dbo.defense_council_plans pl
  ON pl.academic_semester_id = p.academic_semester_id
 AND pl.lead_department_id = p.lead_department_id
 AND pl.defense_round = p.defense_round
 AND pl.is_active = 1
WHERE p.plan_id IS NULL;
');

-- Backfill academic_semester_id & defense_round on defense_council_proposal_projects (only where non-duplicate)
EXEC(N'
UPDATE dcpp
SET dcpp.academic_semester_id = p.academic_semester_id,
    dcpp.defense_round = p.defense_round
FROM dbo.defense_council_proposal_projects dcpp
JOIN dbo.defense_council_proposals p ON p.id = dcpp.proposal_id
WHERE dcpp.academic_semester_id IS NULL
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.defense_council_proposal_projects dup
      JOIN dbo.defense_council_proposals p2 ON p2.id = dup.proposal_id
      WHERE dup.id < dcpp.id
        AND dup.project_id = dcpp.project_id
        AND p2.academic_semester_id = p.academic_semester_id
        AND p2.defense_round = p.defense_round
  );
');

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.defense_council_proposal_projects') AND name = N'uq_dcpp_sem_round_project')
    EXEC(N'CREATE UNIQUE INDEX uq_dcpp_sem_round_project ON dbo.defense_council_proposal_projects(academic_semester_id, defense_round, project_id) WHERE academic_semester_id IS NOT NULL AND defense_round IS NOT NULL');

COMMIT TRANSACTION;
GO
