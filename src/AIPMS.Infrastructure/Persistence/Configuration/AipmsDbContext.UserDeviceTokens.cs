using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Generated;

public partial class AipmsDbContext
{
    public virtual DbSet<UserDeviceToken> UserDeviceTokens { get; set; } = null!;

    private static void ConfigureUserDeviceTokens(ModelBuilder model)
    {
        model.Entity<UserDeviceToken>(e =>
        {
            e.ToTable("user_device_tokens", table =>
            {
                table.HasCheckConstraint("ck_user_device_tokens_platform", "[platform] IN ('ANDROID','IOS','WEB')");
            });
            e.HasKey(x => x.Id).HasName("pk_user_device_tokens");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(128).IsUnicode(false);
            e.Property(x => x.Platform).HasColumnName("platform").HasMaxLength(16).IsUnicode(false);
            e.Property(x => x.Token).HasColumnName("token").HasMaxLength(512);
            e.Property(x => x.AppVersion).HasColumnName("app_version").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at").HasPrecision(0);
            e.HasIndex(x => new { x.UserId, x.DeviceId }).IsUnique().HasDatabaseName("uq_user_device_tokens_user_device");
            e.HasIndex(x => new { x.UserId, x.RevokedAt }).HasDatabaseName("ix_user_device_tokens_user_active");
            e.HasOne<AIPMS.Infrastructure.Persistence.Generated.Models.User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
