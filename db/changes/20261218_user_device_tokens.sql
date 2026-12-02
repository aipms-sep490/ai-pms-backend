-- M-15-BE: Mobile Push Notification device tokens with per-user revocation & shared-device protection.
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
