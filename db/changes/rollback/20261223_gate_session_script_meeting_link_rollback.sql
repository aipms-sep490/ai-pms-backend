-- Rollback for 20261223_gate_session_script_meeting_link.sql
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.gate_session_scripts', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1
        FROM sys.check_constraints
        WHERE name = N'CK_gate_script_mode_target'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        ALTER TABLE dbo.gate_session_scripts DROP CONSTRAINT CK_gate_script_mode_target;
    END;

    IF EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE name = N'UX_gate_session_scripts_meeting_id'
          AND object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        DROP INDEX UX_gate_session_scripts_meeting_id ON dbo.gate_session_scripts;
    END;

    IF EXISTS (
        SELECT 1
        FROM sys.foreign_keys
        WHERE name = N'FK_gate_script_meeting'
          AND parent_object_id = OBJECT_ID(N'dbo.gate_session_scripts')
    )
    BEGIN
        ALTER TABLE dbo.gate_session_scripts DROP CONSTRAINT FK_gate_script_meeting;
    END;

    IF COL_LENGTH(N'dbo.gate_session_scripts', N'meeting_id') IS NOT NULL
    BEGIN
        DELETE FROM dbo.gate_session_scripts WHERE mode = 'ONLINE' AND live_kit_room_name IS NULL AND meeting_id IS NOT NULL;
        ALTER TABLE dbo.gate_session_scripts DROP COLUMN meeting_id;
    END;

    ALTER TABLE dbo.gate_session_scripts WITH CHECK ADD CONSTRAINT CK_gate_script_mode_target
        CHECK ((mode = 'ONLINE' AND live_kit_room_name IS NOT NULL AND room_id IS NULL) OR (mode = 'OFFLINE' AND room_id IS NOT NULL AND live_kit_room_name IS NULL));
END;

COMMIT TRANSACTION;
GO
