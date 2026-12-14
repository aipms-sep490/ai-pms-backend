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
