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
