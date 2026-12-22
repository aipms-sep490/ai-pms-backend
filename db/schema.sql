/*
 AI-PMS Initial Database Schema
 Target: Microsoft SQL Server
 Naming convention: snake_case for tables/columns/constraints/indexes
 Primary keys: BIGINT IDENTITY unless a different key is clearly more appropriate.
*/


USE [AI_PMS];
GO


IF DB_ID(N'AI_PMS') IS NULL
BEGIN
    CREATE DATABASE [AI_PMS];
END;
GO

USE [AI_PMS];
GO

SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
GO

/* =========================================================
   ACADEMIC STRUCTURE (root tables first)
   ========================================================= */

CREATE TABLE dbo.organizations (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(255) NOT NULL,
    description     NVARCHAR(1000) NULL,
    is_active       BIT NOT NULL CONSTRAINT df_organizations_is_active DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_organizations_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_organizations_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_organizations PRIMARY KEY (id),
    CONSTRAINT uq_organizations_code UNIQUE (code)
);
GO

CREATE TABLE dbo.departments (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    organization_id BIGINT NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(255) NOT NULL,
    description     NVARCHAR(1000) NULL,
    is_active       BIT NOT NULL CONSTRAINT df_departments_is_active DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_departments_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_departments_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_departments PRIMARY KEY (id),
    CONSTRAINT uq_departments_org_code UNIQUE (organization_id, code),
    CONSTRAINT fk_departments_organization FOREIGN KEY (organization_id)
        REFERENCES dbo.organizations(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.majors (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    department_id   BIGINT NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(255) NOT NULL,
    description     NVARCHAR(1000) NULL,
    is_active       BIT NOT NULL CONSTRAINT df_majors_is_active DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_majors_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_majors_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_majors PRIMARY KEY (id),
    CONSTRAINT uq_majors_department_code UNIQUE (department_id, code),
    CONSTRAINT fk_majors_department FOREIGN KEY (department_id)
        REFERENCES dbo.departments(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.academic_semesters (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    organization_id BIGINT NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(255) NOT NULL,
    start_date      DATE NOT NULL,
    end_date        DATE NOT NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_academic_semesters_status DEFAULT (N'DRAFT'),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_academic_semesters_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_academic_semesters_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_academic_semesters PRIMARY KEY (id),
    CONSTRAINT uq_academic_semesters_org_code UNIQUE (organization_id, code),
    CONSTRAINT ck_academic_semesters_dates CHECK (end_date >= start_date),
    CONSTRAINT ck_academic_semesters_status CHECK (status IN (N'DRAFT', N'UPCOMING', N'ACTIVE', N'CLOSED', N'ARCHIVED')),
    CONSTRAINT fk_academic_semesters_organization FOREIGN KEY (organization_id)
        REFERENCES dbo.organizations(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.project_periods (
    id                          BIGINT IDENTITY(1,1) NOT NULL,
    academic_semester_id         BIGINT NOT NULL,
    code                        NVARCHAR(50) NOT NULL,
    name                        NVARCHAR(255) NOT NULL,
    period_type                 NVARCHAR(50) NOT NULL,
    start_at                    DATETIME2(0) NOT NULL,
    end_at                      DATETIME2(0) NOT NULL,
    status                      NVARCHAR(20) NOT NULL CONSTRAINT df_project_periods_status DEFAULT (N'DRAFT'),
    min_team_size               INT NULL CONSTRAINT df_project_periods_min_team_size DEFAULT (3),
    max_team_size               INT NULL CONSTRAINT df_project_periods_max_team_size DEFAULT (5),
    min_distinct_majors         INT NULL CONSTRAINT df_project_periods_min_distinct_majors DEFAULT (1),
    max_projects_per_supervisor INT NULL CONSTRAINT df_project_periods_max_projects_per_supervisor DEFAULT (5),
    allowed_project_modes       VARCHAR(200) NOT NULL CONSTRAINT df_project_periods_allowed_modes DEFAULT ('SINGLE_MAJOR,INTERDISCIPLINARY'),
    allowed_proposal_sources    VARCHAR(200) NOT NULL CONSTRAINT df_project_periods_allowed_sources DEFAULT ('PUBLISHED_TOPIC,STUDENT_PROPOSAL'),
    policy_version               INT NOT NULL CONSTRAINT df_project_periods_policy_version DEFAULT (1),
    milestone_template_id          BIGINT NULL,
    milestone_template_version_id  BIGINT NULL,
    rubric_id                   BIGINT NULL,
    created_at                  DATETIME2(0) NOT NULL CONSTRAINT df_project_periods_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at                  DATETIME2(0) NOT NULL CONSTRAINT df_project_periods_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_project_periods PRIMARY KEY (id),
    CONSTRAINT uq_project_periods_semester_code UNIQUE (academic_semester_id, code),
    CONSTRAINT ck_project_periods_dates CHECK (end_at >= start_at),
    CONSTRAINT ck_project_periods_type CHECK (period_type IN (
        N'REGISTRATION', N'PROJECT_REVIEW', N'SUPERVISOR_SELECTION',
        N'EXECUTION', N'FINAL_SUBMISSION', N'EVALUATION'
    )),
    CONSTRAINT ck_project_periods_status CHECK (status IN (N'DRAFT', N'UPCOMING', N'ACTIVE', N'CLOSED', N'ARCHIVED')),
    CONSTRAINT ck_project_periods_team_size CHECK (
        (min_team_size IS NULL AND max_team_size IS NULL) OR
        (min_team_size >= 1 AND max_team_size >= min_team_size)
    ),
    CONSTRAINT ck_project_periods_majors CHECK (
        min_distinct_majors IS NULL OR
        (min_distinct_majors >= 1 AND (max_team_size IS NULL OR min_distinct_majors <= max_team_size))
    ),
    CONSTRAINT ck_project_periods_supervisor CHECK (
        max_projects_per_supervisor IS NULL OR max_projects_per_supervisor >= 1
    ),
    CONSTRAINT ck_project_periods_policy_version CHECK (policy_version >= 1),
    CONSTRAINT fk_project_periods_semester FOREIGN KEY (academic_semester_id)
        REFERENCES dbo.academic_semesters(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   IDENTITY / RBAC
   ========================================================= */

CREATE TABLE dbo.roles (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(100) NOT NULL,
    description     NVARCHAR(500) NULL,
    is_system_role  BIT NOT NULL CONSTRAINT df_roles_is_system_role DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_roles_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_roles_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_roles PRIMARY KEY (id),
    CONSTRAINT uq_roles_code UNIQUE (code)
);
GO

CREATE TABLE dbo.permissions (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    code                    NVARCHAR(100) NOT NULL,
    name                    NVARCHAR(150) NOT NULL,
    description             NVARCHAR(500) NULL,
    is_system_permission    BIT NOT NULL CONSTRAINT df_permissions_is_system_permission DEFAULT (0),
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_permissions_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_permissions_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_permissions PRIMARY KEY (id),
    CONSTRAINT uq_permissions_code UNIQUE (code)
);
GO

CREATE TABLE dbo.users (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    department_id   BIGINT NULL,  -- lecturer / department staff affiliation
    major_id        BIGINT NULL,  -- student major; department is derived through majors
    email           NVARCHAR(320) NOT NULL,
    password_hash   NVARCHAR(500) NOT NULL,
    full_name       NVARCHAR(255) NOT NULL,
    phone           NVARCHAR(30) NULL,
    student_code    NVARCHAR(50) NULL,
    curriculum_code NVARCHAR(100) NULL,
    google_enrollment_pending BIT NOT NULL CONSTRAINT df_users_google_enrollment_pending DEFAULT (0),
    must_change_password BIT NOT NULL CONSTRAINT df_users_must_change_password DEFAULT (0),
    employee_code   NVARCHAR(50) NULL,
    title           NVARCHAR(100) NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_users_status DEFAULT (N'ACTIVE'),
    academic_profile_status NVARCHAR(20) NOT NULL CONSTRAINT df_users_academic_profile_status DEFAULT (N'PENDING'),
    academic_profile_reviewed_by BIGINT NULL,
    academic_profile_reviewed_at DATETIME2(0) NULL,
    academic_profile_rejection_reason NVARCHAR(2000) NULL,
    access_failed_count INT NOT NULL CONSTRAINT df_users_access_failed_count DEFAULT (0),
    lockout_end_at  DATETIME2(0) NULL,
    password_changed_at DATETIME2(0) NULL,
    last_login_at   DATETIME2(0) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_users_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_users_updated_at DEFAULT (SYSUTCDATETIME()),
    row_version     ROWVERSION NOT NULL,
    CONSTRAINT pk_users PRIMARY KEY (id),
    CONSTRAINT uq_users_email UNIQUE (email),
    CONSTRAINT ck_users_status CHECK (status IN (N'ACTIVE', N'INACTIVE', N'SUSPENDED')),
    CONSTRAINT ck_users_academic_profile_status CHECK (academic_profile_status IN (N'PENDING', N'VERIFIED', N'REJECTED')),
    CONSTRAINT ck_users_access_failed_count CHECK (access_failed_count >= 0),
    CONSTRAINT fk_users_department FOREIGN KEY (department_id)
        REFERENCES dbo.departments(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_users_major FOREIGN KEY (major_id)
        REFERENCES dbo.majors(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_users_academic_profile_reviewer FOREIGN KEY (academic_profile_reviewed_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_users_student_code_not_null
ON dbo.users(student_code)
WHERE student_code IS NOT NULL;
GO

CREATE UNIQUE INDEX ux_users_employee_code_not_null
ON dbo.users(employee_code)
WHERE employee_code IS NOT NULL;
GO

CREATE TABLE dbo.user_roles (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    user_id         BIGINT NOT NULL,
    role_id         BIGINT NOT NULL,
    assigned_by     BIGINT NULL,
    assigned_at     DATETIME2(0) NOT NULL CONSTRAINT df_user_roles_assigned_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_user_roles PRIMARY KEY (id),
    CONSTRAINT uq_user_roles_user_role UNIQUE (user_id, role_id),
    CONSTRAINT fk_user_roles_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_user_roles_role FOREIGN KEY (role_id)
        REFERENCES dbo.roles(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_user_roles_assigned_by FOREIGN KEY (assigned_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.role_permissions (
    role_id         BIGINT NOT NULL,
    permission_id   BIGINT NOT NULL,
    assigned_by     BIGINT NULL,
    assigned_at     DATETIME2(0) NOT NULL CONSTRAINT df_role_permissions_assigned_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_role_permissions PRIMARY KEY (role_id, permission_id),
    CONSTRAINT fk_role_permissions_role FOREIGN KEY (role_id)
        REFERENCES dbo.roles(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_role_permissions_permission FOREIGN KEY (permission_id)
        REFERENCES dbo.permissions(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_role_permissions_assigned_by FOREIGN KEY (assigned_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.refresh_tokens (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    user_id             BIGINT NOT NULL,
    token_hash          VARBINARY(64) NOT NULL,
    family_id           UNIQUEIDENTIFIER NOT NULL,
    expires_at          DATETIME2(0) NOT NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_refresh_tokens_created_at DEFAULT (SYSUTCDATETIME()),
    created_by_ip       NVARCHAR(45) NULL,
    user_agent          NVARCHAR(500) NULL,
    revoked_at          DATETIME2(0) NULL,
    revoked_by_ip       NVARCHAR(45) NULL,
    replaced_by_token_id BIGINT NULL,
    reuse_detected_at   DATETIME2(0) NULL,
    CONSTRAINT pk_refresh_tokens PRIMARY KEY (id),
    CONSTRAINT uq_refresh_tokens_token_hash UNIQUE (token_hash),
    CONSTRAINT ck_refresh_tokens_expires_at CHECK (expires_at > created_at),
    CONSTRAINT ck_refresh_tokens_revoked_at CHECK (revoked_at IS NULL OR revoked_at >= created_at),
    CONSTRAINT ck_refresh_tokens_reuse_detected_at CHECK (reuse_detected_at IS NULL OR reuse_detected_at >= created_at),
    CONSTRAINT fk_refresh_tokens_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_refresh_tokens_replaced_by FOREIGN KEY (replaced_by_token_id)
        REFERENCES dbo.refresh_tokens(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.password_reset_tokens (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    user_id         BIGINT NOT NULL,
    token_hash      VARBINARY(64) NOT NULL,
    expires_at      DATETIME2(0) NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_password_reset_tokens_created_at DEFAULT (SYSUTCDATETIME()),
    requested_by_ip NVARCHAR(45) NULL,
    used_at         DATETIME2(0) NULL,
    CONSTRAINT pk_password_reset_tokens PRIMARY KEY (id),
    CONSTRAINT uq_password_reset_tokens_token_hash UNIQUE (token_hash),
    CONSTRAINT ck_password_reset_tokens_expires_at CHECK (expires_at > created_at),
    CONSTRAINT ck_password_reset_tokens_used_at CHECK (used_at IS NULL OR used_at >= created_at),
    CONSTRAINT fk_password_reset_tokens_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE CASCADE ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.audit_logs (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    actor_user_id   BIGINT NULL,
    action          NVARCHAR(100) NOT NULL,
    entity_type     NVARCHAR(100) NOT NULL,
    entity_id       NVARCHAR(100) NULL,
    outcome         NVARCHAR(20) NOT NULL CONSTRAINT df_audit_logs_outcome DEFAULT (N'SUCCESS'),
    correlation_id  UNIQUEIDENTIFIER NULL,
    ip_address      NVARCHAR(45) NULL,
    user_agent      NVARCHAR(500) NULL,
    details_json    NVARCHAR(MAX) NULL,
    occurred_at     DATETIME2(0) NOT NULL CONSTRAINT df_audit_logs_occurred_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_audit_logs PRIMARY KEY (id),
    CONSTRAINT ck_audit_logs_outcome CHECK (outcome IN (N'SUCCESS', N'FAILURE', N'DENIED')),
    CONSTRAINT ck_audit_logs_details_json CHECK (details_json IS NULL OR ISJSON(details_json) = 1),
    CONSTRAINT fk_audit_logs_actor FOREIGN KEY (actor_user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   TEAM
   ========================================================= */

CREATE TABLE dbo.teams (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    academic_semester_id BIGINT NOT NULL,
    code                NVARCHAR(50) NOT NULL,
    name                NVARCHAR(255) NOT NULL,
    description         NVARCHAR(1000) NULL,
    status              NVARCHAR(20) NOT NULL CONSTRAINT df_teams_status DEFAULT (N'FORMING'),
    created_by          BIGINT NOT NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_teams_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at          DATETIME2(0) NOT NULL CONSTRAINT df_teams_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_teams PRIMARY KEY (id),
    CONSTRAINT uq_teams_semester_code UNIQUE (academic_semester_id, code),
    -- Supports a composite FK from team_members so the member semester must match the team semester.
    CONSTRAINT uq_teams_id_semester UNIQUE (id, academic_semester_id),
    CONSTRAINT ck_teams_status CHECK (status IN (N'FORMING', N'ELIGIBLE', N'LOCKED', N'DISBANDED')),
    CONSTRAINT fk_teams_semester FOREIGN KEY (academic_semester_id)
        REFERENCES dbo.academic_semesters(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_teams_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.team_members (
    id                   BIGINT IDENTITY(1,1) NOT NULL,
    team_id              BIGINT NOT NULL,
    academic_semester_id BIGINT NOT NULL,
    user_id              BIGINT NOT NULL,
    is_leader            BIT NOT NULL CONSTRAINT df_team_members_is_leader DEFAULT (0),
    joined_at            DATETIME2(0) NOT NULL CONSTRAINT df_team_members_joined_at DEFAULT (SYSUTCDATETIME()),
    left_at              DATETIME2(0) NULL,
    created_at           DATETIME2(0) NOT NULL CONSTRAINT df_team_members_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at           DATETIME2(0) NOT NULL CONSTRAINT df_team_members_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_team_members PRIMARY KEY (id),
    CONSTRAINT uq_team_members_team_user UNIQUE (team_id, user_id),
    CONSTRAINT ck_team_members_left_at CHECK (left_at IS NULL OR left_at >= joined_at),
    -- Composite FK guarantees academic_semester_id always matches the selected team.
    CONSTRAINT fk_team_members_team FOREIGN KEY (team_id, academic_semester_id)
        REFERENCES dbo.teams(id, academic_semester_id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_team_members_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_team_members_one_leader_per_team
ON dbo.team_members(team_id)
WHERE is_leader = 1 AND left_at IS NULL;
GO

-- A user can belong to only one active team in the same academic semester.
CREATE UNIQUE INDEX ux_team_members_one_active_team_per_semester
ON dbo.team_members(academic_semester_id, user_id)
WHERE left_at IS NULL;
GO

CREATE TABLE dbo.team_invitations (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    team_id         BIGINT NOT NULL,
    invited_user_id BIGINT NOT NULL,
    invited_by      BIGINT NOT NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_team_invitations_status DEFAULT (N'PENDING'),
    message         NVARCHAR(1000) NULL,
    expires_at      DATETIME2(0) NULL,
    responded_at    DATETIME2(0) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_team_invitations_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_team_invitations_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_team_invitations PRIMARY KEY (id),
    CONSTRAINT ck_team_invitations_status CHECK (status IN (N'PENDING', N'ACCEPTED', N'REJECTED', N'CANCELLED', N'EXPIRED')),
    CONSTRAINT fk_team_invitations_team FOREIGN KEY (team_id)
        REFERENCES dbo.teams(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_team_invitations_invited_user FOREIGN KEY (invited_user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_invitations_invited_by FOREIGN KEY (invited_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_team_invitations_pending
ON dbo.team_invitations(team_id, invited_user_id)
WHERE status = N'PENDING';
GO

/* =========================================================
   PROJECT
   ========================================================= */

CREATE TABLE dbo.projects (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    team_id         BIGINT NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    title           NVARCHAR(500) NOT NULL,
    description     NVARCHAR(MAX) NULL,
    objectives      NVARCHAR(MAX) NULL,
    status          NVARCHAR(30) NOT NULL CONSTRAINT df_projects_status DEFAULT (N'DRAFT'),
    registered_at   DATETIME2(0) NOT NULL CONSTRAINT df_projects_registered_at DEFAULT (SYSUTCDATETIME()),
    submitted_at    DATETIME2(0) NULL,
    approved_at     DATETIME2(0) NULL,
    completed_at    DATETIME2(0) NULL,
    created_by      BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_projects_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_projects_updated_at DEFAULT (SYSUTCDATETIME()),
    problem_statement NVARCHAR(MAX) NULL,
    expected_output NVARCHAR(MAX) NULL,
    row_version     ROWVERSION NOT NULL,
    CONSTRAINT pk_projects PRIMARY KEY (id),
    CONSTRAINT uq_projects_code UNIQUE (code),
    CONSTRAINT ck_projects_status CHECK (status IN (
        N'DRAFT', N'SUBMITTED', N'UNDER_REVIEW', N'REVISION_REQUIRED', N'REJECTED', N'APPROVED',
        N'SUPERVISOR_PENDING', N'ACTIVE', N'FINAL_SUBMISSION', N'COMPLETED', N'ARCHIVED'
    )),
    CONSTRAINT fk_projects_team FOREIGN KEY (team_id)
        REFERENCES dbo.teams(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_projects_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE NONCLUSTERED INDEX uq_projects_active_team
ON dbo.projects (team_id)
WHERE status IN (
    N'DRAFT', N'SUBMITTED', N'UNDER_REVIEW', N'REVISION_REQUIRED',
    N'APPROVED', N'SUPERVISOR_PENDING', N'ACTIVE', N'FINAL_SUBMISSION'
);
GO

CREATE TABLE dbo.project_majors (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    major_id        BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_project_majors_created_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_project_majors PRIMARY KEY (id),
    CONSTRAINT uq_project_majors_project_major UNIQUE (project_id, major_id),
    CONSTRAINT fk_project_majors_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_project_majors_major FOREIGN KEY (major_id)
        REFERENCES dbo.majors(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.tags (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    name            NVARCHAR(100) NOT NULL,
    normalized_name NVARCHAR(100) NOT NULL,
    tag_type        NVARCHAR(30) NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_tags_created_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_tags PRIMARY KEY (id),
    CONSTRAINT uq_tags_normalized_name_type UNIQUE (normalized_name, tag_type),
    CONSTRAINT ck_tags_type CHECK (tag_type IN (N'DOMAIN', N'TECHNOLOGY', N'KEYWORD'))
);
GO

CREATE TABLE dbo.project_tags (
    project_id      BIGINT NOT NULL,
    tag_id          BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_project_tags_created_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_project_tags PRIMARY KEY CLUSTERED (project_id, tag_id),
    CONSTRAINT fk_project_tags_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_project_tags_tag FOREIGN KEY (tag_id)
        REFERENCES dbo.tags(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE NONCLUSTERED INDEX ix_project_tags_tag_project ON dbo.project_tags (tag_id, project_id);
GO

CREATE TABLE dbo.project_status_history (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    old_status      NVARCHAR(30) NULL,
    new_status      NVARCHAR(30) NOT NULL,
    changed_by      BIGINT NOT NULL,
    reason          NVARCHAR(1000) NULL,
    changed_at      DATETIME2(0) NOT NULL CONSTRAINT df_project_status_history_changed_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_project_status_history PRIMARY KEY (id),
    CONSTRAINT ck_project_status_history_old CHECK (old_status IS NULL OR old_status IN (
        N'DRAFT', N'SUBMITTED', N'UNDER_REVIEW', N'REVISION_REQUIRED', N'REJECTED', N'APPROVED',
        N'SUPERVISOR_PENDING', N'ACTIVE', N'FINAL_SUBMISSION', N'COMPLETED', N'ARCHIVED'
    )),
    CONSTRAINT ck_project_status_history_new CHECK (new_status IN (
        N'DRAFT', N'SUBMITTED', N'UNDER_REVIEW', N'REVISION_REQUIRED', N'REJECTED', N'APPROVED',
        N'SUPERVISOR_PENDING', N'ACTIVE', N'FINAL_SUBMISSION', N'COMPLETED', N'ARCHIVED'
    )),
    CONSTRAINT fk_project_status_history_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_project_status_history_changed_by FOREIGN KEY (changed_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   SUPERVISOR
   ========================================================= */

CREATE TABLE dbo.supervisor_profiles (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    user_id         BIGINT NOT NULL,
    bio             NVARCHAR(MAX) NULL,
    max_active_projects INT NULL,
    is_available    BIT NOT NULL CONSTRAINT df_supervisor_profiles_is_available DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_profiles_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_profiles_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_supervisor_profiles PRIMARY KEY (id),
    CONSTRAINT uq_supervisor_profiles_user UNIQUE (user_id),
    CONSTRAINT ck_supervisor_profiles_capacity CHECK (max_active_projects IS NULL OR max_active_projects >= 0),
    CONSTRAINT fk_supervisor_profiles_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.supervisor_expertise (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    supervisor_profile_id   BIGINT NOT NULL,
    expertise_name          NVARCHAR(255) NOT NULL,
    proficiency_level       NVARCHAR(50) NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_expertise_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_expertise_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_supervisor_expertise PRIMARY KEY (id),
    CONSTRAINT uq_supervisor_expertise_name UNIQUE (supervisor_profile_id, expertise_name),
    CONSTRAINT fk_supervisor_expertise_profile FOREIGN KEY (supervisor_profile_id)
        REFERENCES dbo.supervisor_profiles(id) ON DELETE CASCADE ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.supervisor_requests (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    project_id              BIGINT NOT NULL,
    supervisor_profile_id   BIGINT NOT NULL,
    requested_by            BIGINT NOT NULL,
    assignment_type         VARCHAR(30) NOT NULL CONSTRAINT df_supervisor_requests_assignment_type DEFAULT ('PRIMARY'),
    major_id                BIGINT NULL,
    status                  NVARCHAR(20) NOT NULL CONSTRAINT df_supervisor_requests_status DEFAULT (N'PENDING'),
    request_message         NVARCHAR(2000) NULL,
    response_message        NVARCHAR(2000) NULL,
    requested_at            DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_requests_requested_at DEFAULT (SYSUTCDATETIME()),
    expires_at              DATETIME2(0) NULL,
    responded_at            DATETIME2(0) NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_requests_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_requests_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_supervisor_requests PRIMARY KEY (id),
    CONSTRAINT ck_supervisor_requests_status CHECK (status IN (N'PENDING', N'ACCEPTED', N'REJECTED', N'CANCELLED', N'EXPIRED', N'RELEASED')),
    CONSTRAINT ck_supervisor_requests_assignment_type CHECK (assignment_type IN ('PRIMARY','DISCIPLINE_MENTOR')),
    CONSTRAINT ck_supervisor_requests_assignment_slot CHECK ((assignment_type = 'PRIMARY' AND major_id IS NULL)
        OR (assignment_type = 'DISCIPLINE_MENTOR' AND major_id IS NOT NULL)),
    CONSTRAINT fk_supervisor_requests_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_requests_profile FOREIGN KEY (supervisor_profile_id)
        REFERENCES dbo.supervisor_profiles(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_requests_requested_by FOREIGN KEY (requested_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_requests_major FOREIGN KEY (major_id)
        REFERENCES dbo.majors(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_supervisor_requests_pending
ON dbo.supervisor_requests(project_id, supervisor_profile_id, assignment_type, major_id)
WHERE status = N'PENDING';
GO

CREATE TABLE dbo.supervisor_assignments (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    project_id              BIGINT NOT NULL,
    supervisor_profile_id   BIGINT NOT NULL,
    supervisor_request_id   BIGINT NOT NULL,
    is_primary              BIT NOT NULL CONSTRAINT df_supervisor_assignments_is_primary DEFAULT (0),
    assignment_type         VARCHAR(30) NOT NULL CONSTRAINT df_supervisor_assignments_assignment_type DEFAULT ('PRIMARY'),
    major_id                BIGINT NULL,
    assigned_by             BIGINT NULL,
    ended_by                BIGINT NULL,
    end_reason              NVARCHAR(2000) NULL,
    replaces_assignment_id  BIGINT NULL,
    assigned_at             DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_assignments_assigned_at DEFAULT (SYSUTCDATETIME()),
    ended_at                DATETIME2(0) NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_assignments_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_assignments_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_supervisor_assignments PRIMARY KEY (id),
    CONSTRAINT uq_supervisor_assignments_request UNIQUE (supervisor_request_id),
    CONSTRAINT ck_supervisor_assignments_dates CHECK (ended_at IS NULL OR ended_at >= assigned_at),
    CONSTRAINT ck_supervisor_assignments_assignment_type CHECK (assignment_type IN ('PRIMARY','DISCIPLINE_MENTOR')),
    CONSTRAINT ck_supervisor_assignments_assignment_slot CHECK ((assignment_type = 'PRIMARY' AND major_id IS NULL)
        OR (assignment_type = 'DISCIPLINE_MENTOR' AND major_id IS NOT NULL AND is_primary = 0)),
    CONSTRAINT fk_supervisor_assignments_assigned_by FOREIGN KEY (assigned_by) REFERENCES dbo.users(id),
    CONSTRAINT fk_supervisor_assignments_ended_by FOREIGN KEY (ended_by) REFERENCES dbo.users(id),
    CONSTRAINT fk_supervisor_assignments_replaces_assignment_id FOREIGN KEY (replaces_assignment_id) REFERENCES dbo.supervisor_assignments(id),
    CONSTRAINT fk_supervisor_assignments_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_assignments_profile FOREIGN KEY (supervisor_profile_id)
        REFERENCES dbo.supervisor_profiles(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_assignments_request FOREIGN KEY (supervisor_request_id)
        REFERENCES dbo.supervisor_requests(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_assignments_major FOREIGN KEY (major_id)
        REFERENCES dbo.majors(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_supervisor_assignments_replacement
ON dbo.supervisor_assignments(replaces_assignment_id) WHERE replaces_assignment_id IS NOT NULL;
GO

CREATE UNIQUE INDEX ux_supervisor_assignments_active_major_mentor
ON dbo.supervisor_assignments(project_id, major_id)
WHERE assignment_type = 'DISCIPLINE_MENTOR' AND ended_at IS NULL;
GO

CREATE UNIQUE INDEX ux_supervisor_assignments_one_primary_active
ON dbo.supervisor_assignments(project_id)
WHERE is_primary = 1 AND ended_at IS NULL;
GO

CREATE TABLE dbo.team_leader_change_requests (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    team_id                 BIGINT NOT NULL,
    project_id              BIGINT NOT NULL,
    requested_by            BIGINT NOT NULL,
    current_leader_user_id BIGINT NOT NULL,
    new_leader_user_id     BIGINT NOT NULL,
    mentor_profile_id       BIGINT NULL,
    status                  NVARCHAR(20) NOT NULL CONSTRAINT df_team_leader_change_requests_status DEFAULT (N'PENDING'),
    request_message         NVARCHAR(2000) NULL,
    response_message        NVARCHAR(2000) NULL,
    requested_at            DATETIME2(0) NOT NULL CONSTRAINT df_team_leader_change_requests_requested_at DEFAULT (SYSUTCDATETIME()),
    responded_at            DATETIME2(0) NULL,
    decided_by_user_id      BIGINT NULL,
    decision_source         NVARCHAR(32) NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_team_leader_change_requests_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_team_leader_change_requests_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_team_leader_change_requests PRIMARY KEY (id),
    CONSTRAINT ck_team_leader_change_requests_status CHECK (status IN (N'PENDING', N'APPROVED', N'REJECTED', N'CANCELLED')),
    CONSTRAINT ck_team_leader_change_requests_decision_source CHECK (decision_source IS NULL OR decision_source IN (N'MENTOR', N'DEPARTMENT_STAFF', N'DEPARTMENT_FORCE')),
    CONSTRAINT fk_team_leader_change_requests_team FOREIGN KEY (team_id)
        REFERENCES dbo.teams(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_requested_by FOREIGN KEY (requested_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_current_leader FOREIGN KEY (current_leader_user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_new_leader FOREIGN KEY (new_leader_user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_mentor_profile FOREIGN KEY (mentor_profile_id)
        REFERENCES dbo.supervisor_profiles(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_team_leader_change_requests_decided_by FOREIGN KEY (decided_by_user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE UNIQUE INDEX ux_team_leader_change_requests_pending
ON dbo.team_leader_change_requests(team_id)
WHERE status = N'PENDING';
GO

CREATE INDEX ix_team_leader_change_requests_team_status
ON dbo.team_leader_change_requests(team_id, status);
GO

CREATE INDEX ix_team_leader_change_requests_mentor_status
ON dbo.team_leader_change_requests(mentor_profile_id, status);
GO

/* =========================================================
   EXECUTION - MILESTONES / TASKS
   ========================================================= */

CREATE TABLE dbo.milestones (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    title           NVARCHAR(255) NOT NULL,
    description     NVARCHAR(MAX) NULL,
    start_date      DATE NULL,
    due_date        DATE NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_milestones_status DEFAULT (N'PLANNED'),
    sort_order      INT NOT NULL CONSTRAINT df_milestones_sort_order DEFAULT (0),
    created_by      BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_milestones_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_milestones_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_milestones PRIMARY KEY (id),
    CONSTRAINT ck_milestones_dates CHECK (due_date IS NULL OR start_date IS NULL OR due_date >= start_date),
    CONSTRAINT ck_milestones_status CHECK (status IN (N'PLANNED', N'IN_PROGRESS', N'COMPLETED', N'CANCELLED')),
    CONSTRAINT fk_milestones_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_milestones_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.milestone_dependencies (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    milestone_id        BIGINT NOT NULL,
    depends_on_milestone_id BIGINT NOT NULL,
    dependency_type     NVARCHAR(30) NOT NULL CONSTRAINT df_milestone_dependencies_type DEFAULT (N'FINISH_TO_START'),
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_milestone_dependencies_created_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_milestone_dependencies PRIMARY KEY (id),
    CONSTRAINT uq_milestone_dependencies_pair UNIQUE (milestone_id, depends_on_milestone_id),
    CONSTRAINT ck_milestone_dependencies_not_self CHECK (milestone_id <> depends_on_milestone_id),
    CONSTRAINT ck_milestone_dependencies_type CHECK (dependency_type = N'FINISH_TO_START'),
    CONSTRAINT fk_milestone_dependencies_milestone FOREIGN KEY (milestone_id)
        REFERENCES dbo.milestones(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_milestone_dependencies_depends_on FOREIGN KEY (depends_on_milestone_id)
        REFERENCES dbo.milestones(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.tasks (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    milestone_id    BIGINT NOT NULL,
    parent_task_id  BIGINT NULL,
    title           NVARCHAR(255) NOT NULL,
    description     NVARCHAR(MAX) NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_tasks_status DEFAULT (N'TODO'),
    priority        NVARCHAR(20) NULL,
    start_at        DATETIME2(0) NULL,
    due_at          DATETIME2(0) NULL,
    completed_at    DATETIME2(0) NULL,
    created_by      BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_tasks_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_tasks_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_tasks PRIMARY KEY (id),
    CONSTRAINT ck_tasks_status CHECK (status IN (N'TODO', N'IN_PROGRESS', N'BLOCKED', N'IN_REVIEW', N'DONE', N'CANCELLED')),
    CONSTRAINT ck_tasks_priority CHECK (priority IS NULL OR priority IN (N'LOW', N'MEDIUM', N'HIGH', N'CRITICAL')),
    CONSTRAINT ck_tasks_dates CHECK (due_at IS NULL OR start_at IS NULL OR due_at >= start_at),
    CONSTRAINT fk_tasks_milestone FOREIGN KEY (milestone_id)
        REFERENCES dbo.milestones(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_tasks_parent FOREIGN KEY (parent_task_id)
        REFERENCES dbo.tasks(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_tasks_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.task_assignees (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    task_id         BIGINT NOT NULL,
    user_id         BIGINT NOT NULL,
    assigned_by     BIGINT NOT NULL,
    assigned_at     DATETIME2(0) NOT NULL CONSTRAINT df_task_assignees_assigned_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_task_assignees PRIMARY KEY (id),
    CONSTRAINT uq_task_assignees_task_user UNIQUE (task_id, user_id),
    CONSTRAINT fk_task_assignees_task FOREIGN KEY (task_id)
        REFERENCES dbo.tasks(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_task_assignees_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_task_assignees_assigned_by FOREIGN KEY (assigned_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.task_dependencies (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    task_id             BIGINT NOT NULL,
    depends_on_task_id  BIGINT NOT NULL,
    dependency_type     NVARCHAR(30) NOT NULL CONSTRAINT df_task_dependencies_type DEFAULT (N'FINISH_TO_START'),
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_task_dependencies_created_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_task_dependencies PRIMARY KEY (id),
    CONSTRAINT uq_task_dependencies_pair UNIQUE (task_id, depends_on_task_id),
    CONSTRAINT ck_task_dependencies_not_self CHECK (task_id <> depends_on_task_id),
    CONSTRAINT ck_task_dependencies_type CHECK (dependency_type IN (N'FINISH_TO_START', N'START_TO_START', N'FINISH_TO_FINISH', N'START_TO_FINISH')),
    CONSTRAINT fk_task_dependencies_task FOREIGN KEY (task_id)
        REFERENCES dbo.tasks(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_task_dependencies_depends_on FOREIGN KEY (depends_on_task_id)
        REFERENCES dbo.tasks(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.task_status_history (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    task_id         BIGINT NOT NULL,
    old_status      NVARCHAR(20) NULL,
    new_status      NVARCHAR(20) NOT NULL,
    changed_by      BIGINT NOT NULL,
    reason          NVARCHAR(1000) NULL,
    changed_at      DATETIME2(0) NOT NULL CONSTRAINT df_task_status_history_changed_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_task_status_history PRIMARY KEY (id),
    CONSTRAINT ck_task_status_history_old CHECK (old_status IS NULL OR old_status IN (N'TODO', N'IN_PROGRESS', N'BLOCKED', N'IN_REVIEW', N'DONE', N'CANCELLED')),
    CONSTRAINT ck_task_status_history_new CHECK (new_status IN (N'TODO', N'IN_PROGRESS', N'BLOCKED', N'IN_REVIEW', N'DONE', N'CANCELLED')),
    CONSTRAINT fk_task_status_history_task FOREIGN KEY (task_id)
        REFERENCES dbo.tasks(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_task_status_history_changed_by FOREIGN KEY (changed_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   PROGRESS & COLLABORATION
   ========================================================= */

CREATE TABLE dbo.progress_reports (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    project_id          BIGINT NOT NULL,
    submitted_by        BIGINT NOT NULL,
    report_type         NVARCHAR(20) NOT NULL,
    period_start        DATE NOT NULL,
    period_end          DATE NOT NULL,
    summary             NVARCHAR(MAX) NOT NULL,
    completed_work      NVARCHAR(MAX) NULL,
    planned_work        NVARCHAR(MAX) NULL,
    issues_and_risks    NVARCHAR(MAX) NULL,
    status              NVARCHAR(20) NOT NULL CONSTRAINT df_progress_reports_status DEFAULT (N'DRAFT'),
    submitted_at        DATETIME2(0) NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_progress_reports_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at          DATETIME2(0) NOT NULL CONSTRAINT df_progress_reports_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_progress_reports PRIMARY KEY (id),
    CONSTRAINT uq_progress_reports_period UNIQUE (project_id, report_type, period_start, period_end),
    CONSTRAINT ck_progress_reports_type CHECK (report_type IN (N'WEEKLY', N'MONTHLY')),
    CONSTRAINT ck_progress_reports_status CHECK (status IN (N'DRAFT', N'SUBMITTED', N'REVIEWED')),
    CONSTRAINT ck_progress_reports_dates CHECK (period_end >= period_start),
    CONSTRAINT fk_progress_reports_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_progress_reports_submitted_by FOREIGN KEY (submitted_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.meetings (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    title           NVARCHAR(255) NOT NULL,
    agenda          NVARCHAR(MAX) NULL,
    meeting_notes   NVARCHAR(MAX) NULL,
    start_at        DATETIME2(0) NOT NULL,
    end_at          DATETIME2(0) NULL,
    location        NVARCHAR(500) NULL,
    online_url      NVARCHAR(1000) NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_meetings_status DEFAULT (N'SCHEDULED'),
    created_by      BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_meetings_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_meetings_updated_at DEFAULT (SYSUTCDATETIME()),
    meeting_delivery_mode VARCHAR(20) NULL CONSTRAINT df_meetings_delivery_mode DEFAULT ('ONSITE'),
    video_channel   VARCHAR(30) NULL CONSTRAINT df_meetings_video_channel DEFAULT ('NONE'),
    CONSTRAINT pk_meetings PRIMARY KEY (id),
    CONSTRAINT ck_meetings_dates CHECK (end_at IS NULL OR end_at >= start_at),
    CONSTRAINT ck_meetings_status CHECK (status IN (N'SCHEDULED', N'COMPLETED', N'CANCELLED')),
    CONSTRAINT ck_meetings_delivery_mode CHECK (meeting_delivery_mode IN ('ONSITE','REMOTE','HYBRID')),
    CONSTRAINT ck_meetings_video_channel CHECK (video_channel IN ('NONE','EXTERNAL_LINK','IN_APP_VIDEO')),
    CONSTRAINT fk_meetings_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_meetings_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.meeting_participants (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    meeting_id      BIGINT NOT NULL,
    user_id         BIGINT NOT NULL,
    attendance_status NVARCHAR(20) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_meeting_participants_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_meeting_participants_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_meeting_participants PRIMARY KEY (id),
    CONSTRAINT uq_meeting_participants_meeting_user UNIQUE (meeting_id, user_id),
    CONSTRAINT ck_meeting_participants_attendance CHECK (attendance_status IS NULL OR attendance_status IN (N'INVITED', N'ACCEPTED', N'DECLINED', N'ATTENDED', N'ABSENT')),
    CONSTRAINT fk_meeting_participants_meeting FOREIGN KEY (meeting_id)
        REFERENCES dbo.meetings(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_meeting_participants_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.meeting_video_sessions (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_video_sessions PRIMARY KEY,
    meeting_id BIGINT NOT NULL,
    provider VARCHAR(30) NOT NULL,
    provider_room_key VARCHAR(255) NOT NULL,
    status VARCHAR(20) NOT NULL,
    started_by BIGINT NULL,
    started_at DATETIME2(7) NULL,
    ended_at DATETIME2(7) NULL,
    failure_code VARCHAR(80) NULL,
    concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_meeting_video_sessions_token DEFAULT NEWSEQUENTIALID(),
    created_at DATETIME2(7) NOT NULL CONSTRAINT df_meeting_video_sessions_created DEFAULT SYSUTCDATETIME(),
    updated_at DATETIME2(7) NOT NULL CONSTRAINT df_meeting_video_sessions_updated DEFAULT SYSUTCDATETIME(),
    CONSTRAINT pk_meeting_video_sessions_check CHECK(status IN ('CREATED','LIVE','ENDED','FAILED')),
    CONSTRAINT fk_meeting_video_sessions_meeting FOREIGN KEY(meeting_id) REFERENCES dbo.meetings(id),
    CONSTRAINT fk_meeting_video_sessions_started_by FOREIGN KEY(started_by) REFERENCES dbo.users(id)
);
CREATE UNIQUE INDEX uq_meeting_video_sessions_room ON dbo.meeting_video_sessions(provider,provider_room_key);
CREATE UNIQUE INDEX ux_meeting_video_sessions_one_active ON dbo.meeting_video_sessions(meeting_id) WHERE status IN ('CREATED','LIVE');
CREATE INDEX ix_meeting_video_sessions_meeting_status ON dbo.meeting_video_sessions(meeting_id,status);
GO
CREATE TABLE dbo.meeting_video_participant_bindings (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_video_bindings PRIMARY KEY,
    meeting_video_session_id BIGINT NOT NULL,
    user_id BIGINT NOT NULL,
    provider_participant_identity VARCHAR(255) NOT NULL,
    created_at DATETIME2(7) NOT NULL CONSTRAINT df_meeting_video_bindings_created DEFAULT SYSUTCDATETIME(),
    CONSTRAINT fk_meeting_video_bindings_session FOREIGN KEY(meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id) ON DELETE CASCADE,
    CONSTRAINT fk_meeting_video_bindings_user FOREIGN KEY(user_id) REFERENCES dbo.users(id)
);
CREATE UNIQUE INDEX ux_meeting_video_bindings_session_user ON dbo.meeting_video_participant_bindings(meeting_video_session_id,user_id);
CREATE UNIQUE INDEX ux_meeting_video_bindings_identity ON dbo.meeting_video_participant_bindings(provider_participant_identity);
GO
CREATE TABLE dbo.meeting_video_presence_sessions (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_video_presence PRIMARY KEY,
    meeting_video_session_id BIGINT NOT NULL,
    user_id BIGINT NOT NULL,
    provider_participant_identity VARCHAR(255) NOT NULL,
    provider_connection_id VARCHAR(255) NULL,
    joined_at DATETIME2(7) NOT NULL,
    left_at DATETIME2(7) NULL,
    disconnect_reason NVARCHAR(255) NULL,
    created_at DATETIME2(7) NOT NULL CONSTRAINT df_meeting_video_presence_created DEFAULT SYSUTCDATETIME(),
    updated_at DATETIME2(7) NOT NULL CONSTRAINT df_meeting_video_presence_updated DEFAULT SYSUTCDATETIME(),
    CONSTRAINT fk_meeting_video_presence_session FOREIGN KEY(meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id) ON DELETE CASCADE,
    CONSTRAINT fk_meeting_video_presence_user FOREIGN KEY(user_id) REFERENCES dbo.users(id)
);
CREATE INDEX ix_meeting_video_presence_lookup ON dbo.meeting_video_presence_sessions(meeting_video_session_id,user_id,joined_at);
GO
CREATE TABLE dbo.video_provider_events (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_video_provider_events PRIMARY KEY,
    provider VARCHAR(30) NOT NULL,
    provider_event_id VARCHAR(255) NOT NULL,
    event_type VARCHAR(80) NOT NULL,
    meeting_video_session_id BIGINT NULL,
    received_at DATETIME2(7) NOT NULL CONSTRAINT df_video_provider_events_received DEFAULT SYSUTCDATETIME(),
    processed_at DATETIME2(7) NULL,
    payload_hash CHAR(64) NOT NULL,
    processing_status VARCHAR(20) NOT NULL,
    error_code VARCHAR(80) NULL,
    CONSTRAINT fk_video_provider_events_session FOREIGN KEY(meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id)
);
CREATE UNIQUE INDEX ux_video_provider_events_id ON dbo.video_provider_events(provider,provider_event_id);
GO
CREATE TABLE dbo.video_provider_cleanup_jobs (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_video_provider_cleanup_jobs PRIMARY KEY,
    meeting_video_session_id BIGINT NOT NULL,
    provider_room_key VARCHAR(255) NOT NULL,
    status VARCHAR(20) NOT NULL,
    attempt_count INT NOT NULL CONSTRAINT df_video_cleanup_attempts DEFAULT 0,
    next_attempt_at DATETIME2(7) NOT NULL,
    lease_token UNIQUEIDENTIFIER NULL,
    lease_until DATETIME2(7) NULL,
    last_error_code VARCHAR(80) NULL,
    created_at DATETIME2(7) NOT NULL CONSTRAINT df_video_cleanup_created DEFAULT SYSUTCDATETIME(),
    completed_at DATETIME2(7) NULL,
    CONSTRAINT ck_video_cleanup_status CHECK(status IN ('PENDING','PROCESSING','SUCCEEDED','FAILED')),
    CONSTRAINT fk_video_cleanup_session FOREIGN KEY(meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id) ON DELETE CASCADE
);
CREATE INDEX ix_video_cleanup_claim ON dbo.video_provider_cleanup_jobs(status,next_attempt_at,lease_until);
GO
CREATE TABLE dbo.deliverables (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    milestone_id    BIGINT NULL,
    title           NVARCHAR(255) NOT NULL,
    description     NVARCHAR(MAX) NULL,
    deliverable_type NVARCHAR(50) NULL,
    due_at          DATETIME2(0) NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_deliverables_status DEFAULT (N'DRAFT'),
    created_by      BIGINT NOT NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_deliverables_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_deliverables_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_deliverables PRIMARY KEY (id),
    CONSTRAINT ck_deliverables_status CHECK (status IN (N'DRAFT', N'OPEN', N'SUBMITTED', N'ACCEPTED', N'REJECTED', N'CLOSED')),
    CONSTRAINT fk_deliverables_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_deliverables_milestone FOREIGN KEY (milestone_id)
        REFERENCES dbo.milestones(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_deliverables_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.deliverable_versions (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    deliverable_id  BIGINT NOT NULL,
    version_number  INT NOT NULL,
    submitted_by    BIGINT NOT NULL,
    submission_note NVARCHAR(MAX) NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_deliverable_versions_status DEFAULT (N'SUBMITTED'),
    submitted_at    DATETIME2(0) NOT NULL CONSTRAINT df_deliverable_versions_submitted_at DEFAULT (SYSUTCDATETIME()),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_deliverable_versions_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_deliverable_versions_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_deliverable_versions PRIMARY KEY (id),
    CONSTRAINT uq_deliverable_versions_number UNIQUE (deliverable_id, version_number),
    CONSTRAINT ck_deliverable_versions_number CHECK (version_number > 0),
    CONSTRAINT ck_deliverable_versions_status CHECK (status IN (N'SUBMITTED', N'ACCEPTED', N'REJECTED', N'SUPERSEDED')),
    CONSTRAINT fk_deliverable_versions_deliverable FOREIGN KEY (deliverable_id)
        REFERENCES dbo.deliverables(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_deliverable_versions_submitted_by FOREIGN KEY (submitted_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.supervisor_feedback (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    project_id              BIGINT NOT NULL,
    supervisor_assignment_id BIGINT NOT NULL,
    progress_report_id      BIGINT NULL,
    deliverable_version_id  BIGINT NULL,
    meeting_id              BIGINT NULL,
    gate_code               VARCHAR(20) NULL,
    feedback_text           NVARCHAR(MAX) NOT NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_feedback_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_supervisor_feedback_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_supervisor_feedback PRIMARY KEY (id),
    CONSTRAINT fk_supervisor_feedback_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_feedback_assignment FOREIGN KEY (supervisor_assignment_id)
        REFERENCES dbo.supervisor_assignments(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_feedback_progress_report FOREIGN KEY (progress_report_id)
        REFERENCES dbo.progress_reports(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_feedback_deliverable_version FOREIGN KEY (deliverable_version_id)
        REFERENCES dbo.deliverable_versions(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_supervisor_feedback_meeting FOREIGN KEY (meeting_id)
        REFERENCES dbo.meetings(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.files (
    id                      BIGINT IDENTITY(1,1) NOT NULL,
    uploaded_by             BIGINT NOT NULL,
    deliverable_version_id  BIGINT NULL,
    progress_report_id      BIGINT NULL,
    meeting_id              BIGINT NULL,
    supervisor_feedback_id  BIGINT NULL,
    task_id                 BIGINT NULL,
    original_file_name      NVARCHAR(500) NOT NULL,
    stored_file_name        NVARCHAR(500) NULL,
    storage_path            NVARCHAR(2000) NOT NULL,
    file_url                NVARCHAR(2000) NULL,
    mime_type               NVARCHAR(255) NULL,
    file_size_bytes         BIGINT NOT NULL,
    checksum_sha256         CHAR(64) NULL,
    created_at              DATETIME2(0) NOT NULL CONSTRAINT df_files_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at              DATETIME2(0) NOT NULL CONSTRAINT df_files_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_files PRIMARY KEY (id),
    CONSTRAINT ck_files_size CHECK (file_size_bytes >= 0),
    CONSTRAINT ck_files_single_parent CHECK (
        (CASE WHEN deliverable_version_id IS NULL THEN 0 ELSE 1 END) +
        (CASE WHEN progress_report_id IS NULL THEN 0 ELSE 1 END) +
        (CASE WHEN meeting_id IS NULL THEN 0 ELSE 1 END) +
        (CASE WHEN supervisor_feedback_id IS NULL THEN 0 ELSE 1 END) +
        (CASE WHEN task_id IS NULL THEN 0 ELSE 1 END) <= 1
    ),
    CONSTRAINT fk_files_uploaded_by FOREIGN KEY (uploaded_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_files_deliverable_version FOREIGN KEY (deliverable_version_id)
        REFERENCES dbo.deliverable_versions(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_files_progress_report FOREIGN KEY (progress_report_id)
        REFERENCES dbo.progress_reports(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_files_meeting FOREIGN KEY (meeting_id)
        REFERENCES dbo.meetings(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_files_task FOREIGN KEY (task_id)
        REFERENCES dbo.tasks(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_files_supervisor_feedback FOREIGN KEY (supervisor_feedback_id)
        REFERENCES dbo.supervisor_feedback(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   EVALUATION
   ========================================================= */

CREATE TABLE dbo.evaluation_criteria (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    code            NVARCHAR(50) NOT NULL,
    name            NVARCHAR(255) NOT NULL,
    description     NVARCHAR(1000) NULL,
    is_active       BIT NOT NULL CONSTRAINT df_evaluation_criteria_is_active DEFAULT (1),
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_evaluation_criteria_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_evaluation_criteria_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_evaluation_criteria PRIMARY KEY (id),
    CONSTRAINT uq_evaluation_criteria_code UNIQUE (code)
);
GO

/*
 Rubrics scope evaluation rules to a department, an academic semester, or both.
 At least one scope must be provided, so a rubric is never an unscoped global grading rule.
*/
CREATE TABLE dbo.rubrics (
    id                   BIGINT IDENTITY(1,1) NOT NULL,
    department_id        BIGINT NULL,
    academic_semester_id BIGINT NULL,
    code                 NVARCHAR(50) NOT NULL,
    name                 NVARCHAR(255) NOT NULL,
    description          NVARCHAR(1000) NULL,
    is_active            BIT NOT NULL CONSTRAINT df_rubrics_is_active DEFAULT (1),
    created_by           BIGINT NOT NULL,
    created_at           DATETIME2(0) NOT NULL CONSTRAINT df_rubrics_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at           DATETIME2(0) NOT NULL CONSTRAINT df_rubrics_updated_at DEFAULT (SYSUTCDATETIME()),
    major_id             BIGINT NULL,
    project_mode         NVARCHAR(32) NULL,
    evaluation_stage     NVARCHAR(32) NULL,
    evaluation_scope     NVARCHAR(32) NULL,
    effective_from       DATE NULL,
    effective_to         DATE NULL,
    approval_reference   NVARCHAR(1000) NULL,
    participating_department_id BIGINT NULL,
    CONSTRAINT pk_rubrics PRIMARY KEY (id),
    CONSTRAINT uq_rubrics_code UNIQUE (code),
    CONSTRAINT ck_rubrics_scope CHECK (department_id IS NOT NULL OR academic_semester_id IS NOT NULL),
    CONSTRAINT ck_rubrics_project_mode CHECK (project_mode IS NULL OR project_mode IN ('SINGLE_MAJOR','INTERDISCIPLINARY')),
    CONSTRAINT ck_rubrics_evaluation_stage CHECK (evaluation_stage IS NULL OR evaluation_stage IN ('ON_GOING','COLD','DEFENSE')),
    CONSTRAINT ck_rubrics_evaluation_scope CHECK (evaluation_scope IS NULL OR evaluation_scope IN ('COMMON','MAJOR_SPECIFIC','INDIVIDUAL')),
    CONSTRAINT ck_rubrics_scope_major CHECK (evaluation_scope IS NULL OR evaluation_scope <> 'COMMON' OR major_id IS NULL),
    CONSTRAINT ck_rubrics_effective_range CHECK (effective_from IS NULL OR effective_to IS NULL OR effective_from <= effective_to),
    CONSTRAINT fk_rubrics_department FOREIGN KEY (department_id)
        REFERENCES dbo.departments(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_rubrics_participating_department FOREIGN KEY (participating_department_id)
        REFERENCES dbo.departments(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_rubrics_semester FOREIGN KEY (academic_semester_id)
        REFERENCES dbo.academic_semesters(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_rubrics_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_rubrics_major FOREIGN KEY (major_id)
        REFERENCES dbo.majors(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE INDEX ix_rubrics_scope ON dbo.rubrics(academic_semester_id, project_mode, evaluation_stage, evaluation_scope, major_id);
GO

ALTER TABLE dbo.project_periods ADD CONSTRAINT fk_project_periods_rubric
    FOREIGN KEY (rubric_id) REFERENCES dbo.rubrics(id) ON DELETE NO ACTION ON UPDATE NO ACTION;
GO

CREATE TABLE dbo.rubric_criteria (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    rubric_id       BIGINT NOT NULL,
    criterion_id    BIGINT NOT NULL,
    parent_id       BIGINT NULL,
    weight_percent  DECIMAL(5,2) NOT NULL,
    max_score       DECIMAL(8,2) NULL,
    sort_order      INT NOT NULL CONSTRAINT df_rubric_criteria_sort_order DEFAULT (0),
    is_required     BIT NOT NULL CONSTRAINT df_rubric_criteria_is_required DEFAULT (1),
    learning_outcome NVARCHAR(500) NULL,
    evidence_guidance NVARCHAR(1000) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_rubric_criteria_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_rubric_criteria_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_rubric_criteria PRIMARY KEY (id),
    CONSTRAINT uq_rubric_criteria_id_rubric UNIQUE (id, rubric_id),
    CONSTRAINT ck_rubric_criteria_parent CHECK (parent_id <> id),
    CONSTRAINT fk_rubric_criteria_parent FOREIGN KEY (parent_id, rubric_id)
        REFERENCES dbo.rubric_criteria(id, rubric_id),
    CONSTRAINT uq_rubric_criteria_rubric_criterion UNIQUE (rubric_id, criterion_id),
    CONSTRAINT ck_rubric_criteria_weight CHECK (weight_percent >= 0 AND weight_percent <= 100),
    CONSTRAINT ck_rubric_criteria_max_score CHECK (max_score > 0),
    CONSTRAINT fk_rubric_criteria_rubric FOREIGN KEY (rubric_id)
        REFERENCES dbo.rubrics(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_rubric_criteria_criterion FOREIGN KEY (criterion_id)
        REFERENCES dbo.evaluation_criteria(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.rubric_criterion_levels (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    rubric_criterion_id BIGINT NOT NULL,
    level_order         INT NOT NULL,
    label               NVARCHAR(100) NOT NULL,
    descriptor          NVARCHAR(1000) NOT NULL,
    score_from          DECIMAL(8,2) NULL,
    score_to            DECIMAL(8,2) NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_rubric_criterion_levels_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at          DATETIME2(0) NOT NULL CONSTRAINT df_rubric_criterion_levels_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_rubric_criterion_levels PRIMARY KEY (id),
    CONSTRAINT uq_rubric_criterion_levels_order UNIQUE (rubric_criterion_id, level_order),
    CONSTRAINT ck_rubric_criterion_levels_order CHECK (level_order > 0),
    CONSTRAINT ck_rubric_criterion_levels_band CHECK (score_from IS NULL OR score_to IS NULL OR score_from <= score_to),
    CONSTRAINT fk_rubric_criterion_levels_criterion FOREIGN KEY (rubric_criterion_id)
        REFERENCES dbo.rubric_criteria(id) ON DELETE CASCADE ON UPDATE NO ACTION
);
GO

CREATE INDEX ix_rubric_criterion_levels_criterion ON dbo.rubric_criterion_levels(rubric_criterion_id, level_order);
GO

CREATE TABLE dbo.evaluations (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    project_id      BIGINT NOT NULL,
    evaluator_id    BIGINT NOT NULL,
    rubric_id       BIGINT NOT NULL,
    evaluation_type NVARCHAR(30) NOT NULL,
    status          NVARCHAR(20) NOT NULL CONSTRAINT df_evaluations_status DEFAULT (N'DRAFT'),
    total_score     DECIMAL(10,2) NULL,
    comments        NVARCHAR(MAX) NULL,
    evaluated_at    DATETIME2(0) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_evaluations_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_evaluations_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_evaluations PRIMARY KEY (id),
    CONSTRAINT ck_evaluations_type CHECK (evaluation_type IN (N'SUPERVISOR', N'LECTURER', N'COMMITTEE', N'FINAL')),
    CONSTRAINT ck_evaluations_status CHECK (status IN (N'DRAFT', N'SUBMITTED', N'FINALIZED')),
    CONSTRAINT ck_evaluations_total_score CHECK (total_score IS NULL OR total_score >= 0),
    CONSTRAINT fk_evaluations_project FOREIGN KEY (project_id)
        REFERENCES dbo.projects(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_evaluations_evaluator FOREIGN KEY (evaluator_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION,
    CONSTRAINT fk_evaluations_rubric FOREIGN KEY (rubric_id)
        REFERENCES dbo.rubrics(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.evaluation_details (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    evaluation_id       BIGINT NOT NULL,
    rubric_criterion_id BIGINT NOT NULL,
    score               DECIMAL(8,2) NOT NULL,
    comments            NVARCHAR(2000) NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_evaluation_details_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at          DATETIME2(0) NOT NULL CONSTRAINT df_evaluation_details_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_evaluation_details PRIMARY KEY (id),
    CONSTRAINT uq_evaluation_details_eval_rubric_criterion UNIQUE (evaluation_id, rubric_criterion_id),
    CONSTRAINT ck_evaluation_details_score CHECK (score >= 0),
    CONSTRAINT fk_evaluation_details_evaluation FOREIGN KEY (evaluation_id)
        REFERENCES dbo.evaluations(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_evaluation_details_rubric_criterion FOREIGN KEY (rubric_criterion_id)
        REFERENCES dbo.rubric_criteria(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   NOTIFICATION
   ========================================================= */

CREATE TABLE dbo.notifications (
    id                  BIGINT IDENTITY(1,1) NOT NULL,
    created_by          BIGINT NULL,
    notification_type   NVARCHAR(50) NOT NULL,
    title               NVARCHAR(255) NOT NULL,
    content             NVARCHAR(MAX) NOT NULL,
    related_entity_type NVARCHAR(50) NULL,
    related_entity_id   BIGINT NULL,
    created_at          DATETIME2(0) NOT NULL CONSTRAINT df_notifications_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at          DATETIME2(0) NOT NULL CONSTRAINT df_notifications_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_notifications PRIMARY KEY (id),
    CONSTRAINT fk_notifications_created_by FOREIGN KEY (created_by)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

CREATE TABLE dbo.notification_recipients (
    id              BIGINT IDENTITY(1,1) NOT NULL,
    notification_id BIGINT NOT NULL,
    user_id         BIGINT NOT NULL,
    is_read         BIT NOT NULL CONSTRAINT df_notification_recipients_is_read DEFAULT (0),
    read_at         DATETIME2(0) NULL,
    delivered_at    DATETIME2(0) NULL,
    realtime_delivered_at DATETIME2(0) NULL,
    created_at      DATETIME2(0) NOT NULL CONSTRAINT df_notification_recipients_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at      DATETIME2(0) NOT NULL CONSTRAINT df_notification_recipients_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT pk_notification_recipients PRIMARY KEY (id),
    CONSTRAINT uq_notification_recipients_notification_user UNIQUE (notification_id, user_id),
    CONSTRAINT ck_notification_recipients_read_at CHECK ((is_read = 0 AND read_at IS NULL) OR is_read = 1),
    CONSTRAINT fk_notification_recipients_notification FOREIGN KEY (notification_id)
        REFERENCES dbo.notifications(id) ON DELETE CASCADE ON UPDATE NO ACTION,
    CONSTRAINT fk_notification_recipients_user FOREIGN KEY (user_id)
        REFERENCES dbo.users(id) ON DELETE NO ACTION ON UPDATE NO ACTION
);
GO

/* =========================================================
   INDEXES FOR COMMON FK / STATUS QUERIES
   ========================================================= */

CREATE INDEX ix_departments_organization_id ON dbo.departments(organization_id);
CREATE INDEX ix_majors_department_id ON dbo.majors(department_id);
CREATE INDEX ix_academic_semesters_organization_status ON dbo.academic_semesters(organization_id, status);
CREATE INDEX ix_project_periods_semester_status ON dbo.project_periods(academic_semester_id, status);
CREATE INDEX ix_users_department_id ON dbo.users(department_id) WHERE department_id IS NOT NULL;
CREATE INDEX ix_users_major_id ON dbo.users(major_id) WHERE major_id IS NOT NULL;
CREATE INDEX ix_user_roles_role_id ON dbo.user_roles(role_id);
CREATE INDEX ix_user_roles_assigned_by ON dbo.user_roles(assigned_by) WHERE assigned_by IS NOT NULL;
CREATE INDEX ix_role_permissions_permission_id ON dbo.role_permissions(permission_id);
CREATE INDEX ix_role_permissions_assigned_by ON dbo.role_permissions(assigned_by) WHERE assigned_by IS NOT NULL;
CREATE INDEX ix_refresh_tokens_user_active ON dbo.refresh_tokens(user_id, expires_at DESC) WHERE revoked_at IS NULL;
CREATE INDEX ix_refresh_tokens_family_id ON dbo.refresh_tokens(family_id, created_at DESC);
CREATE INDEX ix_password_reset_tokens_user_active ON dbo.password_reset_tokens(user_id, expires_at DESC) WHERE used_at IS NULL;
CREATE INDEX ix_audit_logs_occurred_at ON dbo.audit_logs(occurred_at DESC);
CREATE INDEX ix_audit_logs_actor_occurred_at ON dbo.audit_logs(actor_user_id, occurred_at DESC) WHERE actor_user_id IS NOT NULL;
CREATE INDEX ix_audit_logs_entity ON dbo.audit_logs(entity_type, entity_id, occurred_at DESC);
CREATE INDEX ix_audit_logs_correlation_id ON dbo.audit_logs(correlation_id) WHERE correlation_id IS NOT NULL;
CREATE INDEX ix_teams_semester_status ON dbo.teams(academic_semester_id, status);
CREATE INDEX ix_team_members_user_id ON dbo.team_members(user_id);
CREATE INDEX ix_team_members_semester_user ON dbo.team_members(academic_semester_id, user_id);
CREATE INDEX ix_team_invitations_invited_user_status ON dbo.team_invitations(invited_user_id, status);
CREATE INDEX ix_projects_status ON dbo.projects(status);
CREATE INDEX ix_project_majors_major_id ON dbo.project_majors(major_id);
CREATE INDEX ix_project_status_history_project_changed_at ON dbo.project_status_history(project_id, changed_at DESC);
CREATE INDEX ix_supervisor_expertise_profile_id ON dbo.supervisor_expertise(supervisor_profile_id);
CREATE INDEX ix_supervisor_requests_project_status ON dbo.supervisor_requests(project_id, status);
CREATE INDEX ix_supervisor_requests_supervisor_status ON dbo.supervisor_requests(supervisor_profile_id, status);
CREATE INDEX ix_supervisor_assignments_project ON dbo.supervisor_assignments(project_id);
CREATE INDEX ix_supervisor_assignments_supervisor ON dbo.supervisor_assignments(supervisor_profile_id);
CREATE INDEX ix_milestones_project_status ON dbo.milestones(project_id, status);
CREATE INDEX ix_tasks_milestone_status ON dbo.tasks(milestone_id, status);
CREATE INDEX ix_tasks_parent_task_id ON dbo.tasks(parent_task_id) WHERE parent_task_id IS NOT NULL;
CREATE INDEX ix_task_assignees_user_id ON dbo.task_assignees(user_id);
CREATE INDEX ix_task_dependencies_depends_on ON dbo.task_dependencies(depends_on_task_id);
CREATE INDEX ix_task_status_history_task_changed_at ON dbo.task_status_history(task_id, changed_at DESC);
CREATE INDEX ix_progress_reports_project_period ON dbo.progress_reports(project_id, period_start, period_end);
CREATE INDEX ix_meetings_project_start_at ON dbo.meetings(project_id, start_at);
CREATE INDEX ix_meeting_participants_user_id ON dbo.meeting_participants(user_id);
CREATE INDEX ix_deliverables_project_status ON dbo.deliverables(project_id, status);
CREATE INDEX ix_deliverables_milestone_id ON dbo.deliverables(milestone_id) WHERE milestone_id IS NOT NULL;
CREATE INDEX ix_deliverable_versions_deliverable_id ON dbo.deliverable_versions(deliverable_id);
CREATE INDEX ix_supervisor_feedback_project_id ON dbo.supervisor_feedback(project_id);
CREATE INDEX ix_files_uploaded_by ON dbo.files(uploaded_by);
CREATE INDEX ix_files_deliverable_version_id ON dbo.files(deliverable_version_id) WHERE deliverable_version_id IS NOT NULL;
CREATE INDEX ix_files_progress_report_id ON dbo.files(progress_report_id) WHERE progress_report_id IS NOT NULL;
CREATE INDEX ix_files_meeting_id ON dbo.files(meeting_id) WHERE meeting_id IS NOT NULL;
CREATE INDEX ix_rubrics_department_active ON dbo.rubrics(department_id, is_active) WHERE department_id IS NOT NULL;
CREATE INDEX ix_rubrics_semester_active ON dbo.rubrics(academic_semester_id, is_active) WHERE academic_semester_id IS NOT NULL;
CREATE INDEX ix_rubric_criteria_rubric_sort ON dbo.rubric_criteria(rubric_id, sort_order);
CREATE INDEX ix_rubric_criteria_criterion_id ON dbo.rubric_criteria(criterion_id);
CREATE INDEX ix_rubric_criteria_parent_id ON dbo.rubric_criteria(parent_id);
CREATE INDEX ix_evaluations_project_type_status ON dbo.evaluations(project_id, evaluation_type, status);
CREATE INDEX ix_evaluations_evaluator_id ON dbo.evaluations(evaluator_id);
CREATE INDEX ix_evaluations_rubric_id ON dbo.evaluations(rubric_id);
CREATE INDEX ix_evaluation_details_rubric_criterion_id ON dbo.evaluation_details(rubric_criterion_id);
CREATE INDEX ix_notifications_related_entity ON dbo.notifications(related_entity_type, related_entity_id);
CREATE INDEX ix_notification_recipients_user_read ON dbo.notification_recipients(user_id, is_read, created_at DESC);
GO
CREATE INDEX ix_notification_recipients_realtime_pending ON dbo.notification_recipients(realtime_delivered_at, id)
    WHERE realtime_delivered_at IS NULL;
GO

PRINT N'AI-PMS schema created successfully.';

-- Milestone templates are versioned so applied versions remain immutable.
IF OBJECT_ID(N'dbo.milestone_templates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.milestone_templates (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_milestone_templates PRIMARY KEY,
        name NVARCHAR(255) NOT NULL, description NVARCHAR(MAX) NULL,
        status NVARCHAR(20) NOT NULL CONSTRAINT df_milestone_templates_status DEFAULT (N'ACTIVE'),
        created_by BIGINT NOT NULL, created_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_templates_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_templates_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_milestone_templates_status CHECK (status IN (N'ACTIVE', N'INACTIVE')),
        CONSTRAINT fk_milestone_templates_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id));
END;
IF OBJECT_ID(N'dbo.milestone_template_versions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.milestone_template_versions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_milestone_template_versions PRIMARY KEY,
        milestone_template_id BIGINT NOT NULL, version_number INT NOT NULL,
        status NVARCHAR(20) NOT NULL CONSTRAINT df_milestone_template_versions_status DEFAULT (N'DRAFT'),
        created_by BIGINT NOT NULL, created_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_template_versions_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_template_versions_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_milestone_template_versions_status CHECK (status IN (N'DRAFT', N'PUBLISHED', N'ARCHIVED')),
        CONSTRAINT uq_milestone_template_versions_template_version UNIQUE (milestone_template_id, version_number),
        CONSTRAINT fk_milestone_template_versions_template FOREIGN KEY (milestone_template_id) REFERENCES dbo.milestone_templates(id),
        CONSTRAINT fk_milestone_template_versions_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id));
END;
IF OBJECT_ID(N'dbo.milestone_template_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.milestone_template_items (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_milestone_template_items PRIMARY KEY,
        milestone_template_version_id BIGINT NOT NULL, title NVARCHAR(255) NOT NULL, description NVARCHAR(MAX) NULL,
        start_offset_days INT NULL, due_offset_days INT NULL, sort_order INT NOT NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_template_items_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_milestone_template_items_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_milestone_template_items_offsets CHECK (due_offset_days IS NULL OR start_offset_days IS NULL OR due_offset_days >= start_offset_days),
        CONSTRAINT fk_milestone_template_items_version FOREIGN KEY (milestone_template_version_id) REFERENCES dbo.milestone_template_versions(id) ON DELETE CASCADE);
END;
IF OBJECT_ID(N'dbo.project_milestone_template_applications', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_milestone_template_applications (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_milestone_template_applications PRIMARY KEY,
        project_id BIGINT NOT NULL, milestone_template_version_id BIGINT NOT NULL, applied_by BIGINT NOT NULL,
        applied_at DATETIME2(0) NOT NULL CONSTRAINT df_project_milestone_template_applications_applied_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT uq_project_milestone_template_applications_project UNIQUE (project_id),
        CONSTRAINT fk_project_milestone_template_applications_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id) ON DELETE CASCADE,
        CONSTRAINT fk_project_milestone_template_applications_version FOREIGN KEY (milestone_template_version_id) REFERENCES dbo.milestone_template_versions(id),
        CONSTRAINT fk_project_milestone_template_applications_user FOREIGN KEY (applied_by) REFERENCES dbo.users(id));
END;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_project_periods_milestone_template')
    ALTER TABLE dbo.project_periods ADD CONSTRAINT fk_project_periods_milestone_template FOREIGN KEY (milestone_template_id) REFERENCES dbo.milestone_templates(id);
IF COL_LENGTH(N'dbo.files', N'task_id') IS NULL ALTER TABLE dbo.files ADD task_id BIGINT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_files_task') ALTER TABLE dbo.files ADD CONSTRAINT fk_files_task FOREIGN KEY (task_id) REFERENCES dbo.tasks(id);
IF OBJECT_ID(N'dbo.task_comments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.task_comments (id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_task_comments PRIMARY KEY, task_id BIGINT NOT NULL, author_id BIGINT NOT NULL, content NVARCHAR(4000) NOT NULL, created_at DATETIME2(0) NOT NULL CONSTRAINT df_task_comments_created_at DEFAULT (SYSUTCDATETIME()), updated_at DATETIME2(0) NOT NULL CONSTRAINT df_task_comments_updated_at DEFAULT (SYSUTCDATETIME()), CONSTRAINT fk_task_comments_task FOREIGN KEY (task_id) REFERENCES dbo.tasks(id), CONSTRAINT fk_task_comments_author FOREIGN KEY (author_id) REFERENCES dbo.users(id));
END;



GO
CREATE TABLE dbo.academic_profile_verifications (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_profile_verifications PRIMARY KEY,
    user_id BIGINT NOT NULL,
    status NVARCHAR(20) NOT NULL,
    reviewed_by BIGINT NULL,
    reviewed_at DATETIME2(0) NULL,
    rejection_reason NVARCHAR(2000) NULL,
    CONSTRAINT ck_academic_profile_verifications_status CHECK (status IN (N'PENDING', N'VERIFIED', N'REJECTED')),
    CONSTRAINT ck_academic_profile_verifications_reason CHECK (status <> N'REJECTED' OR (rejection_reason IS NOT NULL AND LEN(LTRIM(RTRIM(rejection_reason))) > 0)),
    CONSTRAINT fk_academic_profile_verifications_user FOREIGN KEY (user_id) REFERENCES dbo.users(id),
    CONSTRAINT fk_academic_profile_verifications_reviewer FOREIGN KEY (reviewed_by) REFERENCES dbo.users(id)
);
CREATE INDEX ix_academic_profile_verifications_user ON dbo.academic_profile_verifications(user_id, id);

GO
ALTER TABLE dbo.projects ADD milestones_initialized BIT NOT NULL CONSTRAINT df_projects_milestones_initialized DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.milestone_template_versions', N'locked_at') IS NULL ALTER TABLE dbo.milestone_template_versions ADD locked_at DATETIME2(0) NULL;
GO

GO
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.user_external_logins', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.user_external_logins (
            id bigint IDENTITY PRIMARY KEY,
            user_id bigint NOT NULL REFERENCES dbo.users(id),
            provider varchar(30) NOT NULL,
            subject varchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
            email nvarchar(255) NOT NULL,
            created_at datetime2 NOT NULL,
            updated_at datetime2 NOT NULL,
            CONSTRAINT uq_external_login_subject UNIQUE(provider, subject),
            CONSTRAINT uq_external_login_user UNIQUE(user_id, provider)
        );
    END;
    IF OBJECT_ID(N'dbo.external_login_challenges', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.external_login_challenges (
            id uniqueidentifier NOT NULL PRIMARY KEY,
            purpose varchar(10) NOT NULL,
            user_id bigint NULL REFERENCES dbo.users(id),
            nonce_hash binary(64) NOT NULL,
            browser_hash binary(64) NOT NULL,
            created_at datetime2 NOT NULL,
            expires_at datetime2 NOT NULL,
            consumed_at datetime2 NULL,
            CONSTRAINT ck_external_challenge_purpose CHECK
                ((purpose='LOGIN' AND user_id IS NULL) OR (purpose='LINK' AND user_id IS NOT NULL))
        );
        CREATE INDEX ix_external_challenges_expiry ON dbo.external_login_challenges(expires_at);
    END;
    COMMIT;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    THROW;
END CATCH;
GO

-- Bootstrap source: 20261030_add_rubric_approvals.sql
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.rubric_approvals', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.rubric_approvals (
        id            BIGINT IDENTITY(1,1) NOT NULL,
        rubric_id     BIGINT NOT NULL,
        submitted_by  BIGINT NOT NULL,
        submitted_at  DATETIME2(0) NOT NULL CONSTRAINT df_rubric_approvals_submitted_at DEFAULT (SYSUTCDATETIME()),
        decided_by    BIGINT NULL,
        decided_at    DATETIME2(0) NULL,
        decision      NVARCHAR(16) NULL,
        reason        NVARCHAR(1000) NULL,
        department_id BIGINT NULL,
        scope_role    VARCHAR(20) NULL,
        is_single_staff_self_approval BIT NOT NULL CONSTRAINT df_rubric_approvals_single_staff DEFAULT (0),
        CONSTRAINT pk_rubric_approvals PRIMARY KEY (id),
        CONSTRAINT ck_rubric_approvals_decision CHECK (decision IS NULL OR decision IN ('APPROVED','REJECTED')),
        CONSTRAINT ck_rubric_approvals_decided CHECK ((decided_by IS NULL AND decided_at IS NULL) OR (decided_by IS NOT NULL AND decided_at IS NOT NULL)),
        CONSTRAINT ck_rubric_approvals_scope_role CHECK (scope_role IS NULL OR scope_role IN ('LEAD','PARTICIPATING')),
        CONSTRAINT ck_rubric_approvals_four_eyes CHECK (decided_by IS NULL OR decided_by <> submitted_by OR is_single_staff_self_approval = 1),
        CONSTRAINT fk_rubric_approvals_rubric FOREIGN KEY (rubric_id) REFERENCES dbo.rubrics(id),
        CONSTRAINT fk_rubric_approvals_department FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_rubric_approvals_submitter FOREIGN KEY (submitted_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_rubric_approvals_decider FOREIGN KEY (decided_by) REFERENCES dbo.users(id)
    );
    CREATE INDEX ix_rubric_approvals_rubric ON dbo.rubric_approvals(rubric_id);
END;
COMMIT;
GO

/* Additive governance foundation for the v3 baseline. Safe to run repeatedly. */
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.tasks', N'concurrency_token') IS NULL
    ALTER TABLE dbo.tasks ADD concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_tasks_concurrency_token DEFAULT (NEWSEQUENTIALID());
IF COL_LENGTH(N'dbo.milestones', N'concurrency_token') IS NULL
    ALTER TABLE dbo.milestones ADD concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_milestones_concurrency_token DEFAULT (NEWSEQUENTIALID());
IF COL_LENGTH(N'dbo.progress_reports', N'concurrency_token') IS NULL
    ALTER TABLE dbo.progress_reports ADD concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_progress_reports_concurrency_token DEFAULT (NEWSEQUENTIALID());
IF COL_LENGTH(N'dbo.meetings', N'concurrency_token') IS NULL
    ALTER TABLE dbo.meetings ADD concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_meetings_concurrency_token DEFAULT (NEWSEQUENTIALID());

IF OBJECT_ID(N'dbo.meeting_decisions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.meeting_decisions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_decisions PRIMARY KEY,
        meeting_id BIGINT NOT NULL,
        content NVARCHAR(4000) NOT NULL,
        decided_by BIGINT NOT NULL,
        decided_at DATETIME2(0) NOT NULL CONSTRAINT df_meeting_decisions_decided_at DEFAULT (SYSUTCDATETIME()),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_meeting_decisions_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_meeting_decisions_meeting FOREIGN KEY (meeting_id) REFERENCES dbo.meetings(id),
        CONSTRAINT fk_meeting_decisions_user FOREIGN KEY (decided_by) REFERENCES dbo.users(id)
    );
END;

IF OBJECT_ID(N'dbo.meeting_action_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.meeting_action_items (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_action_items PRIMARY KEY,
        meeting_id BIGINT NOT NULL,
        title NVARCHAR(500) NOT NULL,
        description NVARCHAR(4000) NULL,
        assignee_user_id BIGINT NULL,
        due_at DATETIME2(0) NULL,
        status NVARCHAR(20) NOT NULL CONSTRAINT df_meeting_action_items_status DEFAULT (N'OPEN'),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_meeting_action_items_token DEFAULT (NEWSEQUENTIALID()),
        created_by BIGINT NOT NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_meeting_action_items_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_meeting_action_items_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT ck_meeting_action_items_status CHECK (status IN (N'OPEN',N'IN_PROGRESS',N'DONE',N'CANCELLED')),
        CONSTRAINT fk_meeting_action_items_meeting FOREIGN KEY (meeting_id) REFERENCES dbo.meetings(id),
        CONSTRAINT fk_meeting_action_items_assignee FOREIGN KEY (assignee_user_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_meeting_action_items_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_meeting_decisions_meeting' AND object_id = OBJECT_ID(N'dbo.meeting_decisions'))
    CREATE INDEX ix_meeting_decisions_meeting ON dbo.meeting_decisions(meeting_id, decided_at DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_meeting_action_items_meeting' AND object_id = OBJECT_ID(N'dbo.meeting_action_items'))
    CREATE INDEX ix_meeting_action_items_meeting ON dbo.meeting_action_items(meeting_id, status, due_at);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_meeting_action_items_assignee' AND object_id = OBJECT_ID(N'dbo.meeting_action_items'))
    CREATE INDEX ix_meeting_action_items_assignee ON dbo.meeting_action_items(assignee_user_id, status);
COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.team_eligibility_checks', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.team_eligibility_checks (
            id                   bigint IDENTITY NOT NULL CONSTRAINT pk_team_eligibility_checks PRIMARY KEY,
            team_id              bigint NOT NULL REFERENCES dbo.teams(id),
            project_period_id    bigint NOT NULL REFERENCES dbo.project_periods(id),
            project_id           bigint NULL REFERENCES dbo.projects(id),
            round_type           varchar(20) NOT NULL,
            revision_history_id  bigint NULL REFERENCES dbo.project_status_history(id),
            project_mode         varchar(30) NOT NULL,
            policy_version       nvarchar(100) NOT NULL,
            rule_version         varchar(50) NOT NULL,
            roster_hash          varchar(64) NOT NULL,
            academic_scope_hash  varchar(64) NOT NULL,
            project_context_hash varchar(64) NOT NULL,
            fingerprint          varchar(64) NOT NULL,
            temporal_state_hash  varchar(64) NOT NULL,
            evaluation_key       varchar(64) NOT NULL,
            result               varchar(10) NOT NULL,
            valid_until_at       datetime2(0) NULL,
            checked_by           bigint NOT NULL REFERENCES dbo.users(id),
            checked_at           datetime2(0) NOT NULL CONSTRAINT df_team_eligibility_checks_checked_at DEFAULT (SYSUTCDATETIME()),
            trigger_source       varchar(30) NOT NULL,
            CONSTRAINT ck_team_eligibility_checks_round_type CHECK (round_type IN ('FORMATION', 'INITIAL', 'REVISION')),
            CONSTRAINT ck_team_eligibility_checks_round_integrity CHECK (
                (round_type = 'FORMATION' AND project_id IS NULL AND revision_history_id IS NULL)
                OR (round_type = 'INITIAL' AND project_id IS NOT NULL AND revision_history_id IS NULL)
                OR (round_type = 'REVISION' AND project_id IS NOT NULL AND revision_history_id IS NOT NULL)
            ),
            CONSTRAINT ck_team_eligibility_checks_mode CHECK (project_mode IN ('SINGLE_MAJOR', 'INTERDISCIPLINARY')),
            CONSTRAINT ck_team_eligibility_checks_result CHECK (result IN ('PASS', 'FAIL')),
            CONSTRAINT ck_team_eligibility_checks_trigger CHECK (trigger_source IN ('MANUAL_CHECK', 'REFRESH_ALIAS'))
        );
        CREATE UNIQUE INDEX ux_team_eligibility_checks_team_evaluation_key ON dbo.team_eligibility_checks(team_id, evaluation_key);
        CREATE INDEX ix_team_eligibility_checks_round_lookup ON dbo.team_eligibility_checks(team_id, project_id, round_type, revision_history_id, id DESC);
        CREATE INDEX ix_team_eligibility_checks_team_fingerprint ON dbo.team_eligibility_checks(team_id, fingerprint, id DESC);
    END;

    IF OBJECT_ID(N'dbo.team_eligibility_issues', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.team_eligibility_issues (
            id                   bigint IDENTITY NOT NULL CONSTRAINT pk_team_eligibility_issues PRIMARY KEY,
            eligibility_check_id bigint NOT NULL REFERENCES dbo.team_eligibility_checks(id),
            sort_order           int NOT NULL,
            rule_code            varchar(50) NOT NULL,
            severity             varchar(10) NOT NULL CONSTRAINT df_team_eligibility_issues_severity DEFAULT ('ERROR'),
            major_id             bigint NULL REFERENCES dbo.majors(id),
            user_id              bigint NULL REFERENCES dbo.users(id),
            expected_value       nvarchar(255) NULL,
            actual_value         nvarchar(255) NULL,
            message              nvarchar(1000) NOT NULL,
            created_at           datetime2(0) NOT NULL CONSTRAINT df_team_eligibility_issues_created_at DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT ck_team_eligibility_issues_sort_order CHECK (sort_order >= 0),
            CONSTRAINT ck_team_eligibility_issues_severity CHECK (severity IN ('ERROR', 'WARNING'))
        );
        CREATE UNIQUE INDEX ux_team_eligibility_issues_check_sort ON dbo.team_eligibility_issues(eligibility_check_id, sort_order);
        CREATE INDEX ix_team_eligibility_issues_check ON dbo.team_eligibility_issues(eligibility_check_id);
    END;
    COMMIT;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    THROW;
END CATCH;

GO
-- Existing registration snapshot JSON remains immutable. New submissions capture
-- proposal and project requirement values (including IDs/tokens) in that envelope.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.project_major_requirements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_major_requirements (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_major_requirements PRIMARY KEY,
        project_id BIGINT NOT NULL,
        major_id BIGINT NOT NULL,
        min_members INT NOT NULL,
        max_members INT NOT NULL,
        responsibility NVARCHAR(2000) NOT NULL,
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_project_major_requirements_token DEFAULT NEWID(),
        created_at DATETIME2(7) NOT NULL CONSTRAINT df_project_major_requirements_created DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(7) NOT NULL CONSTRAINT df_project_major_requirements_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_project_major_requirements_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_project_major_requirements_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
        CONSTRAINT uq_project_major_requirements UNIQUE(project_id, major_id),
        CONSTRAINT ck_project_major_requirements_bounds CHECK(min_members >= 1 AND max_members >= min_members),
        CONSTRAINT ck_project_major_requirements_responsibility CHECK(LEN(LTRIM(RTRIM(responsibility))) > 0)
    );
    CREATE INDEX ix_project_major_requirements_major ON dbo.project_major_requirements(major_id);
END;
-- No speculative backfill from team quotas or current proposals into old snapshots.
COMMIT;

GO
-- Additive migration. Run in the intended AI-PMS database; no historical approvals are inferred.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.team_academic_configurations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.team_academic_configurations (
        team_id bigint NOT NULL CONSTRAINT pk_team_academic_configurations PRIMARY KEY,
        project_mode varchar(30) NOT NULL,
        primary_major_id bigint NULL,
        lead_department_id bigint NOT NULL,
        concurrency_token uniqueidentifier NOT NULL,
        CONSTRAINT fk_team_academic_team FOREIGN KEY (team_id) REFERENCES dbo.teams(id),
        CONSTRAINT fk_team_academic_primary FOREIGN KEY (primary_major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_team_academic_lead FOREIGN KEY (lead_department_id) REFERENCES dbo.departments(id),
        CONSTRAINT ck_team_academic_mode CHECK (
            (project_mode = 'SINGLE_MAJOR' AND primary_major_id IS NOT NULL)
            OR (project_mode = 'INTERDISCIPLINARY' AND primary_major_id IS NULL))
    );
END;
IF OBJECT_ID(N'dbo.team_major_requirements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.team_major_requirements (
        team_id bigint NOT NULL,
        major_id bigint NOT NULL,
        min_members int NOT NULL,
        max_members int NOT NULL,
        responsibility nvarchar(1000) NOT NULL,
        CONSTRAINT pk_team_major_requirements PRIMARY KEY (team_id, major_id),
        CONSTRAINT fk_team_requirement_team FOREIGN KEY (team_id) REFERENCES dbo.team_academic_configurations(team_id),
        CONSTRAINT fk_team_requirement_major FOREIGN KEY (major_id) REFERENCES dbo.majors(id),
        CONSTRAINT ck_team_requirement_quota CHECK (min_members >= 1 AND max_members >= min_members),
        CONSTRAINT ck_team_requirement_responsibility CHECK (LEN(LTRIM(RTRIM(responsibility))) > 0)
    );
END;
IF OBJECT_ID(N'dbo.project_registration_snapshots', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_registration_snapshots (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_registration_snapshots PRIMARY KEY,
        project_id bigint NOT NULL,
        project_period_id bigint NOT NULL,
        lead_department_id bigint NOT NULL,
        submitted_by bigint NOT NULL,
        submitted_at datetime2(0) NOT NULL,
        snapshot_json nvarchar(max) NOT NULL,
        is_lead_override bit NOT NULL CONSTRAINT df_prs_lead_override DEFAULT (0),
        override_reason nvarchar(2000) NULL,
        overridden_by bigint NULL,
        overridden_at datetime2(0) NULL,
        consolidated_revision_notes nvarchar(max) NULL,
        CONSTRAINT fk_project_registration_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_project_registration_period FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id),
        CONSTRAINT fk_project_registration_lead FOREIGN KEY (lead_department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_project_registration_submitter FOREIGN KEY (submitted_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_prs_overridden_by FOREIGN KEY (overridden_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_project_registration_json CHECK (ISJSON(snapshot_json) = 1)
    );
    CREATE INDEX ix_project_registration_latest ON dbo.project_registration_snapshots(project_id, id);
END;
IF OBJECT_ID(N'dbo.project_department_decisions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_department_decisions (
        snapshot_id bigint NOT NULL,
        department_id bigint NOT NULL,
        decision varchar(20) NOT NULL,
        decided_by bigint NULL,
        decided_at datetime2(0) NULL,
        reason nvarchar(2000) NULL,
        CONSTRAINT pk_project_department_decisions PRIMARY KEY (snapshot_id, department_id),
        CONSTRAINT fk_project_decision_snapshot FOREIGN KEY (snapshot_id) REFERENCES dbo.project_registration_snapshots(id),
        CONSTRAINT fk_project_decision_department FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_project_decision_actor FOREIGN KEY (decided_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_project_decision_state CHECK (
            (decision = 'PENDING' AND decided_by IS NULL AND decided_at IS NULL)
            OR (decision IN ('APPROVED','REVISION_REQUIRED','REJECTED') AND decided_by IS NOT NULL AND decided_at IS NOT NULL)),
        CONSTRAINT ck_project_decision_reason CHECK (decision NOT IN ('REJECTED','REVISION_REQUIRED') OR (reason IS NOT NULL AND LEN(LTRIM(RTRIM(reason))) > 0))
    );
END;
COMMIT TRANSACTION;

GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.team_academic_configurations', 'responsibility_version') IS NULL
    ALTER TABLE dbo.team_academic_configurations ADD responsibility_version UNIQUEIDENTIFIER NULL;
IF OBJECT_ID('dbo.team_major_responsibilities', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.team_major_responsibilities (
        id BIGINT IDENTITY PRIMARY KEY,
        team_id BIGINT NOT NULL, major_id BIGINT NOT NULL,
        content NVARCHAR(2000) NOT NULL, sort_order INT NOT NULL,
        concurrency_token UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        created_by BIGINT NOT NULL, created_at DATETIME2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_responsibility_requirement FOREIGN KEY(team_id,major_id) REFERENCES dbo.team_major_requirements(team_id,major_id) ON DELETE CASCADE,
        CONSTRAINT fk_responsibility_actor FOREIGN KEY(created_by) REFERENCES dbo.users(id),
        CONSTRAINT uq_responsibility_order UNIQUE(team_id,major_id,sort_order),
        CONSTRAINT ck_responsibility_content CHECK(LEN(LTRIM(RTRIM(content)))>0 AND sort_order>=0)
    );
END;
IF OBJECT_ID('dbo.task_disciplines', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.task_disciplines (
        task_id BIGINT NOT NULL, major_id BIGINT NOT NULL,
        role VARCHAR(20) NOT NULL,
        created_by BIGINT NOT NULL, created_at DATETIME2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT pk_task_disciplines PRIMARY KEY(task_id,major_id),
        CONSTRAINT fk_task_discipline_task FOREIGN KEY(task_id) REFERENCES dbo.tasks(id) ON DELETE CASCADE,
        CONSTRAINT fk_task_discipline_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_task_discipline_actor FOREIGN KEY(created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_task_discipline_role CHECK(role IN ('PRIMARY','SUPPORTING'))
    );
    CREATE UNIQUE INDEX uq_task_discipline_primary ON dbo.task_disciplines(task_id) WHERE role='PRIMARY';
    CREATE INDEX ix_task_discipline_major ON dbo.task_disciplines(major_id,task_id);
END;
IF OBJECT_ID('dbo.project_evidence', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_evidence (
        id BIGINT IDENTITY PRIMARY KEY,
        project_id BIGINT NOT NULL, major_id BIGINT NULL,
        source_type VARCHAR(30) NOT NULL, source_id BIGINT NOT NULL,
        task_id BIGINT NULL, deliverable_id BIGINT NULL, meeting_id BIGINT NULL, progress_report_id BIGINT NULL, file_id BIGINT NULL,
        notes NVARCHAR(2000) NULL,
        verification_status VARCHAR(20) NOT NULL DEFAULT 'PENDING',
        submitted_by BIGINT NOT NULL, submitted_at DATETIME2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_evidence_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_evidence_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_evidence_actor FOREIGN KEY(submitted_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_evidence_task FOREIGN KEY(task_id) REFERENCES dbo.tasks(id),
        CONSTRAINT fk_evidence_deliverable FOREIGN KEY(deliverable_id) REFERENCES dbo.deliverables(id),
        CONSTRAINT fk_evidence_meeting FOREIGN KEY(meeting_id) REFERENCES dbo.meetings(id),
        CONSTRAINT fk_evidence_report FOREIGN KEY(progress_report_id) REFERENCES dbo.progress_reports(id),
        CONSTRAINT fk_evidence_file FOREIGN KEY(file_id) REFERENCES dbo.files(id),
        CONSTRAINT uq_evidence_source UNIQUE(project_id,source_type,source_id,major_id),
        CONSTRAINT ck_evidence_status CHECK(verification_status IN ('PENDING','UNKNOWN','VERIFIED','REJECTED')),
        CONSTRAINT ck_evidence_source CHECK(
            (CASE WHEN task_id IS NULL THEN 0 ELSE 1 END + CASE WHEN deliverable_id IS NULL THEN 0 ELSE 1 END +
             CASE WHEN meeting_id IS NULL THEN 0 ELSE 1 END + CASE WHEN progress_report_id IS NULL THEN 0 ELSE 1 END +
             CASE WHEN file_id IS NULL THEN 0 ELSE 1 END)=1 AND
            ((source_type='TASK' AND task_id IS NOT NULL AND source_id=task_id) OR
             (source_type='DELIVERABLE' AND deliverable_id IS NOT NULL AND source_id=deliverable_id) OR
             (source_type='MEETING' AND meeting_id IS NOT NULL AND source_id=meeting_id) OR
             (source_type='PROGRESS_REPORT' AND progress_report_id IS NOT NULL AND source_id=progress_report_id) OR
             (source_type='FILE' AND file_id IS NOT NULL AND source_id=file_id)))
    );
    CREATE INDEX ix_evidence_project_time ON dbo.project_evidence(project_id,submitted_at DESC,id DESC);
    CREATE INDEX ix_evidence_project_major ON dbo.project_evidence(project_id,major_id,verification_status);
END;
-- Legacy tasks/files are not assigned guessed majors or verification outcomes.
COMMIT;

GO
-- Apply after db/schema.sql on a new database, or to an existing AI-PMS database.
-- Review and apply before deploying the Rubrics API; does not switch databases.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.rubric_versions', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.rubric_versions (
            rubric_id BIGINT NOT NULL,
            root_rubric_id BIGINT NOT NULL,
            version_number INT NOT NULL,
            status VARCHAR(20) NOT NULL,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            CONSTRAINT pk_rubric_versions PRIMARY KEY (rubric_id),
            CONSTRAINT fk_rubric_versions_rubric FOREIGN KEY (rubric_id) REFERENCES dbo.rubrics(id),
            CONSTRAINT fk_rubric_versions_root FOREIGN KEY (root_rubric_id) REFERENCES dbo.rubrics(id),
            CONSTRAINT uq_rubric_versions_family_number UNIQUE (root_rubric_id, version_number),
            CONSTRAINT ck_rubric_versions_status CHECK (status IN ('DRAFT','PENDING_APPROVAL','PUBLISHED','RETIRED')),
            CONSTRAINT ck_rubric_versions_number CHECK (version_number > 0)
        );
    END;

    -- No reliable publication history exists for legacy rows. Protect all of them;
    -- never infer an editable draft from is_active = 0 or rename/relink evaluations.
    INSERT INTO dbo.rubric_versions (rubric_id, root_rubric_id, version_number, status, concurrency_token)
    SELECT r.id, r.id, 1, CASE WHEN r.is_active = 1 THEN 'PUBLISHED' ELSE 'RETIRED' END, NEWID()
    FROM dbo.rubrics r WITH (UPDLOCK, HOLDLOCK)
    WHERE NOT EXISTS (SELECT 1 FROM dbo.rubric_versions v WITH (UPDLOCK, HOLDLOCK) WHERE v.rubric_id = r.id);

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
-- Prerequisite: schema.sql and 20260911_add_rubric_versions.sql.
-- Additive draft-evaluation foundation. Does not infer assignments for legacy evaluations.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.rubric_versions', N'U') IS NULL
        THROW 51000, 'Apply the rubric version migration first.', 1;

    IF OBJECT_ID(N'dbo.evaluation_assignments', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.evaluation_assignments (
            id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_evaluation_assignments PRIMARY KEY,
            project_id BIGINT NOT NULL,
            evaluator_id BIGINT NOT NULL,
            rubric_id BIGINT NOT NULL,
            project_period_id BIGINT NOT NULL,
            department_id BIGINT NOT NULL,
            evaluation_type NVARCHAR(30) NOT NULL,
            status NVARCHAR(20) NOT NULL,
            assigned_by BIGINT NOT NULL,
            assigned_at DATETIME2(0) NOT NULL,
            revoked_at DATETIME2(0) NULL,
            revocation_reason NVARCHAR(1000) NULL,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            CONSTRAINT fk_evaluation_assignments_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_evaluation_assignments_evaluator FOREIGN KEY (evaluator_id) REFERENCES dbo.users(id),
            CONSTRAINT fk_evaluation_assignments_rubric FOREIGN KEY (rubric_id) REFERENCES dbo.rubrics(id),
            CONSTRAINT fk_evaluation_assignments_period FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id),
            CONSTRAINT fk_evaluation_assignments_department FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
            CONSTRAINT fk_evaluation_assignments_actor FOREIGN KEY (assigned_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_evaluation_assignments_type CHECK (evaluation_type IN (N'SUPERVISOR',N'LECTURER')),
            CONSTRAINT ck_evaluation_assignments_state CHECK (
                (status = N'ACTIVE' AND revoked_at IS NULL AND revocation_reason IS NULL)
                OR (status = N'REVOKED' AND revoked_at >= assigned_at AND LEN(LTRIM(RTRIM(revocation_reason))) > 0 AND revoked_at IS NOT NULL AND revocation_reason IS NOT NULL))
        );
        CREATE UNIQUE INDEX uq_evaluation_assignments_active ON dbo.evaluation_assignments(project_id,evaluator_id,evaluation_type) WHERE status = N'ACTIVE';
        CREATE INDEX ix_evaluation_assignments_evaluator ON dbo.evaluation_assignments(evaluator_id,status,id);
    END;

    IF OBJECT_ID(N'dbo.evaluation_draft_states', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.evaluation_draft_states (
            evaluation_id BIGINT NOT NULL CONSTRAINT pk_evaluation_draft_states PRIMARY KEY,
            assignment_id BIGINT NOT NULL CONSTRAINT uq_evaluation_draft_states_assignment UNIQUE,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            calculation_rule VARCHAR(50) NOT NULL,
            CONSTRAINT fk_evaluation_draft_states_evaluation FOREIGN KEY (evaluation_id) REFERENCES dbo.evaluations(id),
            CONSTRAINT fk_evaluation_draft_states_assignment FOREIGN KEY (assignment_id) REFERENCES dbo.evaluation_assignments(id),
            CONSTRAINT ck_evaluation_draft_states_rule CHECK (calculation_rule = 'WEIGHTED_10_AWAY_FROM_ZERO_2DP_V1')
        );
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
-- BE-16 slice 1: draft selections only, not official locked submissions.
-- Prerequisite: canonical schema.sql. Additive and rerunnable; no legacy backfill.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.projects', N'U') IS NULL OR OBJECT_ID(N'dbo.deliverable_versions', N'U') IS NULL
        THROW 51000, 'Apply the canonical schema before final-submission drafts.', 1;

    IF OBJECT_ID(N'dbo.final_submission_drafts', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submission_drafts (
            id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_final_submission_drafts PRIMARY KEY,
            project_id BIGINT NOT NULL CONSTRAINT uq_final_submission_drafts_project UNIQUE,
            project_period_id BIGINT NOT NULL,
            notes NVARCHAR(MAX) NULL,
            created_by BIGINT NOT NULL,
            updated_by BIGINT NOT NULL,
            created_at DATETIME2(0) NOT NULL,
            updated_at DATETIME2(0) NOT NULL,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            CONSTRAINT fk_final_submission_drafts_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_final_submission_drafts_period FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id),
            CONSTRAINT fk_final_submission_drafts_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id),
            CONSTRAINT fk_final_submission_drafts_editor FOREIGN KEY (updated_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_final_submission_drafts_notes CHECK (notes IS NULL OR DATALENGTH(notes) <= 20000)
        );
    END;
    IF OBJECT_ID(N'dbo.final_submission_draft_items', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submission_draft_items (
            draft_id BIGINT NOT NULL,
            deliverable_version_id BIGINT NOT NULL,
            CONSTRAINT pk_final_submission_draft_items PRIMARY KEY (draft_id, deliverable_version_id),
            CONSTRAINT fk_final_submission_draft_items_draft FOREIGN KEY (draft_id) REFERENCES dbo.final_submission_drafts(id),
            CONSTRAINT fk_final_submission_draft_items_version FOREIGN KEY (deliverable_version_id) REFERENCES dbo.deliverable_versions(id)
        );
        CREATE INDEX ix_final_submission_draft_items_version ON dbo.final_submission_draft_items(deliverable_version_id);
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
-- BE-16 slice 2. Additive, rerunnable; no backfill of legacy FINAL_SUBMISSION projects.
-- Apply before deploying the new API. Does not publish grades or archive projects.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.final_submission_drafts', N'U') IS NULL
        THROW 51000, 'Apply final-submission drafts first.', 1;
    IF OBJECT_ID(N'dbo.final_submission_requirements', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submission_requirements (
            project_id BIGINT NOT NULL CONSTRAINT pk_final_submission_requirements PRIMARY KEY,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            updated_by BIGINT NOT NULL,
            updated_at DATETIME2(0) NOT NULL,
            CONSTRAINT fk_final_requirements_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_final_requirements_editor FOREIGN KEY (updated_by) REFERENCES dbo.users(id)
        );
    END;
    IF OBJECT_ID(N'dbo.final_submission_requirement_items', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submission_requirement_items (
            project_id BIGINT NOT NULL,
            deliverable_id BIGINT NOT NULL,
            CONSTRAINT pk_final_submission_requirement_items PRIMARY KEY (project_id, deliverable_id),
            CONSTRAINT fk_final_requirement_items_policy FOREIGN KEY (project_id) REFERENCES dbo.final_submission_requirements(project_id),
            CONSTRAINT fk_final_requirement_items_deliverable FOREIGN KEY (deliverable_id) REFERENCES dbo.deliverables(id)
        );
        CREATE INDEX ix_final_requirement_items_deliverable ON dbo.final_submission_requirement_items(deliverable_id);
    END;
    IF OBJECT_ID(N'dbo.final_submissions', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submissions (
            id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_final_submissions PRIMARY KEY,
            project_id BIGINT NOT NULL CONSTRAINT uq_final_submissions_project UNIQUE,
            project_period_id BIGINT NOT NULL,
            submitted_by BIGINT NOT NULL,
            submitted_at DATETIME2(0) NOT NULL,
            deadline DATETIME2(0) NOT NULL,
            notes NVARCHAR(MAX) NULL,
            draft_concurrency_token UNIQUEIDENTIFIER NOT NULL,
            requirements_concurrency_token UNIQUEIDENTIFIER NOT NULL,
            CONSTRAINT fk_final_submissions_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_final_submissions_period FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id),
            CONSTRAINT fk_final_submissions_submitter FOREIGN KEY (submitted_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_final_submissions_notes CHECK (notes IS NULL OR DATALENGTH(notes) <= 20000),
            CONSTRAINT ck_final_submissions_deadline CHECK (submitted_at < deadline)
        );
    END;
    IF OBJECT_ID(N'dbo.final_submission_items', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.final_submission_items (
            submission_id BIGINT NOT NULL,
            deliverable_version_id BIGINT NOT NULL,
            deliverable_id BIGINT NOT NULL,
            title NVARCHAR(255) NOT NULL,
            version_number INT NOT NULL,
            status_at_submission VARCHAR(20) NOT NULL,
            was_required BIT NOT NULL,
            files_json NVARCHAR(MAX) NOT NULL,
            CONSTRAINT pk_final_submission_items PRIMARY KEY (submission_id, deliverable_version_id),
            CONSTRAINT uq_final_submission_items_deliverable UNIQUE (submission_id, deliverable_id),
            CONSTRAINT fk_final_submission_items_submission FOREIGN KEY (submission_id) REFERENCES dbo.final_submissions(id),
            CONSTRAINT fk_final_submission_items_version FOREIGN KEY (deliverable_version_id) REFERENCES dbo.deliverable_versions(id),
            CONSTRAINT fk_final_submission_items_deliverable FOREIGN KEY (deliverable_id) REFERENCES dbo.deliverables(id),
            CONSTRAINT ck_final_submission_items_version CHECK (version_number > 0),
            CONSTRAINT ck_final_submission_items_status CHECK (status_at_submission IN ('SUBMITTED','ACCEPTED')),
            CONSTRAINT ck_final_submission_items_files CHECK (ISJSON(files_json) = 1 AND files_json <> N'[]')
        );
        CREATE INDEX ix_final_submission_items_version ON dbo.final_submission_items(deliverable_version_id);
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
-- BE-09: immutable evaluation evidence/score snapshot. Apply after BE-16 locked packages.
-- Additive and rerunnable; does not finalize or backfill historical grades.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.evaluation_draft_states', N'U') IS NULL
        OR OBJECT_ID(N'dbo.final_submissions', N'U') IS NULL
        THROW 51000, 'Apply evaluation drafts and locked final submissions first.', 1;
    IF OBJECT_ID(N'dbo.evaluation_finalizations', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.evaluation_finalizations (
            evaluation_id BIGINT NOT NULL CONSTRAINT pk_evaluation_finalizations PRIMARY KEY,
            final_submission_id BIGINT NOT NULL,
            finalized_by BIGINT NOT NULL,
            finalized_at DATETIME2(0) NOT NULL,
            snapshot_json NVARCHAR(MAX) NOT NULL,
            CONSTRAINT fk_evaluation_finalizations_evaluation FOREIGN KEY (evaluation_id) REFERENCES dbo.evaluations(id),
            CONSTRAINT fk_evaluation_finalizations_submission FOREIGN KEY (final_submission_id) REFERENCES dbo.final_submissions(id),
            CONSTRAINT fk_evaluation_finalizations_actor FOREIGN KEY (finalized_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_evaluation_finalizations_snapshot CHECK (ISJSON(snapshot_json) = 1)
        );
        CREATE INDEX ix_evaluation_finalizations_submission ON dbo.evaluation_finalizations(final_submission_id);
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
-- BE-16 result policy and publication; additive/rerunnable, no historical backfill.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.evaluation_finalizations', N'U') IS NULL
        THROW 51000, 'Apply evaluation finalizations first.', 1;
    IF OBJECT_ID(N'dbo.project_result_policies', N'U') IS NULL
        CREATE TABLE dbo.project_result_policies (
            project_id BIGINT NOT NULL CONSTRAINT pk_project_result_policies PRIMARY KEY,
            pass_threshold DECIMAL(4,2) NOT NULL,
            concurrency_token UNIQUEIDENTIFIER NOT NULL,
            updated_by BIGINT NOT NULL,
            updated_at DATETIME2(0) NOT NULL,
            CONSTRAINT fk_result_policy_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_result_policy_actor FOREIGN KEY (updated_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_result_policy_threshold CHECK (pass_threshold BETWEEN 0 AND 10)
        );
    IF OBJECT_ID(N'dbo.project_result_policy_items', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.project_result_policy_items (
            project_id BIGINT NOT NULL, assignment_id BIGINT NOT NULL, weight_percent DECIMAL(5,2) NOT NULL,
            CONSTRAINT pk_project_result_policy_items PRIMARY KEY (project_id, assignment_id),
            CONSTRAINT fk_result_policy_items_policy FOREIGN KEY (project_id) REFERENCES dbo.project_result_policies(project_id),
            CONSTRAINT fk_result_policy_items_assignment FOREIGN KEY (assignment_id) REFERENCES dbo.evaluation_assignments(id),
            CONSTRAINT ck_result_policy_items_weight CHECK (weight_percent > 0 AND weight_percent <= 100)
        );
        CREATE INDEX ix_result_policy_items_assignment ON dbo.project_result_policy_items(assignment_id);
    END;
    IF OBJECT_ID(N'dbo.project_results', N'U') IS NULL
        CREATE TABLE dbo.project_results (
            id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_results PRIMARY KEY,
            project_id BIGINT NOT NULL CONSTRAINT uq_project_results_project UNIQUE,
            final_submission_id BIGINT NOT NULL, published_by BIGINT NOT NULL, published_at DATETIME2(0) NOT NULL,
            snapshot_json NVARCHAR(MAX) NOT NULL,
            CONSTRAINT fk_project_results_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
            CONSTRAINT fk_project_results_submission FOREIGN KEY (final_submission_id) REFERENCES dbo.final_submissions(id),
            CONSTRAINT fk_project_results_actor FOREIGN KEY (published_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_project_results_snapshot CHECK (ISJSON(snapshot_json) = 1)
        );
    IF OBJECT_ID(N'dbo.project_result_evaluations', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.project_result_evaluations (
            result_id BIGINT NOT NULL, evaluation_id BIGINT NOT NULL,
            CONSTRAINT pk_project_result_evaluations PRIMARY KEY (result_id, evaluation_id),
            CONSTRAINT fk_result_evaluations_result FOREIGN KEY (result_id) REFERENCES dbo.project_results(id),
            CONSTRAINT fk_result_evaluations_finalization FOREIGN KEY (evaluation_id) REFERENCES dbo.evaluation_finalizations(evaluation_id)
        );
        CREATE INDEX ix_project_result_evaluations_evaluation ON dbo.project_result_evaluations(evaluation_id);
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO
/* Baseline PR4. Additive and rerunnable. Historical scope is never inferred. */
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.period_policy_versions',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.period_policy_versions (
  id BIGINT IDENTITY PRIMARY KEY, project_period_id BIGINT NOT NULL REFERENCES dbo.project_periods(id),
  version INT NOT NULL, status NVARCHAR(20) NOT NULL CHECK(status IN ('DRAFT','PUBLISHED','LOCKED')),
  effective_from DATETIME2(7) NOT NULL, effective_to DATETIME2(7) NOT NULL,
  snapshot_json NVARCHAR(MAX) NOT NULL CHECK(ISJSON(snapshot_json)=1), concurrency_token UNIQUEIDENTIFIER NOT NULL,
  created_by BIGINT NULL REFERENCES dbo.users(id), created_at DATETIME2(7) NOT NULL,
  CONSTRAINT uq_period_policy_version UNIQUE(project_period_id,version), CHECK(effective_from < effective_to)
 );
 CREATE TABLE dbo.period_policy_usages (
  id BIGINT IDENTITY PRIMARY KEY, policy_version_id BIGINT NOT NULL REFERENCES dbo.period_policy_versions(id),
  entity_type NVARCHAR(40) NOT NULL, entity_id BIGINT NOT NULL, created_at DATETIME2(7) NOT NULL,
  CONSTRAINT uq_period_policy_usage UNIQUE(entity_type,entity_id)
 );
 CREATE INDEX ix_policy_usage_version ON dbo.period_policy_usages(policy_version_id);
END;
IF OBJECT_ID(N'dbo.evaluation_schemes',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.evaluation_schemes (
  id BIGINT IDENTITY PRIMARY KEY, root_id BIGINT NULL REFERENCES dbo.evaluation_schemes(id), version INT NOT NULL,
  project_id BIGINT NOT NULL REFERENCES dbo.projects(id), project_period_id BIGINT NOT NULL REFERENCES dbo.project_periods(id),
  name NVARCHAR(200) NOT NULL, status NVARCHAR(20) NOT NULL CHECK(status IN ('DRAFT','PUBLISHED','RETIRED')),
  pass_threshold DECIMAL(5,2) NOT NULL CHECK(pass_threshold BETWEEN 0 AND 10), concurrency_token UNIQUEIDENTIFIER NOT NULL,
  policy_version_id BIGINT NULL REFERENCES dbo.period_policy_versions(id), students_json NVARCHAR(MAX) NOT NULL,
  registration_snapshot_json NVARCHAR(MAX) NOT NULL,
  calculation_rule NVARCHAR(100) NOT NULL,
  created_by BIGINT NOT NULL REFERENCES dbo.users(id), created_at DATETIME2(7) NOT NULL,
  published_by BIGINT NULL REFERENCES dbo.users(id), published_at DATETIME2(7) NULL,
  CONSTRAINT uq_evaluation_scheme_version UNIQUE(project_id,version)
 );
 CREATE UNIQUE INDEX uq_evaluation_scheme_published ON dbo.evaluation_schemes(project_id) WHERE status='PUBLISHED';
 CREATE TABLE dbo.evaluation_scheme_components (
  id BIGINT IDENTITY PRIMARY KEY, scheme_id BIGINT NOT NULL REFERENCES dbo.evaluation_schemes(id) ON DELETE CASCADE,
  name NVARCHAR(200) NOT NULL, scope NVARCHAR(20) NOT NULL CHECK(scope IN ('COMMON','MAJOR_SPECIFIC','INDIVIDUAL')),
  major_id BIGINT NULL REFERENCES dbo.majors(id), rubric_id BIGINT NOT NULL REFERENCES dbo.rubrics(id),
  project_weight_percent DECIMAL(9,4) NOT NULL CHECK(project_weight_percent BETWEEN 0 AND 100),
  student_weight_percent DECIMAL(9,4) NOT NULL CHECK(student_weight_percent BETWEEN 0 AND 100),
  required_evaluators INT NOT NULL CHECK(required_evaluators BETWEEN 1 AND 20),
  CHECK((scope='COMMON' AND major_id IS NULL) OR (scope IN ('MAJOR_SPECIFIC','INDIVIDUAL') AND major_id IS NOT NULL)),
  CHECK(scope<>'INDIVIDUAL' OR project_weight_percent=0)
 );
 CREATE TABLE dbo.student_results (
  id BIGINT IDENTITY PRIMARY KEY, project_id BIGINT NOT NULL REFERENCES dbo.projects(id),
  student_id BIGINT NOT NULL REFERENCES dbo.users(id), major_id BIGINT NOT NULL REFERENCES dbo.majors(id),
  scheme_id BIGINT NOT NULL REFERENCES dbo.evaluation_schemes(id), total_score DECIMAL(5,2) NOT NULL CHECK(total_score BETWEEN 0 AND 10),
  pass_threshold DECIMAL(5,2) NOT NULL, outcome NVARCHAR(20) NOT NULL CHECK(outcome IN ('PASSED','FAILED')),
  calculation_rule NVARCHAR(100) NOT NULL, published_by BIGINT NOT NULL REFERENCES dbo.users(id),
  published_at DATETIME2(7) NOT NULL, snapshot_json NVARCHAR(MAX) NOT NULL CHECK(ISJSON(snapshot_json)=1),
  CONSTRAINT uq_student_result UNIQUE(project_id,student_id)
 );
 CREATE TABLE dbo.student_result_evaluations (
  result_id BIGINT NOT NULL REFERENCES dbo.student_results(id), evaluation_id BIGINT NOT NULL REFERENCES dbo.evaluations(id),
  PRIMARY KEY(result_id,evaluation_id)
 );
END;
IF COL_LENGTH('dbo.evaluation_assignments','scope') IS NULL
BEGIN
 ALTER TABLE dbo.evaluation_assignments ADD scope NVARCHAR(20) NOT NULL CONSTRAINT df_evaluation_scope DEFAULT('UNKNOWN'),
  major_id BIGINT NULL REFERENCES dbo.majors(id), student_id BIGINT NULL REFERENCES dbo.users(id),
  component_id BIGINT NULL REFERENCES dbo.evaluation_scheme_components(id),
  policy_version_id BIGINT NULL REFERENCES dbo.period_policy_versions(id), scope_snapshot_json NVARCHAR(MAX) NULL;
END;
EXEC(N'IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(''dbo.evaluation_assignments'') AND name=''uq_evaluation_assignments_active'')
 DROP INDEX uq_evaluation_assignments_active ON dbo.evaluation_assignments;
 IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(''dbo.evaluation_assignments'') AND name=''uq_scoped_evaluation_assignment'')
 CREATE UNIQUE INDEX uq_scoped_evaluation_assignment ON dbo.evaluation_assignments(project_id,component_id,student_id,evaluator_id) WHERE status=''ACTIVE'' AND component_id IS NOT NULL;
 IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(''dbo.evaluation_assignments'') AND name=''uq_legacy_evaluation_assignment'')
 CREATE UNIQUE INDEX uq_legacy_evaluation_assignment ON dbo.evaluation_assignments(project_id,evaluator_id,evaluation_type) WHERE status=''ACTIVE'' AND component_id IS NULL;');
IF OBJECT_ID('dbo.ck_evaluation_assignment_scope','C') IS NULL
 EXEC(N'ALTER TABLE dbo.evaluation_assignments ADD CONSTRAINT ck_evaluation_assignment_scope CHECK(
 (scope=''UNKNOWN'' AND component_id IS NULL AND major_id IS NULL AND student_id IS NULL) OR
 (component_id IS NOT NULL AND policy_version_id IS NOT NULL AND scope_snapshot_json IS NOT NULL AND (
 (scope=''COMMON'' AND major_id IS NULL AND student_id IS NULL) OR
 (scope=''MAJOR_SPECIFIC'' AND major_id IS NOT NULL AND student_id IS NULL) OR
 (scope=''INDIVIDUAL'' AND major_id IS NOT NULL AND student_id IS NOT NULL))));');
IF COL_LENGTH('dbo.evaluation_schemes','calculation_rule') IS NULL
    ALTER TABLE dbo.evaluation_schemes ADD calculation_rule NVARCHAR(100) NOT NULL
        CONSTRAINT df_evaluation_scheme_calculation_rule DEFAULT('COMPONENT_EQUAL_EVALUATOR_MEAN_WEIGHTED_10_AWAY_2DP_V1');
COMMIT;

GO
-- BE-03A: Reporting Cycles (progress_report_periods)
CREATE TABLE dbo.progress_report_periods (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_progress_report_periods PRIMARY KEY,
    project_id BIGINT NOT NULL CONSTRAINT fk_progress_report_periods_project REFERENCES dbo.projects(id),
    project_period_id BIGINT NOT NULL CONSTRAINT fk_progress_report_periods_period REFERENCES dbo.project_periods(id),
    report_type NVARCHAR(20) NOT NULL CONSTRAINT ck_progress_report_periods_type CHECK (report_type IN (N'WEEKLY', N'MONTHLY')),
    period_start DATETIME2(0) NOT NULL,
    period_end DATETIME2(0) NOT NULL,
    deadline DATETIME2(0) NOT NULL,
    late_policy NVARCHAR(20) NOT NULL CONSTRAINT df_progress_report_periods_late_policy DEFAULT (N'BLOCK') CONSTRAINT ck_progress_report_periods_policy CHECK (late_policy IN (N'BLOCK', N'FLAG')),
    concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_progress_report_periods_token DEFAULT (NEWSEQUENTIALID()),
    created_by BIGINT NOT NULL CONSTRAINT fk_progress_report_periods_creator REFERENCES dbo.users(id),
    created_at DATETIME2(0) NOT NULL CONSTRAINT df_progress_report_periods_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at DATETIME2(0) NOT NULL CONSTRAINT df_progress_report_periods_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT ck_progress_report_periods_range CHECK (period_end > period_start)
);
GO
CREATE INDEX ix_progress_report_periods_lookup ON dbo.progress_report_periods(project_id, report_type, period_start, period_end);
GO

-- BE-03A: New columns on progress_reports
ALTER TABLE dbo.progress_reports ADD progress_report_period_id BIGINT NULL CONSTRAINT fk_progress_reports_period_id REFERENCES dbo.progress_report_periods(id);
ALTER TABLE dbo.progress_reports ADD is_late BIT NULL;
ALTER TABLE dbo.progress_reports ADD in_progress_work NVARCHAR(MAX) NULL;
ALTER TABLE dbo.progress_reports ADD blockers NVARCHAR(MAX) NULL;
ALTER TABLE dbo.progress_reports ADD risks NVARCHAR(MAX) NULL;
ALTER TABLE dbo.progress_reports ADD next_actions NVARCHAR(MAX) NULL;
GO
CREATE UNIQUE INDEX uq_progress_reports_period_id ON dbo.progress_reports(progress_report_period_id) WHERE progress_report_period_id IS NOT NULL;
GO

-- BE-03A: New columns on meetings
ALTER TABLE dbo.meetings ADD minutes NVARCHAR(MAX) NULL;
ALTER TABLE dbo.meetings ADD decisions NVARCHAR(MAX) NULL;
ALTER TABLE dbo.meetings ADD blockers NVARCHAR(MAX) NULL;
GO

-- BE-03A: Generic Project Action Items
CREATE TABLE dbo.project_action_items (
    id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_action_items PRIMARY KEY,
    project_id BIGINT NOT NULL CONSTRAINT fk_project_action_items_project REFERENCES dbo.projects(id),
    source_type NVARCHAR(30) NOT NULL,
    meeting_id BIGINT NULL CONSTRAINT fk_project_action_items_meeting REFERENCES dbo.meetings(id),
    progress_report_id BIGINT NULL CONSTRAINT fk_project_action_items_report REFERENCES dbo.progress_reports(id),
    title NVARCHAR(500) NOT NULL,
    description NVARCHAR(MAX) NULL,
    owner_id BIGINT NULL CONSTRAINT fk_project_action_items_owner REFERENCES dbo.users(id),
    task_id BIGINT NULL CONSTRAINT fk_project_action_items_task REFERENCES dbo.tasks(id),
    milestone_id BIGINT NULL CONSTRAINT fk_project_action_items_milestone REFERENCES dbo.milestones(id),
    due_at DATETIME2(0) NULL,
    status NVARCHAR(20) NOT NULL CONSTRAINT df_project_action_items_status DEFAULT (N'TODO'),
    concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_project_action_items_token DEFAULT (NEWSEQUENTIALID()),
    created_by BIGINT NOT NULL CONSTRAINT fk_project_action_items_creator REFERENCES dbo.users(id),
    created_at DATETIME2(0) NOT NULL CONSTRAINT df_project_action_items_created_at DEFAULT (SYSUTCDATETIME()),
    updated_at DATETIME2(0) NOT NULL CONSTRAINT df_project_action_items_updated_at DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT ck_project_action_items_source CHECK (
        (source_type = N'MEETING' AND meeting_id IS NOT NULL AND progress_report_id IS NULL) OR
        (source_type = N'PROGRESS_REPORT' AND progress_report_id IS NOT NULL AND meeting_id IS NULL)
    ),
    CONSTRAINT ck_project_action_items_status CHECK (status IN (N'TODO', N'IN_PROGRESS', N'BLOCKED', N'DONE', N'CANCELLED'))
);
GO
CREATE INDEX ix_project_action_items_project ON dbo.project_action_items(project_id, status, due_at);
CREATE INDEX ix_project_action_items_owner ON dbo.project_action_items(owner_id, status);
CREATE INDEX ix_project_action_items_meeting ON dbo.project_action_items(meeting_id) WHERE meeting_id IS NOT NULL;
CREATE INDEX ix_project_action_items_report ON dbo.project_action_items(progress_report_id) WHERE progress_report_id IS NOT NULL;
GO

GO
/* Password recovery outbox. Additive and safe to rerun. */
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH(N'dbo.users', N'password_recovery_invalid_before') IS NULL
    ALTER TABLE dbo.users ADD password_recovery_invalid_before DATETIME2(7) NULL;
IF OBJECT_ID(N'dbo.password_recovery_requests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.password_recovery_requests (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_password_recovery_requests PRIMARY KEY,
        email_hash VARCHAR(64) NOT NULL,
        protected_payload NVARCHAR(MAX) NULL,
        status VARCHAR(20) NOT NULL,
        created_at DATETIME2(7) NOT NULL,
        expires_at DATETIME2(7) NOT NULL,
        next_attempt_at DATETIME2(7) NOT NULL,
        attempt_count INT NOT NULL CONSTRAINT df_password_recovery_attempts DEFAULT(0),
        lease_token UNIQUEIDENTIFIER NULL,
        lease_until DATETIME2(7) NULL,
        reset_token_id BIGINT NULL CONSTRAINT fk_password_recovery_token REFERENCES dbo.password_reset_tokens(id),
        completed_at DATETIME2(7) NULL,
        error_code VARCHAR(40) NULL,
        CONSTRAINT ck_password_recovery_status CHECK(status IN ('PENDING','SENDING','RETRY','SENT','SKIPPED','SUPERSEDED','EXPIRED','FAILED')),
        CONSTRAINT ck_password_recovery_attempts CHECK(attempt_count >= 0),
        CONSTRAINT ck_password_recovery_expiry CHECK(expires_at > created_at)
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.password_recovery_requests') AND name=N'ix_password_recovery_claim')
    CREATE INDEX ix_password_recovery_claim ON dbo.password_recovery_requests(status,next_attempt_at,lease_until);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.password_recovery_requests') AND name=N'ix_password_recovery_email')
    CREATE INDEX ix_password_recovery_email ON dbo.password_recovery_requests(email_hash,id DESC);
COMMIT TRANSACTION;

SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.users', 'row_version') IS NULL
    ALTER TABLE dbo.users ADD row_version rowversion NOT NULL;
COMMIT;
GO

-- Bootstrap source: 20261023_add_academic_knowledge.sql
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.academic_knowledge_documents','U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_knowledge_documents (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_knowledge_documents PRIMARY KEY,
        title nvarchar(255) NOT NULL,
        document_type varchar(50) NOT NULL,
        department_id bigint NULL,
        academic_semester_id bigint NULL,
        project_period_id bigint NULL,
        status varchar(20) NOT NULL CONSTRAINT df_knowledge_document_status DEFAULT('DRAFT'),
        current_version nvarchar(64) NOT NULL CONSTRAINT df_knowledge_document_current_version DEFAULT(N'1.0'),
        created_by bigint NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_knowledge_document_created_at DEFAULT(sysutcdatetime()),
        updated_at datetime2(7) NOT NULL CONSTRAINT df_knowledge_document_updated_at DEFAULT(sysutcdatetime()),
        CONSTRAINT ck_knowledge_document_status CHECK(status IN ('DRAFT','PUBLISHED','RETIRED')),
        CONSTRAINT fk_knowledge_document_department FOREIGN KEY(department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_knowledge_document_semester FOREIGN KEY(academic_semester_id) REFERENCES dbo.academic_semesters(id),
        CONSTRAINT fk_knowledge_document_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id),
        CONSTRAINT fk_knowledge_document_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id)
    );
    CREATE INDEX ix_knowledge_documents_scope ON dbo.academic_knowledge_documents(status, department_id, academic_semester_id, project_period_id);
END;

IF OBJECT_ID('dbo.academic_knowledge_document_versions','U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_knowledge_document_versions (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_knowledge_document_versions PRIMARY KEY,
        document_id bigint NOT NULL,
        version nvarchar(64) NOT NULL,
        status varchar(20) NOT NULL CONSTRAINT df_knowledge_document_version_status DEFAULT('DRAFT'),
        content nvarchar(max) NOT NULL,
        source_file_name nvarchar(255) NULL,
        source_checksum varchar(128) NULL,
        effective_from datetime2(7) NULL,
        effective_to datetime2(7) NULL,
        created_by bigint NOT NULL,
        published_by bigint NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_knowledge_document_version_created_at DEFAULT(sysutcdatetime()),
        published_at datetime2(7) NULL,
        CONSTRAINT uq_knowledge_document_version UNIQUE(document_id, version),
        CONSTRAINT ck_knowledge_document_version_status CHECK(status IN ('DRAFT','PUBLISHED','RETIRED')),
        CONSTRAINT fk_knowledge_document_version_document FOREIGN KEY(document_id) REFERENCES dbo.academic_knowledge_documents(id) ON DELETE CASCADE,
        CONSTRAINT fk_knowledge_document_version_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_knowledge_document_version_publisher FOREIGN KEY(published_by) REFERENCES dbo.users(id)
    );
END;

IF OBJECT_ID('dbo.academic_knowledge_chunks','U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_knowledge_chunks (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_knowledge_chunks PRIMARY KEY,
        document_version_id bigint NOT NULL,
        ordinal int NOT NULL,
        heading nvarchar(500) NULL,
        page_number int NULL,
        content nvarchar(max) NOT NULL,
        search_text nvarchar(max) NOT NULL,
        CONSTRAINT uq_knowledge_chunk_ordinal UNIQUE(document_version_id, ordinal),
        CONSTRAINT fk_knowledge_chunk_version FOREIGN KEY(document_version_id) REFERENCES dbo.academic_knowledge_document_versions(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_knowledge_chunks_search ON dbo.academic_knowledge_chunks(document_version_id, ordinal);
END;

IF OBJECT_ID('dbo.academic_knowledge_index_jobs','U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_knowledge_index_jobs (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_knowledge_index_jobs PRIMARY KEY,
        document_version_id bigint NOT NULL,
        status varchar(20) NOT NULL CONSTRAINT df_knowledge_index_status DEFAULT('PENDING'),
        error nvarchar(2000) NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_knowledge_index_created_at DEFAULT(sysutcdatetime()),
        completed_at datetime2(7) NULL,
        CONSTRAINT ck_knowledge_index_status CHECK(status IN ('PENDING','RUNNING','COMPLETED','FAILED')),
        CONSTRAINT fk_knowledge_index_version FOREIGN KEY(document_version_id) REFERENCES dbo.academic_knowledge_document_versions(id) ON DELETE CASCADE
    );
END;
IF OBJECT_ID('dbo.academic_knowledge_query_runs','U') IS NULL
BEGIN
 CREATE TABLE dbo.academic_knowledge_query_runs(id bigint IDENTITY PRIMARY KEY,actor_id bigint NOT NULL,project_id bigint NULL,scope varchar(20) NOT NULL,query_hash varchar(64) NOT NULL,status varchar(24) NOT NULL,model_version nvarchar(128) NOT NULL,evidence_json nvarchar(max) NOT NULL,result_json nvarchar(max) NOT NULL,started_at datetime2(7) NOT NULL,completed_at datetime2(7) NOT NULL,CONSTRAINT fk_knowledge_query_actor FOREIGN KEY(actor_id) REFERENCES dbo.users(id),CONSTRAINT fk_knowledge_query_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id));
 CREATE INDEX ix_knowledge_query_actor ON dbo.academic_knowledge_query_runs(actor_id,id DESC);
END;

IF OBJECT_ID('dbo.academic_knowledge_publications','U') IS NULL
BEGIN
 CREATE TABLE dbo.academic_knowledge_publications(
 id bigint IDENTITY CONSTRAINT pk_academic_knowledge_publications PRIMARY KEY,
 document_id bigint NOT NULL, document_version_id bigint NULL, actor_id bigint NOT NULL,
 action varchar(20) NOT NULL, occurred_at datetime2(7) NOT NULL,
 CONSTRAINT ck_knowledge_publication_action CHECK(action IN ('PUBLISHED','RETIRED')),
 CONSTRAINT fk_knowledge_publication_document FOREIGN KEY(document_id) REFERENCES dbo.academic_knowledge_documents(id),
 CONSTRAINT fk_knowledge_publication_version FOREIGN KEY(document_version_id) REFERENCES dbo.academic_knowledge_document_versions(id),
 CONSTRAINT fk_knowledge_publication_actor FOREIGN KEY(actor_id) REFERENCES dbo.users(id));
END;
COMMIT;
GO



GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.chat_conversations','U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_conversations (
        id bigint IDENTITY PRIMARY KEY,
        kind nvarchar(10) NOT NULL,
        team_id bigint NULL REFERENCES dbo.teams(id),
        project_id bigint NULL REFERENCES dbo.projects(id),
        first_user_id bigint NULL REFERENCES dbo.users(id),
        second_user_id bigint NULL REFERENCES dbo.users(id),
        status nvarchar(12) NOT NULL DEFAULT 'OPEN',
        sequence bigint NOT NULL DEFAULT 0,
        version bigint NOT NULL DEFAULT 0,
        created_at datetime2(7) NOT NULL,
        updated_at datetime2(7) NOT NULL,
        concurrency_token uniqueidentifier NOT NULL DEFAULT NEWID(),
        CONSTRAINT ck_chat_conversation_shape CHECK (
            (kind='DIRECT' AND team_id IS NULL AND project_id IS NULL AND first_user_id IS NOT NULL AND second_user_id IS NOT NULL AND first_user_id<second_user_id) OR
            (kind='TEAM' AND team_id IS NOT NULL AND project_id IS NULL AND first_user_id IS NULL AND second_user_id IS NULL) OR
            (kind='PROJECT' AND project_id IS NOT NULL AND team_id IS NULL AND first_user_id IS NULL AND second_user_id IS NULL)),
        CONSTRAINT ck_chat_conversation_state CHECK(status IN ('OPEN','READ_ONLY') AND sequence>=0 AND version>=0)
    );
    CREATE UNIQUE INDEX ux_chat_direct ON dbo.chat_conversations(first_user_id,second_user_id) WHERE kind='DIRECT';
    CREATE UNIQUE INDEX ux_chat_team ON dbo.chat_conversations(team_id) WHERE kind='TEAM';
    CREATE UNIQUE INDEX ux_chat_project ON dbo.chat_conversations(project_id) WHERE kind='PROJECT';
    CREATE INDEX ix_chat_inbox ON dbo.chat_conversations(updated_at DESC,id DESC);
END;
IF OBJECT_ID('dbo.chat_membership_intervals','U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_membership_intervals (
        id bigint IDENTITY PRIMARY KEY,
        conversation_id bigint NOT NULL REFERENCES dbo.chat_conversations(id),
        user_id bigint NOT NULL REFERENCES dbo.users(id),
        from_sequence bigint NOT NULL,
        left_sequence bigint NULL,
        source_key nvarchar(64) NOT NULL,
        retained bit NOT NULL DEFAULT 0,
        joined_at datetime2(7) NOT NULL,
        left_at datetime2(7) NULL,
        CONSTRAINT ck_chat_interval CHECK(from_sequence>0 AND (left_sequence IS NULL OR left_sequence>=from_sequence-1))
    );
    CREATE UNIQUE INDEX ux_chat_open_member ON dbo.chat_membership_intervals(conversation_id,user_id) WHERE left_at IS NULL;
    CREATE INDEX ix_chat_member_lookup ON dbo.chat_membership_intervals(user_id,conversation_id,left_at) INCLUDE(from_sequence,retained);
END;
IF OBJECT_ID('dbo.chat_messages','U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_messages (
        id bigint IDENTITY PRIMARY KEY,
        conversation_id bigint NOT NULL REFERENCES dbo.chat_conversations(id),
        sequence bigint NOT NULL,
        sender_id bigint NOT NULL REFERENCES dbo.users(id),
        client_message_id uniqueidentifier NOT NULL,
        request_hash varchar(64) NOT NULL,
        reply_to_message_id bigint NULL,
        body nvarchar(4000) NULL,
        created_at datetime2(7) NOT NULL,
        edited_at datetime2(7) NULL,
        recalled_at datetime2(7) NULL,
        concurrency_token uniqueidentifier NOT NULL,
        CONSTRAINT uq_chat_message_parent UNIQUE(conversation_id,id),
        CONSTRAINT fk_chat_reply FOREIGN KEY(conversation_id,reply_to_message_id) REFERENCES dbo.chat_messages(conversation_id,id),
        CONSTRAINT ck_chat_message_body CHECK((recalled_at IS NULL AND body IS NOT NULL AND LEN(body)>0) OR (recalled_at IS NOT NULL AND body IS NULL)),
        CONSTRAINT ck_chat_message_sequence CHECK(sequence>0)
    );
    CREATE UNIQUE INDEX ux_chat_message_order ON dbo.chat_messages(conversation_id,sequence);
    CREATE UNIQUE INDEX ux_chat_message_retry ON dbo.chat_messages(conversation_id,sender_id,client_message_id);
END;
IF OBJECT_ID('dbo.chat_member_state','U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_member_state (
        conversation_id bigint NOT NULL REFERENCES dbo.chat_conversations(id),
        user_id bigint NOT NULL REFERENCES dbo.users(id),
        last_read_sequence bigint NOT NULL DEFAULT 0 CHECK(last_read_sequence>=0),
        updated_at datetime2(7) NOT NULL,
        PRIMARY KEY(conversation_id,user_id)
    );
END;
IF OBJECT_ID('dbo.chat_outbox','U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_outbox (
        id bigint IDENTITY PRIMARY KEY,
        event_id uniqueidentifier NOT NULL UNIQUE,
        conversation_id bigint NOT NULL REFERENCES dbo.chat_conversations(id),
        version bigint NOT NULL,
        event_type nvarchar(32) NOT NULL,
        status nvarchar(12) NOT NULL DEFAULT 'PENDING',
        attempt_count int NOT NULL DEFAULT 0,
        next_attempt_at datetime2(7) NOT NULL,
        lease_token uniqueidentifier NULL,
        lease_until datetime2(7) NULL,
        created_at datetime2(7) NOT NULL,
        completed_at datetime2(7) NULL,
        error_code nvarchar(64) NULL,
        CONSTRAINT ck_chat_outbox_status CHECK(status IN ('PENDING','PROCESSING','SUCCEEDED','FAILED')),
        CONSTRAINT ck_chat_outbox_attempt CHECK(attempt_count>=0)
    );
    CREATE INDEX ix_chat_outbox_claim ON dbo.chat_outbox(status,next_attempt_at,lease_until);
END;
COMMIT;
GO
-- This view grants chat participation, never platform-wide Admin access.
CREATE OR ALTER VIEW dbo.chat_scope_members AS
SELECT CAST('TEAM' AS nvarchar(10)) AS kind, tm.team_id AS scope_id, tm.user_id,
    CAST(CONCAT('T:',tm.id,':',CONVERT(varchar(33),tm.joined_at,126)) AS nvarchar(128)) AS source_key
FROM dbo.team_members tm JOIN dbo.users u ON u.id=tm.user_id
JOIN dbo.departments d ON d.id=u.department_id JOIN dbo.organizations o ON o.id=d.organization_id
WHERE tm.left_at IS NULL AND u.status='ACTIVE' AND d.is_active=1 AND o.is_active=1
AND EXISTS(SELECT 1 FROM dbo.user_roles ur JOIN dbo.roles r ON r.id=ur.role_id WHERE ur.user_id=u.id AND r.code='STUDENT')
UNION ALL
SELECT 'PROJECT',p.id,tm.user_id,CAST(CONCAT('T:',tm.id,':',CONVERT(varchar(33),tm.joined_at,126)) AS nvarchar(128))
FROM dbo.projects p JOIN dbo.team_members tm ON tm.team_id=p.team_id JOIN dbo.users u ON u.id=tm.user_id
JOIN dbo.departments d ON d.id=u.department_id JOIN dbo.organizations o ON o.id=d.organization_id
WHERE tm.left_at IS NULL AND u.status='ACTIVE' AND d.is_active=1 AND o.is_active=1
AND EXISTS(SELECT 1 FROM dbo.user_roles ur JOIN dbo.roles r ON r.id=ur.role_id WHERE ur.user_id=u.id AND r.code='STUDENT')
UNION ALL
SELECT 'PROJECT',a.project_id,sp.user_id,CAST(CONCAT('S:',a.id,':',CONVERT(varchar(33),a.assigned_at,126)) AS nvarchar(128))
FROM dbo.supervisor_assignments a JOIN dbo.supervisor_profiles sp ON sp.id=a.supervisor_profile_id
JOIN dbo.users u ON u.id=sp.user_id JOIN dbo.departments d ON d.id=u.department_id JOIN dbo.organizations o ON o.id=d.organization_id
WHERE a.ended_at IS NULL AND u.status='ACTIVE' AND d.is_active=1 AND o.is_active=1 AND a.assignment_type IN ('PRIMARY','DISCIPLINE_MENTOR')
AND EXISTS(SELECT 1 FROM dbo.user_roles ur JOIN dbo.roles r ON r.id=ur.role_id WHERE ur.user_id=u.id AND r.code='LECTURER');
GO
-- Close an interval at the source mutation, even if no chat request observes the gap.
CREATE OR ALTER TRIGGER dbo.tr_chat_team_members ON dbo.team_members AFTER UPDATE,DELETE AS
BEGIN
    SET NOCOUNT ON;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id
    WHERE cm.left_at IS NULL AND cm.retained=0 AND EXISTS (
        SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.id=d.id
        WHERE d.user_id=cm.user_id AND (i.id IS NULL OR i.left_at IS NOT NULL OR i.joined_at<>d.joined_at OR i.user_id<>d.user_id OR i.team_id<>d.team_id)
        AND (c.kind='DIRECT' OR c.team_id=d.team_id OR EXISTS(SELECT 1 FROM dbo.projects p WHERE p.id=c.project_id AND p.team_id=d.team_id)));
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_supervisors ON dbo.supervisor_assignments AFTER UPDATE,DELETE AS
BEGIN
    SET NOCOUNT ON;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id
    WHERE cm.left_at IS NULL AND cm.retained=0 AND EXISTS (
        SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.id=d.id JOIN dbo.supervisor_profiles sp ON sp.id=d.supervisor_profile_id
        WHERE sp.user_id=cm.user_id AND (i.id IS NULL OR i.ended_at IS NOT NULL OR i.supervisor_profile_id<>d.supervisor_profile_id OR i.project_id<>d.project_id)
        AND (c.kind='DIRECT' OR c.project_id=d.project_id));
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_users ON dbo.users AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT (UPDATE(status) OR UPDATE(department_id)) RETURN;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id
    JOIN inserted i ON i.id=cm.user_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND (i.status<>d.status OR ISNULL(i.department_id,0)<>ISNULL(d.department_id,0));
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_roles ON dbo.user_roles AFTER DELETE,UPDATE AS
BEGIN
    SET NOCOUNT ON;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id
    WHERE cm.left_at IS NULL AND EXISTS(SELECT 1 FROM deleted d WHERE d.user_id=cm.user_id);
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_project_close ON dbo.projects AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(status) RETURN;
    UPDATE cm SET retained=1 FROM dbo.chat_membership_intervals cm
    JOIN dbo.chat_conversations c ON c.id=cm.conversation_id JOIN inserted i ON i.id=c.project_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND c.kind='PROJECT' AND c.status='OPEN'
        AND i.status IN ('COMPLETED','ARCHIVED','CANCELLED') AND i.status<>d.status
        AND EXISTS(SELECT 1 FROM dbo.chat_scope_members s WHERE s.kind='PROJECT' AND s.scope_id=i.id AND s.user_id=cm.user_id);
    UPDATE c SET status='READ_ONLY',updated_at=SYSUTCDATETIME(),version=version+1
    FROM dbo.chat_conversations c JOIN inserted i ON i.id=c.project_id
    WHERE c.kind='PROJECT' AND c.status='OPEN' AND i.status IN ('COMPLETED','ARCHIVED','CANCELLED');
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_team_close ON dbo.teams AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(status) RETURN;
    UPDATE cm SET retained=1 FROM dbo.chat_membership_intervals cm
    JOIN dbo.chat_conversations c ON c.id=cm.conversation_id JOIN inserted i ON i.id=c.team_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND c.kind='TEAM' AND c.status='OPEN'
        AND i.status IN ('DISBANDED','CLOSED','ARCHIVED') AND i.status<>d.status
        AND EXISTS(SELECT 1 FROM dbo.chat_scope_members s WHERE s.kind='TEAM' AND s.scope_id=i.id AND s.user_id=cm.user_id);
    UPDATE c SET status='READ_ONLY',updated_at=SYSUTCDATETIME(),version=version+1
    FROM dbo.chat_conversations c JOIN inserted i ON i.id=c.team_id
    WHERE c.kind='TEAM' AND c.status='OPEN' AND i.status IN ('DISBANDED','CLOSED','ARCHIVED');
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_department ON dbo.departments AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(is_active) RETURN;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id JOIN dbo.users u ON u.id=cm.user_id
    JOIN inserted i ON i.id=u.department_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND i.is_active=0 AND d.is_active=1;
END;
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_organization ON dbo.organizations AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(is_active) RETURN;
    UPDATE cm SET left_at=SYSUTCDATETIME(),left_sequence=c.sequence
    FROM dbo.chat_membership_intervals cm JOIN dbo.chat_conversations c ON c.id=cm.conversation_id JOIN dbo.users u ON u.id=cm.user_id
    JOIN dbo.departments dept ON dept.id=u.department_id JOIN inserted i ON i.id=dept.organization_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND i.is_active=0 AND d.is_active=1;
END;
GO

-- V5 foundation: bootstrap also contains all manifest-created tables.
GO

-- Bootstrap source: 20260913_add_topic_catalog.sql
SET QUOTED_IDENTIFIER ON;
GO
-- Additive catalogue foundation. Run against the intended AI-PMS database.
-- Does not create projects, reserve topics, or infer historical proposal sources.
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.project_topics', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.project_topics (
            id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_topics PRIMARY KEY,
            project_period_id bigint NOT NULL,
            lead_department_id bigint NOT NULL,
            code varchar(50) NOT NULL,
            status varchar(20) NOT NULL,
            title nvarchar(300) NOT NULL,
            description nvarchar(4000) NULL,
            problem_statement nvarchar(4000) NULL,
            objectives nvarchar(4000) NULL,
            expected_output nvarchar(4000) NULL,
            domain nvarchar(200) NULL,
            technologies_json nvarchar(max) NOT NULL,
            keywords_json nvarchar(max) NOT NULL,
            project_mode varchar(30) NOT NULL,
            primary_major_id bigint NULL,
            created_by bigint NOT NULL,
            updated_by bigint NOT NULL,
            created_at datetime2(0) NOT NULL,
            updated_at datetime2(0) NOT NULL,
            published_by bigint NULL,
            published_at datetime2(0) NULL,
            closed_by bigint NULL,
            closed_at datetime2(0) NULL,
            close_reason nvarchar(2000) NULL,
            concurrency_token uniqueidentifier NOT NULL,
            max_teams int NOT NULL CONSTRAINT df_project_topics_max_teams DEFAULT (1),
            track_code varchar(20) NULL,
            suggested_supervisor_profile_id bigint NULL,
            CONSTRAINT fk_topic_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id),
            CONSTRAINT fk_topic_lead FOREIGN KEY(lead_department_id) REFERENCES dbo.departments(id),
            CONSTRAINT fk_topic_primary_major FOREIGN KEY(primary_major_id) REFERENCES dbo.majors(id),
            CONSTRAINT fk_topic_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
            CONSTRAINT fk_topic_updater FOREIGN KEY(updated_by) REFERENCES dbo.users(id),
            CONSTRAINT fk_topic_publisher FOREIGN KEY(published_by) REFERENCES dbo.users(id),
            CONSTRAINT fk_topic_closer FOREIGN KEY(closed_by) REFERENCES dbo.users(id),
            CONSTRAINT ck_topic_identity CHECK (LEN(LTRIM(RTRIM(code))) > 0 AND LEN(LTRIM(RTRIM(title))) > 0),
            CONSTRAINT ck_project_topics_max_teams CHECK (max_teams >= 1),
            CONSTRAINT ck_topic_mode CHECK (
                (project_mode = 'SINGLE_MAJOR' AND primary_major_id IS NOT NULL)
                OR (project_mode = 'INTERDISCIPLINARY' AND primary_major_id IS NULL)),
            CONSTRAINT ck_topic_tags CHECK (ISJSON(technologies_json) = 1 AND ISJSON(keywords_json) = 1
                AND LEFT(LTRIM(technologies_json), 1) = '[' AND LEFT(LTRIM(keywords_json), 1) = '['),
            CONSTRAINT ck_topic_lifecycle CHECK (
                (status = 'DRAFT' AND published_by IS NULL AND published_at IS NULL AND closed_by IS NULL AND closed_at IS NULL AND close_reason IS NULL)
                OR (status = 'PUBLISHED' AND published_by IS NOT NULL AND published_at IS NOT NULL AND closed_by IS NULL AND closed_at IS NULL AND close_reason IS NULL)
                OR (status = 'CLOSED' AND closed_by IS NOT NULL AND closed_at IS NOT NULL AND close_reason IS NOT NULL AND LEN(LTRIM(RTRIM(close_reason))) > 0
                    AND ((published_by IS NULL AND published_at IS NULL) OR (published_by IS NOT NULL AND published_at IS NOT NULL))))
        );
        CREATE UNIQUE INDEX uq_project_topics_period_code ON dbo.project_topics(project_period_id, code);
        CREATE INDEX ix_project_topics_period_status ON dbo.project_topics(project_period_id, status, id);
    END;
    IF OBJECT_ID(N'dbo.topic_major_requirements', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.topic_major_requirements (
            topic_id bigint NOT NULL,
            major_id bigint NOT NULL,
            department_id bigint NOT NULL,
            min_members int NOT NULL,
            max_members int NOT NULL,
            responsibility nvarchar(1000) NOT NULL,
            CONSTRAINT pk_topic_major_requirements PRIMARY KEY(topic_id, major_id),
            CONSTRAINT fk_topic_requirement_topic FOREIGN KEY(topic_id) REFERENCES dbo.project_topics(id),
            CONSTRAINT fk_topic_requirement_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
            CONSTRAINT fk_topic_requirement_department FOREIGN KEY(department_id) REFERENCES dbo.departments(id),
            CONSTRAINT ck_topic_requirement_quota CHECK (min_members >= 1 AND max_members >= min_members AND max_members <= 100),
            CONSTRAINT ck_topic_requirement_responsibility CHECK (LEN(LTRIM(RTRIM(responsibility))) > 0)
        );
        CREATE INDEX ix_topic_requirement_major ON dbo.topic_major_requirements(major_id, topic_id);
        CREATE INDEX ix_topic_requirement_department ON dbo.topic_major_requirements(department_id, topic_id);
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;

GO

-- Bootstrap source: 20260916_add_contribution_snapshots.sql
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID(N'dbo.contribution_snapshots', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.contribution_snapshots (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_contribution_snapshots PRIMARY KEY,
        project_id BIGINT NOT NULL,
        user_id BIGINT NOT NULL,
        snapshot_at DATETIME2(0) NOT NULL,
        snapshot_hash CHAR(64) NOT NULL,
        activity_score FLOAT NOT NULL,
        evidence_count INT NOT NULL,
        snapshot_json NVARCHAR(MAX) NOT NULL,
        CONSTRAINT fk_contribution_snapshots_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_contribution_snapshots_user FOREIGN KEY (user_id) REFERENCES dbo.users(id),
        CONSTRAINT ck_contribution_snapshots_json CHECK (ISJSON(snapshot_json) = 1)
    );
    CREATE UNIQUE INDEX ux_contribution_snapshots_hash ON dbo.contribution_snapshots(project_id, user_id, snapshot_hash);
END

GO

-- Bootstrap source: 20260918_add_scheduled_notification_occurrences.sql
SET QUOTED_IDENTIFIER ON;
GO
-- Apply after the base schema. No generated schema or application data is changed.
IF OBJECT_ID(N'dbo.scheduled_notification_occurrences', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.scheduled_notification_occurrences (
        project_id BIGINT NOT NULL,
        occurrence_key VARCHAR(180) NOT NULL,
        notification_id BIGINT NOT NULL,
        CONSTRAINT pk_scheduled_notification_occurrences PRIMARY KEY (project_id, occurrence_key),
        CONSTRAINT uq_scheduled_notification_occurrences_notification UNIQUE (notification_id),
        CONSTRAINT fk_scheduled_notification_occurrences_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_scheduled_notification_occurrences_notification FOREIGN KEY (notification_id) REFERENCES dbo.notifications(id)
    );
END;
GO

GO

-- Bootstrap source: 20260918_add_notification_email_deliveries.sql
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID(N'dbo.notification_email_deliveries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.notification_email_deliveries (
        notification_recipient_id BIGINT NOT NULL,
        status VARCHAR(20) NOT NULL CONSTRAINT df_notification_email_deliveries_status DEFAULT ('PENDING'),
        attempt_count INT NOT NULL CONSTRAINT df_notification_email_deliveries_attempts DEFAULT (0),
        next_attempt_at DATETIME2(0) NOT NULL CONSTRAINT df_notification_email_deliveries_next DEFAULT (SYSUTCDATETIME()),
        last_attempt_at DATETIME2(0) NULL,
        sent_at DATETIME2(0) NULL,
        last_error NVARCHAR(1000) NULL,
        CONSTRAINT pk_notification_email_deliveries PRIMARY KEY (notification_recipient_id),
        CONSTRAINT ck_notification_email_deliveries_status CHECK (status IN ('PENDING','SENDING','SENT','RETRY','FAILED')),
        CONSTRAINT fk_notification_email_deliveries_recipient FOREIGN KEY (notification_recipient_id)
            REFERENCES dbo.notification_recipients(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_notification_email_deliveries_queue
        ON dbo.notification_email_deliveries(status, next_attempt_at);
END;
GO

GO

-- Bootstrap source: 20260921_add_student_qualifications.sql
SET QUOTED_IDENTIFIER ON;
GO
-- Student project-participation qualification and period policy.
-- Additive/rerunnable. Apply after db/schema.sql and existing 202609xx change scripts.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.student_qualifications', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.student_qualifications
        (
            id BIGINT IDENTITY(1,1) NOT NULL,
            user_id BIGINT NOT NULL,
            organization_id BIGINT NOT NULL,
            qualification_type VARCHAR(50) NOT NULL,
            training_status VARCHAR(30) NOT NULL,
            verification_status VARCHAR(30) NOT NULL,
            certificate_number NVARCHAR(100) NULL,
            certificate_file_id BIGINT NULL,
            issued_at DATETIME2(0) NULL,
            expires_at DATETIME2(0) NULL,
            verified_by BIGINT NULL,
            verified_at DATETIME2(0) NULL,
            rejection_reason NVARCHAR(1000) NULL,
            concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_student_qualifications_token DEFAULT NEWID(),
            created_at DATETIME2(0) NOT NULL CONSTRAINT df_student_qualifications_created DEFAULT SYSUTCDATETIME(),
            updated_at DATETIME2(0) NOT NULL CONSTRAINT df_student_qualifications_updated DEFAULT SYSUTCDATETIME(),
            CONSTRAINT pk_student_qualifications PRIMARY KEY (id),
            CONSTRAINT uq_student_qualifications_user_type UNIQUE (user_id, qualification_type),
            CONSTRAINT ck_student_qualifications_training_status CHECK (training_status IN ('PENDING_TRAINING','TRAINING_COMPLETED')),
            CONSTRAINT ck_student_qualifications_verification_status CHECK (verification_status IN ('PENDING_VERIFICATION','VERIFIED','REJECTED','EXPIRED')),
            CONSTRAINT fk_student_qualifications_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE,
            CONSTRAINT fk_student_qualifications_organization FOREIGN KEY (organization_id) REFERENCES dbo.organizations(id),
            CONSTRAINT fk_student_qualifications_verified_by FOREIGN KEY (verified_by) REFERENCES dbo.users(id),
            CONSTRAINT fk_student_qualifications_certificate_file FOREIGN KEY (certificate_file_id) REFERENCES dbo.files(id)
        );

        CREATE INDEX ix_student_qualifications_org_status_updated
            ON dbo.student_qualifications(organization_id, verification_status, updated_at DESC);
    END;

    IF OBJECT_ID(N'dbo.project_period_qualification_policies', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.project_period_qualification_policies
        (
            project_period_id BIGINT NOT NULL,
            require_student_qualification BIT NOT NULL CONSTRAINT df_ppqp_require DEFAULT 0,
            qualification_type VARCHAR(50) NOT NULL CONSTRAINT df_ppqp_type DEFAULT 'CAPSTONE_READINESS',
            require_certificate BIT NOT NULL CONSTRAINT df_ppqp_certificate DEFAULT 1,
            check_expiration BIT NOT NULL CONSTRAINT df_ppqp_expiration DEFAULT 1,
            updated_at DATETIME2(0) NOT NULL CONSTRAINT df_ppqp_updated DEFAULT SYSUTCDATETIME(),
            CONSTRAINT pk_project_period_qualification_policies PRIMARY KEY (project_period_id),
            CONSTRAINT fk_project_period_qualification_policy_period
                FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id) ON DELETE CASCADE
        );
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

GO

GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

-- These codes are the actual ASP.NET authorization policies, not academic grants.
-- Role-permission rows cannot override an assignment or frozen resource scope.
INSERT dbo.permissions(code,name,description,is_system_permission)
SELECT v.code,v.name,v.description,1
FROM (VALUES
    (N'AdminOnly',N'Platform administration',N'Admin-only policy; academic publication and scoring still require resource authority.'),
    (N'AcademicManagement',N'Academic management entry',N'Admin or department staff entry policy; frozen department/component scope is checked by the workflow.'),
    (N'LecturerOnly',N'Lecturer entry',N'Lecturer role entry policy; active assignment and resource scope remain required.'),
    (N'StudentOnly',N'Student entry',N'Student role entry policy; ownership, project membership and state remain required.'),
    (N'ProjectAccess',N'Project access',N'Project resource access policy; does not grant academic mutation authority.'),
    (N'AccountSecurityManagement',N'Account security administration',N'Admin account/security policy; no evaluator or publication authority implied.')
) v(code,name,description)
WHERE NOT EXISTS(SELECT 1 FROM dbo.permissions p WITH (UPDLOCK,HOLDLOCK) WHERE p.code=v.code);

COMMIT;

GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.deliverables','evidence_scope') IS NULL
    ALTER TABLE dbo.deliverables ADD evidence_scope varchar(20) NULL;
IF COL_LENGTH('dbo.deliverables','target_major_id') IS NULL
    ALTER TABLE dbo.deliverables ADD target_major_id bigint NULL;
IF COL_LENGTH('dbo.deliverables','target_student_id') IS NULL
    ALTER TABLE dbo.deliverables ADD target_student_id bigint NULL;
GO
-- NULL is deliberately legacy/unknown; historical targets are never inferred.
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_deliverables_evidence_target')
    ALTER TABLE dbo.deliverables WITH CHECK ADD CONSTRAINT ck_deliverables_evidence_target CHECK (
        (evidence_scope IS NULL AND target_major_id IS NULL AND target_student_id IS NULL)
        OR (evidence_scope IS NOT NULL AND (
            (evidence_scope='COMMON' AND target_major_id IS NULL AND target_student_id IS NULL)
            OR (evidence_scope='MAJOR_SPECIFIC' AND target_major_id IS NOT NULL AND target_student_id IS NULL)
            OR (evidence_scope='INDIVIDUAL' AND target_major_id IS NOT NULL AND target_student_id IS NOT NULL))));
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='fk_deliverables_target_major')
    ALTER TABLE dbo.deliverables WITH CHECK ADD CONSTRAINT fk_deliverables_target_major FOREIGN KEY(target_major_id) REFERENCES dbo.majors(id);
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='fk_deliverables_target_student')
    ALTER TABLE dbo.deliverables WITH CHECK ADD CONSTRAINT fk_deliverables_target_student FOREIGN KEY(target_student_id) REFERENCES dbo.users(id);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.deliverables') AND name='ix_deliverables_evidence_target')
    CREATE INDEX ix_deliverables_evidence_target ON dbo.deliverables(project_id,evidence_scope,target_major_id,target_student_id);
COMMIT;
GO

GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.evaluation_schemes','governance_json') IS NULL
    ALTER TABLE dbo.evaluation_schemes ADD governance_json nvarchar(max) NULL;
IF COL_LENGTH('dbo.evaluation_schemes','locked_at') IS NULL
    ALTER TABLE dbo.evaluation_schemes ADD locked_at datetime2(0) NULL;
IF COL_LENGTH('dbo.evaluation_scheme_components','evaluator_weights_json') IS NULL
    ALTER TABLE dbo.evaluation_scheme_components ADD evaluator_weights_json nvarchar(max) NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_scheme_governance_json')
    ALTER TABLE dbo.evaluation_schemes WITH CHECK ADD CONSTRAINT ck_scheme_governance_json
        CHECK(governance_json IS NULL OR ISJSON(governance_json)=1);
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_component_evaluator_weights_json')
    ALTER TABLE dbo.evaluation_scheme_components WITH CHECK ADD CONSTRAINT ck_component_evaluator_weights_json
        CHECK(evaluator_weights_json IS NULL OR ISJSON(evaluator_weights_json)=1);
-- NULL remains unknown for legacy schemes; no inferred approval or lock timestamp.
COMMIT;
GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.cold_report_templates','U') IS NULL
BEGIN
 CREATE TABLE dbo.cold_report_templates (
  id bigint IDENTITY PRIMARY KEY, major_id bigint NULL, project_period_id bigint NOT NULL,
  version int NOT NULL, name nvarchar(200) NOT NULL, reports_json nvarchar(max) NOT NULL,
  scope nvarchar(32) NULL,
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL,
  CONSTRAINT fk_cold_template_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
  CONSTRAINT fk_cold_template_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id),
  CONSTRAINT fk_cold_template_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_cold_template_json CHECK(ISJSON(reports_json)=1),
  CONSTRAINT ck_cold_template_version CHECK(version>0),
  CONSTRAINT ck_cold_template_scope CHECK(scope IS NULL OR scope IN ('COMMON','MAJOR_SPECIFIC','INDIVIDUAL')),
  CONSTRAINT ck_cold_template_scope_major CHECK(scope <> 'COMMON' OR major_id IS NULL),
  CONSTRAINT uq_cold_template_version UNIQUE(major_id,project_period_id,version));
END;
IF OBJECT_ID('dbo.cold_packages','U') IS NULL
BEGIN
 CREATE TABLE dbo.cold_packages (
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, project_period_id bigint NOT NULL,
  deadline datetime2(0) NOT NULL, status varchar(20) NOT NULL,
  registration_snapshot_json nvarchar(max) NOT NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_cold_package_token DEFAULT NEWID(),
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL, locked_by bigint NULL, locked_at datetime2(0) NULL,
  CONSTRAINT uq_cold_package_project UNIQUE(project_id),
  CONSTRAINT fk_cold_package_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_cold_package_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id),
  CONSTRAINT fk_cold_package_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT fk_cold_package_locker FOREIGN KEY(locked_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_cold_package_json CHECK(ISJSON(registration_snapshot_json)=1),
  CONSTRAINT ck_cold_package_status CHECK((status='OPEN' AND locked_by IS NULL AND locked_at IS NULL)
   OR (status='LOCKED' AND locked_by IS NOT NULL AND locked_at IS NOT NULL)));
END;
IF OBJECT_ID('dbo.cold_checklist_items','U') IS NULL
BEGIN
 CREATE TABLE dbo.cold_checklist_items (
  id bigint IDENTITY PRIMARY KEY, package_id bigint NOT NULL, template_id bigint NOT NULL,
  template_version int NOT NULL, report_type varchar(80) NOT NULL, name nvarchar(200) NOT NULL,
  required bit NOT NULL, scope varchar(20) NOT NULL, major_id bigint NULL, student_id bigint NULL,
  CONSTRAINT fk_cold_item_package FOREIGN KEY(package_id) REFERENCES dbo.cold_packages(id),
  CONSTRAINT fk_cold_item_template FOREIGN KEY(template_id) REFERENCES dbo.cold_report_templates(id),
  CONSTRAINT fk_cold_item_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
  CONSTRAINT fk_cold_item_student FOREIGN KEY(student_id) REFERENCES dbo.users(id),
  CONSTRAINT ck_cold_item_target CHECK((scope='COMMON' AND major_id IS NULL AND student_id IS NULL) OR (scope='MAJOR_SPECIFIC' AND major_id IS NOT NULL AND student_id IS NULL) OR (scope='INDIVIDUAL' AND major_id IS NOT NULL AND student_id IS NOT NULL)),
  CONSTRAINT uq_cold_item_target UNIQUE(package_id,report_type,major_id,student_id));
END;
IF OBJECT_ID('dbo.cold_submissions','U') IS NULL
BEGIN
 CREATE TABLE dbo.cold_submissions (
  id bigint IDENTITY PRIMARY KEY, checklist_item_id bigint NOT NULL, version int NOT NULL,
  status varchar(20) NOT NULL, note nvarchar(2000) NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_cold_submission_token DEFAULT NEWID(),
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL, submitted_at datetime2(0) NULL, locked_at datetime2(0) NULL,
  CONSTRAINT fk_cold_submission_item FOREIGN KEY(checklist_item_id) REFERENCES dbo.cold_checklist_items(id),
  CONSTRAINT fk_cold_submission_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT uq_cold_submission_version UNIQUE(checklist_item_id,version),
  CONSTRAINT ck_cold_submission_version CHECK(version>0),
  CONSTRAINT ck_cold_submission_status CHECK((status='DRAFT' AND submitted_at IS NULL AND locked_at IS NULL)
   OR (status='SUBMITTED' AND submitted_at IS NOT NULL AND locked_at IS NULL)
   OR (status='LOCKED' AND submitted_at IS NOT NULL AND locked_at IS NOT NULL)));
 CREATE UNIQUE INDEX ux_cold_submission_draft ON dbo.cold_submissions(checklist_item_id) WHERE status='DRAFT';
END;
IF OBJECT_ID('dbo.cold_submission_files','U') IS NULL
BEGIN
 CREATE TABLE dbo.cold_submission_files (
  submission_id bigint NOT NULL, file_id bigint NOT NULL, file_name nvarchar(255) NOT NULL,
  content_type varchar(150) NOT NULL, size_bytes bigint NOT NULL, sha256 varchar(64) NOT NULL, storage_key nvarchar(500) NOT NULL,
  CONSTRAINT pk_cold_submission_file PRIMARY KEY(submission_id,file_id),
  CONSTRAINT uq_cold_submission_file UNIQUE(file_id),
  CONSTRAINT fk_cold_file_submission FOREIGN KEY(submission_id) REFERENCES dbo.cold_submissions(id),
  CONSTRAINT fk_cold_file_file FOREIGN KEY(file_id) REFERENCES dbo.files(id),
  CONSTRAINT ck_cold_file_size CHECK(size_bytes>0 AND size_bytes<=104857600));
END;
COMMIT;
GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.evaluation_scheme_components','stage') IS NULL
 ALTER TABLE dbo.evaluation_scheme_components ADD stage varchar(20) NULL;
IF COL_LENGTH('dbo.evaluation_assignments','stage') IS NULL
 ALTER TABLE dbo.evaluation_assignments ADD stage varchar(20) NULL;
IF COL_LENGTH('dbo.evaluation_assignments','cold_package_id') IS NULL
 ALTER TABLE dbo.evaluation_assignments ADD cold_package_id bigint NULL;
GO
IF OBJECT_ID('dbo.ck_scheme_component_stage','C') IS NULL
 ALTER TABLE dbo.evaluation_scheme_components WITH CHECK ADD CONSTRAINT ck_scheme_component_stage
 CHECK(stage IS NULL OR stage IN ('ON_GOING','COLD','DEFENSE'));
IF OBJECT_ID('dbo.ck_assignment_stage','C') IS NULL
 ALTER TABLE dbo.evaluation_assignments WITH CHECK ADD CONSTRAINT ck_assignment_stage
 CHECK((stage IS NULL AND cold_package_id IS NULL) OR
 (stage IS NOT NULL AND stage IN ('ON_GOING','DEFENSE') AND cold_package_id IS NULL) OR (stage IS NOT NULL AND stage='COLD' AND cold_package_id IS NOT NULL));
IF OBJECT_ID('dbo.fk_assignment_cold_package','F') IS NULL
 ALTER TABLE dbo.evaluation_assignments WITH CHECK ADD CONSTRAINT fk_assignment_cold_package
 FOREIGN KEY(cold_package_id) REFERENCES dbo.cold_packages(id);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.evaluation_assignments') AND name='ix_assignment_cold_package')
 CREATE INDEX ix_assignment_cold_package ON dbo.evaluation_assignments(cold_package_id) WHERE cold_package_id IS NOT NULL;
IF OBJECT_ID('dbo.ck_evaluation_assignments_type','C') IS NOT NULL
 ALTER TABLE dbo.evaluation_assignments DROP CONSTRAINT ck_evaluation_assignments_type;
ALTER TABLE dbo.evaluation_assignments WITH CHECK ADD CONSTRAINT ck_evaluation_assignments_type
 CHECK(evaluation_type IN (N'SUPERVISOR',N'LECTURER',N'COMMITTEE'));
COMMIT;
GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.weekly_assessments','U') IS NULL
BEGIN
 CREATE TABLE dbo.weekly_assessments(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, student_id bigint NOT NULL, major_id bigint NOT NULL,
  academic_semester_id bigint NOT NULL, week_number int NOT NULL, start_date date NOT NULL, end_date date NOT NULL,
  time_zone_id varchar(100) NOT NULL, version int NOT NULL, status varchar(20) NOT NULL,
  rubric_id bigint NOT NULL, rubric_json nvarchar(max) NOT NULL, total_score decimal(5,2) NULL,
  comments nvarchar(2000) NULL, revision_reason nvarchar(1000) NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_weekly_token DEFAULT NEWID(),
  created_by bigint NOT NULL, primary_assignment_id bigint NOT NULL, created_at datetime2(0) NOT NULL,
  updated_at datetime2(0) NOT NULL, submitted_at datetime2(0) NULL,
  CONSTRAINT fk_weekly_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_weekly_student FOREIGN KEY(student_id) REFERENCES dbo.users(id),
  CONSTRAINT fk_weekly_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
  CONSTRAINT fk_weekly_semester FOREIGN KEY(academic_semester_id) REFERENCES dbo.academic_semesters(id),
  CONSTRAINT fk_weekly_rubric FOREIGN KEY(rubric_id) REFERENCES dbo.rubrics(id),
  CONSTRAINT fk_weekly_primary FOREIGN KEY(primary_assignment_id) REFERENCES dbo.supervisor_assignments(id),
  CONSTRAINT fk_weekly_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_weekly_dates CHECK(week_number BETWEEN 1 AND 105 AND end_date>=start_date AND DATEDIFF(day,start_date,end_date)<=6),
  CONSTRAINT ck_weekly_version CHECK(version>0), CONSTRAINT ck_weekly_rubric_json CHECK(ISJSON(rubric_json)=1),
  CONSTRAINT ck_weekly_total CHECK(total_score IS NULL OR total_score BETWEEN 0 AND 10),
  CONSTRAINT ck_weekly_status CHECK((status IN ('DRAFT','SUPERSEDED') AND submitted_at IS NULL) OR (status='SUBMITTED' AND submitted_at IS NOT NULL AND total_score IS NOT NULL)),
  CONSTRAINT uq_weekly_version UNIQUE(project_id,student_id,week_number,version));
 CREATE UNIQUE INDEX ux_weekly_draft ON dbo.weekly_assessments(project_id,student_id,week_number) WHERE status='DRAFT';
 CREATE INDEX ix_weekly_student ON dbo.weekly_assessments(student_id,status,project_id,week_number);
END;
IF OBJECT_ID('dbo.weekly_assessment_scores','U') IS NULL
 CREATE TABLE dbo.weekly_assessment_scores(
  assessment_id bigint NOT NULL, rubric_criterion_id bigint NOT NULL, score decimal(8,2) NULL, comments nvarchar(2000) NULL,
  CONSTRAINT pk_weekly_scores PRIMARY KEY(assessment_id,rubric_criterion_id),
  CONSTRAINT fk_weekly_score_assessment FOREIGN KEY(assessment_id) REFERENCES dbo.weekly_assessments(id),
  CONSTRAINT ck_weekly_score CHECK(score IS NULL OR score>=0));
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.project_evidence_reviews','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_evidence_reviews(
  id bigint IDENTITY PRIMARY KEY, evidence_id bigint NOT NULL, source_version_id bigint NULL,
  source_version varchar(64) NOT NULL, source_snapshot_json nvarchar(max) NOT NULL,
  reviewer_id bigint NOT NULL, supervisor_assignment_id bigint NOT NULL,
  decision varchar(20) NOT NULL, reason nvarchar(2000) NOT NULL, reviewed_at datetime2(0) NOT NULL,
  CONSTRAINT fk_evidence_review_evidence FOREIGN KEY(evidence_id) REFERENCES dbo.project_evidence(id),
  CONSTRAINT fk_evidence_review_version FOREIGN KEY(source_version_id) REFERENCES dbo.deliverable_versions(id),
  CONSTRAINT fk_evidence_review_reviewer FOREIGN KEY(reviewer_id) REFERENCES dbo.users(id),
  CONSTRAINT fk_evidence_review_assignment FOREIGN KEY(supervisor_assignment_id) REFERENCES dbo.supervisor_assignments(id),
  CONSTRAINT ck_evidence_review_json CHECK(ISJSON(source_snapshot_json)=1),
  CONSTRAINT ck_evidence_review_decision CHECK(decision IN ('ACCEPTED','CHANGES_REQUESTED','REJECTED')),
  CONSTRAINT ck_evidence_review_reason CHECK(LEN(LTRIM(RTRIM(reason)))>0));
 CREATE INDEX ix_evidence_review_history ON dbo.project_evidence_reviews(evidence_id,id);
END;
IF OBJECT_ID('dbo.project_checkpoints','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_checkpoints(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, title nvarchar(200) NOT NULL, major_id bigint NULL,
  planned_at datetime2(0) NOT NULL, concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_checkpoint_token DEFAULT NEWID(),
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL, updated_at datetime2(0) NOT NULL,
  CONSTRAINT fk_checkpoint_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_checkpoint_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
  CONSTRAINT fk_checkpoint_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id));
 CREATE INDEX ix_checkpoint_project ON dbo.project_checkpoints(project_id,major_id,planned_at,id);
END;
IF OBJECT_ID('dbo.project_checkpoint_decisions','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_checkpoint_decisions(
  id bigint IDENTITY PRIMARY KEY, checkpoint_id bigint NOT NULL, decision varchar(20) NOT NULL, reason nvarchar(2000) NOT NULL,
  evidence_json nvarchar(max) NOT NULL, decided_by bigint NOT NULL, decided_at datetime2(0) NOT NULL,
  CONSTRAINT fk_checkpoint_decision_checkpoint FOREIGN KEY(checkpoint_id) REFERENCES dbo.project_checkpoints(id),
  CONSTRAINT fk_checkpoint_decision_actor FOREIGN KEY(decided_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_checkpoint_decision CHECK(decision IN ('MET','AT_RISK','NOT_MET','CANCELLED')),
  CONSTRAINT ck_checkpoint_evidence CHECK(ISJSON(evidence_json)=1),
  CONSTRAINT ck_checkpoint_reason CHECK(LEN(LTRIM(RTRIM(reason)))>0));
 CREATE INDEX ix_checkpoint_decisions ON dbo.project_checkpoint_decisions(checkpoint_id,id);
END;
IF OBJECT_ID('dbo.defense_committees','U') IS NULL
BEGIN
 CREATE TABLE dbo.defense_committees(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, name nvarchar(200) NOT NULL, created_by bigint NOT NULL, created_at datetime2(0) NOT NULL,
  status varchar(20) NOT NULL CONSTRAINT df_defense_committee_status DEFAULT 'DRAFT',
  version int NOT NULL CONSTRAINT df_defense_committee_version DEFAULT 1,
  CONSTRAINT ck_defense_committee_status CHECK(status IN ('DRAFT','CONFIRMED','SUPERSEDED')),
  CONSTRAINT fk_defense_committee_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_defense_committee_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id));
 CREATE INDEX ix_defense_committee_project ON dbo.defense_committees(project_id,id);
 CREATE UNIQUE INDEX ux_defense_committee_confirmed ON dbo.defense_committees(project_id) WHERE status = 'CONFIRMED';
END;
IF OBJECT_ID('dbo.defense_committee_members','U') IS NULL
 CREATE TABLE dbo.defense_committee_members(
  committee_id bigint NOT NULL, user_id bigint NOT NULL, major_id bigint NOT NULL,
  CONSTRAINT pk_defense_members PRIMARY KEY(committee_id,user_id,major_id),
  CONSTRAINT fk_defense_member_committee FOREIGN KEY(committee_id) REFERENCES dbo.defense_committees(id),
  CONSTRAINT fk_defense_member_user FOREIGN KEY(user_id) REFERENCES dbo.users(id),
  CONSTRAINT fk_defense_member_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id));
IF OBJECT_ID('dbo.defense_sessions','U') IS NULL
BEGIN
 CREATE TABLE dbo.defense_sessions(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, committee_id bigint NOT NULL,
  start_at datetime2(0) NOT NULL, end_at datetime2(0) NOT NULL, room nvarchar(100) NOT NULL, status varchar(20) NOT NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_defense_token DEFAULT NEWID(),
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL,
  cancellation_reason nvarchar(2000) NULL, cancelled_by bigint NULL, cancelled_at datetime2(0) NULL,
  CONSTRAINT fk_defense_session_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_defense_session_committee FOREIGN KEY(committee_id) REFERENCES dbo.defense_committees(id),
  CONSTRAINT fk_defense_session_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT fk_defense_session_canceller FOREIGN KEY(cancelled_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_defense_dates CHECK(end_at>start_at AND DATEDIFF(second,start_at,end_at)<=28800),
  CONSTRAINT ck_defense_status CHECK((status='SCHEDULED' AND cancelled_at IS NULL AND cancelled_by IS NULL AND cancellation_reason IS NULL)
   OR (status='CANCELLED' AND cancelled_at IS NOT NULL AND cancelled_by IS NOT NULL AND cancellation_reason IS NOT NULL AND LEN(LTRIM(RTRIM(cancellation_reason)))>0)));
 CREATE UNIQUE INDEX ux_defense_scheduled_project ON dbo.defense_sessions(project_id) WHERE status='SCHEDULED';
 CREATE INDEX ix_defense_schedule ON dbo.defense_sessions(status,start_at,end_at) INCLUDE(project_id,committee_id,room);
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.meetings','series_id') IS NULL ALTER TABLE dbo.meetings ADD series_id uniqueidentifier NULL;
IF COL_LENGTH('dbo.meetings','occurrence_number') IS NULL ALTER TABLE dbo.meetings ADD occurrence_number int NULL;
IF COL_LENGTH('dbo.meetings','recurrence') IS NULL ALTER TABLE dbo.meetings ADD recurrence varchar(12) NOT NULL CONSTRAINT df_meeting_recurrence DEFAULT 'NONE';
IF COL_LENGTH('dbo.meetings','notes_version') IS NULL ALTER TABLE dbo.meetings ADD notes_version int NOT NULL CONSTRAINT df_meeting_notes_version DEFAULT 0;
IF COL_LENGTH('dbo.meetings','notes_locked_at') IS NULL ALTER TABLE dbo.meetings ADD notes_locked_at datetime2(0) NULL;
IF COL_LENGTH('dbo.meetings','notes_locked_by') IS NULL ALTER TABLE dbo.meetings ADD notes_locked_by bigint NULL;
IF COL_LENGTH('dbo.meeting_participants','rsvp_status') IS NULL
BEGIN
 ALTER TABLE dbo.meeting_participants ADD rsvp_status varchar(12) NOT NULL CONSTRAINT df_meeting_rsvp DEFAULT 'INVITED';
 EXEC(N'UPDATE dbo.meeting_participants SET rsvp_status=attendance_status WHERE attendance_status IN (''INVITED'',''ACCEPTED'',''DECLINED'')');
END;
IF COL_LENGTH('dbo.meeting_participants','rsvp_token') IS NULL ALTER TABLE dbo.meeting_participants ADD rsvp_token uniqueidentifier NOT NULL CONSTRAINT df_meeting_rsvp_token DEFAULT NEWID();
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_meeting_recurrence')
 EXEC(N'ALTER TABLE dbo.meetings ADD CONSTRAINT ck_meeting_recurrence CHECK(recurrence IN (''NONE'',''WEEKLY'',''BIWEEKLY'') AND ((series_id IS NULL AND occurrence_number IS NULL AND recurrence=''NONE'') OR (series_id IS NOT NULL AND occurrence_number IS NOT NULL AND occurrence_number BETWEEN 1 AND 12 AND (recurrence<>''NONE'' OR occurrence_number=1))))');
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_meeting_notes_lock')
 EXEC(N'ALTER TABLE dbo.meetings ADD CONSTRAINT ck_meeting_notes_lock CHECK(notes_version>=0 AND ((notes_locked_at IS NULL AND notes_locked_by IS NULL) OR (notes_locked_at IS NOT NULL AND notes_locked_by IS NOT NULL AND notes_version>0)))');
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='fk_meeting_notes_locker')
 EXEC(N'ALTER TABLE dbo.meetings ADD CONSTRAINT fk_meeting_notes_locker FOREIGN KEY(notes_locked_by) REFERENCES dbo.users(id)');
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_meeting_rsvp')
 EXEC(N'ALTER TABLE dbo.meeting_participants ADD CONSTRAINT ck_meeting_rsvp CHECK(rsvp_status IN (''INVITED'',''ACCEPTED'',''TENTATIVE'',''DECLINED''))');
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.meetings') AND name='ux_meeting_occurrence')
 EXEC(N'CREATE UNIQUE INDEX ux_meeting_occurrence ON dbo.meetings(series_id,occurrence_number) WHERE series_id IS NOT NULL');
IF OBJECT_ID('dbo.meeting_notes_versions','U') IS NULL
BEGIN
 CREATE TABLE dbo.meeting_notes_versions(
  id bigint IDENTITY PRIMARY KEY, meeting_id bigint NOT NULL, version int NOT NULL, is_locked bit NOT NULL,
  meeting_notes nvarchar(max) NULL, minutes nvarchar(max) NULL, decisions nvarchar(max) NULL, blockers nvarchar(max) NULL,
  governance_json nvarchar(max) NOT NULL, changed_by bigint NOT NULL, changed_at datetime2(0) NOT NULL,
  CONSTRAINT fk_notes_version_meeting FOREIGN KEY(meeting_id) REFERENCES dbo.meetings(id),
  CONSTRAINT fk_notes_version_actor FOREIGN KEY(changed_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_notes_version CHECK(version>0 AND ISJSON(governance_json)=1),
  CONSTRAINT uq_notes_version UNIQUE(meeting_id,version));
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.sprints','U') IS NULL
BEGIN
 CREATE TABLE dbo.sprints(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, name nvarchar(200) NOT NULL,
  status varchar(16) NOT NULL CONSTRAINT df_sprint_status DEFAULT 'PLANNED',
  start_at datetime2(7) NOT NULL,end_at datetime2(7) NOT NULL,started_at datetime2(7) NULL,completed_at datetime2(7) NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_sprint_token DEFAULT NEWID(),
  created_by bigint NOT NULL,created_at datetime2(7) NOT NULL,updated_at datetime2(7) NOT NULL,
  CONSTRAINT fk_sprint_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_sprint_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_sprint_status CHECK(status IN ('PLANNED','ACTIVE','COMPLETED')),
  CONSTRAINT ck_sprint_dates CHECK(end_at>start_at AND DATEDIFF(day,start_at,end_at)<=90),
  CONSTRAINT ck_sprint_lifecycle CHECK((status='PLANNED' AND started_at IS NULL AND completed_at IS NULL)
    OR(status='ACTIVE' AND started_at IS NOT NULL AND completed_at IS NULL)
    OR(status='COMPLETED' AND started_at IS NOT NULL AND completed_at IS NOT NULL AND completed_at>=started_at)));
 CREATE UNIQUE INDEX ux_sprint_active ON dbo.sprints(project_id) WHERE status='ACTIVE';
 CREATE INDEX ix_sprint_project ON dbo.sprints(project_id,id);
END;
IF COL_LENGTH('dbo.tasks','sprint_id') IS NULL ALTER TABLE dbo.tasks ADD sprint_id bigint NULL;
IF COL_LENGTH('dbo.tasks','story_points') IS NULL ALTER TABLE dbo.tasks ADD story_points int NULL;
IF COL_LENGTH('dbo.tasks','task_code') IS NULL EXEC(N'ALTER TABLE dbo.tasks ADD task_code AS (''TASK-''+CONVERT(varchar(20),id)) PERSISTED');
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='fk_task_sprint')
 EXEC(N'ALTER TABLE dbo.tasks ADD CONSTRAINT fk_task_sprint FOREIGN KEY(sprint_id) REFERENCES dbo.sprints(id)');
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_task_story_points')
 EXEC(N'ALTER TABLE dbo.tasks ADD CONSTRAINT ck_task_story_points CHECK(story_points IS NULL OR story_points IN (1,2,3,5,8,13))');
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.tasks') AND name='ux_task_code')
 EXEC(N'CREATE UNIQUE INDEX ux_task_code ON dbo.tasks(task_code)');
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.tasks') AND name='ix_task_sprint')
 EXEC(N'CREATE INDEX ix_task_sprint ON dbo.tasks(sprint_id,id)');
IF OBJECT_ID('dbo.task_board_labels','U') IS NULL
BEGIN
 CREATE TABLE dbo.task_board_labels(task_id bigint NOT NULL,label varchar(32) NOT NULL,
  CONSTRAINT pk_task_board_labels PRIMARY KEY(task_id,label),
  CONSTRAINT fk_board_label_task FOREIGN KEY(task_id) REFERENCES dbo.tasks(id) ON DELETE CASCADE);
 CREATE INDEX ix_board_label ON dbo.task_board_labels(label,task_id);
END;
IF OBJECT_ID('dbo.sprint_task_events','U') IS NULL
BEGIN
 CREATE TABLE dbo.sprint_task_events(id bigint IDENTITY PRIMARY KEY,sprint_id bigint NOT NULL,task_id bigint NOT NULL,
  kind varchar(16) NOT NULL,in_scope bit NOT NULL,task_status varchar(20) NOT NULL,story_points int NULL,
  actor_id bigint NOT NULL,occurred_at datetime2(7) NOT NULL,
  CONSTRAINT fk_sprint_event_sprint FOREIGN KEY(sprint_id) REFERENCES dbo.sprints(id),
  CONSTRAINT fk_sprint_event_task FOREIGN KEY(task_id) REFERENCES dbo.tasks(id),
  CONSTRAINT fk_sprint_event_actor FOREIGN KEY(actor_id) REFERENCES dbo.users(id),
  CONSTRAINT ck_sprint_event_kind CHECK(kind IN ('BASELINE','SCOPE','ESTIMATE','STATUS')),
  CONSTRAINT ck_sprint_event_points CHECK(story_points IS NULL OR story_points IN (1,2,3,5,8,13)));
 CREATE INDEX ix_sprint_events ON dbo.sprint_task_events(sprint_id,id);
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.chat_member_state','muted_until') IS NULL
 ALTER TABLE dbo.chat_member_state ADD muted_until datetime2(7) NULL;
IF COL_LENGTH('dbo.chat_outbox','message_id') IS NULL
 ALTER TABLE dbo.chat_outbox ADD message_id bigint NULL;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='fk_chat_outbox_message')
 EXEC(N'ALTER TABLE dbo.chat_outbox ADD CONSTRAINT fk_chat_outbox_message FOREIGN KEY(message_id) REFERENCES dbo.chat_messages(id)');
IF OBJECT_ID('dbo.chat_uploads','U') IS NULL
BEGIN
 CREATE TABLE dbo.chat_uploads(
  id bigint IDENTITY PRIMARY KEY, conversation_id bigint NOT NULL, uploaded_by bigint NOT NULL,
  storage_key varchar(32) NOT NULL, file_name nvarchar(255) NOT NULL, content_type varchar(128) NOT NULL,
  size_bytes bigint NOT NULL, sha256 varchar(64) NOT NULL, status varchar(16) NOT NULL,
  created_at datetime2(7) NOT NULL, expires_at datetime2(7) NOT NULL,
  CONSTRAINT fk_chat_upload_conversation FOREIGN KEY(conversation_id) REFERENCES dbo.chat_conversations(id),
  CONSTRAINT fk_chat_upload_actor FOREIGN KEY(uploaded_by) REFERENCES dbo.users(id),
  CONSTRAINT ck_chat_upload_status CHECK(status IN ('UPLOADING','READY','ATTACHED','DELETING','DELETED')),
  CONSTRAINT ck_chat_upload_size CHECK(size_bytes BETWEEN 1 AND 10485760));
 CREATE UNIQUE INDEX ux_chat_upload_key ON dbo.chat_uploads(storage_key);
 CREATE INDEX ix_chat_upload_cleanup ON dbo.chat_uploads(status,expires_at,id);
 CREATE INDEX ix_chat_upload_owner ON dbo.chat_uploads(conversation_id,uploaded_by,status);
END;
IF OBJECT_ID('dbo.chat_message_attachments','U') IS NULL
BEGIN
 CREATE TABLE dbo.chat_message_attachments(message_id bigint NOT NULL,upload_id bigint NOT NULL,
  CONSTRAINT pk_chat_message_attachment PRIMARY KEY(message_id,upload_id),
  CONSTRAINT fk_chat_attachment_message FOREIGN KEY(message_id) REFERENCES dbo.chat_messages(id),
  CONSTRAINT fk_chat_attachment_upload FOREIGN KEY(upload_id) REFERENCES dbo.chat_uploads(id));
 CREATE UNIQUE INDEX ux_chat_attachment_upload ON dbo.chat_message_attachments(upload_id);
END;
IF OBJECT_ID('dbo.chat_reactions','U') IS NULL
BEGIN
 CREATE TABLE dbo.chat_reactions(message_id bigint NOT NULL,user_id bigint NOT NULL,emoji nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
  created_at datetime2(7) NOT NULL,
  CONSTRAINT pk_chat_reaction PRIMARY KEY(message_id,user_id,emoji),
  CONSTRAINT fk_chat_reaction_message FOREIGN KEY(message_id) REFERENCES dbo.chat_messages(id),
  CONSTRAINT fk_chat_reaction_actor FOREIGN KEY(user_id) REFERENCES dbo.users(id));
END;
-- Empty body permits attachment-only messages; the service requires at least one linked upload.
IF EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='ck_chat_message_body')
 ALTER TABLE dbo.chat_messages DROP CONSTRAINT ck_chat_message_body;
ALTER TABLE dbo.chat_messages WITH CHECK ADD CONSTRAINT ck_chat_message_body
 CHECK((recalled_at IS NULL AND body IS NOT NULL) OR (recalled_at IS NOT NULL AND body IS NULL));
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.ai_runs','U') IS NULL
BEGIN
 CREATE TABLE dbo.ai_runs(id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL,actor_id bigint NOT NULL,report_id bigint NULL,
  kind varchar(24) NOT NULL,status varchar(24) NOT NULL,model_version varchar(64) NOT NULL,config_version varchar(64) NOT NULL,
  scope_hash varchar(64) NOT NULL,result_json nvarchar(max) NULL,evidence_json nvarchar(max) NOT NULL,error_code varchar(64) NULL,
  started_at datetime2(7) NOT NULL,completed_at datetime2(7) NULL,
  CONSTRAINT fk_ai_run_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_ai_run_actor FOREIGN KEY(actor_id) REFERENCES dbo.users(id),
  CONSTRAINT fk_ai_run_report FOREIGN KEY(report_id) REFERENCES dbo.progress_reports(id),
  CONSTRAINT ck_ai_run_kind CHECK(kind IN ('PROJECT_ASK','REPORT_SUMMARY','PROGRESS_ANALYSIS','DELIVERABLE_REVIEW')),
  CONSTRAINT ck_ai_run_status CHECK(status IN ('RUNNING','COMPLETED','FALLBACK','INSUFFICIENT_EVIDENCE','FAILED')),
  CONSTRAINT ck_ai_run_result CHECK(result_json IS NULL OR ISJSON(result_json)=1),
  CONSTRAINT ck_ai_run_evidence CHECK(ISJSON(evidence_json)=1));
 CREATE INDEX ix_ai_run_history ON dbo.ai_runs(project_id,actor_id,id DESC);
END;
COMMIT;
GO

IF OBJECT_ID('dbo.ai_deliverable_review_runs','U') IS NULL
BEGIN
 CREATE TABLE dbo.ai_deliverable_review_runs(id bigint NOT NULL PRIMARY KEY, project_id bigint NOT NULL, deliverable_id bigint NOT NULL, deliverable_version_id bigint NOT NULL,
   rubric_id bigint NOT NULL, rubric_version int NULL, checklist_id bigint NULL, checklist_version int NULL, evidence_snapshot nvarchar(max) NOT NULL,
   CONSTRAINT fk_ai_review_run_ai FOREIGN KEY(id) REFERENCES dbo.ai_runs(id), CONSTRAINT fk_ai_review_run_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
   CONSTRAINT fk_ai_review_run_version FOREIGN KEY(deliverable_version_id) REFERENCES dbo.deliverable_versions(id), CONSTRAINT ck_ai_review_snapshot CHECK(ISJSON(evidence_snapshot)=1));
 CREATE INDEX ix_ai_review_version ON dbo.ai_deliverable_review_runs(project_id, deliverable_version_id, id DESC);
END;
IF OBJECT_ID('dbo.ai_deliverable_review_criteria','U') IS NULL
BEGIN
 CREATE TABLE dbo.ai_deliverable_review_criteria(run_id bigint NOT NULL, criterion_id bigint NOT NULL, criterion_name nvarchar(500) NOT NULL, status varchar(24) NOT NULL,
   CONSTRAINT pk_ai_review_criteria PRIMARY KEY(run_id, criterion_id), CONSTRAINT fk_ai_review_criteria_run FOREIGN KEY(run_id) REFERENCES dbo.ai_deliverable_review_runs(id));
END;
IF OBJECT_ID('dbo.ai_deliverable_review_findings','U') IS NULL
BEGIN
 CREATE TABLE dbo.ai_deliverable_review_findings(id bigint IDENTITY PRIMARY KEY, run_id bigint NOT NULL, criterion_id bigint NOT NULL, kind varchar(24) NOT NULL, content nvarchar(2000) NOT NULL,
   CONSTRAINT fk_ai_review_finding_criterion FOREIGN KEY(run_id, criterion_id) REFERENCES dbo.ai_deliverable_review_criteria(run_id, criterion_id));
END;
IF OBJECT_ID('dbo.ai_deliverable_review_citations','U') IS NULL
BEGIN
 CREATE TABLE dbo.ai_deliverable_review_citations(id bigint IDENTITY PRIMARY KEY, run_id bigint NOT NULL, title nvarchar(500) NOT NULL, version varchar(64) NOT NULL, section nvarchar(500) NOT NULL,
   CONSTRAINT fk_ai_review_citation_run FOREIGN KEY(run_id) REFERENCES dbo.ai_deliverable_review_runs(id));
END;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.team_members','membership_generation') IS NULL
 ALTER TABLE dbo.team_members ADD membership_generation UNIQUEIDENTIFIER NOT NULL
 CONSTRAINT df_team_member_generation DEFAULT(NEWID()) WITH VALUES;
IF OBJECT_ID('dbo.project_working_agreements','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_working_agreements (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_working_agreements PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_working_agreement_project REFERENCES dbo.projects(id),
  version INT NOT NULL CONSTRAINT ck_working_agreement_version CHECK(version > 0),
  status VARCHAR(20) NOT NULL CONSTRAINT ck_working_agreement_status CHECK(status IN ('DRAFT','ACTIVE','SUPERSEDED')),
  content_json NVARCHAR(MAX) NOT NULL CONSTRAINT ck_working_agreement_content CHECK(ISJSON(content_json)=1),
  concurrency_token UNIQUEIDENTIFIER NOT NULL,
  created_by BIGINT NOT NULL CONSTRAINT fk_working_agreement_author REFERENCES dbo.users(id),
  created_at DATETIME2(0) NOT NULL, published_at DATETIME2(0) NULL,
  CONSTRAINT uq_working_agreement_version UNIQUE(project_id,version)
 );
 CREATE UNIQUE INDEX ux_working_agreement_active ON dbo.project_working_agreements(project_id) WHERE status='ACTIVE';
 CREATE UNIQUE INDEX ux_working_agreement_draft ON dbo.project_working_agreements(project_id) WHERE status='DRAFT';
END;
IF OBJECT_ID('dbo.agreement_members','U') IS NULL
BEGIN
 CREATE TABLE dbo.agreement_members (
  agreement_id BIGINT NOT NULL CONSTRAINT fk_agreement_member_agreement REFERENCES dbo.project_working_agreements(id),
  user_id BIGINT NOT NULL CONSTRAINT fk_agreement_member_user REFERENCES dbo.users(id),
  team_member_id BIGINT NOT NULL CONSTRAINT fk_agreement_member_membership REFERENCES dbo.team_members(id),
  membership_joined_at DATETIME2(0) NOT NULL,
  membership_generation UNIQUEIDENTIFIER NOT NULL,
  accepted_at DATETIME2(0) NULL,
  CONSTRAINT pk_agreement_members PRIMARY KEY(agreement_id,user_id)
 );
 CREATE INDEX ix_agreement_member_user ON dbo.agreement_members(user_id,agreement_id);
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.supervisor_recommendation_runs','U') IS NULL
BEGIN
 CREATE TABLE dbo.supervisor_recommendation_runs (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_supervisor_recommendation_runs PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_recommendation_project REFERENCES dbo.projects(id),
  created_by BIGINT NOT NULL CONSTRAINT fk_recommendation_actor REFERENCES dbo.users(id),
  created_at DATETIME2(0) NOT NULL, engine_version VARCHAR(30) NOT NULL,
  assignment_type VARCHAR(30) NOT NULL, major_id BIGINT NULL CONSTRAINT fk_recommendation_major REFERENCES dbo.majors(id),
  search NVARCHAR(255) NULL, page INT NOT NULL, page_size INT NOT NULL, total_count BIGINT NOT NULL,
  CONSTRAINT ck_recommendation_scope CHECK ((assignment_type='PRIMARY' AND major_id IS NULL) OR (assignment_type='DISCIPLINE_MENTOR' AND major_id IS NOT NULL)),
  CONSTRAINT ck_recommendation_paging CHECK (page BETWEEN 1 AND 100000 AND page_size BETWEEN 1 AND 100 AND total_count >= 0)
 );
 CREATE INDEX ix_recommendation_project_history ON dbo.supervisor_recommendation_runs(project_id,id DESC);
END;
IF OBJECT_ID('dbo.supervisor_recommendation_items','U') IS NULL
BEGIN
 CREATE TABLE dbo.supervisor_recommendation_items (
  run_id BIGINT NOT NULL CONSTRAINT fk_recommendation_item_run REFERENCES dbo.supervisor_recommendation_runs(id),
  position INT NOT NULL CONSTRAINT ck_recommendation_position CHECK(position BETWEEN 1 AND 100),
  supervisor_profile_id BIGINT NOT NULL CONSTRAINT fk_recommendation_profile REFERENCES dbo.supervisor_profiles(id),
  snapshot_json NVARCHAR(MAX) NOT NULL CONSTRAINT ck_recommendation_snapshot CHECK(ISJSON(snapshot_json)=1),
  CONSTRAINT pk_supervisor_recommendation_items PRIMARY KEY(run_id,position),
  CONSTRAINT uq_recommendation_profile UNIQUE(run_id,supervisor_profile_id)
 );
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.peer_evaluation_rounds','U') IS NULL
BEGIN
 CREATE TABLE dbo.peer_evaluation_rounds (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_peer_rounds PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_peer_round_project REFERENCES dbo.projects(id),
  title NVARCHAR(200) NOT NULL, status VARCHAR(20) NOT NULL CONSTRAINT ck_peer_round_status CHECK(status IN ('OPEN','CLOSED')),
  opens_at DATETIME2(0) NOT NULL, closes_at DATETIME2(0) NOT NULL, closed_at DATETIME2(0) NULL,
  concurrency_token UNIQUEIDENTIFIER NOT NULL,
  created_by BIGINT NOT NULL CONSTRAINT fk_peer_round_author REFERENCES dbo.users(id),
  primary_assignment_id BIGINT NOT NULL CONSTRAINT fk_peer_round_primary REFERENCES dbo.supervisor_assignments(id),
  created_at DATETIME2(0) NOT NULL,
  CONSTRAINT ck_peer_round_dates CHECK(opens_at < closes_at),
  CONSTRAINT ck_peer_round_closed CHECK((status='OPEN' AND closed_at IS NULL) OR (status='CLOSED' AND closed_at IS NOT NULL))
 );
 CREATE UNIQUE INDEX ux_peer_round_open ON dbo.peer_evaluation_rounds(project_id) WHERE status='OPEN';
 CREATE INDEX ix_peer_round_project ON dbo.peer_evaluation_rounds(project_id,id DESC);
END;
IF OBJECT_ID('dbo.peer_round_members','U') IS NULL
BEGIN
 CREATE TABLE dbo.peer_round_members (
  round_id BIGINT NOT NULL CONSTRAINT fk_peer_member_round REFERENCES dbo.peer_evaluation_rounds(id),
  user_id BIGINT NOT NULL CONSTRAINT fk_peer_member_user REFERENCES dbo.users(id),
  major_id BIGINT NOT NULL CONSTRAINT fk_peer_member_major REFERENCES dbo.majors(id),
  department_id BIGINT NOT NULL CONSTRAINT fk_peer_member_department REFERENCES dbo.departments(id),
  team_member_id BIGINT NOT NULL CONSTRAINT fk_peer_member_membership REFERENCES dbo.team_members(id),
  membership_generation UNIQUEIDENTIFIER NOT NULL, membership_joined_at DATETIME2(0) NOT NULL,
  full_name NVARCHAR(255) NOT NULL,
  CONSTRAINT pk_peer_members PRIMARY KEY(round_id,user_id)
 );
END;
IF OBJECT_ID('dbo.peer_submissions','U') IS NULL
BEGIN
 CREATE TABLE dbo.peer_submissions (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_peer_submissions PRIMARY KEY,
  round_id BIGINT NOT NULL CONSTRAINT fk_peer_submission_round REFERENCES dbo.peer_evaluation_rounds(id),
  author_id BIGINT NOT NULL CONSTRAINT fk_peer_submission_author REFERENCES dbo.users(id),
  status VARCHAR(20) NOT NULL CONSTRAINT ck_peer_submission_status CHECK(status IN ('DRAFT','SUBMITTED')),
  concurrency_token UNIQUEIDENTIFIER NOT NULL, updated_at DATETIME2(0) NOT NULL, submitted_at DATETIME2(0) NULL,
  CONSTRAINT uq_peer_submission_author UNIQUE(round_id,author_id),
  CONSTRAINT fk_peer_submission_roster FOREIGN KEY(round_id,author_id) REFERENCES dbo.peer_round_members(round_id,user_id),
  CONSTRAINT ck_peer_submission_time CHECK((status='DRAFT' AND submitted_at IS NULL) OR (status='SUBMITTED' AND submitted_at IS NOT NULL))
 );
END;
IF OBJECT_ID('dbo.peer_submission_items','U') IS NULL
BEGIN
 CREATE TABLE dbo.peer_submission_items (
  submission_id BIGINT NOT NULL CONSTRAINT fk_peer_item_submission REFERENCES dbo.peer_submissions(id),
  target_user_id BIGINT NOT NULL CONSTRAINT fk_peer_item_target REFERENCES dbo.users(id),
  rating INT NOT NULL CONSTRAINT ck_peer_rating CHECK(rating BETWEEN 1 AND 5),
  comment NVARCHAR(2000) NULL,
  CONSTRAINT pk_peer_items PRIMARY KEY(submission_id,target_user_id)
 );
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.result_correction_bundles','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_correction_bundles (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_result_correction_bundles PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_correction_bundle_project REFERENCES dbo.projects(id),
  created_by BIGINT NOT NULL CONSTRAINT fk_correction_bundle_creator REFERENCES dbo.users(id),
  created_at DATETIME2(0) NOT NULL, reason NVARCHAR(2000) NOT NULL,
  status VARCHAR(20) NOT NULL CONSTRAINT ck_correction_bundle_status CHECK(status IN ('DRAFT','PUBLISHED')),
  base_stamp CHAR(64) NOT NULL, concurrency_token UNIQUEIDENTIFIER NOT NULL,
  published_by BIGINT NULL CONSTRAINT fk_correction_bundle_publisher REFERENCES dbo.users(id),
  published_at DATETIME2(0) NULL,
  CONSTRAINT ck_correction_separation CHECK(published_by IS NULL OR published_by <> created_by),
  CONSTRAINT ck_correction_publication CHECK((status='DRAFT' AND published_by IS NULL AND published_at IS NULL)
    OR (status='PUBLISHED' AND published_by IS NOT NULL AND published_at IS NOT NULL))
 );
 CREATE INDEX ix_correction_bundle_project ON dbo.result_correction_bundles(project_id,id DESC);
END;
IF OBJECT_ID('dbo.result_score_amendments','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_score_amendments (
  bundle_id BIGINT NOT NULL CONSTRAINT fk_amendment_bundle REFERENCES dbo.result_correction_bundles(id),
  evaluation_id BIGINT NOT NULL CONSTRAINT fk_amendment_evaluation REFERENCES dbo.evaluations(id),
  criterion_id BIGINT NOT NULL CONSTRAINT fk_amendment_criterion REFERENCES dbo.rubric_criteria(id),
  score DECIMAL(9,2) NOT NULL CONSTRAINT ck_amendment_score CHECK(score >= 0), reason NVARCHAR(2000) NOT NULL,
  CONSTRAINT pk_result_score_amendments PRIMARY KEY(bundle_id,evaluation_id,criterion_id)
 );
END;
IF OBJECT_ID('dbo.result_revisions','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_revisions (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_result_revisions PRIMARY KEY,
  bundle_id BIGINT NOT NULL CONSTRAINT fk_revision_bundle REFERENCES dbo.result_correction_bundles(id),
  project_id BIGINT NOT NULL CONSTRAINT fk_revision_project REFERENCES dbo.projects(id),
  target_key BIGINT NOT NULL, student_id BIGINT NULL CONSTRAINT fk_revision_student REFERENCES dbo.users(id),
  version INT NOT NULL CONSTRAINT ck_result_revision_version CHECK(version >= 2),
  previous_revision_id BIGINT NULL CONSTRAINT fk_revision_previous REFERENCES dbo.result_revisions(id),
  snapshot_json NVARCHAR(MAX) NOT NULL CONSTRAINT ck_revision_snapshot CHECK(ISJSON(snapshot_json)=1),
  published_by BIGINT NOT NULL CONSTRAINT fk_revision_publisher REFERENCES dbo.users(id), published_at DATETIME2(0) NOT NULL,
  CONSTRAINT ck_revision_target CHECK((target_key=0 AND student_id IS NULL) OR (student_id IS NOT NULL AND target_key=student_id AND student_id>0)),
  CONSTRAINT ck_revision_chain CHECK((version=2 AND previous_revision_id IS NULL) OR (version>2 AND previous_revision_id IS NOT NULL)),
  CONSTRAINT uq_result_revision_version UNIQUE(project_id,target_key,version),
  CONSTRAINT uq_result_revision_bundle_target UNIQUE(bundle_id,target_key)
 );
END;
COMMIT;
GO

SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.result_appeal_policies','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_appeal_policies (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_appeal_policy PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_appeal_policy_project REFERENCES dbo.projects(id),
  version INT NOT NULL CONSTRAINT ck_appeal_policy_version CHECK(version>0),
  approval_reference NVARCHAR(1000) NOT NULL,
  recorded_by BIGINT NOT NULL CONSTRAINT fk_appeal_policy_recorder REFERENCES dbo.users(id),
  recorded_at DATETIME2(0) NOT NULL,
  CONSTRAINT uq_appeal_policy_version UNIQUE(project_id,version)
 );
END;
IF OBJECT_ID('dbo.result_appeal_windows','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_appeal_windows (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_appeal_window PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_appeal_window_project REFERENCES dbo.projects(id),
  policy_id BIGINT NOT NULL CONSTRAINT fk_appeal_window_policy REFERENCES dbo.result_appeal_policies(id),
  opens_at DATETIME2(0) NOT NULL, closes_at DATETIME2(0) NOT NULL,
  status VARCHAR(20) NOT NULL CONSTRAINT ck_appeal_window_status CHECK(status IN ('OPEN','CLOSED')),
  targets_json NVARCHAR(MAX) NOT NULL CONSTRAINT ck_appeal_window_targets CHECK(ISJSON(targets_json)=1),
  created_by BIGINT NOT NULL CONSTRAINT fk_appeal_window_creator REFERENCES dbo.users(id),
  concurrency_token UNIQUEIDENTIFIER NOT NULL,
  CONSTRAINT ck_appeal_window_dates CHECK(opens_at<closes_at)
 );
 CREATE INDEX ix_appeal_window_project ON dbo.result_appeal_windows(project_id,id DESC);
END;
IF OBJECT_ID('dbo.result_appeal_requests','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_appeal_requests (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_appeal_request PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_appeal_request_project REFERENCES dbo.projects(id),
  policy_id BIGINT NOT NULL CONSTRAINT fk_appeal_request_policy REFERENCES dbo.result_appeal_policies(id),
  window_id BIGINT NULL CONSTRAINT fk_appeal_request_window REFERENCES dbo.result_appeal_windows(id),
  source VARCHAR(30) NOT NULL CONSTRAINT ck_appeal_request_source CHECK(source IN ('STUDENT_APPEAL','STAFF_CORRECTION')),
  target_key BIGINT NOT NULL, student_id BIGINT NULL CONSTRAINT fk_appeal_request_student REFERENCES dbo.users(id),
  result_version INT NOT NULL CONSTRAINT ck_appeal_request_version CHECK(result_version>0),
  component_id BIGINT NOT NULL CONSTRAINT fk_appeal_request_component REFERENCES dbo.evaluation_scheme_components(id),
  scope VARCHAR(30) NOT NULL CONSTRAINT ck_appeal_request_scope CHECK(scope IN ('COMMON','MAJOR_SPECIFIC','INDIVIDUAL')),
  major_id BIGINT NULL CONSTRAINT fk_appeal_request_major REFERENCES dbo.majors(id),
  responsible_department_id BIGINT NOT NULL CONSTRAINT fk_appeal_request_department REFERENCES dbo.departments(id),
  frozen_inputs NVARCHAR(MAX) NOT NULL CONSTRAINT ck_appeal_request_snapshot CHECK(ISJSON(frozen_inputs)=1),
  base_stamp CHAR(64) NOT NULL,
  status VARCHAR(20) NOT NULL CONSTRAINT ck_appeal_request_status CHECK(status IN ('PENDING','UNDER_REVIEW','ACCEPTED','REJECTED','WITHDRAWN')),
  requested_by BIGINT NOT NULL CONSTRAINT fk_appeal_request_creator REFERENCES dbo.users(id),
  requested_at DATETIME2(0) NOT NULL, reason NVARCHAR(2000) NOT NULL,
  reviewer_id BIGINT NULL CONSTRAINT fk_appeal_request_reviewer REFERENCES dbo.users(id),
  proposal VARCHAR(20) NULL, review_reason NVARCHAR(2000) NULL,
  bundle_id BIGINT NULL CONSTRAINT fk_appeal_request_bundle REFERENCES dbo.result_correction_bundles(id),
  decided_by BIGINT NULL CONSTRAINT fk_appeal_request_decider REFERENCES dbo.users(id),
  decided_at DATETIME2(0) NULL, decision_reason NVARCHAR(2000) NULL,
  concurrency_token UNIQUEIDENTIFIER NOT NULL,
  CONSTRAINT ck_appeal_request_target CHECK((target_key=0 AND student_id IS NULL) OR (student_id IS NOT NULL AND student_id>0 AND target_key=student_id)),
  CONSTRAINT ck_appeal_request_student CHECK(source<>'STUDENT_APPEAL' OR (student_id IS NOT NULL AND requested_by=student_id AND window_id IS NOT NULL)),
  CONSTRAINT ck_appeal_request_proposal CHECK(proposal IS NULL OR (proposal='KEEP' AND bundle_id IS NULL) OR (proposal='AMEND' AND bundle_id IS NOT NULL)),
  CONSTRAINT ck_appeal_request_accepted CHECK(status<>'ACCEPTED' OR (bundle_id IS NOT NULL AND decided_by IS NOT NULL AND decided_at IS NOT NULL))
  ,CONSTRAINT ck_appeal_independent_decision CHECK(decided_by IS NULL OR reviewer_id IS NULL OR decided_by<>reviewer_id)
 );
 CREATE UNIQUE INDEX ux_appeal_request_active ON dbo.result_appeal_requests(project_id,target_key,result_version) WHERE status IN ('PENDING','UNDER_REVIEW');
 CREATE INDEX ix_appeal_request_project ON dbo.result_appeal_requests(project_id,id DESC);
END;
IF OBJECT_ID('dbo.result_appeal_files','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_appeal_files (
  request_id BIGINT NOT NULL CONSTRAINT fk_appeal_file_request REFERENCES dbo.result_appeal_requests(id),
  file_id BIGINT NOT NULL CONSTRAINT fk_appeal_file_file REFERENCES dbo.files(id),
  file_name NVARCHAR(255) NOT NULL, content_type NVARCHAR(200) NOT NULL,
  size_bytes BIGINT NOT NULL CONSTRAINT ck_appeal_file_size CHECK(size_bytes>0 AND size_bytes<=10485760),
  sha256 CHAR(64) NOT NULL, storage_key NVARCHAR(500) NOT NULL,
  CONSTRAINT pk_appeal_file PRIMARY KEY(request_id,file_id)
 );
END;
IF OBJECT_ID('dbo.result_appeal_events','U') IS NULL
BEGIN
 CREATE TABLE dbo.result_appeal_events (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_appeal_event PRIMARY KEY,
  request_id BIGINT NOT NULL CONSTRAINT fk_appeal_event_request REFERENCES dbo.result_appeal_requests(id),
  actor_id BIGINT NOT NULL CONSTRAINT fk_appeal_event_actor REFERENCES dbo.users(id),
  bundle_id BIGINT NULL CONSTRAINT fk_appeal_event_bundle REFERENCES dbo.result_correction_bundles(id),
  action VARCHAR(40) NOT NULL, at DATETIME2(0) NOT NULL, reason NVARCHAR(2000) NULL
 );
 CREATE INDEX ix_appeal_event_request ON dbo.result_appeal_events(request_id,id DESC);
END;
COMMIT;
GO

GO
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_experts','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_experts (
  user_id BIGINT NOT NULL CONSTRAINT pk_industry_experts PRIMARY KEY CONSTRAINT fk_industry_expert_user REFERENCES dbo.users(id),
  organization NVARCHAR(255) NOT NULL,
  created_at DATETIME2(0) NOT NULL,
  created_by BIGINT NOT NULL CONSTRAINT fk_industry_expert_creator REFERENCES dbo.users(id),
  enrolled_at DATETIME2(0) NULL
 );
END;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_invitations','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_invitations (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_industry_invitations PRIMARY KEY,
  expert_id BIGINT NOT NULL CONSTRAINT fk_industry_invite_expert REFERENCES dbo.industry_experts(user_id),
  email NVARCHAR(255) NOT NULL, token_hash VARCHAR(128) NOT NULL,
  protected_token NVARCHAR(MAX) NULL,
  created_at DATETIME2(0) NOT NULL, expires_at DATETIME2(0) NOT NULL,
  consumed_at DATETIME2(0) NULL, revoked_at DATETIME2(0) NULL,
  notification_id BIGINT NOT NULL CONSTRAINT fk_industry_invite_notification REFERENCES dbo.notifications(id),
  CONSTRAINT ck_industry_invite_dates CHECK(expires_at>created_at),
  CONSTRAINT uq_industry_invite_hash UNIQUE(token_hash),
  CONSTRAINT uq_industry_invite_notification UNIQUE(notification_id)
 );
 CREATE INDEX ix_industry_invite_expert ON dbo.industry_invitations(expert_id,id DESC);
END;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_challenges','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_challenges (
  id UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_industry_challenges PRIMARY KEY,
  nonce_hash VARCHAR(128) NOT NULL, browser_hash VARCHAR(128) NOT NULL,
  expires_at DATETIME2(0) NOT NULL, consumed_at DATETIME2(0) NULL
 );
 CREATE INDEX ix_industry_challenge_expiry ON dbo.industry_challenges(expires_at);
END;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_assignments','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_assignments (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_industry_assignments PRIMARY KEY,
  project_id BIGINT NOT NULL CONSTRAINT fk_industry_assignment_project REFERENCES dbo.projects(id),
  expert_id BIGINT NOT NULL CONSTRAINT fk_industry_assignment_expert REFERENCES dbo.industry_experts(user_id),
  scope VARCHAR(20) NOT NULL, major_id BIGINT NULL CONSTRAINT fk_industry_assignment_major REFERENCES dbo.majors(id),
  starts_at DATETIME2(0) NOT NULL, ends_at DATETIME2(0) NOT NULL,
  assigned_by BIGINT NOT NULL CONSTRAINT fk_industry_assignment_creator REFERENCES dbo.users(id),
  created_at DATETIME2(0) NOT NULL, revoked_at DATETIME2(0) NULL,
  concurrency_token UNIQUEIDENTIFIER NOT NULL,
  CONSTRAINT ck_industry_assignment_scope CHECK((scope='COMMON' AND major_id IS NULL) OR (scope='MAJOR_SPECIFIC' AND major_id IS NOT NULL)),
  CONSTRAINT ck_industry_assignment_dates CHECK(ends_at>starts_at)
 );
 CREATE INDEX ix_industry_assignment_expert ON dbo.industry_assignments(expert_id,revoked_at,starts_at,ends_at);
 CREATE INDEX ix_industry_assignment_project ON dbo.industry_assignments(project_id,id DESC);
END;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_evidence_shares','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_evidence_shares (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_industry_shares PRIMARY KEY,
  assignment_id BIGINT NOT NULL CONSTRAINT fk_industry_share_assignment REFERENCES dbo.industry_assignments(id),
  deliverable_version_id BIGINT NOT NULL CONSTRAINT fk_industry_share_version REFERENCES dbo.deliverable_versions(id),
  file_id BIGINT NOT NULL CONSTRAINT fk_industry_share_file REFERENCES dbo.files(id),
  file_name NVARCHAR(255) NOT NULL, content_type NVARCHAR(200) NOT NULL,
  size_bytes BIGINT NOT NULL CONSTRAINT ck_industry_share_size CHECK(size_bytes>0),
  sha256 CHAR(64) NOT NULL, storage_key NVARCHAR(500) NOT NULL,
  shared_by BIGINT NOT NULL CONSTRAINT fk_industry_share_creator REFERENCES dbo.users(id),
  shared_at DATETIME2(0) NOT NULL, revoked_at DATETIME2(0) NULL
 );
 CREATE UNIQUE INDEX ux_industry_share_active ON dbo.industry_evidence_shares(assignment_id,file_id) WHERE revoked_at IS NULL;
END;
-- [DEPRECATED — Out of scope V4 Core: do not reference in new code]
IF OBJECT_ID('dbo.industry_feedback','U') IS NULL
BEGIN
 CREATE TABLE dbo.industry_feedback (
  id BIGINT IDENTITY NOT NULL CONSTRAINT pk_industry_feedback PRIMARY KEY,
  assignment_id BIGINT NOT NULL CONSTRAINT fk_industry_feedback_assignment REFERENCES dbo.industry_assignments(id),
  version INT NOT NULL CONSTRAINT ck_industry_feedback_version CHECK(version>0),
  content NVARCHAR(MAX) NOT NULL CONSTRAINT ck_industry_feedback_length CHECK(LEN(content) BETWEEN 1 AND 10000),
  submitted_by BIGINT NOT NULL CONSTRAINT fk_industry_feedback_author REFERENCES dbo.users(id),
  submitted_at DATETIME2(0) NOT NULL,
  CONSTRAINT uq_industry_feedback_version UNIQUE(assignment_id,version)
 );
END;
COMMIT;

GO

/* REVIEW GATES core tables (kept additive and rerunnable) */
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.review_gate_templates','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_templates(
  id bigint IDENTITY PRIMARY KEY, project_period_id bigint NULL, code varchar(50) NOT NULL, name nvarchar(255) NOT NULL,
  mode varchar(30) NOT NULL, major nvarchar(255) NOT NULL, status varchar(20) NOT NULL CONSTRAINT df_review_gate_template_status DEFAULT 'DRAFT',
  version int NOT NULL CONSTRAINT df_review_gate_template_version DEFAULT 1, concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_review_gate_template_token DEFAULT NEWID(),
  created_by bigint NOT NULL, created_at datetime2(0) NOT NULL CONSTRAINT df_review_gate_template_created DEFAULT SYSUTCDATETIME(), updated_at datetime2(0) NOT NULL CONSTRAINT df_review_gate_template_updated DEFAULT SYSUTCDATETIME(),
  CONSTRAINT uq_review_gate_template_code_version UNIQUE(code,version),
  CONSTRAINT ck_review_gate_template_mode CHECK(mode IN ('SINGLE_MAJOR','INTERDISCIPLINARY')),
  CONSTRAINT ck_review_gate_template_status CHECK(status IN ('DRAFT','PROPOSED','PUBLISHED')),
  CONSTRAINT fk_review_gate_template_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id),
  CONSTRAINT fk_review_gate_template_creator FOREIGN KEY(created_by) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.review_gate_definitions','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_definitions(
  id bigint IDENTITY PRIMARY KEY, template_id bigint NOT NULL, code varchar(20) NOT NULL, sequence int NOT NULL,
  title nvarchar(255) NOT NULL, objective nvarchar(2000) NOT NULL, required bit NOT NULL CONSTRAINT df_review_gate_required DEFAULT 1,
  block_next_gate bit NOT NULL CONSTRAINT df_review_gate_block_next DEFAULT 1, blocks_defense bit NOT NULL CONSTRAINT df_review_gate_blocks_defense DEFAULT 0,
  window_start datetime2(0) NULL, window_end datetime2(0) NULL, weight decimal(5,2) NULL, reviewer_policy varchar(100) NOT NULL, review_scope varchar(30) NOT NULL,
  CONSTRAINT uq_review_gate_definition_code UNIQUE(template_id,code), CONSTRAINT fk_review_gate_definition_template FOREIGN KEY(template_id) REFERENCES dbo.review_gate_templates(id)
 );
END;
IF OBJECT_ID('dbo.review_gate_requirements','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_requirements(
  id bigint IDENTITY PRIMARY KEY, gate_definition_id bigint NOT NULL, code varchar(50) NOT NULL, title nvarchar(255) NOT NULL,
  description nvarchar(2000) NULL, type varchar(40) NOT NULL, scope varchar(30) NOT NULL, major_id bigint NULL, target_student_id bigint NULL,
  verification varchar(30) NOT NULL, required bit NOT NULL CONSTRAINT df_review_gate_requirement_required DEFAULT 1,
  CONSTRAINT uq_review_gate_requirement_code UNIQUE(gate_definition_id,code), CONSTRAINT fk_review_gate_requirement_gate FOREIGN KEY(gate_definition_id) REFERENCES dbo.review_gate_definitions(id),
  CONSTRAINT fk_review_gate_requirement_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id), CONSTRAINT fk_review_gate_requirement_target_student FOREIGN KEY(target_student_id) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.project_gate_instances','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_gate_instances(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, template_id bigint NOT NULL, template_version int NOT NULL, code varchar(20) NOT NULL,
  sequence int NOT NULL, title nvarchar(255) NOT NULL, objective nvarchar(2000) NOT NULL, status varchar(30) NOT NULL,
  review_eligibility varchar(20) NOT NULL, required bit NOT NULL, block_next_gate bit NOT NULL CONSTRAINT df_project_gate_block_next_bootstrap DEFAULT 1, blocks_defense bit NOT NULL CONSTRAINT df_project_gate_blocks_defense_bootstrap DEFAULT 0, window_start datetime2(0) NULL, window_end datetime2(0) NULL, weight decimal(5,2) NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_project_gate_token DEFAULT NEWID(), created_at datetime2(0) NOT NULL CONSTRAINT df_project_gate_created DEFAULT SYSUTCDATETIME(),
  CONSTRAINT uq_project_gate_code UNIQUE(project_id,code), CONSTRAINT fk_project_gate_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id), CONSTRAINT fk_project_gate_template FOREIGN KEY(template_id) REFERENCES dbo.review_gate_templates(id)
 );
END;
IF OBJECT_ID('dbo.project_gate_requirements','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_gate_requirements(
  id bigint IDENTITY PRIMARY KEY, gate_instance_id bigint NOT NULL, code varchar(50) NOT NULL, title nvarchar(255) NOT NULL, type varchar(40) NOT NULL,
  scope varchar(30) NOT NULL, major_id bigint NULL, target_student_id bigint NULL, required bit NOT NULL, verification_status varchar(20) NOT NULL,
  latest_evidence_id bigint NULL, reviewer_feedback nvarchar(2000) NULL,
  CONSTRAINT uq_project_gate_requirement_code UNIQUE(gate_instance_id,code), CONSTRAINT fk_project_gate_requirement_gate FOREIGN KEY(gate_instance_id) REFERENCES dbo.project_gate_instances(id), CONSTRAINT fk_project_gate_requirement_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id), CONSTRAINT fk_project_gate_requirement_target_student FOREIGN KEY(target_student_id) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.review_gate_evidence','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_evidence(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, requirement_id bigint NOT NULL, version int NOT NULL, artifact_name nvarchar(255) NOT NULL,
  notes nvarchar(2000) NULL, submitted_by bigint NOT NULL, submitted_at datetime2(0) NOT NULL, status varchar(20) NOT NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_review_gate_evidence_token DEFAULT NEWID(),
  CONSTRAINT uq_review_gate_evidence_version UNIQUE(requirement_id,version), CONSTRAINT fk_review_gate_evidence_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id), CONSTRAINT fk_review_gate_evidence_requirement FOREIGN KEY(requirement_id) REFERENCES dbo.project_gate_requirements(id), CONSTRAINT fk_review_gate_evidence_submitter FOREIGN KEY(submitted_by) REFERENCES dbo.users(id)
 );
END;
IF COL_LENGTH('dbo.review_gate_evidence','content_type') IS NULL ALTER TABLE dbo.review_gate_evidence ADD content_type varchar(255) NOT NULL CONSTRAINT df_review_gate_evidence_content_type DEFAULT 'application/octet-stream';
IF COL_LENGTH('dbo.review_gate_evidence','size_bytes') IS NULL ALTER TABLE dbo.review_gate_evidence ADD size_bytes bigint NOT NULL CONSTRAINT df_review_gate_evidence_size DEFAULT 0;
IF COL_LENGTH('dbo.review_gate_evidence','sha256') IS NULL ALTER TABLE dbo.review_gate_evidence ADD sha256 varchar(64) NOT NULL CONSTRAINT df_review_gate_evidence_sha DEFAULT '';
IF COL_LENGTH('dbo.review_gate_evidence','storage_key') IS NULL ALTER TABLE dbo.review_gate_evidence ADD storage_key varchar(32) NOT NULL CONSTRAINT df_review_gate_evidence_storage DEFAULT '';
IF COL_LENGTH('dbo.review_gate_evidence','link_url') IS NULL ALTER TABLE dbo.review_gate_evidence ADD link_url varchar(2048) NULL;
IF OBJECT_ID('dbo.review_gate_assignments','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_assignments(
  id bigint IDENTITY PRIMARY KEY, gate_instance_id bigint NOT NULL, reviewer_id bigint NOT NULL, scope varchar(30) NOT NULL, major_id bigint NULL, student_id bigint NULL,
  status varchar(20) NOT NULL, latest_decision varchar(30) NULL, reviewer_notes nvarchar(2000) NULL, concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_review_gate_assignment_token DEFAULT NEWID(), created_at datetime2(0) NOT NULL CONSTRAINT df_review_gate_assignment_created DEFAULT SYSUTCDATETIME(),
  CONSTRAINT uq_review_gate_assignment UNIQUE(gate_instance_id,reviewer_id,scope,major_id,student_id), CONSTRAINT fk_review_gate_assignment_gate FOREIGN KEY(gate_instance_id) REFERENCES dbo.project_gate_instances(id), CONSTRAINT fk_review_gate_assignment_reviewer FOREIGN KEY(reviewer_id) REFERENCES dbo.users(id), CONSTRAINT fk_review_gate_assignment_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id), CONSTRAINT fk_review_gate_assignment_student FOREIGN KEY(student_id) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.review_gate_evidence_verifications','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_evidence_verifications(
  id bigint IDENTITY PRIMARY KEY, evidence_id bigint NOT NULL, assignment_id bigint NOT NULL, decision varchar(20) NOT NULL, feedback nvarchar(2000) NULL, reviewer_id bigint NOT NULL, created_at datetime2(0) NOT NULL,
  CONSTRAINT fk_review_gate_verification_evidence FOREIGN KEY(evidence_id) REFERENCES dbo.review_gate_evidence(id), CONSTRAINT fk_review_gate_verification_assignment FOREIGN KEY(assignment_id) REFERENCES dbo.review_gate_assignments(id), CONSTRAINT fk_review_gate_verification_reviewer FOREIGN KEY(reviewer_id) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.review_gate_decisions','U') IS NULL
BEGIN
 CREATE TABLE dbo.review_gate_decisions(
  id bigint IDENTITY PRIMARY KEY, assignment_id bigint NOT NULL, decision varchar(30) NOT NULL, notes nvarchar(2000) NOT NULL, decided_by bigint NOT NULL, decided_at datetime2(0) NOT NULL,
  CONSTRAINT fk_review_gate_decision_assignment FOREIGN KEY(assignment_id) REFERENCES dbo.review_gate_assignments(id), CONSTRAINT fk_review_gate_decision_actor FOREIGN KEY(decided_by) REFERENCES dbo.users(id)
 );
END;
IF OBJECT_ID('dbo.project_gate_scope_decisions','U') IS NULL
BEGIN
 CREATE TABLE dbo.project_gate_scope_decisions(
  id bigint IDENTITY PRIMARY KEY, project_id bigint NOT NULL, scope varchar(30) NOT NULL, major_id bigint NULL,
  status varchar(30) NOT NULL, notes nvarchar(2000) NULL, decided_by bigint NOT NULL, decided_at datetime2(0) NOT NULL,
  concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_project_gate_scope_token DEFAULT NEWID(),
  CONSTRAINT uq_project_gate_scope UNIQUE(project_id,scope),
  CONSTRAINT fk_project_gate_scope_project FOREIGN KEY(project_id) REFERENCES dbo.projects(id),
  CONSTRAINT fk_project_gate_scope_major FOREIGN KEY(major_id) REFERENCES dbo.majors(id),
  CONSTRAINT fk_project_gate_scope_actor FOREIGN KEY(decided_by) REFERENCES dbo.users(id)
 );
 CREATE INDEX ix_project_gate_scope_project ON dbo.project_gate_scope_decisions(project_id,status);
END;
IF COL_LENGTH('dbo.review_gate_requirements','target_student_id') IS NULL ALTER TABLE dbo.review_gate_requirements ADD target_student_id bigint NULL;
IF COL_LENGTH('dbo.project_gate_requirements','target_student_id') IS NULL ALTER TABLE dbo.project_gate_requirements ADD target_student_id bigint NULL;
IF COL_LENGTH('dbo.review_gate_assignments','student_id') IS NULL ALTER TABLE dbo.review_gate_assignments ADD student_id bigint NULL;
IF COL_LENGTH('dbo.review_gate_assignments','revoked_at') IS NULL ALTER TABLE dbo.review_gate_assignments ADD revoked_at datetime2(0) NULL;
IF COL_LENGTH('dbo.review_gate_assignments','revoked_by') IS NULL ALTER TABLE dbo.review_gate_assignments ADD revoked_by bigint NULL;
IF COL_LENGTH('dbo.review_gate_assignments','revocation_reason') IS NULL ALTER TABLE dbo.review_gate_assignments ADD revocation_reason nvarchar(2000) NULL;
IF COL_LENGTH('dbo.project_gate_instances','block_next_gate') IS NULL ALTER TABLE dbo.project_gate_instances ADD block_next_gate bit NOT NULL CONSTRAINT df_project_gate_block_next DEFAULT 1;
IF COL_LENGTH('dbo.project_gate_instances','blocks_defense') IS NULL ALTER TABLE dbo.project_gate_instances ADD blocks_defense bit NOT NULL CONSTRAINT df_project_gate_blocks_defense DEFAULT 0;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_review_gate_requirement_target_student')
    EXEC(N'ALTER TABLE dbo.review_gate_requirements ADD CONSTRAINT fk_review_gate_requirement_target_student FOREIGN KEY(target_student_id) REFERENCES dbo.users(id)');
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_project_gate_requirement_target_student')
    EXEC(N'ALTER TABLE dbo.project_gate_requirements ADD CONSTRAINT fk_project_gate_requirement_target_student FOREIGN KEY(target_student_id) REFERENCES dbo.users(id)');
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_review_gate_assignment_student')
    EXEC(N'ALTER TABLE dbo.review_gate_assignments ADD CONSTRAINT fk_review_gate_assignment_student FOREIGN KEY(student_id) REFERENCES dbo.users(id)');
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'uq_review_gate_assignment' AND parent_object_id = OBJECT_ID(N'dbo.review_gate_assignments'))
   AND NOT EXISTS (
       SELECT 1
       FROM sys.indexes i
       JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
       JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
       WHERE i.object_id = OBJECT_ID(N'dbo.review_gate_assignments')
         AND i.name = N'uq_review_gate_assignment' AND c.name = N'major_id')
BEGIN
 ALTER TABLE dbo.review_gate_assignments DROP CONSTRAINT uq_review_gate_assignment;
 EXEC(N'ALTER TABLE dbo.review_gate_assignments ADD CONSTRAINT uq_review_gate_assignment UNIQUE(gate_instance_id,reviewer_id,scope,major_id,student_id)');
END;
COMMIT;
GO
-- Bootstrap source: 20261025_add_assistant_conversations.sql
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.assistant_conversations', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.assistant_conversations (
        id bigint IDENTITY CONSTRAINT pk_assistant_conversations PRIMARY KEY,
        actor_id bigint NOT NULL CONSTRAINT fk_assistant_conversation_actor REFERENCES dbo.users(id),
        project_id bigint NULL CONSTRAINT fk_assistant_conversation_project REFERENCES dbo.projects(id),
        department_id bigint NULL CONSTRAINT fk_assistant_conversation_department REFERENCES dbo.departments(id),
        scope varchar(20) NOT NULL CONSTRAINT ck_assistant_conversation_scope CHECK(scope IN ('ACADEMIC','PROJECT','COMBINED')),
        title nvarchar(120) NOT NULL,
        revision int NOT NULL CONSTRAINT ck_assistant_conversation_revision CHECK(revision >= 0),
        updated_at datetime2(7) NOT NULL,
        deleted_at datetime2(7) NULL
    );
    CREATE INDEX ix_assistant_conversations_owner ON dbo.assistant_conversations(actor_id, project_id, id);
END;
IF OBJECT_ID('dbo.assistant_conversation_turns', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.assistant_conversation_turns (
        id bigint IDENTITY CONSTRAINT pk_assistant_conversation_turns PRIMARY KEY,
        conversation_id bigint NOT NULL CONSTRAINT fk_assistant_turn_conversation REFERENCES dbo.assistant_conversations(id),
        revision int NOT NULL CONSTRAINT ck_assistant_turn_revision CHECK(revision > 0),
        query nvarchar(2000) NOT NULL,
        run_id bigint NOT NULL CONSTRAINT fk_assistant_turn_run REFERENCES dbo.academic_knowledge_query_runs(id),
        CONSTRAINT uq_assistant_turn_revision UNIQUE(conversation_id, revision)
    );
END;
COMMIT;

GO

-- Bootstrap source: 20261025_add_risk_history.sql
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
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

GO

-- Bootstrap source: 20261115_department_document_templates.sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.department_document_templates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.department_document_templates (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_department_document_templates PRIMARY KEY,
        department_id bigint NOT NULL CONSTRAINT fk_department_document_templates_department REFERENCES dbo.departments(id),
        major_id bigint NOT NULL CONSTRAINT fk_department_document_templates_major REFERENCES dbo.majors(id),
        project_period_id bigint NULL CONSTRAINT fk_department_document_templates_period REFERENCES dbo.project_periods(id),
        code varchar(60) NOT NULL,
        title nvarchar(200) NOT NULL,
        version int NOT NULL CONSTRAINT ck_department_document_templates_version CHECK(version > 0),
        status varchar(20) NOT NULL CONSTRAINT ck_department_document_templates_status CHECK(status IN ('DRAFT','PUBLISHED','RETIRED')),
        file_name nvarchar(255) NOT NULL,
        content_type varchar(150) NOT NULL,
        size_bytes bigint NOT NULL CONSTRAINT ck_department_document_templates_size CHECK(size_bytes > 0 AND size_bytes <= 20971520),
        sha256 char(64) NOT NULL,
        storage_key varchar(80) NOT NULL,
        concurrency_token uniqueidentifier NOT NULL,
        uploaded_by bigint NOT NULL CONSTRAINT fk_department_document_templates_uploader REFERENCES dbo.users(id),
        uploaded_at datetime2(0) NOT NULL,
        published_at datetime2(0) NULL
    );
    CREATE UNIQUE INDEX ux_department_document_templates_version
        ON dbo.department_document_templates(department_id, major_id, project_period_id, code, version);
    CREATE INDEX ix_department_document_templates_scope
        ON dbo.department_document_templates(major_id, project_period_id, status, code, version DESC);
END;
COMMIT;

GO

-- Bootstrap source: 20261117_user_avatars.sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.user_avatars', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.user_avatars (
        user_id bigint NOT NULL CONSTRAINT pk_user_avatars PRIMARY KEY,
        storage_key varchar(80) NOT NULL,
        content_type varchar(30) NOT NULL
            CONSTRAINT ck_user_avatars_content_type CHECK (content_type IN ('image/png', 'image/jpeg')),
        size_bytes bigint NOT NULL
            CONSTRAINT ck_user_avatars_size CHECK (size_bytes > 0 AND size_bytes <= 2097152),
        sha256 char(64) NOT NULL,
        concurrency_token uniqueidentifier NOT NULL,
        updated_at datetime2(0) NOT NULL,
        CONSTRAINT fk_user_avatars_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE
    );
    CREATE UNIQUE INDEX ux_user_avatars_storage_key ON dbo.user_avatars(storage_key);
END;
COMMIT;

GO

-- Bootstrap source: 20261118_task_dependency_impacts.sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.task_dependency_impacts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.task_dependency_impacts
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_task_dependency_impacts PRIMARY KEY,
        task_id bigint NOT NULL,
        predecessor_task_id bigint NOT NULL,
        reopen_history_id bigint NOT NULL,
        status varchar(24) NOT NULL,
        reopened_at datetime2(7) NOT NULL,
        reopened_by bigint NOT NULL,
        reopen_reason nvarchar(1000) NOT NULL,
        reviewed_at datetime2(7) NULL,
        reviewed_by bigint NULL,
        review_reason nvarchar(1000) NULL,
        CONSTRAINT fk_task_dependency_impacts_task FOREIGN KEY (task_id) REFERENCES dbo.tasks(id),
        CONSTRAINT fk_task_dependency_impacts_predecessor FOREIGN KEY (predecessor_task_id) REFERENCES dbo.tasks(id),
        CONSTRAINT fk_task_dependency_impacts_history FOREIGN KEY (reopen_history_id) REFERENCES dbo.task_status_history(id),
        CONSTRAINT fk_task_dependency_impacts_reopened_by FOREIGN KEY (reopened_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_task_dependency_impacts_reviewed_by FOREIGN KEY (reviewed_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_task_dependency_impacts_status CHECK (status IN ('PENDING','CONFIRMED_VALID','REWORK_REQUIRED')),
        CONSTRAINT ck_task_dependency_impacts_review CHECK (
            (status = 'PENDING' AND reviewed_at IS NULL AND reviewed_by IS NULL AND review_reason IS NULL)
            OR (status <> 'PENDING' AND reviewed_at IS NOT NULL AND reviewed_by IS NOT NULL AND review_reason IS NOT NULL AND LEN(LTRIM(RTRIM(review_reason))) > 0)),
        CONSTRAINT ck_task_dependency_impacts_reason CHECK (LEN(LTRIM(RTRIM(reopen_reason))) > 0),
        CONSTRAINT uq_task_dependency_impacts_reopen UNIQUE (task_id, reopen_history_id)
    );
    CREATE INDEX ix_task_dependency_impacts_pending ON dbo.task_dependency_impacts(task_id, status);
END;

COMMIT TRANSACTION;

GO


-- Bootstrap source: 20261122_add_task_criteria.sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.task_criteria', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.task_criteria
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_task_criteria PRIMARY KEY,
        task_id bigint NOT NULL,
        title nvarchar(500) NOT NULL,
        is_completed bit NOT NULL CONSTRAINT df_task_criteria_is_completed DEFAULT (0),
        sort_order int NOT NULL CONSTRAINT df_task_criteria_sort_order DEFAULT (0),
        completed_at datetime2(7) NULL,
        completed_by bigint NULL,
        created_by bigint NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_task_criteria_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at datetime2(7) NOT NULL CONSTRAINT df_task_criteria_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_task_criteria_task FOREIGN KEY (task_id) REFERENCES dbo.tasks(id) ON DELETE CASCADE,
        CONSTRAINT fk_task_criteria_completed_by FOREIGN KEY (completed_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_task_criteria_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_task_criteria_title CHECK (LEN(LTRIM(RTRIM(title))) > 0),
        CONSTRAINT ck_task_criteria_completion CHECK (
            (is_completed = 0 AND completed_at IS NULL AND completed_by IS NULL)
            OR (is_completed = 1 AND completed_at IS NOT NULL AND completed_by IS NOT NULL))
    );
    CREATE INDEX ix_task_criteria_task_order ON dbo.task_criteria(task_id, sort_order, id);
END;

IF OBJECT_ID(N'dbo.ai_setup_applications', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ai_setup_applications
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_ai_setup_applications PRIMARY KEY,
        actor_id bigint NOT NULL,
        idempotency_key uniqueidentifier NOT NULL,
        scope_type varchar(32) NOT NULL,
        project_id bigint NULL,
        run_id bigint NULL,
        result_json nvarchar(max) NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_ai_setup_applications_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_ai_setup_applications_actor FOREIGN KEY (actor_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_ai_setup_applications_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT ck_ai_setup_applications_scope CHECK (scope_type IN ('PROJECT', 'RUBRIC', 'REVIEW_GATE', 'COLD_TEMPLATE', 'TOPIC_BATCH', 'KNOWLEDGE_DOC', 'MILESTONE_TEMPLATE', 'SEMESTER_ROLLOVER')),
        CONSTRAINT uq_ai_setup_applications_actor_key UNIQUE (actor_id, idempotency_key)
    );
    CREATE INDEX ix_ai_setup_applications_project ON dbo.ai_setup_applications(project_id, created_at);
END;

COMMIT TRANSACTION;

GO

-- PR-P0-A (P0.3): Assignment validity windows and scope lookup indexes.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.evaluation_assignments', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.evaluation_assignments', N'valid_from') IS NULL
        ALTER TABLE dbo.evaluation_assignments ADD valid_from datetime2(0) NULL;
    IF COL_LENGTH(N'dbo.evaluation_assignments', N'valid_until') IS NULL
        ALTER TABLE dbo.evaluation_assignments ADD valid_until datetime2(0) NULL;

    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_evaluation_assignments_validity' AND parent_object_id = OBJECT_ID(N'dbo.evaluation_assignments'))
        EXEC(N'ALTER TABLE dbo.evaluation_assignments ADD CONSTRAINT ck_evaluation_assignments_validity CHECK (valid_from IS NULL OR valid_until IS NULL OR valid_until >= valid_from);');

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_evaluation_assignments_validity' AND object_id = OBJECT_ID(N'dbo.evaluation_assignments'))
        EXEC(N'CREATE INDEX ix_evaluation_assignments_validity ON dbo.evaluation_assignments(evaluator_id, project_id, status, valid_from, valid_until);');
END;

IF OBJECT_ID(N'dbo.review_gate_assignments', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.review_gate_assignments', N'valid_from') IS NULL
        ALTER TABLE dbo.review_gate_assignments ADD valid_from datetime2(0) NULL;
    IF COL_LENGTH(N'dbo.review_gate_assignments', N'valid_until') IS NULL
        ALTER TABLE dbo.review_gate_assignments ADD valid_until datetime2(0) NULL;

    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_review_gate_assignments_validity' AND parent_object_id = OBJECT_ID(N'dbo.review_gate_assignments'))
        EXEC(N'ALTER TABLE dbo.review_gate_assignments ADD CONSTRAINT ck_review_gate_assignments_validity CHECK (valid_from IS NULL OR valid_until IS NULL OR valid_until >= valid_from);');

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_review_gate_assignments_validity' AND object_id = OBJECT_ID(N'dbo.review_gate_assignments'))
        EXEC(N'CREATE INDEX ix_review_gate_assignments_validity ON dbo.review_gate_assignments(reviewer_id, gate_instance_id, status, valid_from, valid_until);');
END;

COMMIT TRANSACTION;
GO

-- PR-P0-B (P0.9, P0.10, POL-01, POL-03, POL-06):
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.rubric_criteria', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.rubric_criteria', N'target_scope') IS NULL
        ALTER TABLE dbo.rubric_criteria ADD target_scope varchar(20) NULL;
    IF COL_LENGTH(N'dbo.rubric_criteria', N'is_integration') IS NULL
        ALTER TABLE dbo.rubric_criteria ADD is_integration bit NOT NULL CONSTRAINT df_rubric_criteria_is_integration DEFAULT 0;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_rubric_criteria_target_scope' AND parent_object_id = OBJECT_ID(N'dbo.rubric_criteria'))
        EXEC(N'ALTER TABLE dbo.rubric_criteria ADD CONSTRAINT ck_rubric_criteria_target_scope CHECK (target_scope IS NULL OR target_scope IN (''PROJECT'',''MAJOR'',''STUDENT''));');
END;

IF OBJECT_ID(N'dbo.evaluation_scheme_components', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.evaluation_scheme_components', N'target_scope') IS NULL
        ALTER TABLE dbo.evaluation_scheme_components ADD target_scope varchar(20) NULL;
    IF COL_LENGTH(N'dbo.evaluation_scheme_components', N'is_integration') IS NULL
        ALTER TABLE dbo.evaluation_scheme_components ADD is_integration bit NOT NULL CONSTRAINT df_eval_scheme_comp_is_integration DEFAULT 0;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_eval_scheme_comp_target_scope' AND parent_object_id = OBJECT_ID(N'dbo.evaluation_scheme_components'))
        EXEC(N'ALTER TABLE dbo.evaluation_scheme_components ADD CONSTRAINT ck_eval_scheme_comp_target_scope CHECK (target_scope IS NULL OR target_scope IN (''PROJECT'',''MAJOR'',''STUDENT''));');
END;

IF OBJECT_ID(N'dbo.evaluation_assignments', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.evaluation_assignments', N'defense_session_id') IS NULL
        ALTER TABLE dbo.evaluation_assignments ADD defense_session_id bigint NULL;
    IF OBJECT_ID(N'dbo.defense_sessions', N'U') IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_evaluation_assignments_defense_session')
        EXEC(N'ALTER TABLE dbo.evaluation_assignments ADD CONSTRAINT fk_evaluation_assignments_defense_session FOREIGN KEY (defense_session_id) REFERENCES dbo.defense_sessions(id);');
END;

IF OBJECT_ID(N'dbo.project_periods', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.project_periods', N'enable_defense_room_scheduling') IS NULL
        ALTER TABLE dbo.project_periods ADD enable_defense_room_scheduling bit NOT NULL CONSTRAINT df_project_periods_defense_sched DEFAULT 0;
END;

IF OBJECT_ID(N'dbo.student_results', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.student_results', N'outcome_detail') IS NULL
        ALTER TABLE dbo.student_results ADD outcome_detail varchar(40) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_student_results_outcome_detail' AND parent_object_id = OBJECT_ID(N'dbo.student_results'))
        EXEC(N'ALTER TABLE dbo.student_results ADD CONSTRAINT ck_student_results_outcome_detail CHECK (outcome_detail IS NULL OR outcome_detail IN (''PASSED'',''FAILED_TOTAL'',''FAILED_COMPONENT_FLOOR'',''DEFENSE_ABSENT''));');
END;

IF OBJECT_ID(N'dbo.gate_individual_process_scores', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gate_individual_process_scores (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_gate_individual_process_scores PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NOT NULL,
        student_id bigint NOT NULL,
        supervisor_assignment_id bigint NOT NULL,
        score decimal(5,2) NOT NULL,
        gate_weight_percent decimal(5,2) NOT NULL,
        mentor_reference_notes nvarchar(2000) NULL,
        comments nvarchar(2000) NULL,
        status varchar(20) NOT NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_gate_ind_proc_token DEFAULT NEWID(),
        created_at datetime2(0) NOT NULL,
        updated_at datetime2(0) NOT NULL,
        finalized_at datetime2(0) NULL,
        CONSTRAINT uq_gate_individual_process_score UNIQUE (gate_instance_id, student_id),
        CONSTRAINT fk_gate_ind_proc_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_gate_ind_proc_gate FOREIGN KEY (gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT fk_gate_ind_proc_student FOREIGN KEY (student_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_gate_ind_proc_supervisor FOREIGN KEY (supervisor_assignment_id) REFERENCES dbo.supervisor_assignments(id),
        CONSTRAINT ck_gate_ind_proc_score CHECK (score BETWEEN 0 AND 10),
        CONSTRAINT ck_gate_ind_proc_weight CHECK (gate_weight_percent > 0 AND gate_weight_percent <= 100),
        CONSTRAINT ck_gate_ind_proc_status CHECK (status IN ('DRAFT','FINALIZED'))
    );
    CREATE INDEX ix_gate_individual_process_project ON dbo.gate_individual_process_scores(project_id, student_id, status);
END;

IF OBJECT_ID(N'dbo.student_defense_absences', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.student_defense_absences (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_student_defense_absences PRIMARY KEY,
        project_id bigint NOT NULL,
        student_id bigint NOT NULL,
        recorded_by bigint NOT NULL,
        reason nvarchar(2000) NOT NULL,
        minutes_reference nvarchar(500) NULL,
        recorded_at datetime2(0) NOT NULL,
        CONSTRAINT uq_student_defense_absence UNIQUE (project_id, student_id),
        CONSTRAINT fk_student_defense_absence_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_student_defense_absence_student FOREIGN KEY (student_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_student_defense_absence_actor FOREIGN KEY (recorded_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_student_defense_absence_reason CHECK (LEN(LTRIM(RTRIM(reason))) > 0)
    );
END;

COMMIT TRANSACTION;
GO

-- PR-P0-C (P0.4, P0.6, P0.7, P0.8):
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.files', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.files', N'scan_status') IS NULL
        ALTER TABLE dbo.files ADD scan_status varchar(20) NOT NULL CONSTRAINT df_files_scan_status DEFAULT 'READY';
    IF COL_LENGTH(N'dbo.files', N'scan_provider') IS NULL
        ALTER TABLE dbo.files ADD scan_provider varchar(50) NULL;
    IF COL_LENGTH(N'dbo.files', N'scanned_at') IS NULL
        ALTER TABLE dbo.files ADD scanned_at datetime2(0) NULL;
    IF COL_LENGTH(N'dbo.files', N'scan_details') IS NULL
        ALTER TABLE dbo.files ADD scan_details nvarchar(1000) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_files_scan_status' AND parent_object_id = OBJECT_ID(N'dbo.files'))
        EXEC(N'ALTER TABLE dbo.files ADD CONSTRAINT ck_files_scan_status CHECK (scan_status IN (''UPLOADING'',''SCANNING'',''READY'',''QUARANTINED'',''PREVIEW_FAILED''));');
END;

IF OBJECT_ID(N'dbo.review_gate_evidence', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.review_gate_evidence', N'scan_status') IS NULL
        ALTER TABLE dbo.review_gate_evidence ADD scan_status varchar(20) NOT NULL CONSTRAINT df_review_gate_evidence_scan_status DEFAULT 'READY';
    IF COL_LENGTH(N'dbo.review_gate_evidence', N'scan_provider') IS NULL
        ALTER TABLE dbo.review_gate_evidence ADD scan_provider varchar(50) NULL;
    IF COL_LENGTH(N'dbo.review_gate_evidence', N'scanned_at') IS NULL
        ALTER TABLE dbo.review_gate_evidence ADD scanned_at datetime2(0) NULL;
    IF COL_LENGTH(N'dbo.review_gate_evidence', N'scan_details') IS NULL
        ALTER TABLE dbo.review_gate_evidence ADD scan_details nvarchar(1000) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_review_gate_evidence_scan_status' AND parent_object_id = OBJECT_ID(N'dbo.review_gate_evidence'))
        EXEC(N'ALTER TABLE dbo.review_gate_evidence ADD CONSTRAINT ck_review_gate_evidence_scan_status CHECK (scan_status IN (''UPLOADING'',''SCANNING'',''READY'',''QUARANTINED'',''PREVIEW_FAILED''));');
END;

IF OBJECT_ID(N'dbo.review_gate_packages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.review_gate_packages (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_review_gate_packages PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NOT NULL,
        round_number int NOT NULL,
        idempotency_key varchar(128) NOT NULL,
        request_hash varchar(64) NOT NULL,
        notes nvarchar(2000) NULL,
        submitted_by bigint NOT NULL,
        submitted_at datetime2(0) NOT NULL,
        CONSTRAINT uq_review_gate_packages_idempotency UNIQUE (gate_instance_id, idempotency_key),
        CONSTRAINT uq_review_gate_packages_round UNIQUE (gate_instance_id, round_number),
        CONSTRAINT fk_review_gate_packages_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_review_gate_packages_gate FOREIGN KEY (gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT fk_review_gate_packages_submitter FOREIGN KEY (submitted_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_review_gate_packages_round CHECK (round_number > 0)
    );
    CREATE INDEX ix_review_gate_packages_gate ON dbo.review_gate_packages(gate_instance_id, round_number DESC);
END;

IF OBJECT_ID(N'dbo.review_gate_package_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.review_gate_package_items (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_review_gate_package_items PRIMARY KEY,
        package_id bigint NOT NULL,
        requirement_id bigint NOT NULL,
        evidence_id bigint NOT NULL,
        evidence_version int NOT NULL,
        sha256 varchar(64) NOT NULL,
        CONSTRAINT uq_review_gate_package_items_req UNIQUE (package_id, requirement_id),
        CONSTRAINT fk_review_gate_pkg_items_pkg FOREIGN KEY (package_id) REFERENCES dbo.review_gate_packages(id),
        CONSTRAINT fk_review_gate_pkg_items_req FOREIGN KEY (requirement_id) REFERENCES dbo.project_gate_requirements(id),
        CONSTRAINT fk_review_gate_pkg_items_ev FOREIGN KEY (evidence_id) REFERENCES dbo.review_gate_evidence(id),
        CONSTRAINT ck_review_gate_pkg_items_ver CHECK (evidence_version > 0)
    );
    CREATE INDEX ix_review_gate_package_items_evidence ON dbo.review_gate_package_items(evidence_id);
END;

IF OBJECT_ID(N'dbo.review_gate_evidence_verifications', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.review_gate_evidence_verifications', N'package_id') IS NULL
        ALTER TABLE dbo.review_gate_evidence_verifications ADD package_id bigint NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_gate_ev_verifications_package')
        EXEC(N'ALTER TABLE dbo.review_gate_evidence_verifications ADD CONSTRAINT fk_gate_ev_verifications_package FOREIGN KEY (package_id) REFERENCES dbo.review_gate_packages(id);');
END;

IF OBJECT_ID(N'dbo.review_gate_decisions', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.review_gate_decisions', N'package_id') IS NULL
        ALTER TABLE dbo.review_gate_decisions ADD package_id bigint NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_gate_decisions_package')
        EXEC(N'ALTER TABLE dbo.review_gate_decisions ADD CONSTRAINT fk_gate_decisions_package FOREIGN KEY (package_id) REFERENCES dbo.review_gate_packages(id);');
END;

IF OBJECT_ID(N'dbo.file_preview_derivatives', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.file_preview_derivatives (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_file_preview_derivatives PRIMARY KEY,
        file_id bigint NULL,
        gate_evidence_id bigint NULL,
        derivative_type varchar(30) NOT NULL,
        status varchar(20) NOT NULL,
        payload_json nvarchar(max) NULL,
        error_reason nvarchar(500) NULL,
        created_at datetime2(0) NOT NULL,
        updated_at datetime2(0) NOT NULL,
        CONSTRAINT fk_file_preview_deriv_file FOREIGN KEY (file_id) REFERENCES dbo.files(id),
        CONSTRAINT fk_file_preview_deriv_gate_ev FOREIGN KEY (gate_evidence_id) REFERENCES dbo.review_gate_evidence(id),
        CONSTRAINT ck_file_preview_deriv_target CHECK (file_id IS NOT NULL OR gate_evidence_id IS NOT NULL),
        CONSTRAINT ck_file_preview_deriv_type CHECK (derivative_type IN ('OFFICE_TEXT','PPTX_SLIDES','XLSX_GRID','ZIP_TREE','IMAGE_SAFE')),
        CONSTRAINT ck_file_preview_deriv_status CHECK (status IN ('READY','PREVIEW_FAILED'))
    );
    CREATE INDEX ix_file_preview_deriv_file ON dbo.file_preview_derivatives(file_id) WHERE file_id IS NOT NULL;
    CREATE INDEX ix_file_preview_deriv_gate_ev ON dbo.file_preview_derivatives(gate_evidence_id) WHERE gate_evidence_id IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.team_academic_configurations', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.team_academic_configurations', N'track_code') IS NULL
        ALTER TABLE dbo.team_academic_configurations ADD track_code varchar(20) NULL;
    IF COL_LENGTH(N'dbo.team_academic_configurations', N'has_integration_deliverable') IS NULL
        ALTER TABLE dbo.team_academic_configurations ADD has_integration_deliverable bit NOT NULL CONSTRAINT df_team_cfg_has_int DEFAULT 0;
    IF COL_LENGTH(N'dbo.team_academic_configurations', N'mkt_attribution_limits_note') IS NULL
        ALTER TABLE dbo.team_academic_configurations ADD mkt_attribution_limits_note nvarchar(2000) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_team_academic_track' AND parent_object_id = OBJECT_ID(N'dbo.team_academic_configurations'))
        EXEC(N'ALTER TABLE dbo.team_academic_configurations ADD CONSTRAINT ck_team_academic_track CHECK (track_code IS NULL OR track_code IN (''IT_ONLY'',''MKT_ONLY'',''IT_MKT''));');
END;

IF OBJECT_ID(N'dbo.projects', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.projects', N'track_code') IS NULL
        ALTER TABLE dbo.projects ADD track_code varchar(20) NULL;
    IF COL_LENGTH(N'dbo.projects', N'integration_deliverable_summary') IS NULL
        ALTER TABLE dbo.projects ADD integration_deliverable_summary nvarchar(2000) NULL;
    IF COL_LENGTH(N'dbo.projects', N'mkt_attribution_limits') IS NULL
        ALTER TABLE dbo.projects ADD mkt_attribution_limits nvarchar(2000) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_projects_track_code' AND parent_object_id = OBJECT_ID(N'dbo.projects'))
        EXEC(N'ALTER TABLE dbo.projects ADD CONSTRAINT ck_projects_track_code CHECK (track_code IS NULL OR track_code IN (''IT_ONLY'',''MKT_ONLY'',''IT_MKT''));');
END;

IF OBJECT_ID(N'dbo.project_gate_round_scope_decisions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_round_scope_decisions (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_round_scope_decisions PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NOT NULL,
        round_number int NOT NULL,
        scope varchar(30) NOT NULL,
        department_id bigint NULL,
        major_id bigint NULL,
        decision varchar(30) NOT NULL CONSTRAINT df_gate_round_scope_decision DEFAULT 'PENDING',
        notes nvarchar(2000) NULL,
        decided_by bigint NULL,
        decided_at datetime2(0) NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_gate_round_scope_token DEFAULT NEWID(),
        CONSTRAINT uq_gate_round_scope UNIQUE (gate_instance_id, round_number, scope),
        CONSTRAINT fk_gate_round_scope_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_gate_round_scope_gate FOREIGN KEY (gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT fk_gate_round_scope_dept FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_gate_round_scope_major FOREIGN KEY (major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_gate_round_scope_actor FOREIGN KEY (decided_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_gate_round_scope_round CHECK (round_number > 0),
        CONSTRAINT ck_gate_round_scope_decision CHECK (decision IN ('PENDING','PASSED','REVISION_REQUIRED','OVERRIDDEN_PASS'))
    );
    CREATE INDEX ix_gate_round_scope_project ON dbo.project_gate_round_scope_decisions(project_id, gate_instance_id, round_number);
END;

IF OBJECT_ID(N'dbo.workflow_sla_notifications', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.workflow_sla_notifications (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_workflow_sla_notifications PRIMARY KEY,
        entity_type varchar(40) NOT NULL,
        entity_id bigint NOT NULL,
        round_number int NOT NULL CONSTRAINT df_workflow_sla_round DEFAULT 1,
        department_id bigint NOT NULL,
        sla_tier varchar(20) NOT NULL,
        sent_at datetime2(0) NOT NULL,
        CONSTRAINT uq_workflow_sla_dedup UNIQUE (entity_type, entity_id, round_number, department_id, sla_tier),
        CONSTRAINT fk_workflow_sla_dept FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT ck_workflow_sla_entity CHECK (entity_type IN ('PROJECT_REVIEW','REVIEW_GATE')),
        CONSTRAINT ck_workflow_sla_tier CHECK (sla_tier IN ('REMINDER_48H','ESCALATION_72H'))
    );
    CREATE INDEX ix_workflow_sla_lookup ON dbo.workflow_sla_notifications(entity_type, entity_id, sla_tier);
END;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.academic_blueprints', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_blueprints (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_blueprints PRIMARY KEY,
        academic_semester_id bigint NOT NULL,
        track_code varchar(20) NOT NULL,
        code varchar(60) NOT NULL,
        name nvarchar(255) NOT NULL,
        version int NOT NULL CONSTRAINT df_academic_blueprints_version DEFAULT 1,
        status varchar(20) NOT NULL CONSTRAINT df_academic_blueprints_status DEFAULT 'DRAFT',
        lead_department_id bigint NOT NULL,
        participating_department_id bigint NULL,
        period_policy_version_id bigint NULL,
        gate_template_id bigint NULL,
        milestone_template_id bigint NULL,
        rubric_id bigint NULL,
        config_json nvarchar(max) NOT NULL CONSTRAINT df_academic_blueprints_config DEFAULT N'{}',
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_academic_blueprints_token DEFAULT NEWID(),
        created_by bigint NOT NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_academic_blueprints_created_at DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_academic_blueprints_updated_at DEFAULT SYSUTCDATETIME(),
        published_at datetime2(0) NULL,
        CONSTRAINT uq_academic_blueprints_code_ver UNIQUE (academic_semester_id, code, version),
        CONSTRAINT fk_academic_blueprints_semester FOREIGN KEY (academic_semester_id) REFERENCES dbo.academic_semesters(id),
        CONSTRAINT fk_academic_blueprints_lead_dept FOREIGN KEY (lead_department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_academic_blueprints_part_dept FOREIGN KEY (participating_department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_academic_blueprints_gate_tpl FOREIGN KEY (gate_template_id) REFERENCES dbo.review_gate_templates(id),
        CONSTRAINT fk_academic_blueprints_ms_tpl FOREIGN KEY (milestone_template_id) REFERENCES dbo.milestone_templates(id),
        CONSTRAINT fk_academic_blueprints_rubric FOREIGN KEY (rubric_id) REFERENCES dbo.rubrics(id),
        CONSTRAINT fk_academic_blueprints_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_academic_blueprints_track CHECK (track_code IN ('IT_ONLY','MKT_ONLY','IT_MKT')),
        CONSTRAINT ck_academic_blueprints_status CHECK (status IN ('DRAFT','IN_REVIEW','PUBLISHED','RETIRED')),
        CONSTRAINT ck_academic_blueprints_version CHECK (version > 0)
    );
    CREATE INDEX ix_academic_blueprints_semester_track ON dbo.academic_blueprints(academic_semester_id, track_code, status);
END;

IF OBJECT_ID(N'dbo.academic_blueprint_approvals', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.academic_blueprint_approvals (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_academic_blueprint_approvals PRIMARY KEY,
        blueprint_id bigint NOT NULL,
        department_id bigint NOT NULL,
        scope_role varchar(30) NOT NULL,
        decision varchar(20) NOT NULL CONSTRAINT df_blueprint_approvals_decision DEFAULT 'PENDING',
        decided_by bigint NULL,
        decided_at datetime2(0) NULL,
        notes nvarchar(1000) NULL,
        CONSTRAINT uq_academic_blueprint_approvals UNIQUE (blueprint_id, department_id),
        CONSTRAINT fk_blueprint_approvals_bp FOREIGN KEY (blueprint_id) REFERENCES dbo.academic_blueprints(id),
        CONSTRAINT fk_blueprint_approvals_dept FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_blueprint_approvals_actor FOREIGN KEY (decided_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_blueprint_approvals_role CHECK (scope_role IN ('LEAD','PARTICIPATING')),
        CONSTRAINT ck_blueprint_approvals_decision CHECK (decision IN ('PENDING','APPROVED','REJECTED'))
    );
END;

IF OBJECT_ID(N'dbo.project_blueprint_snapshots', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_blueprint_snapshots (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_blueprint_snapshots PRIMARY KEY,
        project_id bigint NOT NULL,
        blueprint_id bigint NOT NULL,
        blueprint_version int NOT NULL,
        snapshot_json nvarchar(max) NOT NULL,
        applied_by bigint NOT NULL,
        applied_at datetime2(0) NOT NULL CONSTRAINT df_project_blueprint_snapshots_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_project_blueprint_snapshots_project UNIQUE (project_id),
        CONSTRAINT fk_project_bp_snap_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_project_bp_snap_bp FOREIGN KEY (blueprint_id) REFERENCES dbo.academic_blueprints(id),
        CONSTRAINT fk_project_bp_snap_actor FOREIGN KEY (applied_by) REFERENCES dbo.users(id)
    );
END;

IF OBJECT_ID(N'dbo.gate_deadline_change_requests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gate_deadline_change_requests (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_gate_deadline_change_requests PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NOT NULL,
        requested_submission_due_at datetime2(0) NOT NULL,
        requested_review_end_at datetime2(0) NOT NULL,
        requested_revision_due_at datetime2(0) NOT NULL,
        reason nvarchar(2000) NOT NULL,
        status varchar(20) NOT NULL CONSTRAINT df_gate_dcr_status DEFAULT 'PENDING',
        requested_by bigint NOT NULL,
        reviewed_by bigint NULL,
        review_notes nvarchar(2000) NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_gate_dcr_created_at DEFAULT SYSUTCDATETIME(),
        reviewed_at datetime2(0) NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_gate_dcr_token DEFAULT NEWID(),
        CONSTRAINT fk_gate_dcr_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_gate_dcr_gate FOREIGN KEY (gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT fk_gate_dcr_requester FOREIGN KEY (requested_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_gate_dcr_reviewer FOREIGN KEY (reviewed_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_gate_dcr_status CHECK (status IN ('PENDING','APPROVED','REJECTED')),
        CONSTRAINT ck_gate_dcr_order CHECK (requested_submission_due_at <= requested_review_end_at AND requested_review_end_at <= requested_revision_due_at)
    );
    CREATE INDEX ix_gate_dcr_project_gate ON dbo.gate_deadline_change_requests(project_id, gate_instance_id, status);
END;

IF COL_LENGTH(N'dbo.project_gate_instances', N'submission_due_at') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD submission_due_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.project_gate_instances', N'review_window_end_at') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD review_window_end_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.project_gate_instances', N'revision_due_at') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD revision_due_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.project_gate_instances', N'offset_rule_json') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD offset_rule_json nvarchar(1000) NULL;

IF COL_LENGTH(N'dbo.milestones', N'template_origin_id') IS NULL
    ALTER TABLE dbo.milestones ADD template_origin_id nvarchar(100) NULL;
IF COL_LENGTH(N'dbo.milestones', N'is_user_customized') IS NULL
    ALTER TABLE dbo.milestones ADD is_user_customized bit NOT NULL CONSTRAINT df_milestones_is_user_customized DEFAULT 0;

IF COL_LENGTH(N'dbo.sprints', N'template_origin_id') IS NULL
    ALTER TABLE dbo.sprints ADD template_origin_id nvarchar(100) NULL;
IF COL_LENGTH(N'dbo.sprints', N'is_user_customized') IS NULL
    ALTER TABLE dbo.sprints ADD is_user_customized bit NOT NULL CONSTRAINT df_sprints_is_user_customized DEFAULT 0;

IF COL_LENGTH(N'dbo.tasks', N'template_origin_id') IS NULL
    ALTER TABLE dbo.tasks ADD template_origin_id nvarchar(100) NULL;
IF COL_LENGTH(N'dbo.tasks', N'is_user_customized') IS NULL
    ALTER TABLE dbo.tasks ADD is_user_customized bit NOT NULL CONSTRAINT df_tasks_is_user_customized DEFAULT 0;
IF COL_LENGTH(N'dbo.tasks', N'is_core_gate_task') IS NULL
    ALTER TABLE dbo.tasks ADD is_core_gate_task bit NOT NULL CONSTRAINT df_tasks_is_core_gate_task DEFAULT 0;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.review_gate_requirements', N'target_cardinality') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD target_cardinality varchar(20) NOT NULL CONSTRAINT df_rgr_target_cardinality DEFAULT 'PROJECT';
IF COL_LENGTH(N'dbo.review_gate_requirements', N'delivery_stage') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD delivery_stage varchar(20) NULL;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'feeds_cold') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD feeds_cold bit NOT NULL CONSTRAINT df_rgr_feeds_cold DEFAULT 0;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'feeds_defense') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD feeds_defense bit NOT NULL CONSTRAINT df_rgr_feeds_defense DEFAULT 0;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'input_kind') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD input_kind varchar(30) NULL;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'template_document_id') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD template_document_id bigint NULL;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'carry_forward_from_code') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD carry_forward_from_code varchar(50) NULL;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'policy_tag') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD policy_tag varchar(60) NULL;
IF COL_LENGTH(N'dbo.review_gate_requirements', N'rubric_criterion_ref') IS NULL
    ALTER TABLE dbo.review_gate_requirements ADD rubric_criterion_ref varchar(50) NULL;

IF COL_LENGTH(N'dbo.project_gate_requirements', N'target_cardinality') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD target_cardinality varchar(20) NOT NULL CONSTRAINT df_pgr_target_cardinality DEFAULT 'PROJECT';
IF COL_LENGTH(N'dbo.project_gate_requirements', N'delivery_stage') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD delivery_stage varchar(20) NULL;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'feeds_cold') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD feeds_cold bit NOT NULL CONSTRAINT df_pgr_feeds_cold DEFAULT 0;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'feeds_defense') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD feeds_defense bit NOT NULL CONSTRAINT df_pgr_feeds_defense DEFAULT 0;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'input_kind') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD input_kind varchar(30) NULL;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'template_document_id') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD template_document_id bigint NULL;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'carry_forward_from_code') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD carry_forward_from_code varchar(50) NULL;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'policy_tag') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD policy_tag varchar(60) NULL;
IF COL_LENGTH(N'dbo.project_gate_requirements', N'rubric_criterion_ref') IS NULL
    ALTER TABLE dbo.project_gate_requirements ADD rubric_criterion_ref varchar(50) NULL;

IF COL_LENGTH(N'dbo.department_document_templates', N'scope') IS NULL
    ALTER TABLE dbo.department_document_templates ADD scope varchar(30) NOT NULL CONSTRAINT df_dept_doc_tpl_scope DEFAULT 'MAJOR_SPECIFIC';

IF COL_LENGTH(N'dbo.final_submission_drafts', N'lock_workflow_status') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD lock_workflow_status varchar(30) NOT NULL CONSTRAINT df_fsd_lock_workflow_status DEFAULT 'OPEN';
IF COL_LENGTH(N'dbo.final_submission_drafts', N'lock_requested_by') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD lock_requested_by bigint NULL;
IF COL_LENGTH(N'dbo.final_submission_drafts', N'lock_requested_at') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD lock_requested_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.final_submission_drafts', N'locked_by_supervisor_id') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD locked_by_supervisor_id bigint NULL;
IF COL_LENGTH(N'dbo.final_submission_drafts', N'force_locked_by') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD force_locked_by bigint NULL;
IF COL_LENGTH(N'dbo.final_submission_drafts', N'force_lock_reason') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD force_lock_reason nvarchar(1000) NULL;

IF COL_LENGTH(N'dbo.final_submissions', N'locked_by_supervisor_id') IS NULL
    ALTER TABLE dbo.final_submissions ADD locked_by_supervisor_id bigint NULL;
IF COL_LENGTH(N'dbo.final_submissions', N'force_locked_by') IS NULL
    ALTER TABLE dbo.final_submissions ADD force_locked_by bigint NULL;
IF COL_LENGTH(N'dbo.final_submissions', N'force_lock_reason') IS NULL
    ALTER TABLE dbo.final_submissions ADD force_lock_reason nvarchar(1000) NULL;
IF COL_LENGTH(N'dbo.final_submissions', N'cold_manifest_sha256') IS NULL
    ALTER TABLE dbo.final_submissions ADD cold_manifest_sha256 char(64) NULL;

IF COL_LENGTH(N'dbo.cold_checklist_items', N'waived_status') IS NULL
    ALTER TABLE dbo.cold_checklist_items ADD waived_status varchar(30) NULL;

IF OBJECT_ID(N'dbo.review_gate_checklist_templates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.review_gate_checklist_templates (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_review_gate_checklist_templates PRIMARY KEY,
        academic_semester_id bigint NOT NULL,
        track_code varchar(20) NOT NULL,
        code varchar(60) NOT NULL,
        name nvarchar(255) NOT NULL,
        version int NOT NULL CONSTRAINT df_rgct_version DEFAULT 1,
        status varchar(20) NOT NULL CONSTRAINT df_rgct_status DEFAULT 'DRAFT',
        lead_department_id bigint NOT NULL,
        items_json nvarchar(max) NOT NULL CONSTRAINT df_rgct_items DEFAULT N'[]',
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_rgct_token DEFAULT NEWID(),
        created_by bigint NOT NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_rgct_created_at DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_rgct_updated_at DEFAULT SYSUTCDATETIME(),
        published_at datetime2(0) NULL,
        CONSTRAINT uq_rgct_code_ver UNIQUE (academic_semester_id, code, version),
        CONSTRAINT fk_rgct_semester FOREIGN KEY (academic_semester_id) REFERENCES dbo.academic_semesters(id),
        CONSTRAINT fk_rgct_dept FOREIGN KEY (lead_department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_rgct_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_rgct_track CHECK (track_code IN ('IT_ONLY','MKT_ONLY','IT_MKT')),
        CONSTRAINT ck_rgct_status CHECK (status IN ('DRAFT','PUBLISHED','RETIRED'))
    );
END;

IF OBJECT_ID(N'dbo.project_gate_checklists', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_checklists (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_checklists PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NOT NULL,
        template_id bigint NULL,
        version int NOT NULL CONSTRAINT df_pgc_version DEFAULT 1,
        status varchar(20) NOT NULL CONSTRAINT df_pgc_status DEFAULT 'DRAFT',
        advisor_recommendation varchar(30) NOT NULL CONSTRAINT df_pgc_adv_rec DEFAULT 'PENDING',
        reviewer_recommendation varchar(30) NOT NULL CONSTRAINT df_pgc_rev_rec DEFAULT 'PENDING',
        review3_consensus_status varchar(30) NOT NULL CONSTRAINT df_pgc_r3_consensus DEFAULT 'PENDING_RECOMMENDATIONS',
        published_by bigint NULL,
        published_at datetime2(0) NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_pgc_token DEFAULT NEWID(),
        created_at datetime2(0) NOT NULL CONSTRAINT df_pgc_created_at DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_pgc_updated_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_pgc_gate_ver UNIQUE (gate_instance_id, version),
        CONSTRAINT fk_pgc_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_pgc_gate FOREIGN KEY (gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT fk_pgc_template FOREIGN KEY (template_id) REFERENCES dbo.review_gate_checklist_templates(id),
        CONSTRAINT fk_pgc_publisher FOREIGN KEY (published_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_pgc_status CHECK (status IN ('DRAFT','PUBLISHED')),
        CONSTRAINT ck_pgc_adv_rec CHECK (advisor_recommendation IN ('PENDING','RECOMMEND_DEFENSE','NOT_RECOMMENDED')),
        CONSTRAINT ck_pgc_rev_rec CHECK (reviewer_recommendation IN ('PENDING','RECOMMEND_DEFENSE','NOT_RECOMMENDED')),
        CONSTRAINT ck_pgc_consensus CHECK (review3_consensus_status IN ('PENDING_RECOMMENDATIONS','AGREE','DISAGREE'))
    );
    CREATE INDEX ix_pgc_project_gate ON dbo.project_gate_checklists(project_id, gate_instance_id, version DESC);
END;

IF OBJECT_ID(N'dbo.project_gate_checklist_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_checklist_items (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_checklist_items PRIMARY KEY,
        checklist_id bigint NOT NULL,
        item_code varchar(50) NOT NULL,
        section nvarchar(150) NOT NULL,
        track_scope varchar(20) NOT NULL,
        major_id bigint NULL,
        condition_tag varchar(40) NOT NULL CONSTRAINT df_pgci_cond DEFAULT 'NONE',
        core_question nvarchar(1000) NOT NULL,
        priority varchar(20) NOT NULL,
        weight decimal(5,2) NOT NULL CONSTRAINT df_pgci_weight DEFAULT 1.00,
        is_applicable bit NOT NULL CONSTRAINT df_pgci_app DEFAULT 1,
        na_reason nvarchar(500) NULL,
        tailored_checkpoints nvarchar(2000) NULL,
        tailored_evidence nvarchar(2000) NULL,
        reviewer_focus_prompt nvarchar(2000) NULL,
        source_ref nvarchar(500) NULL,
        advisory_status varchar(30) NULL,
        advisory_notes nvarchar(2000) NULL,
        advisory_by bigint NULL,
        reviewer_score decimal(3,1) NULL,
        reviewer_notes nvarchar(2000) NULL,
        reviewer_by bigint NULL,
        CONSTRAINT uq_pgci_checklist_code UNIQUE (checklist_id, item_code),
        CONSTRAINT fk_pgci_checklist FOREIGN KEY (checklist_id) REFERENCES dbo.project_gate_checklists(id),
        CONSTRAINT fk_pgci_major FOREIGN KEY (major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_pgci_advisory_by FOREIGN KEY (advisory_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_pgci_reviewer_by FOREIGN KEY (reviewer_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_pgci_track_scope CHECK (track_scope IN ('COMMON','IT','MKT','INTEGRATION')),
        CONSTRAINT ck_pgci_priority CHECK (priority IN ('Mandatory','Recommended','Conditional')),
        CONSTRAINT ck_pgci_weight CHECK (weight > 0),
        CONSTRAINT ck_pgci_rev_score CHECK (reviewer_score IS NULL OR reviewer_score IN (0.0, 0.5, 1.0))
    );
END;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.tasks', N'blocked_since_at') IS NULL
    ALTER TABLE dbo.tasks ADD blocked_since_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.tasks', N'blocker_reason') IS NULL
    ALTER TABLE dbo.tasks ADD blocker_reason nvarchar(1000) NULL;
IF COL_LENGTH(N'dbo.tasks', N'gate_requirement_id') IS NULL
    ALTER TABLE dbo.tasks ADD gate_requirement_id bigint NULL;
IF COL_LENGTH(N'dbo.tasks', N'deleted_at') IS NULL
    ALTER TABLE dbo.tasks ADD deleted_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.tasks', N'deleted_by') IS NULL
    ALTER TABLE dbo.tasks ADD deleted_by bigint NULL;
IF COL_LENGTH(N'dbo.tasks', N'restore_until_at') IS NULL
    ALTER TABLE dbo.tasks ADD restore_until_at datetime2(0) NULL;

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_tasks_gate_requirement')
    EXEC(N'ALTER TABLE dbo.tasks ADD CONSTRAINT fk_tasks_gate_requirement FOREIGN KEY (gate_requirement_id) REFERENCES dbo.project_gate_requirements(id)');
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_tasks_deleted_by')
    EXEC(N'ALTER TABLE dbo.tasks ADD CONSTRAINT fk_tasks_deleted_by FOREIGN KEY (deleted_by) REFERENCES dbo.users(id)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_tasks_active_milestone' AND object_id = OBJECT_ID(N'dbo.tasks'))
    EXEC(N'CREATE INDEX ix_tasks_active_milestone ON dbo.tasks(milestone_id) WHERE deleted_at IS NULL');

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.meeting_decisions', N'superseded_by_decision_id') IS NULL
    ALTER TABLE dbo.meeting_decisions ADD superseded_by_decision_id bigint NULL;

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_meeting_decisions_superseded_by')
    EXEC(N'ALTER TABLE dbo.meeting_decisions ADD CONSTRAINT fk_meeting_decisions_superseded_by FOREIGN KEY (superseded_by_decision_id) REFERENCES dbo.meeting_decisions(id)');

IF COL_LENGTH(N'dbo.tasks', N'task_category') IS NULL
    ALTER TABLE dbo.tasks ADD task_category varchar(60) NULL;
IF COL_LENGTH(N'dbo.tasks', N'discipline_sub_status') IS NULL
    ALTER TABLE dbo.tasks ADD discipline_sub_status varchar(40) NULL;
IF COL_LENGTH(N'dbo.tasks', N'handoff_flag') IS NULL
    ALTER TABLE dbo.tasks ADD handoff_flag varchar(30) NULL;
IF COL_LENGTH(N'dbo.tasks', N'handoff_flagged_at') IS NULL
    ALTER TABLE dbo.tasks ADD handoff_flagged_at datetime2(0) NULL;

IF OBJECT_ID(N'dbo.project_labels', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_labels (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_labels PRIMARY KEY,
        project_id bigint NOT NULL,
        slug varchar(32) NOT NULL,
        name nvarchar(60) NOT NULL,
        color_hex char(7) NOT NULL,
        description nvarchar(200) NULL,
        is_system bit NOT NULL CONSTRAINT df_project_labels_is_system DEFAULT 0,
        created_by bigint NOT NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_project_labels_created_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_project_labels_slug UNIQUE (project_id, slug),
        CONSTRAINT fk_project_labels_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_project_labels_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id)
    );
END;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- PR-P2-B: Optional Admin Defense Room Scheduler (V4 45m/60m, 15m Break, Cold Buffer, Tech Check, Standby Pool)
IF COL_LENGTH(N'dbo.project_periods', N'cold_window_end_at') IS NULL
    ALTER TABLE dbo.project_periods ADD cold_window_end_at datetime2(0) NULL;

IF COL_LENGTH(N'dbo.project_periods', N'defense_buffer_hours') IS NULL
    ALTER TABLE dbo.project_periods ADD defense_buffer_hours int NOT NULL CONSTRAINT df_project_periods_defense_buffer DEFAULT 12;

-- ============================================================================
-- TK-W0-12: Synced core tables & columns from db/changes/ (placed before rooms/tech_checks alter block)
-- ============================================================================
IF COL_LENGTH(N'dbo.projects', N'topic_id') IS NULL
    ALTER TABLE dbo.projects ADD topic_id bigint NULL;
IF COL_LENGTH(N'dbo.projects', N'proposal_source') IS NULL
    ALTER TABLE dbo.projects ADD proposal_source varchar(30) NOT NULL CONSTRAINT df_projects_proposal_source DEFAULT ('STUDENT_PROPOSAL');
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_projects_proposal_source' AND parent_object_id = OBJECT_ID(N'dbo.projects'))
    EXEC(N'ALTER TABLE dbo.projects ADD CONSTRAINT ck_projects_proposal_source CHECK (proposal_source IN (''STUDENT_PROPOSAL'', ''PUBLISHED_TOPIC''));');
IF OBJECT_ID(N'dbo.project_topics', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_projects_topic' AND parent_object_id = OBJECT_ID(N'dbo.projects'))
    EXEC(N'ALTER TABLE dbo.projects ADD CONSTRAINT fk_projects_topic FOREIGN KEY (topic_id) REFERENCES dbo.project_topics(id) ON DELETE NO ACTION ON UPDATE NO ACTION;');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_projects_topic_id' AND object_id = OBJECT_ID(N'dbo.projects'))
    EXEC(N'CREATE NONCLUSTERED INDEX ix_projects_topic_id ON dbo.projects(topic_id) WHERE topic_id IS NOT NULL;');

IF OBJECT_ID(N'dbo.rooms', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.rooms (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        code nvarchar(50) NOT NULL,
        building nvarchar(50) NOT NULL,
        floor int NOT NULL,
        capacity int NOT NULL CONSTRAINT df_room_capacity DEFAULT 40,
        status varchar(20) NOT NULL CONSTRAINT df_room_status DEFAULT 'ACTIVE',
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_room_token DEFAULT NEWID(),
        created_at datetime2(0) NOT NULL CONSTRAINT df_room_created DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_room_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_room_code UNIQUE(code),
        CONSTRAINT ck_room_capacity CHECK(capacity > 0),
        CONSTRAINT ck_room_status CHECK(status IN ('ACTIVE','MAINTENANCE','INACTIVE'))
    );
    CREATE INDEX ix_room_building_floor ON dbo.rooms(building, floor);
END;

IF COL_LENGTH(N'dbo.defense_sessions', N'room_id') IS NULL
    ALTER TABLE dbo.defense_sessions ADD room_id bigint NULL;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_defense_session_room')
    EXEC(N'ALTER TABLE dbo.defense_sessions ADD CONSTRAINT fk_defense_session_room FOREIGN KEY(room_id) REFERENCES dbo.rooms(id)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.defense_sessions') AND name = N'ix_defense_session_room_start')
    EXEC(N'CREATE INDEX ix_defense_session_room_start ON dbo.defense_sessions(room_id, start_at)');

IF COL_LENGTH(N'dbo.defense_committees', N'concurrency_token') IS NULL
    ALTER TABLE dbo.defense_committees ADD concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_defense_committee_token DEFAULT NEWID();
IF COL_LENGTH(N'dbo.defense_committee_members', N'role') IS NULL
    ALTER TABLE dbo.defense_committee_members ADD role varchar(20) NOT NULL CONSTRAINT df_defense_committee_member_role DEFAULT 'MEMBER';

IF OBJECT_ID(N'dbo.defense_schedule_change_requests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_schedule_change_requests (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        defense_session_id bigint NOT NULL,
        requester_id bigint NOT NULL,
        current_room_id bigint NOT NULL,
        current_start_at datetimeoffset(0) NOT NULL,
        current_end_at datetimeoffset(0) NOT NULL,
        desired_room_id bigint NOT NULL,
        desired_start_at datetimeoffset(0) NOT NULL,
        desired_end_at datetimeoffset(0) NOT NULL,
        reason_category varchar(50) NOT NULL,
        reason_details nvarchar(2000) NOT NULL,
        evidence_file_url nvarchar(500) NULL,
        status varchar(30) NOT NULL CONSTRAINT df_defense_change_status DEFAULT 'PENDING',
        reviewer_id bigint NULL,
        review_note nvarchar(2000) NULL,
        reviewed_at datetimeoffset(0) NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_defense_change_token DEFAULT NEWID(),
        created_at datetimeoffset(0) NOT NULL CONSTRAINT df_defense_change_created DEFAULT SYSDATETIMEOFFSET(),
        CONSTRAINT fk_defense_change_session FOREIGN KEY(defense_session_id) REFERENCES dbo.defense_sessions(id),
        CONSTRAINT fk_defense_change_requester FOREIGN KEY(requester_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_defense_change_reviewer FOREIGN KEY(reviewer_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_defense_change_current_room FOREIGN KEY(current_room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT fk_defense_change_desired_room FOREIGN KEY(desired_room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT ck_defense_change_status CHECK(status IN ('PENDING','APPROVED','REJECTED','WITHDRAWN')),
        CONSTRAINT ck_defense_change_reason CHECK(reason_category IN ('ROOM_FACILITY_ISSUE','SCHEDULE_CLASH','SPECIAL_REQUIREMENT','OTHER'))
    );
    CREATE INDEX ix_defense_change_session_status ON dbo.defense_schedule_change_requests(defense_session_id, status);
END;

IF COL_LENGTH(N'dbo.review_gate_assignments', N'session_role') IS NULL
    ALTER TABLE dbo.review_gate_assignments ADD session_role varchar(20) NOT NULL CONSTRAINT DF_gate_assignment_session_role DEFAULT 'MEMBER';

IF OBJECT_ID(N'dbo.gate_session_scripts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gate_session_scripts (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        project_gate_instance_id bigint NOT NULL UNIQUE,
        mode varchar(20) NOT NULL,
        room_id bigint NULL,
        live_kit_room_name nvarchar(100) NULL,
        live_kit_session_id nvarchar(100) NULL,
        scheduled_start_at datetimeoffset(0) NOT NULL,
        scheduled_end_at datetimeoffset(0) NOT NULL,
        actual_start_at datetimeoffset(0) NULL,
        actual_end_at datetimeoffset(0) NULL,
        total_duration_minutes int NULL,
        presences_json nvarchar(max) NOT NULL CONSTRAINT DF_gate_script_presences DEFAULT '[]',
        agenda_stages_json nvarchar(max) NOT NULL CONSTRAINT DF_gate_script_agenda DEFAULT '[]',
        qa_log_json nvarchar(max) NOT NULL CONSTRAINT DF_gate_script_qa DEFAULT '[]',
        remediation_items_json nvarchar(max) NOT NULL CONSTRAINT DF_gate_script_remediation DEFAULT '[]',
        general_notes nvarchar(max) NULL,
        verdict varchar(30) NOT NULL CONSTRAINT DF_gate_script_verdict DEFAULT 'PENDING',
        signed_by_secretary nvarchar(100) NULL,
        signed_by_chair nvarchar(100) NULL,
        published_at datetimeoffset(0) NULL,
        published_by bigint NULL,
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT DF_gate_script_token DEFAULT NEWID(),
        created_at datetimeoffset(0) NOT NULL CONSTRAINT DF_gate_script_created DEFAULT SYSDATETIMEOFFSET(),
        updated_at datetimeoffset(0) NOT NULL CONSTRAINT DF_gate_script_updated DEFAULT SYSDATETIMEOFFSET(),
        CONSTRAINT FK_gate_script_gate FOREIGN KEY(project_gate_instance_id) REFERENCES dbo.project_gate_instances(id),
        CONSTRAINT FK_gate_script_room FOREIGN KEY(room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT FK_gate_script_published_by FOREIGN KEY(published_by) REFERENCES dbo.users(id),
        CONSTRAINT CK_gate_script_mode CHECK (mode IN ('ONLINE','OFFLINE')),
        CONSTRAINT CK_gate_script_mode_target CHECK ((mode='ONLINE' AND live_kit_room_name IS NOT NULL AND room_id IS NULL) OR (mode='OFFLINE' AND room_id IS NOT NULL AND live_kit_room_name IS NULL))
    );
END;

IF OBJECT_ID(N'dbo.project_period_calendars', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_period_calendars (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        project_period_id bigint NOT NULL,
        working_days_of_week int NOT NULL CONSTRAINT df_period_calendar_days DEFAULT 62,
        holidays_json nvarchar(max) NOT NULL CONSTRAINT df_period_calendar_holidays DEFAULT N'[]',
        concurrency_token uniqueidentifier NOT NULL CONSTRAINT df_period_calendar_token DEFAULT NEWID(),
        created_at datetime2(0) NOT NULL CONSTRAINT df_period_calendar_created DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_period_calendar_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_period_calendar_period UNIQUE(project_period_id),
        CONSTRAINT fk_period_calendar_period FOREIGN KEY(project_period_id) REFERENCES dbo.project_periods(id) ON DELETE CASCADE,
        CONSTRAINT ck_period_calendar_days CHECK(working_days_of_week BETWEEN 1 AND 127),
        CONSTRAINT ck_period_calendar_holidays CHECK(ISJSON(holidays_json) = 1)
    );
END;

IF COL_LENGTH(N'dbo.project_gate_instances', N'decision_source') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD decision_source varchar(20) NOT NULL CONSTRAINT DF_project_gate_decision_source DEFAULT 'REVIEW';
IF COL_LENGTH(N'dbo.project_gate_instances', N'overridden_by') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD overridden_by bigint NULL;
IF COL_LENGTH(N'dbo.project_gate_instances', N'overridden_at') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD overridden_at datetime2(0) NULL;
IF COL_LENGTH(N'dbo.project_gate_instances', N'override_reason') IS NULL
    ALTER TABLE dbo.project_gate_instances ADD override_reason nvarchar(2000) NULL;

IF OBJECT_ID(N'dbo.department_specializations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.department_specializations (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_department_specializations PRIMARY KEY,
        department_id bigint NOT NULL,
        major_id bigint NULL,
        code nvarchar(50) NOT NULL,
        name nvarchar(200) NOT NULL,
        description nvarchar(500) NULL,
        is_active bit NOT NULL CONSTRAINT df_department_specializations_is_active DEFAULT 1,
        created_at datetime2(0) NOT NULL CONSTRAINT df_department_specializations_created_at DEFAULT SYSUTCDATETIME(),
        updated_at datetime2(0) NOT NULL CONSTRAINT df_department_specializations_updated_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_department_specializations_dept_code UNIQUE (department_id, code),
        CONSTRAINT fk_department_specializations_department FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_department_specializations_major FOREIGN KEY (major_id) REFERENCES dbo.majors(id)
    );
    CREATE INDEX ix_department_specializations_dept_major ON dbo.department_specializations(department_id, major_id, is_active);
END;

IF COL_LENGTH(N'dbo.users', N'class_code') IS NULL
    ALTER TABLE dbo.users ADD class_code nvarchar(50) NULL;
IF COL_LENGTH(N'dbo.users', N'specialization_id') IS NULL
    ALTER TABLE dbo.users ADD specialization_id bigint NULL;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_users_specialization')
    EXEC(N'ALTER TABLE dbo.users ADD CONSTRAINT fk_users_specialization FOREIGN KEY (specialization_id) REFERENCES dbo.department_specializations(id)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.users') AND name = N'ix_users_department_class_spec')
    EXEC(N'CREATE INDEX ix_users_department_class_spec ON dbo.users(department_id, class_code, specialization_id) WHERE department_id IS NOT NULL');

IF OBJECT_ID(N'dbo.rooms', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.rooms', N'room_cluster_type') IS NULL
        EXEC(N'ALTER TABLE dbo.rooms ADD room_cluster_type varchar(30) NULL');

    IF COL_LENGTH(N'dbo.rooms', N'equipment_tags_json') IS NULL
        EXEC(N'ALTER TABLE dbo.rooms ADD equipment_tags_json nvarchar(1000) NULL');

    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_rooms_cluster_type')
        EXEC(N'ALTER TABLE dbo.rooms ADD CONSTRAINT ck_rooms_cluster_type CHECK (room_cluster_type IS NULL OR room_cluster_type IN (''IT'',''MKT'',''INTERDISCIPLINARY'',''GENERAL''))');
END;

IF COL_LENGTH(N'dbo.defense_sessions', N'schedule_policy_version') IS NULL
    ALTER TABLE dbo.defense_sessions ADD schedule_policy_version varchar(30) NOT NULL CONSTRAINT df_defense_sessions_policy DEFAULT 'LEGACY_75M';

IF COL_LENGTH(N'dbo.defense_sessions', N'slot_duration_minutes') IS NULL
    ALTER TABLE dbo.defense_sessions ADD slot_duration_minutes int NOT NULL CONSTRAINT df_defense_sessions_duration DEFAULT 75;

IF OBJECT_ID(N'dbo.rooms', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.defense_tech_checks', N'U') IS NULL
BEGIN
    EXEC(N'CREATE TABLE dbo.defense_tech_checks (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_defense_tech_checks PRIMARY KEY,
        project_id bigint NOT NULL,
        room_id bigint NOT NULL,
        checked_by bigint NOT NULL,
        status varchar(20) NOT NULL CONSTRAINT df_defense_tech_checks_status DEFAULT ''PENDING'',
        notes nvarchar(1000) NULL,
        checked_at datetime2(0) NOT NULL CONSTRAINT df_defense_tech_checks_checked_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT ck_defense_tech_checks_status CHECK (status IN (''PENDING'',''PASSED'',''FAILED'')),
        CONSTRAINT fk_defense_tech_checks_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_defense_tech_checks_room FOREIGN KEY (room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT fk_defense_tech_checks_checker FOREIGN KEY (checked_by) REFERENCES dbo.users(id)
    )');
END;

IF OBJECT_ID(N'dbo.defense_standby_pool', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_standby_pool (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_defense_standby_pool PRIMARY KEY,
        project_period_id bigint NOT NULL,
        user_id bigint NOT NULL,
        major_id bigint NOT NULL,
        department_id bigint NOT NULL,
        is_available bit NOT NULL CONSTRAINT df_defense_standby_available DEFAULT 1,
        created_at datetime2(0) NOT NULL CONSTRAINT df_defense_standby_created_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_defense_standby_pool_entry UNIQUE (project_period_id, user_id, major_id),
        CONSTRAINT fk_defense_standby_period FOREIGN KEY (project_period_id) REFERENCES dbo.project_periods(id),
        CONSTRAINT fk_defense_standby_user FOREIGN KEY (user_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_defense_standby_major FOREIGN KEY (major_id) REFERENCES dbo.majors(id),
        CONSTRAINT fk_defense_standby_dept FOREIGN KEY (department_id) REFERENCES dbo.departments(id)
    );
END;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- PR-P2-C: All-in-One Hub Pure Core (Spec Vault, Context Chat & Anchored Comments, Internal Heatmap, Health Pulse)
IF COL_LENGTH(N'dbo.deliverable_versions', N'changelog') IS NULL
    ALTER TABLE dbo.deliverable_versions ADD changelog nvarchar(2000) NULL;

IF COL_LENGTH(N'dbo.tasks', N'source_message_id') IS NULL
    ALTER TABLE dbo.tasks ADD source_message_id bigint NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.tasks') AND name = N'ux_tasks_source_message')
    EXEC(N'CREATE UNIQUE INDEX ux_tasks_source_message ON dbo.tasks(source_message_id) WHERE source_message_id IS NOT NULL AND deleted_at IS NULL');

IF COL_LENGTH(N'dbo.meeting_decisions', N'source_message_id') IS NULL
    ALTER TABLE dbo.meeting_decisions ADD source_message_id bigint NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.meeting_decisions') AND name = N'ux_meeting_decisions_source_message')
    EXEC(N'CREATE UNIQUE INDEX ux_meeting_decisions_source_message ON dbo.meeting_decisions(source_message_id) WHERE source_message_id IS NOT NULL');

IF OBJECT_ID(N'dbo.chat_conversations', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.chat_conversations', N'channel_scope') IS NULL
        EXEC(N'ALTER TABLE dbo.chat_conversations ADD channel_scope varchar(30) NULL');

    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_chat_conversations_channel_scope')
        EXEC(N'ALTER TABLE dbo.chat_conversations ADD CONSTRAINT ck_chat_conversations_channel_scope CHECK (channel_scope IS NULL OR channel_scope IN (''GENERAL'',''IT'',''MKT''))');
END;

IF OBJECT_ID(N'dbo.project_pinned_resources', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_pinned_resources (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_pinned_resources PRIMARY KEY,
        project_id bigint NOT NULL,
        resource_type varchar(30) NOT NULL CONSTRAINT df_project_pinned_resources_type DEFAULT 'OTHER',
        title nvarchar(200) NOT NULL,
        url nvarchar(1000) NOT NULL,
        created_by bigint NOT NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_project_pinned_resources_created_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT ck_project_pinned_resources_type CHECK (resource_type IN ('FIGMA','DRIVE','DOC','REPO_LINK','OTHER')),
        CONSTRAINT fk_project_pinned_resources_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_project_pinned_resources_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id)
    );
END;

IF OBJECT_ID(N'dbo.evidence_anchored_comments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.evidence_anchored_comments (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_evidence_anchored_comments PRIMARY KEY,
        project_id bigint NOT NULL,
        gate_instance_id bigint NULL,
        evidence_id bigint NULL,
        anchor_ref nvarchar(200) NOT NULL,
        severity varchar(20) NOT NULL CONSTRAINT df_evidence_anchored_comments_severity DEFAULT 'INFO',
        status varchar(20) NOT NULL CONSTRAINT df_evidence_anchored_comments_status DEFAULT 'OPEN',
        content nvarchar(2000) NOT NULL,
        created_by bigint NOT NULL,
        resolved_by bigint NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_evidence_anchored_comments_created_at DEFAULT SYSUTCDATETIME(),
        resolved_at datetime2(0) NULL,
        CONSTRAINT ck_evidence_anchored_comments_severity CHECK (severity IN ('INFO','WARNING','CRITICAL')),
        CONSTRAINT ck_evidence_anchored_comments_status CHECK (status IN ('OPEN','RESOLVED')),
        CONSTRAINT fk_evidence_anchored_comments_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_evidence_anchored_comments_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT fk_evidence_anchored_comments_resolver FOREIGN KEY (resolved_by) REFERENCES dbo.users(id)
    );
    CREATE INDEX ix_evidence_anchored_comments_gate_status ON dbo.evidence_anchored_comments(project_id, gate_instance_id, status);
END;

IF OBJECT_ID(N'dbo.evidence_rubric_criterion_links', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.evidence_rubric_criterion_links (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_evidence_rubric_criterion_links PRIMARY KEY,
        project_id bigint NOT NULL,
        evidence_id bigint NOT NULL,
        rubric_criterion_id bigint NOT NULL,
        created_by bigint NOT NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_evidence_rubric_criterion_links_created_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_evidence_rubric_criterion_link UNIQUE (evidence_id, rubric_criterion_id),
        CONSTRAINT fk_evidence_rubric_links_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_evidence_rubric_links_criterion FOREIGN KEY (rubric_criterion_id) REFERENCES dbo.rubric_criteria(id),
        CONSTRAINT fk_evidence_rubric_links_creator FOREIGN KEY (created_by) REFERENCES dbo.users(id)
    );
END;

COMMIT TRANSACTION;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.meeting_transcript_segments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.meeting_transcript_segments
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_transcript_segments PRIMARY KEY,
        meeting_id bigint NOT NULL,
        meeting_video_session_id bigint NULL,
        speaker_user_id bigint NULL,
        speaker_name nvarchar(200) NOT NULL,
        language varchar(20) NOT NULL CONSTRAINT df_meeting_transcript_segments_language DEFAULT ('vi-VN'),
        source varchar(24) NOT NULL CONSTRAINT df_meeting_transcript_segments_source DEFAULT ('WEB_SPEECH'),
        content nvarchar(2000) NOT NULL,
        is_highlighted bit NOT NULL CONSTRAINT df_meeting_transcript_segments_highlighted DEFAULT (0),
        client_segment_id varchar(64) NULL,
        spoken_at datetime2(7) NOT NULL CONSTRAINT df_meeting_transcript_segments_spoken_at DEFAULT (SYSUTCDATETIME()),
        created_by bigint NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_meeting_transcript_segments_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_meeting_transcript_segments_meeting FOREIGN KEY (meeting_id) REFERENCES dbo.meetings(id) ON DELETE CASCADE,
        CONSTRAINT fk_meeting_transcript_segments_video_session FOREIGN KEY (meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id),
        CONSTRAINT fk_meeting_transcript_segments_speaker FOREIGN KEY (speaker_user_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_meeting_transcript_segments_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_meeting_transcript_segments_content CHECK (LEN(LTRIM(RTRIM(content))) > 0),
        CONSTRAINT ck_meeting_transcript_segments_speaker_name CHECK (LEN(LTRIM(RTRIM(speaker_name))) > 0),
        CONSTRAINT ck_meeting_transcript_segments_source CHECK (source IN ('WEB_SPEECH', 'AUDIO_STT', 'MANUAL_NOTE'))
    );
    CREATE INDEX ix_meeting_transcript_segments_meeting_spoken
        ON dbo.meeting_transcript_segments(meeting_id, spoken_at, id);
    CREATE UNIQUE INDEX uq_meeting_transcript_segments_client_id
        ON dbo.meeting_transcript_segments(meeting_id, client_segment_id)
        WHERE client_segment_id IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.meeting_ai_insights', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.meeting_ai_insights
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_meeting_ai_insights PRIMARY KEY,
        meeting_id bigint NOT NULL,
        meeting_video_session_id bigint NULL,
        insight_type varchar(32) NOT NULL,
        status varchar(20) NOT NULL,
        model_version nvarchar(120) NULL,
        transcript_segment_count int NOT NULL CONSTRAINT df_meeting_ai_insights_seg_count DEFAULT (0),
        last_segment_id bigint NULL,
        summary_text nvarchar(max) NOT NULL,
        payload_json nvarchar(max) NOT NULL,
        created_by bigint NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_meeting_ai_insights_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_meeting_ai_insights_meeting FOREIGN KEY (meeting_id) REFERENCES dbo.meetings(id) ON DELETE CASCADE,
        CONSTRAINT fk_meeting_ai_insights_video_session FOREIGN KEY (meeting_video_session_id) REFERENCES dbo.meeting_video_sessions(id),
        CONSTRAINT fk_meeting_ai_insights_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_meeting_ai_insights_type CHECK (insight_type IN ('LIVE_PULSE', 'FULL_MINUTES', 'COACH_CHECK')),
        CONSTRAINT ck_meeting_ai_insights_status CHECK (status IN ('COMPLETED', 'FALLBACK'))
    );
    CREATE INDEX ix_meeting_ai_insights_meeting_created
        ON dbo.meeting_ai_insights(meeting_id, created_at DESC, id DESC);
END;

COMMIT TRANSACTION;

GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.ai_copilot_snapshots', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ai_copilot_snapshots
    (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_ai_copilot_snapshots PRIMARY KEY,
        feature_key varchar(48) NOT NULL,
        scope_type varchar(24) NOT NULL,
        scope_id bigint NOT NULL,
        project_id bigint NULL,
        department_id bigint NULL,
        status varchar(20) NOT NULL CONSTRAINT df_ai_copilot_snapshots_status DEFAULT ('COMPLETED'),
        model_version nvarchar(120) NULL,
        headline nvarchar(400) NOT NULL,
        payload_json nvarchar(max) NOT NULL,
        created_by bigint NOT NULL,
        created_at datetime2(7) NOT NULL CONSTRAINT df_ai_copilot_snapshots_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_ai_copilot_snapshots_project FOREIGN KEY (project_id) REFERENCES dbo.projects(id),
        CONSTRAINT fk_ai_copilot_snapshots_department FOREIGN KEY (department_id) REFERENCES dbo.departments(id),
        CONSTRAINT fk_ai_copilot_snapshots_created_by FOREIGN KEY (created_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_ai_copilot_snapshots_status CHECK (status IN ('COMPLETED', 'FALLBACK')),
        CONSTRAINT ck_ai_copilot_snapshots_scope CHECK (scope_type IN ('PROJECT', 'TEAM', 'EVALUATION', 'APPEAL', 'DEPARTMENT', 'SEMESTER', 'GATE_INSTANCE', 'TASK', 'SPRINT'))
    );
    CREATE INDEX ix_ai_copilot_snapshots_lookup
        ON dbo.ai_copilot_snapshots(feature_key, scope_type, scope_id, created_at DESC, id DESC);
    CREATE INDEX ix_ai_copilot_snapshots_project
        ON dbo.ai_copilot_snapshots(project_id, created_at DESC)
        WHERE project_id IS NOT NULL;
END;

COMMIT TRANSACTION;

GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.assistant_conversations', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.assistant_conversations', N'is_pinned') IS NULL
    BEGIN
        ALTER TABLE dbo.assistant_conversations
            ADD is_pinned bit NOT NULL
                CONSTRAINT df_assistant_conversations_is_pinned DEFAULT (0);
    END;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.assistant_conversations')
          AND name = N'ix_assistant_conversations_actor_pin'
    )
    BEGIN
        EXEC(N'CREATE INDEX ix_assistant_conversations_actor_pin
            ON dbo.assistant_conversations(actor_id, project_id, is_pinned DESC, updated_at DESC, id DESC)
            WHERE deleted_at IS NULL;');
    END;
END;

IF OBJECT_ID(N'dbo.academic_knowledge_query_runs', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.academic_knowledge_query_runs', N'feedback_rating') IS NULL
    BEGIN
        ALTER TABLE dbo.academic_knowledge_query_runs
            ADD feedback_rating smallint NULL;
    END;

    IF COL_LENGTH(N'dbo.academic_knowledge_query_runs', N'feedback_note') IS NULL
    BEGIN
        ALTER TABLE dbo.academic_knowledge_query_runs
            ADD feedback_note nvarchar(400) NULL;
    END;

    IF COL_LENGTH(N'dbo.academic_knowledge_query_runs', N'feedback_at') IS NULL
    BEGIN
        ALTER TABLE dbo.academic_knowledge_query_runs
            ADD feedback_at datetime2(7) NULL;
    END;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.academic_knowledge_query_runs')
          AND name = N'ck_academic_knowledge_query_runs_feedback'
    )
    BEGIN
        EXEC(N'ALTER TABLE dbo.academic_knowledge_query_runs
            ADD CONSTRAINT ck_academic_knowledge_query_runs_feedback
                CHECK (feedback_rating IS NULL OR feedback_rating IN (-1, 1));');
    END;
END;

-- Sync 9 migration constraints/indexes into canonical schema.sql for zero-drift parity (TK-W0-12)
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_project_periods_milestone_template_version')
    EXEC(N'ALTER TABLE dbo.project_periods ADD CONSTRAINT fk_project_periods_milestone_template_version FOREIGN KEY (milestone_template_version_id) REFERENCES dbo.milestone_template_versions(id)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.milestone_template_versions') AND name = N'ix_milestone_template_versions_template_status')
    EXEC(N'CREATE INDEX ix_milestone_template_versions_template_status ON dbo.milestone_template_versions(milestone_template_id, status)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.milestone_template_items') AND name = N'ix_milestone_template_items_version_sort')
    EXEC(N'CREATE INDEX ix_milestone_template_items_version_sort ON dbo.milestone_template_items(milestone_template_version_id, sort_order)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.files') AND name = N'ix_files_task_id')
    EXEC(N'CREATE INDEX ix_files_task_id ON dbo.files(task_id) WHERE task_id IS NOT NULL');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.meetings') AND name = N'ix_meetings_video_channel')
    EXEC(N'CREATE INDEX ix_meetings_video_channel ON dbo.meetings(video_channel, status)');
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_review_gate_assignment_revoked_by')
    EXEC(N'ALTER TABLE dbo.review_gate_assignments ADD CONSTRAINT fk_review_gate_assignment_revoked_by FOREIGN KEY(revoked_by) REFERENCES dbo.users(id)');
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_review_gate_assignment_revocation')
    EXEC(N'ALTER TABLE dbo.review_gate_assignments ADD CONSTRAINT ck_review_gate_assignment_revocation CHECK ((status <> ''REVOKED'' AND revoked_at IS NULL AND revoked_by IS NULL AND revocation_reason IS NULL) OR (status = ''REVOKED'' AND revoked_at IS NOT NULL AND revoked_by IS NOT NULL AND LEN(LTRIM(RTRIM(revocation_reason))) > 0))');
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_review_gate_definition_weight')
    EXEC(N'ALTER TABLE dbo.review_gate_definitions ADD CONSTRAINT ck_review_gate_definition_weight CHECK (weight IS NULL OR (weight >= 0 AND weight <= 100))');
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'ck_project_gate_instance_weight')
    EXEC(N'ALTER TABLE dbo.project_gate_instances ADD CONSTRAINT ck_project_gate_instance_weight CHECK (weight IS NULL OR (weight >= 0 AND weight <= 100))');

-- Mark 6 dead industry_* tables as DEPRECATED via SQL Server extended properties (TK-W0-12)
DECLARE @depTables TABLE (tbl sysname);
INSERT INTO @depTables(tbl)
VALUES (N'industry_experts'), (N'industry_invitations'), (N'industry_challenges'),
       (N'industry_assignments'), (N'industry_evidence_shares'), (N'industry_feedback');

DECLARE @tbl sysname;
DECLARE @desc nvarchar(500) = N'DEPRECATED: Out of scope for V4 core; do not reference in new code.';
DECLARE dep_cur CURSOR LOCAL FAST_FORWARD FOR SELECT tbl FROM @depTables;
OPEN dep_cur;
FETCH NEXT FROM dep_cur INTO @tbl;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF OBJECT_ID(N'dbo.' + @tbl, N'U') IS NOT NULL
    BEGIN
        IF EXISTS (
            SELECT 1 FROM sys.extended_properties
            WHERE major_id = OBJECT_ID(N'dbo.' + @tbl) AND minor_id = 0 AND name = N'MS_Description'
        )
            EXEC sys.sp_updateextendedproperty @name = N'MS_Description', @value = @desc,
                @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @tbl;
        ELSE
            EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = @desc,
                @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @tbl;
    END;
    FETCH NEXT FROM dep_cur INTO @tbl;
END;
CLOSE dep_cur;
DEALLOCATE dep_cur;

COMMIT TRANSACTION;
GO

-- TK-W2-06: Per-assignment verification on review_gate_evidence_verifications (additive)
IF OBJECT_ID(N'dbo.review_gate_evidence_verifications', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.review_gate_evidence_verifications', N'requirement_id') IS NULL
        ALTER TABLE dbo.review_gate_evidence_verifications ADD requirement_id BIGINT NULL;
END;
GO

IF OBJECT_ID(N'dbo.review_gate_evidence_verifications', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.review_gate_evidence_verifications', N'requirement_id') IS NOT NULL
BEGIN
    UPDATE v
    SET v.requirement_id = e.requirement_id
    FROM dbo.review_gate_evidence_verifications v
    INNER JOIN dbo.review_gate_evidence e ON e.id = v.evidence_id
    WHERE v.requirement_id IS NULL;

    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys
        WHERE name = N'fk_review_gate_verification_requirement'
          AND parent_object_id = OBJECT_ID(N'dbo.review_gate_evidence_verifications')
    )
        ALTER TABLE dbo.review_gate_evidence_verifications
            ADD CONSTRAINT fk_review_gate_verification_requirement
            FOREIGN KEY (requirement_id) REFERENCES dbo.project_gate_requirements(id);

    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.review_gate_evidence_verifications')
          AND name = N'ix_rg_ev_verify_assign_pkg_req'
    )
        CREATE INDEX ix_rg_ev_verify_assign_pkg_req
            ON dbo.review_gate_evidence_verifications(assignment_id, package_id, requirement_id, id DESC);
END;
GO

-- TK-W2-09: Relax rubric_id / required_evaluators for POL-03 INDIVIDUAL+ON_GOING and allow independent Mentor notes before Primary draft
IF OBJECT_ID(N'dbo.evaluation_scheme_components', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.evaluation_scheme_components')
          AND name = N'rubric_id' AND is_nullable = 0
    )
        ALTER TABLE dbo.evaluation_scheme_components ALTER COLUMN rubric_id BIGINT NULL;

    DECLARE @dropEvalCkSchema NVARCHAR(MAX) = N'';
    SELECT @dropEvalCkSchema += N'ALTER TABLE dbo.evaluation_scheme_components DROP CONSTRAINT ' + QUOTENAME(name) + N';'
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.evaluation_scheme_components')
      AND definition LIKE N'%required_evaluators%'
      AND name <> N'ck_eval_scheme_comp_evaluators';
    IF LEN(@dropEvalCkSchema) > 0 EXEC sp_executesql @dropEvalCkSchema;

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.evaluation_scheme_components')
          AND name = N'ck_eval_scheme_comp_evaluators'
    )
        ALTER TABLE dbo.evaluation_scheme_components
            ADD CONSTRAINT ck_eval_scheme_comp_evaluators
            CHECK (
                (scope = N'INDIVIDUAL' AND stage = 'ON_GOING' AND required_evaluators BETWEEN 0 AND 20)
                OR (required_evaluators BETWEEN 1 AND 20 AND rubric_id IS NOT NULL)
            );
END;
GO

IF OBJECT_ID(N'dbo.gate_individual_process_scores', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.gate_individual_process_scores')
          AND name = N'score' AND is_nullable = 0
    )
        ALTER TABLE dbo.gate_individual_process_scores ALTER COLUMN score DECIMAL(5,2) NULL;

    IF EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.gate_individual_process_scores')
          AND name = N'supervisor_assignment_id' AND is_nullable = 0
    )
        ALTER TABLE dbo.gate_individual_process_scores ALTER COLUMN supervisor_assignment_id BIGINT NULL;

    IF COL_LENGTH(N'dbo.gate_individual_process_scores', N'mentor_note_updated_by') IS NULL
        ALTER TABLE dbo.gate_individual_process_scores ADD mentor_note_updated_by BIGINT NULL;

    IF COL_LENGTH(N'dbo.gate_individual_process_scores', N'mentor_note_updated_at') IS NULL
        ALTER TABLE dbo.gate_individual_process_scores ADD mentor_note_updated_at DATETIME2(0) NULL;
END;
GO

IF OBJECT_ID(N'dbo.gate_individual_process_scores', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys
        WHERE name = N'fk_gate_ind_proc_mentor_note_actor'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_individual_process_scores')
    )
        ALTER TABLE dbo.gate_individual_process_scores
            ADD CONSTRAINT fk_gate_ind_proc_mentor_note_actor
            FOREIGN KEY (mentor_note_updated_by) REFERENCES dbo.users(id);

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE name = N'ck_gate_ind_proc_finalized_fields'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_individual_process_scores')
    )
        ALTER TABLE dbo.gate_individual_process_scores
            ADD CONSTRAINT ck_gate_ind_proc_finalized_fields
            CHECK (status <> 'FINALIZED' OR (score IS NOT NULL AND supervisor_assignment_id IS NOT NULL));
END;
GO

-- Wave 3 (TK-W3-01): Allow Force-Lock after deadline while preserving strict deadline check for normal locks
IF OBJECT_ID(N'dbo.final_submissions', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.final_submissions')
          AND name = N'ck_final_submissions_deadline'
    )
        ALTER TABLE dbo.final_submissions DROP CONSTRAINT ck_final_submissions_deadline;
END;
GO

IF OBJECT_ID(N'dbo.final_submissions', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.final_submissions')
          AND name = N'ck_final_submissions_deadline'
    )
        ALTER TABLE dbo.final_submissions
            ADD CONSTRAINT ck_final_submissions_deadline
            CHECK (submitted_at < deadline OR force_locked_by IS NOT NULL);
END;
GO

-- Wave 4 (TK-W4-02): QD-04 Appeal Scope, combined componentIds, gate amendments, absence revocation audit, WITHDRAWN sync
IF OBJECT_ID(N'dbo.result_appeal_requests', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_appeal_requests')
          AND name = N'ck_appeal_request_status'
          AND definition NOT LIKE N'%WITHDRAWN%'
    )
        ALTER TABLE dbo.result_appeal_requests DROP CONSTRAINT ck_appeal_request_status;

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_appeal_requests')
          AND name = N'ck_appeal_request_status'
    )
        ALTER TABLE dbo.result_appeal_requests
            ADD CONSTRAINT ck_appeal_request_status
            CHECK (status IN ('PENDING','UNDER_REVIEW','ACCEPTED','REJECTED','WITHDRAWN'));

    IF COL_LENGTH(N'dbo.result_appeal_requests', N'appeal_kind') IS NULL
        ALTER TABLE dbo.result_appeal_requests
            ADD appeal_kind VARCHAR(30) NOT NULL CONSTRAINT df_appeal_request_kind DEFAULT 'INDEPENDENT_80';

    IF COL_LENGTH(N'dbo.result_appeal_requests', N'component_ids_json') IS NULL
        ALTER TABLE dbo.result_appeal_requests ADD component_ids_json NVARCHAR(MAX) NULL;

    IF COL_LENGTH(N'dbo.result_appeal_requests', N'supervisor_note') IS NULL
        ALTER TABLE dbo.result_appeal_requests ADD supervisor_note NVARCHAR(2000) NULL;

    IF COL_LENGTH(N'dbo.result_appeal_requests', N'supervisor_responded_by') IS NULL
        ALTER TABLE dbo.result_appeal_requests ADD supervisor_responded_by BIGINT NULL;

    IF COL_LENGTH(N'dbo.result_appeal_requests', N'supervisor_responded_at') IS NULL
        ALTER TABLE dbo.result_appeal_requests ADD supervisor_responded_at DATETIME2(0) NULL;
END;
GO

IF OBJECT_ID(N'dbo.result_appeal_requests', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_appeal_requests')
          AND name = N'ck_appeal_request_kind'
    )
        ALTER TABLE dbo.result_appeal_requests
            ADD CONSTRAINT ck_appeal_request_kind
            CHECK (appeal_kind IN ('INDEPENDENT_80','PROCESS_20_ERRATA','DEFENSE_ABSENT_CONTEST'));

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_appeal_requests')
          AND name = N'ck_appeal_request_component_ids'
    )
        ALTER TABLE dbo.result_appeal_requests
            ADD CONSTRAINT ck_appeal_request_component_ids
            CHECK (component_ids_json IS NULL OR ISJSON(component_ids_json) = 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_appeal_requests')
          AND name = N'fk_appeal_request_supervisor_responder'
    )
        ALTER TABLE dbo.result_appeal_requests
            ADD CONSTRAINT fk_appeal_request_supervisor_responder
            FOREIGN KEY (supervisor_responded_by) REFERENCES dbo.users(id);
END;
GO

IF OBJECT_ID(N'dbo.result_correction_bundles', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.result_correction_bundles', N'absence_override_json') IS NULL
        ALTER TABLE dbo.result_correction_bundles ADD absence_override_json NVARCHAR(MAX) NULL;
END;
GO

IF OBJECT_ID(N'dbo.result_correction_bundles', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.result_correction_bundles')
          AND name = N'ck_correction_bundle_absence_override'
    )
        ALTER TABLE dbo.result_correction_bundles
            ADD CONSTRAINT ck_correction_bundle_absence_override
            CHECK (absence_override_json IS NULL OR ISJSON(absence_override_json) = 1);
END;
GO

IF OBJECT_ID(N'dbo.result_gate_score_amendments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.result_gate_score_amendments (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_result_gate_score_amendments PRIMARY KEY,
        bundle_id BIGINT NOT NULL CONSTRAINT fk_gate_amendment_bundle REFERENCES dbo.result_correction_bundles(id),
        gate_score_id BIGINT NOT NULL CONSTRAINT fk_gate_amendment_score REFERENCES dbo.gate_individual_process_scores(id),
        gate_number INT NOT NULL CONSTRAINT ck_gate_amendment_number CHECK (gate_number BETWEEN 1 AND 3),
        score DECIMAL(5,2) NOT NULL CONSTRAINT ck_gate_amendment_score CHECK (score BETWEEN 0 AND 10),
        reason NVARCHAR(2000) NOT NULL,
        CONSTRAINT uq_gate_amendment_bundle_score UNIQUE (bundle_id, gate_score_id)
    );
END;
GO

IF OBJECT_ID(N'dbo.student_defense_absences', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.student_defense_absences', N'revoked_by') IS NULL
        ALTER TABLE dbo.student_defense_absences ADD revoked_by BIGINT NULL;

    IF COL_LENGTH(N'dbo.student_defense_absences', N'revoked_at') IS NULL
        ALTER TABLE dbo.student_defense_absences ADD revoked_at DATETIME2(0) NULL;

    IF COL_LENGTH(N'dbo.student_defense_absences', N'revoked_reason') IS NULL
        ALTER TABLE dbo.student_defense_absences ADD revoked_reason NVARCHAR(2000) NULL;

    IF COL_LENGTH(N'dbo.student_defense_absences', N'revoked_by_appeal_id') IS NULL
        ALTER TABLE dbo.student_defense_absences ADD revoked_by_appeal_id BIGINT NULL;
END;
GO

IF OBJECT_ID(N'dbo.student_defense_absences', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1 FROM sys.key_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.student_defense_absences')
          AND name = N'uq_student_defense_absence'
    )
        ALTER TABLE dbo.student_defense_absences DROP CONSTRAINT uq_student_defense_absence;

    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.student_defense_absences')
          AND name = N'ux_student_defense_absence_active'
    )
        CREATE UNIQUE INDEX ux_student_defense_absence_active
            ON dbo.student_defense_absences(project_id, student_id)
            WHERE revoked_at IS NULL;

    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys
        WHERE parent_object_id = OBJECT_ID(N'dbo.student_defense_absences')
          AND name = N'fk_student_defense_absence_revoker'
    )
        ALTER TABLE dbo.student_defense_absences
            ADD CONSTRAINT fk_student_defense_absence_revoker
            FOREIGN KEY (revoked_by) REFERENCES dbo.users(id);

    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys
        WHERE parent_object_id = OBJECT_ID(N'dbo.student_defense_absences')
          AND name = N'fk_student_defense_absence_appeal'
    )
        ALTER TABLE dbo.student_defense_absences
            ADD CONSTRAINT fk_student_defense_absence_appeal
            FOREIGN KEY (revoked_by_appeal_id) REFERENCES dbo.result_appeal_requests(id);

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.student_defense_absences')
          AND name = N'ck_student_defense_absence_revocation'
    )
        ALTER TABLE dbo.student_defense_absences
            ADD CONSTRAINT ck_student_defense_absence_revocation
            CHECK ((revoked_at IS NULL AND revoked_by IS NULL AND revoked_reason IS NULL)
                OR (revoked_at IS NOT NULL AND revoked_by IS NOT NULL AND LEN(LTRIM(RTRIM(ISNULL(revoked_reason, N'')))) > 0));
END;
GO

-- Wave 4 (TK-W4-06): Retain and lock DIRECT conversations on ARCHIVED when no other live scope is shared
GO
CREATE OR ALTER TRIGGER dbo.tr_chat_project_close ON dbo.projects AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(status) RETURN;

    UPDATE cm SET retained=1 FROM dbo.chat_membership_intervals cm
    JOIN dbo.chat_conversations c ON c.id=cm.conversation_id JOIN inserted i ON i.id=c.project_id JOIN deleted d ON d.id=i.id
    WHERE cm.left_at IS NULL AND c.kind='PROJECT' AND c.status='OPEN'
        AND i.status IN ('COMPLETED','ARCHIVED','CANCELLED') AND i.status<>d.status
        AND EXISTS(SELECT 1 FROM dbo.chat_scope_members s WHERE s.kind='PROJECT' AND s.scope_id=i.id AND s.user_id=cm.user_id);
    UPDATE c SET status='READ_ONLY',updated_at=SYSUTCDATETIME(),version=version+1
    FROM dbo.chat_conversations c JOIN inserted i ON i.id=c.project_id
    WHERE c.kind='PROJECT' AND c.status='OPEN' AND i.status IN ('COMPLETED','ARCHIVED','CANCELLED');

    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.id=i.id WHERE i.status='ARCHIVED' AND d.status<>'ARCHIVED')
    BEGIN
        DECLARE @archivedDirect TABLE (conversation_id BIGINT PRIMARY KEY);

        INSERT INTO @archivedDirect (conversation_id)
        SELECT DISTINCT c.id
        FROM dbo.chat_conversations c
        JOIN inserted i ON i.status='ARCHIVED'
        JOIN deleted d ON d.id=i.id AND d.status<>'ARCHIVED'
        WHERE c.kind='DIRECT' AND c.status='OPEN'
          AND (
              EXISTS (SELECT 1 FROM dbo.team_members tm WHERE tm.team_id=i.team_id AND tm.user_id=c.first_user_id)
              OR EXISTS (SELECT 1 FROM dbo.supervisor_assignments sa JOIN dbo.supervisor_profiles sp ON sp.id=sa.supervisor_profile_id WHERE sa.project_id=i.id AND sp.user_id=c.first_user_id)
          )
          AND (
              EXISTS (SELECT 1 FROM dbo.team_members tm WHERE tm.team_id=i.team_id AND tm.user_id=c.second_user_id)
              OR EXISTS (SELECT 1 FROM dbo.supervisor_assignments sa JOIN dbo.supervisor_profiles sp ON sp.id=sa.supervisor_profile_id WHERE sa.project_id=i.id AND sp.user_id=c.second_user_id)
          )
          AND NOT EXISTS (
              SELECT 1
              FROM dbo.chat_scope_members s1
              JOIN dbo.chat_scope_members s2 ON s2.kind=s1.kind AND s2.scope_id=s1.scope_id
              WHERE s1.user_id=c.first_user_id AND s2.user_id=c.second_user_id
                AND (
                    (s1.kind='PROJECT' AND EXISTS (
                        SELECT 1 FROM dbo.projects p
                        WHERE p.id=s1.scope_id AND p.status NOT IN ('COMPLETED','ARCHIVED','CANCELLED')
                    ))
                    OR
                    (s1.kind='TEAM' AND s1.scope_id<>i.team_id AND EXISTS (
                        SELECT 1 FROM dbo.teams t
                        WHERE t.id=s1.scope_id AND t.status NOT IN ('DISBANDED','CLOSED','ARCHIVED')
                          AND NOT EXISTS (SELECT 1 FROM dbo.projects tp WHERE tp.team_id=t.id AND tp.status IN ('ARCHIVED','CANCELLED'))
                    ))
                )
          );

        IF EXISTS (SELECT 1 FROM @archivedDirect)
        BEGIN
            UPDATE cm SET retained=1
            FROM dbo.chat_membership_intervals cm
            JOIN @archivedDirect ad ON ad.conversation_id=cm.conversation_id
            WHERE cm.left_at IS NULL;

            UPDATE c SET status='READ_ONLY', updated_at=SYSUTCDATETIME(), version=version+1
            FROM dbo.chat_conversations c
            JOIN @archivedDirect ad ON ad.conversation_id=c.id
            WHERE c.status='OPEN';
        END;
    END;
END;
GO

-- Wave 4 (TK-W4-07): Immutability SQL triggers on 4 finalized/published score tables
GO
CREATE OR ALTER TRIGGER dbo.tr_immutable_evaluation_finalizations
ON dbo.evaluation_finalizations
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51009, N'Immutable score table dbo.evaluation_finalizations cannot be updated or deleted.', 1;
END;
GO

CREATE OR ALTER TRIGGER dbo.tr_immutable_project_results
ON dbo.project_results
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51009, N'Immutable score table dbo.project_results cannot be updated or deleted.', 1;
END;
GO

CREATE OR ALTER TRIGGER dbo.tr_immutable_student_results
ON dbo.student_results
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51009, N'Immutable score table dbo.student_results cannot be updated or deleted.', 1;
END;
GO

CREATE OR ALTER TRIGGER dbo.tr_immutable_result_revisions
ON dbo.result_revisions
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51009, N'Immutable score table dbo.result_revisions cannot be updated or deleted.', 1;
END;
GO

-- Bootstrap source: 20261129_ai_hybrid_rag_and_mlops.sql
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

-- Bootstrap source: 20261218_user_device_tokens.sql
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.user_device_tokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.user_device_tokens (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_user_device_tokens PRIMARY KEY,
        user_id BIGINT NOT NULL,
        device_id VARCHAR(128) NOT NULL,
        platform VARCHAR(16) NOT NULL,
        token NVARCHAR(512) NOT NULL,
        app_version VARCHAR(32) NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_user_device_tokens_created_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_user_device_tokens_updated_at DEFAULT SYSUTCDATETIME(),
        revoked_at DATETIME2(0) NULL,
        CONSTRAINT fk_user_device_tokens_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE,
        CONSTRAINT ck_user_device_tokens_platform CHECK (platform IN ('ANDROID', 'IOS', 'WEB'))
    );

    CREATE UNIQUE INDEX uq_user_device_tokens_user_device
        ON dbo.user_device_tokens (user_id, device_id);

    CREATE INDEX ix_user_device_tokens_token
        ON dbo.user_device_tokens (token)
        WHERE revoked_at IS NULL;

    CREATE INDEX ix_user_device_tokens_user_active
        ON dbo.user_device_tokens (user_id, revoked_at);
END
GO

-- Bootstrap source: 20261219_project_gate_checklist_item_reviews.sql
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRANSACTION;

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

COMMIT TRANSACTION;
GO

-- 20261220_add_campus_3d_map.sql: Optional FPT Da Nang 3D Campus Map additive tables (non-blocking)
IF OBJECT_ID(N'dbo.campus_room_spatials', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.campus_room_spatials (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        room_id bigint NULL,
        room_code nvarchar(50) NOT NULL,
        building_code varchar(30) NOT NULL,
        floor_number int NOT NULL,
        room_type varchar(30) NOT NULL CONSTRAINT df_campus_spatial_type DEFAULT 'classroom',
        pos_x float NOT NULL DEFAULT 0,
        pos_y float NOT NULL DEFAULT 0,
        pos_z float NOT NULL DEFAULT 0,
        width float NOT NULL DEFAULT 5.4,
        depth float NOT NULL DEFAULT 5.8,
        height float NOT NULL DEFAULT 3.1,
        rotation_y float NOT NULL DEFAULT 0,
        door_x float NOT NULL DEFAULT 0,
        door_z float NOT NULL DEFAULT 0,
        model_asset_code varchar(50) NULL,
        verification_status varchar(30) NOT NULL CONSTRAINT df_campus_spatial_ver DEFAULT 'demo',
        source_reference nvarchar(300) NOT NULL CONSTRAINT df_campus_spatial_src DEFAULT N'FPT Da Nang 3D Campus Spatial Catalog',
        draft_json nvarchar(max) NULL,
        version int NOT NULL CONSTRAINT df_campus_spatial_ver_num DEFAULT 1,
        updated_by bigint NULL,
        updated_at datetime2(0) NOT NULL CONSTRAINT df_campus_spatial_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_campus_spatial_code UNIQUE (room_code),
        CONSTRAINT fk_campus_spatial_room FOREIGN KEY (room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT fk_campus_spatial_user FOREIGN KEY (updated_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_campus_spatial_ver CHECK (verification_status IN ('verified','design_reference','demo','missing'))
    );
    CREATE INDEX ix_campus_spatial_bldg_floor ON dbo.campus_room_spatials(building_code, floor_number);
    CREATE UNIQUE INDEX ux_campus_spatial_room_id ON dbo.campus_room_spatials(room_id) WHERE room_id IS NOT NULL;
END;
GO

IF OBJECT_ID(N'dbo.campus_room_equipments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.campus_room_equipments (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        room_code nvarchar(50) NOT NULL,
        room_id bigint NULL,
        name nvarchar(200) NOT NULL,
        category varchar(40) NOT NULL CONSTRAINT df_campus_eq_cat DEFAULT 'GENERAL',
        quantity int NOT NULL CONSTRAINT df_campus_eq_qty DEFAULT 1,
        status varchar(20) NOT NULL CONSTRAINT df_campus_eq_status DEFAULT 'WORKING',
        notes nvarchar(1000) NOT NULL CONSTRAINT df_campus_eq_notes DEFAULT N'',
        reported_by bigint NULL,
        last_checked_at datetime2(0) NULL,
        updated_at datetime2(0) NOT NULL CONSTRAINT df_campus_eq_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_campus_eq_room FOREIGN KEY (room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT fk_campus_eq_user FOREIGN KEY (reported_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_campus_eq_qty CHECK (quantity > 0),
        CONSTRAINT ck_campus_eq_status CHECK (status IN ('WORKING','MAINTENANCE','BROKEN'))
    );
    CREATE INDEX ix_campus_eq_room_code ON dbo.campus_room_equipments(room_code);
END;
GO

IF OBJECT_ID(N'dbo.campus_room_images', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.campus_room_images (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        room_code nvarchar(50) NOT NULL,
        room_id bigint NULL,
        url nvarchar(500) NOT NULL,
        caption nvarchar(300) NOT NULL CONSTRAINT df_campus_img_caption DEFAULT N'',
        camera_angle varchar(40) NOT NULL CONSTRAINT df_campus_img_angle DEFAULT 'front',
        source_reference nvarchar(300) NOT NULL CONSTRAINT df_campus_img_src DEFAULT N'Campus Survey',
        verification_status varchar(30) NOT NULL CONSTRAINT df_campus_img_ver DEFAULT 'demo',
        is_360_equirectangular bit NOT NULL CONSTRAINT df_campus_img_360 DEFAULT 0,
        uploaded_by bigint NULL,
        created_at datetime2(0) NOT NULL CONSTRAINT df_campus_img_created DEFAULT SYSUTCDATETIME(),
        CONSTRAINT fk_campus_img_room FOREIGN KEY (room_id) REFERENCES dbo.rooms(id),
        CONSTRAINT fk_campus_img_user FOREIGN KEY (uploaded_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_campus_img_ver CHECK (verification_status IN ('verified','design_reference','demo','missing'))
    );
    CREATE INDEX ix_campus_img_room_code ON dbo.campus_room_images(room_code);
END;
GO

IF OBJECT_ID(N'dbo.campus_session_attendances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.campus_session_attendances (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        session_kind varchar(20) NOT NULL,
        session_id bigint NOT NULL,
        room_code nvarchar(50) NOT NULL,
        user_id bigint NOT NULL,
        attendee_type varchar(30) NOT NULL,
        status varchar(20) NOT NULL CONSTRAINT df_campus_att_status DEFAULT 'PENDING',
        note nvarchar(500) NOT NULL CONSTRAINT df_campus_att_note DEFAULT N'',
        checked_in_at datetime2(0) NULL,
        checked_in_by bigint NULL,
        updated_at datetime2(0) NOT NULL CONSTRAINT df_campus_att_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_campus_att_session_user UNIQUE (session_kind, session_id, user_id),
        CONSTRAINT fk_campus_att_user FOREIGN KEY (user_id) REFERENCES dbo.users(id),
        CONSTRAINT fk_campus_att_actor FOREIGN KEY (checked_in_by) REFERENCES dbo.users(id),
        CONSTRAINT ck_campus_att_kind CHECK (session_kind IN ('DEFENSE','GATE3')),
        CONSTRAINT ck_campus_att_type CHECK (attendee_type IN ('STUDENT','COUNCIL_MEMBER','REVIEWER','SUPERVISOR')),
        CONSTRAINT ck_campus_att_status CHECK (status IN ('PENDING','PRESENT','LATE','ABSENT','EXCUSED'))
    );
    CREATE INDEX ix_campus_att_session ON dbo.campus_session_attendances(session_kind, session_id);
END;
GO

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
GO

-- Bootstrap source: 20261223_gate_session_script_meeting_link.sql
-- Online Review Gate (G1-G3) auto-scheduling: link gate_session_scripts to meetings (LiveKit video rooms)
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.gate_session_scripts', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.gate_session_scripts', N'meeting_id') IS NULL
    BEGIN
        ALTER TABLE dbo.gate_session_scripts ADD meeting_id BIGINT NULL;
    END;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.foreign_keys
        WHERE name = N'FK_gate_script_meeting'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        EXEC(N'ALTER TABLE dbo.gate_session_scripts ADD CONSTRAINT FK_gate_script_meeting FOREIGN KEY (meeting_id) REFERENCES dbo.meetings(id) ON DELETE NO ACTION');
    END;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE name = N'UX_gate_session_scripts_meeting_id'
          AND object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_gate_session_scripts_meeting_id ON dbo.gate_session_scripts(meeting_id) WHERE meeting_id IS NOT NULL');
    END;

    IF EXISTS (
        SELECT 1
        FROM sys.check_constraints
        WHERE name = N'CK_gate_script_mode_target'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        ALTER TABLE dbo.gate_session_scripts DROP CONSTRAINT CK_gate_script_mode_target;
    END;

    EXEC(N'ALTER TABLE dbo.gate_session_scripts WITH CHECK ADD CONSTRAINT CK_gate_script_mode_target CHECK ((mode = ''ONLINE'' AND (live_kit_room_name IS NOT NULL OR meeting_id IS NOT NULL) AND room_id IS NULL) OR (mode = ''OFFLINE'' AND room_id IS NOT NULL AND live_kit_room_name IS NULL))');
END;

COMMIT TRANSACTION;
GO

-- Bootstrap source: 20261224_v52_business_core_and_box_voting.sql
-- AI-PMS V5.2 Business Core & Champion Box Voting (100% Additive, Idempotent, Zero DROP TABLE)
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO
BEGIN TRANSACTION;

-- 1. external_portal_configs (FLM / EDUNEXT / FAP)
IF OBJECT_ID(N'dbo.external_portal_configs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.external_portal_configs (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_external_portal_configs PRIMARY KEY,
        organization_id BIGINT NOT NULL CONSTRAINT fk_ext_portal_org REFERENCES dbo.organizations(id),
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_ext_portal_sem REFERENCES dbo.academic_semesters(id),
        department_id BIGINT NULL CONSTRAINT fk_ext_portal_dept REFERENCES dbo.departments(id),
        major_id BIGINT NULL CONSTRAINT fk_ext_portal_major REFERENCES dbo.majors(id),
        portal_type NVARCHAR(24) NOT NULL CONSTRAINT ck_ext_portal_type CHECK (portal_type IN (N'FLM', N'EDUNEXT', N'FAP')),
        url NVARCHAR(500) NOT NULL,
        label NVARCHAR(200) NULL,
        updated_by BIGINT NOT NULL CONSTRAINT fk_ext_portal_user REFERENCES dbo.users(id),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_ext_portal_updated_at DEFAULT SYSUTCDATETIME(),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_ext_portal_token DEFAULT NEWID()
    );
    CREATE UNIQUE INDEX uq_ext_portal_scope ON dbo.external_portal_configs(organization_id, academic_semester_id, portal_type, department_id, major_id);
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.external_portal_configs') AND name = N'uq_ext_portal_scope')
    CREATE UNIQUE INDEX uq_ext_portal_scope ON dbo.external_portal_configs(organization_id, academic_semester_id, portal_type, department_id, major_id);

-- 2. projects.defense_eligibility*
IF COL_LENGTH(N'dbo.projects', N'defense_eligibility') IS NULL
    ALTER TABLE dbo.projects ADD defense_eligibility NVARCHAR(24) NOT NULL CONSTRAINT df_projects_defense_eligibility DEFAULT N'PENDING';
IF COL_LENGTH(N'dbo.projects', N'defense_eligibility_note') IS NULL
    ALTER TABLE dbo.projects ADD defense_eligibility_note NVARCHAR(500) NULL;
IF COL_LENGTH(N'dbo.projects', N'defense_eligibility_updated_at') IS NULL
    ALTER TABLE dbo.projects ADD defense_eligibility_updated_at DATETIME2(0) NULL;

-- 3. project_gate_review_sessions (Stage 1-2-3 unified Online/Offline review schedule)
IF OBJECT_ID(N'dbo.project_gate_review_sessions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_gate_review_sessions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_gate_review_sessions PRIMARY KEY,
        gate_instance_id BIGINT NOT NULL CONSTRAINT fk_pgrs_gate REFERENCES dbo.project_gate_instances(id),
        mode NVARCHAR(16) NOT NULL CONSTRAINT ck_pgrs_mode CHECK (mode IN (N'ONLINE', N'OFFLINE')),
        scheduled_start_at DATETIME2(0) NOT NULL,
        scheduled_end_at DATETIME2(0) NOT NULL,
        room_id BIGINT NULL,
        room_code NVARCHAR(80) NULL,
        meeting_url NVARCHAR(500) NULL,
        status NVARCHAR(24) NOT NULL CONSTRAINT df_pgrs_status DEFAULT N'DRAFT',
        published_at DATETIME2(0) NULL,
        published_by BIGINT NULL CONSTRAINT fk_pgrs_pub_by REFERENCES dbo.users(id),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_pgrs_token DEFAULT NEWID(),
        CONSTRAINT ck_pgrs_window CHECK (scheduled_start_at < scheduled_end_at)
    );
    CREATE INDEX ix_pgrs_gate ON dbo.project_gate_review_sessions(gate_instance_id, status);
    CREATE INDEX ix_pgrs_time ON dbo.project_gate_review_sessions(scheduled_start_at, scheduled_end_at);
END;

-- 4. peer_evaluation_rounds (Champion Box Voting + Override + Exempt)
IF COL_LENGTH(N'dbo.peer_evaluation_rounds', N'trigger_stage') IS NULL
    ALTER TABLE dbo.peer_evaluation_rounds ADD trigger_stage NVARCHAR(32) NOT NULL CONSTRAINT df_peer_rounds_trigger_stage DEFAULT N'MILESTONE_4';
IF COL_LENGTH(N'dbo.peer_evaluation_rounds', N'voting_mode') IS NULL
    ALTER TABLE dbo.peer_evaluation_rounds ADD voting_mode NVARCHAR(32) NOT NULL CONSTRAINT df_peer_rounds_voting_mode DEFAULT N'BOX_CONSTANT_SUM_100';
IF COL_LENGTH(N'dbo.peer_evaluation_rounds', N'override_close_reason') IS NULL
    ALTER TABLE dbo.peer_evaluation_rounds ADD override_close_reason NVARCHAR(500) NULL;

-- Widen peer_evaluation_rounds.status to VARCHAR(30) & allow CLOSED_BY_OVERRIDE / EXEMPT
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.peer_evaluation_rounds') AND name = N'ck_peer_round_status')
    ALTER TABLE dbo.peer_evaluation_rounds DROP CONSTRAINT ck_peer_round_status;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.peer_evaluation_rounds') AND name = N'ck_peer_round_closed')
    ALTER TABLE dbo.peer_evaluation_rounds DROP CONSTRAINT ck_peer_round_closed;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.peer_evaluation_rounds') AND name = N'ux_peer_round_open')
    DROP INDEX ux_peer_round_open ON dbo.peer_evaluation_rounds;
ALTER TABLE dbo.peer_evaluation_rounds ALTER COLUMN status VARCHAR(30) NOT NULL;
ALTER TABLE dbo.peer_evaluation_rounds ADD CONSTRAINT ck_peer_round_status CHECK (status IN ('OPEN', 'CLOSED', 'CLOSED_BY_OVERRIDE', 'EXEMPT'));
ALTER TABLE dbo.peer_evaluation_rounds ADD CONSTRAINT ck_peer_round_closed CHECK ((status = 'OPEN' AND closed_at IS NULL) OR (status IN ('CLOSED', 'CLOSED_BY_OVERRIDE', 'EXEMPT') AND closed_at IS NOT NULL));
CREATE UNIQUE INDEX ux_peer_round_open ON dbo.peer_evaluation_rounds(project_id) WHERE status = 'OPEN';

-- 5. peer_round_members (withdrawal waive anti-deadlock)
IF COL_LENGTH(N'dbo.peer_round_members', N'is_waived') IS NULL
    ALTER TABLE dbo.peer_round_members ADD is_waived BIT NOT NULL CONSTRAINT df_peer_round_members_waived DEFAULT 0;
IF COL_LENGTH(N'dbo.peer_round_members', N'waived_at') IS NULL
    ALTER TABLE dbo.peer_round_members ADD waived_at DATETIME2(0) NULL;

-- 6. peer_submission_items (Box Voting 100pts + 3 axes + Champion flag)
IF COL_LENGTH(N'dbo.peer_submission_items', N'allocation_points') IS NULL
    ALTER TABLE dbo.peer_submission_items ADD allocation_points INT NULL;
IF COL_LENGTH(N'dbo.peer_submission_items', N'schedule_score') IS NULL
    ALTER TABLE dbo.peer_submission_items ADD schedule_score TINYINT NULL;
IF COL_LENGTH(N'dbo.peer_submission_items', N'quality_score') IS NULL
    ALTER TABLE dbo.peer_submission_items ADD quality_score TINYINT NULL;
IF COL_LENGTH(N'dbo.peer_submission_items', N'collab_score') IS NULL
    ALTER TABLE dbo.peer_submission_items ADD collab_score TINYINT NULL;
IF COL_LENGTH(N'dbo.peer_submission_items', N'is_champion_vote') IS NULL
    ALTER TABLE dbo.peer_submission_items ADD is_champion_vote BIT NOT NULL CONSTRAINT df_peer_items_champion DEFAULT 0;

-- 7. final_submission_drafts.submission_cycle
IF COL_LENGTH(N'dbo.final_submission_drafts', N'submission_cycle') IS NULL
    ALTER TABLE dbo.final_submission_drafts ADD submission_cycle INT NOT NULL CONSTRAINT df_fsd_submission_cycle DEFAULT 0;

-- 8. final_submission_draft_reviews (Mentor MKT Check-Return loop)
IF OBJECT_ID(N'dbo.final_submission_draft_reviews', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.final_submission_draft_reviews (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_final_submission_draft_reviews PRIMARY KEY,
        draft_id BIGINT NOT NULL CONSTRAINT fk_fsdr_draft REFERENCES dbo.final_submission_drafts(id),
        submission_cycle INT NOT NULL,
        supervisor_assignment_id BIGINT NOT NULL CONSTRAINT fk_fsdr_sup_assign REFERENCES dbo.supervisor_assignments(id),
        reviewer_user_id BIGINT NOT NULL CONSTRAINT fk_fsdr_reviewer REFERENCES dbo.users(id),
        major_id BIGINT NULL CONSTRAINT fk_fsdr_major REFERENCES dbo.majors(id),
        decision NVARCHAR(24) NOT NULL CONSTRAINT ck_fsdr_decision CHECK (decision IN (N'PENDING', N'APPROVED', N'RETURNED')),
        feedback_notes NVARCHAR(2000) NULL,
        reviewed_at DATETIME2(0) NULL,
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_fsdr_token DEFAULT NEWID()
    );
    CREATE INDEX ix_fsdr_draft_cycle ON dbo.final_submission_draft_reviews(draft_id, submission_cycle);
    CREATE INDEX ix_fsdr_reviewer ON dbo.final_submission_draft_reviews(reviewer_user_id, decision);
END;

-- 9. final_submissions (EduNext receipt tracking)
IF COL_LENGTH(N'dbo.final_submissions', N'edunext_submission_url') IS NULL
    ALTER TABLE dbo.final_submissions ADD edunext_submission_url NVARCHAR(500) NULL;
IF COL_LENGTH(N'dbo.final_submissions', N'edunext_receipt_code') IS NULL
    ALTER TABLE dbo.final_submissions ADD edunext_receipt_code NVARCHAR(120) NULL;
IF COL_LENGTH(N'dbo.final_submissions', N'edunext_submitted_at') IS NULL
    ALTER TABLE dbo.final_submissions ADD edunext_submitted_at DATETIME2(0) NULL;

-- 10. Multi-Council Proposal & Lecturer Availability (4 tables)
IF OBJECT_ID(N'dbo.lecturer_availability_blocks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lecturer_availability_blocks (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_lecturer_availability_blocks PRIMARY KEY,
        lecturer_user_id BIGINT NOT NULL CONSTRAINT fk_lab_user REFERENCES dbo.users(id),
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_lab_sem REFERENCES dbo.academic_semesters(id),
        start_at DATETIME2(0) NOT NULL,
        end_at DATETIME2(0) NOT NULL,
        reason NVARCHAR(300) NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_lab_created DEFAULT SYSUTCDATETIME(),
        CONSTRAINT ck_lab_window CHECK (start_at < end_at)
    );
    CREATE INDEX ix_lab_user_sem ON dbo.lecturer_availability_blocks(lecturer_user_id, academic_semester_id, start_at);
END;

IF OBJECT_ID(N'dbo.defense_council_proposals', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_proposals (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_defense_council_proposals PRIMARY KEY,
        academic_semester_id BIGINT NOT NULL CONSTRAINT fk_dcp_sem REFERENCES dbo.academic_semesters(id),
        lead_department_id BIGINT NOT NULL CONSTRAINT fk_dcp_dept REFERENCES dbo.departments(id),
        council_code NVARCHAR(60) NOT NULL,
        name NVARCHAR(200) NOT NULL,
        defense_round NVARCHAR(24) NOT NULL CONSTRAINT df_dcp_round DEFAULT N'MAIN',
        scheduled_start_at DATETIME2(0) NULL,
        scheduled_end_at DATETIME2(0) NULL,
        room_id BIGINT NULL,
        room_code NVARCHAR(80) NULL,
        status NVARCHAR(24) NOT NULL CONSTRAINT df_dcp_status DEFAULT N'DRAFT',
        created_by BIGINT NOT NULL CONSTRAINT fk_dcp_created_by REFERENCES dbo.users(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_dcp_created_at DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_dcp_updated_at DEFAULT SYSUTCDATETIME(),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_dcp_token DEFAULT NEWID(),
        CONSTRAINT ck_dcp_round CHECK (defense_round IN (N'MAIN', N'SECOND_DEFENSE')),
        CONSTRAINT ck_dcp_status CHECK (status IN (N'DRAFT', N'CONFLICT_FREE', N'HAS_CONFLICTS', N'EXPORTED')),
        CONSTRAINT ck_dcp_window CHECK (scheduled_start_at IS NULL OR scheduled_end_at IS NULL OR scheduled_start_at < scheduled_end_at),
        CONSTRAINT uq_dcp_sem_code UNIQUE (academic_semester_id, council_code)
    );
    CREATE INDEX ix_dcp_sem_dept ON dbo.defense_council_proposals(academic_semester_id, lead_department_id);
END;

-- 11. project_action_items.meeting_action_item_id (canonical ID link for meeting action items)
IF OBJECT_ID(N'dbo.project_action_items', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.project_action_items', N'meeting_action_item_id') IS NULL
    ALTER TABLE dbo.project_action_items ADD meeting_action_item_id BIGINT NULL;
IF OBJECT_ID(N'dbo.project_action_items', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.meeting_action_items', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'fk_project_action_items_meeting_action' AND parent_object_id = OBJECT_ID(N'dbo.project_action_items'))
    EXEC(N'ALTER TABLE dbo.project_action_items ADD CONSTRAINT fk_project_action_items_meeting_action FOREIGN KEY (meeting_action_item_id) REFERENCES dbo.meeting_action_items(id)');
IF OBJECT_ID(N'dbo.project_action_items', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ux_project_action_items_meeting_action' AND object_id = OBJECT_ID(N'dbo.project_action_items'))
    EXEC(N'CREATE UNIQUE INDEX ux_project_action_items_meeting_action ON dbo.project_action_items(meeting_action_item_id) WHERE meeting_action_item_id IS NOT NULL');

IF OBJECT_ID(N'dbo.defense_council_proposal_members', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_proposal_members (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_dcp_members PRIMARY KEY,
        proposal_id BIGINT NOT NULL CONSTRAINT fk_dcpm_proposal REFERENCES dbo.defense_council_proposals(id),
        lecturer_user_id BIGINT NOT NULL CONSTRAINT fk_dcpm_user REFERENCES dbo.users(id),
        department_id BIGINT NOT NULL CONSTRAINT fk_dcpm_dept REFERENCES dbo.departments(id),
        major_id BIGINT NULL CONSTRAINT fk_dcpm_major REFERENCES dbo.majors(id),
        role_code NVARCHAR(32) NOT NULL CONSTRAINT df_dcpm_role DEFAULT N'MEMBER',
        nominated_by BIGINT NOT NULL CONSTRAINT fk_dcpm_nom_by REFERENCES dbo.users(id),
        nominated_at DATETIME2(0) NOT NULL CONSTRAINT df_dcpm_nom_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_dcpm_proposal_user UNIQUE (proposal_id, lecturer_user_id)
    );
END;

IF OBJECT_ID(N'dbo.defense_council_proposal_projects', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.defense_council_proposal_projects (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_dcp_projects PRIMARY KEY,
        proposal_id BIGINT NOT NULL CONSTRAINT fk_dcpp_proposal REFERENCES dbo.defense_council_proposals(id),
        project_id BIGINT NOT NULL CONSTRAINT fk_dcpp_project REFERENCES dbo.projects(id),
        slot_order INT NOT NULL CONSTRAINT df_dcpp_order DEFAULT 1,
        slot_start_at DATETIME2(0) NULL,
        slot_end_at DATETIME2(0) NULL,
        assigned_by BIGINT NOT NULL CONSTRAINT fk_dcpp_by REFERENCES dbo.users(id),
        assigned_at DATETIME2(0) NOT NULL CONSTRAINT df_dcpp_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_dcpp_proposal_project UNIQUE (proposal_id, project_id)
    );
END;

COMMIT TRANSACTION;
GO

-- Bootstrap source: 20261225_v53_seamless_execution_4_pillars.sql
-- AI-PMS V5.3 Seamless Execution (4 Pillars: Inline Annotation, Chat Promote, Multi-Group Broadcast, Weekly Focus)
-- 100% Additive, Idempotent, Zero DROP TABLE
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO
BEGIN TRANSACTION;

-- ============================================================================
-- PILLAR 1: INLINE DOCUMENT ANNOTATIONS & REPLIES
-- ============================================================================
IF OBJECT_ID(N'dbo.document_annotations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.document_annotations (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_document_annotations PRIMARY KEY,
        project_id BIGINT NOT NULL CONSTRAINT fk_doc_ann_project REFERENCES dbo.projects(id),
        target_type NVARCHAR(32) NOT NULL CONSTRAINT ck_doc_ann_target_type
            CHECK (target_type IN (N'GATE_EVIDENCE', N'DELIVERABLE_VERSION', N'PROJECT_FILE')),
        target_id BIGINT NOT NULL,
        gate_code NVARCHAR(20) NULL,
        file_version INT NOT NULL CONSTRAINT df_doc_ann_file_ver DEFAULT 1,
        file_sha256 VARCHAR(64) NOT NULL,
        target_major_id BIGINT NULL CONSTRAINT fk_doc_ann_major REFERENCES dbo.majors(id),
        author_user_id BIGINT NOT NULL CONSTRAINT fk_doc_ann_author REFERENCES dbo.users(id),
        author_role NVARCHAR(24) NOT NULL CONSTRAINT ck_doc_ann_author_role
            CHECK (author_role IN (N'PRIMARY', N'DISCIPLINE_MENTOR', N'STAGE_REVIEWER')),
        page_number INT NOT NULL CONSTRAINT ck_doc_ann_page CHECK (page_number >= 1),
        anchor_type NVARCHAR(24) NOT NULL CONSTRAINT ck_doc_ann_anchor_type
            CHECK (anchor_type IN (N'TEXT_HIGHLIGHT', N'AREA_BOX')),
        rects_json NVARCHAR(MAX) NOT NULL, -- JSON array of normalized rects {x,y,w,h} in [0..1]
        quote_text NVARCHAR(1000) NULL,
        severity NVARCHAR(20) NOT NULL CONSTRAINT df_doc_ann_severity DEFAULT N'MUST_FIX'
            CONSTRAINT ck_doc_ann_severity CHECK (severity IN (N'MUST_FIX', N'CLARIFY', N'SUGGESTION')),
        rubric_criterion_id BIGINT NULL,
        comment_body NVARCHAR(2000) NOT NULL,
        visibility NVARCHAR(20) NOT NULL CONSTRAINT df_doc_ann_visibility DEFAULT N'DRAFT'
            CONSTRAINT ck_doc_ann_visibility CHECK (visibility IN (N'DRAFT', N'PUBLISHED')),
        status NVARCHAR(24) NOT NULL CONSTRAINT df_doc_ann_status DEFAULT N'OPEN'
            CONSTRAINT ck_doc_ann_status CHECK (status IN (N'OPEN', N'RESOLVED_BY_STUDENT', N'VERIFIED', N'REOPENED')),
        resolution_note NVARCHAR(1000) NULL,
        resolved_by BIGINT NULL CONSTRAINT fk_doc_ann_resolved_by REFERENCES dbo.users(id),
        resolved_at DATETIME2(0) NULL,
        verified_by BIGINT NULL CONSTRAINT fk_doc_ann_verified_by REFERENCES dbo.users(id),
        verified_at DATETIME2(0) NULL,
        linked_task_id BIGINT NULL CONSTRAINT fk_doc_ann_task REFERENCES dbo.tasks(id),
        published_at DATETIME2(0) NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_doc_ann_created DEFAULT SYSUTCDATETIME(),
        updated_at DATETIME2(0) NOT NULL CONSTRAINT df_doc_ann_updated DEFAULT SYSUTCDATETIME(),
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_doc_ann_token DEFAULT NEWSEQUENTIALID()
    );
    CREATE INDEX ix_doc_ann_target ON dbo.document_annotations(project_id, target_type, target_id, file_version, visibility);
    CREATE INDEX ix_doc_ann_project_status ON dbo.document_annotations(project_id, visibility, status);
    CREATE INDEX ix_doc_ann_author_draft ON dbo.document_annotations(author_user_id, visibility) WHERE visibility = N'DRAFT';
END;

IF OBJECT_ID(N'dbo.document_annotation_replies', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.document_annotation_replies (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_document_annotation_replies PRIMARY KEY,
        annotation_id BIGINT NOT NULL CONSTRAINT fk_doc_ann_rep_ann REFERENCES dbo.document_annotations(id) ON DELETE CASCADE,
        author_user_id BIGINT NOT NULL CONSTRAINT fk_doc_ann_rep_author REFERENCES dbo.users(id),
        body NVARCHAR(2000) NOT NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_doc_ann_rep_created DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX ix_doc_ann_rep_ann ON dbo.document_annotation_replies(annotation_id, created_at);
END;

-- ============================================================================
-- PILLAR 2: CHAT MESSAGE-TO-ACTION (PROJECT DECISIONS & MESSAGE LINKS)
-- ============================================================================
IF OBJECT_ID(N'dbo.project_decisions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.project_decisions (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_project_decisions PRIMARY KEY,
        project_id BIGINT NOT NULL CONSTRAINT fk_proj_dec_project REFERENCES dbo.projects(id),
        source_type NVARCHAR(24) NOT NULL CONSTRAINT df_proj_dec_source DEFAULT N'CHAT'
            CONSTRAINT ck_proj_dec_source CHECK (source_type IN (N'CHAT', N'MANUAL')),
        source_conversation_id BIGINT NULL,
        source_message_id BIGINT NULL,
        title NVARCHAR(300) NOT NULL,
        content NVARCHAR(4000) NOT NULL,
        decided_by BIGINT NOT NULL CONSTRAINT fk_proj_dec_user REFERENCES dbo.users(id),
        decided_at DATETIME2(0) NOT NULL CONSTRAINT df_proj_dec_at DEFAULT SYSUTCDATETIME(),
        superseded_by_id BIGINT NULL CONSTRAINT fk_proj_dec_superseded REFERENCES dbo.project_decisions(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_proj_dec_created DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX ix_proj_dec_project ON dbo.project_decisions(project_id, decided_at DESC);
END;

IF OBJECT_ID(N'dbo.chat_message_links', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.chat_message_links (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_chat_message_links PRIMARY KEY,
        conversation_id BIGINT NOT NULL,
        message_id BIGINT NOT NULL,
        project_id BIGINT NOT NULL CONSTRAINT fk_cml_project REFERENCES dbo.projects(id),
        link_type NVARCHAR(24) NOT NULL CONSTRAINT ck_cml_type
            CHECK (link_type IN (N'TASK', N'DECISION', N'TASK_EVIDENCE')),
        target_id BIGINT NOT NULL, -- task_id / project_decision_id / file_id
        secondary_task_id BIGINT NULL CONSTRAINT fk_cml_sec_task REFERENCES dbo.tasks(id), -- task_id when link_type = TASK_EVIDENCE
        target_label NVARCHAR(300) NULL,
        created_by BIGINT NOT NULL CONSTRAINT fk_cml_creator REFERENCES dbo.users(id),
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_cml_created DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_cml_msg_type_target UNIQUE (message_id, link_type, target_id)
    );
    CREATE INDEX ix_cml_conv_msg ON dbo.chat_message_links(conversation_id, message_id);
    CREATE INDEX ix_cml_task_lookup ON dbo.chat_message_links(link_type, target_id) WHERE link_type = N'TASK';
END;

-- ============================================================================
-- PILLAR 3: MULTI-GROUP BROADCAST CHECKLIST
-- ============================================================================
IF OBJECT_ID(N'dbo.supervisor_broadcasts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.supervisor_broadcasts (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_supervisor_broadcasts PRIMARY KEY,
        lecturer_user_id BIGINT NOT NULL CONSTRAINT fk_sb_lecturer REFERENCES dbo.users(id),
        sender_role NVARCHAR(24) NOT NULL CONSTRAINT ck_sb_role
            CHECK (sender_role IN (N'PRIMARY', N'DISCIPLINE_MENTOR')),
        title NVARCHAR(250) NOT NULL,
        instructions NVARCHAR(3000) NOT NULL,
        require_attachment BIT NOT NULL CONSTRAINT df_sb_req_att DEFAULT 0,
        due_at DATETIME2(0) NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_sb_created DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX ix_sb_lecturer ON dbo.supervisor_broadcasts(lecturer_user_id, created_at DESC);
END;

IF OBJECT_ID(N'dbo.supervisor_broadcast_targets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.supervisor_broadcast_targets (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_supervisor_broadcast_targets PRIMARY KEY,
        broadcast_id BIGINT NOT NULL CONSTRAINT fk_sbt_broadcast REFERENCES dbo.supervisor_broadcasts(id) ON DELETE CASCADE,
        project_id BIGINT NOT NULL CONSTRAINT fk_sbt_project REFERENCES dbo.projects(id),
        status NVARCHAR(24) NOT NULL CONSTRAINT df_sbt_status DEFAULT N'UNREAD'
            CONSTRAINT ck_sbt_status CHECK (status IN (N'UNREAD', N'ACKNOWLEDGED', N'SUBMITTED', N'VERIFIED', N'NEEDS_REVISION')),
        acknowledged_by BIGINT NULL CONSTRAINT fk_sbt_ack_by REFERENCES dbo.users(id),
        acknowledged_at DATETIME2(0) NULL,
        response_note NVARCHAR(2000) NULL,
        evidence_file_id BIGINT NULL CONSTRAINT fk_sbt_file REFERENCES dbo.files(id),
        linked_task_id BIGINT NULL CONSTRAINT fk_sbt_task REFERENCES dbo.tasks(id),
        responded_by BIGINT NULL CONSTRAINT fk_sbt_resp_by REFERENCES dbo.users(id),
        responded_at DATETIME2(0) NULL,
        reviewer_note NVARCHAR(1000) NULL,
        verified_by BIGINT NULL CONSTRAINT fk_sbt_ver_by REFERENCES dbo.users(id),
        verified_at DATETIME2(0) NULL,
        last_reminded_at DATETIME2(0) NULL,
        concurrency_token UNIQUEIDENTIFIER NOT NULL CONSTRAINT df_sbt_token DEFAULT NEWSEQUENTIALID(),
        CONSTRAINT uq_sbt_broadcast_project UNIQUE (broadcast_id, project_id)
    );
    CREATE INDEX ix_sbt_project_status ON dbo.supervisor_broadcast_targets(project_id, status);
    CREATE INDEX ix_sbt_broadcast ON dbo.supervisor_broadcast_targets(broadcast_id, status);
END;

-- ============================================================================
-- PILLAR 4: WEEKLY FOCUS COMMITMENT & PROGRESS REPORT SNAPSHOT
-- ============================================================================
IF OBJECT_ID(N'dbo.weekly_focus_tasks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.weekly_focus_tasks (
        id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_weekly_focus_tasks PRIMARY KEY,
        project_id BIGINT NOT NULL CONSTRAINT fk_wft_project REFERENCES dbo.projects(id),
        progress_report_period_id BIGINT NULL CONSTRAINT fk_wft_period REFERENCES dbo.progress_report_periods(id),
        week_start_date DATE NOT NULL, -- ISO Monday in Vietnam timezone (UTC+7)
        task_id BIGINT NOT NULL CONSTRAINT fk_wft_task REFERENCES dbo.tasks(id),
        pinned_by BIGINT NOT NULL CONSTRAINT fk_wft_user REFERENCES dbo.users(id),
        pinned_by_role NVARCHAR(24) NOT NULL CONSTRAINT ck_wft_role
            CHECK (pinned_by_role IN (N'STUDENT', N'PRIMARY', N'DISCIPLINE_MENTOR')),
        note NVARCHAR(500) NULL,
        created_at DATETIME2(0) NOT NULL CONSTRAINT df_wft_created DEFAULT SYSUTCDATETIME(),
        CONSTRAINT uq_wft_project_week_task UNIQUE (project_id, week_start_date, task_id)
    );
    CREATE INDEX ix_wft_project_week ON dbo.weekly_focus_tasks(project_id, week_start_date);
    CREATE INDEX ix_wft_period ON dbo.weekly_focus_tasks(progress_report_period_id) WHERE progress_report_period_id IS NOT NULL;
END;

IF COL_LENGTH(N'dbo.progress_reports', N'weekly_focus_snapshot_json') IS NULL
    ALTER TABLE dbo.progress_reports ADD weekly_focus_snapshot_json NVARCHAR(MAX) NULL;

-- ============================================================================
-- UNIFIED ACTION ITEMS EXTENSION (1 Nguồn Chân lý cho project_action_items)
-- ============================================================================
IF COL_LENGTH(N'dbo.project_action_items', N'document_annotation_id') IS NULL
    ALTER TABLE dbo.project_action_items ADD document_annotation_id BIGINT NULL
        CONSTRAINT fk_pai_doc_ann REFERENCES dbo.document_annotations(id);

IF COL_LENGTH(N'dbo.project_action_items', N'broadcast_target_id') IS NULL
    ALTER TABLE dbo.project_action_items ADD broadcast_target_id BIGINT NULL
        CONSTRAINT fk_pai_broadcast_target REFERENCES dbo.supervisor_broadcast_targets(id);

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.project_action_items') AND name = N'ck_project_action_items_source')
    ALTER TABLE dbo.project_action_items DROP CONSTRAINT ck_project_action_items_source;

EXEC(N'
ALTER TABLE dbo.project_action_items ADD CONSTRAINT ck_project_action_items_source CHECK (
    (source_type = N''MEETING'' AND meeting_id IS NOT NULL AND progress_report_id IS NULL AND document_annotation_id IS NULL AND broadcast_target_id IS NULL) OR
    (source_type = N''PROGRESS_REPORT'' AND progress_report_id IS NOT NULL AND meeting_id IS NULL AND document_annotation_id IS NULL AND broadcast_target_id IS NULL) OR
    (source_type = N''DOCUMENT_ANNOTATION'' AND document_annotation_id IS NOT NULL AND meeting_id IS NULL AND progress_report_id IS NULL AND broadcast_target_id IS NULL) OR
    (source_type = N''SUPERVISOR_BROADCAST'' AND broadcast_target_id IS NOT NULL AND meeting_id IS NULL AND progress_report_id IS NULL AND document_annotation_id IS NULL)
);
');

COMMIT TRANSACTION;
GO
