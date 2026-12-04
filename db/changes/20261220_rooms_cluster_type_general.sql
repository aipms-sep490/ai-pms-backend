-- BUG-18 / CL-11: Allow 'GENERAL' room_cluster_type on dbo.rooms (fallback cluster for interdisciplinary & any track)
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.rooms', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1
        FROM sys.check_constraints
        WHERE name = N'ck_rooms_cluster_type'
          AND parent_object_id = OBJECT_ID(N'dbo.rooms')
    )
    BEGIN
        ALTER TABLE dbo.rooms DROP CONSTRAINT ck_rooms_cluster_type;
    END;

    ALTER TABLE dbo.rooms WITH CHECK ADD CONSTRAINT ck_rooms_cluster_type
        CHECK (room_cluster_type IS NULL OR room_cluster_type IN ('IT','MKT','INTERDISCIPLINARY','GENERAL'));
END;

COMMIT TRANSACTION;
GO
