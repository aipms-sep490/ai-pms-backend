-- Optional FPT Da Nang 3D Campus Map extension tables (100% additive, non-blocking).
-- Never modifies or alters any core AI-PMS tables (rooms, defense_sessions, gate_session_scripts, projects).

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
