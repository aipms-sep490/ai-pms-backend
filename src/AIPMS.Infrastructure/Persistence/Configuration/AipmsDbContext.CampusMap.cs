using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Generated;

public partial class AipmsDbContext
{
    private static void ConfigureCampusMap(ModelBuilder b)
    {
        b.Entity<CampusRoomSpatial>(e =>
        {
            e.ToTable("campus_room_spatials");
            e.HasKey(x => x.Id);
            e.Property(x => x.RoomCode).HasMaxLength(50);
            e.Property(x => x.BuildingCode).HasMaxLength(30).IsUnicode(false);
            e.Property(x => x.RoomType).HasMaxLength(30).IsUnicode(false);
            e.Property(x => x.ModelAssetCode).HasMaxLength(50).IsUnicode(false);
            e.Property(x => x.VerificationStatus).HasMaxLength(30).IsUnicode(false);
            e.Property(x => x.SourceReference).HasMaxLength(300);
            e.HasIndex(x => x.RoomCode).IsUnique();
            e.HasIndex(x => new { x.BuildingCode, x.FloorNumber });
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<CampusRoomEquipment>(e =>
        {
            e.ToTable("campus_room_equipments");
            e.HasKey(x => x.Id);
            e.Property(x => x.RoomCode).HasMaxLength(50);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Category).HasMaxLength(40).IsUnicode(false);
            e.Property(x => x.Status).HasMaxLength(20).IsUnicode(false);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.HasIndex(x => x.RoomCode);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<CampusRoomImage>(e =>
        {
            e.ToTable("campus_room_images");
            e.HasKey(x => x.Id);
            e.Property(x => x.RoomCode).HasMaxLength(50);
            e.Property(x => x.Url).HasMaxLength(500);
            e.Property(x => x.Caption).HasMaxLength(300);
            e.Property(x => x.CameraAngle).HasMaxLength(40).IsUnicode(false);
            e.Property(x => x.SourceReference).HasMaxLength(300);
            e.Property(x => x.VerificationStatus).HasMaxLength(30).IsUnicode(false);
            e.HasIndex(x => x.RoomCode);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<CampusSessionAttendance>(e =>
        {
            e.ToTable("campus_session_attendances");
            e.HasKey(x => x.Id);
            e.Property(x => x.SessionKind).HasMaxLength(20).IsUnicode(false);
            e.Property(x => x.RoomCode).HasMaxLength(50);
            e.Property(x => x.AttendeeType).HasMaxLength(30).IsUnicode(false);
            e.Property(x => x.Status).HasMaxLength(20).IsUnicode(false);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.SessionKind, x.SessionId, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.SessionKind, x.SessionId });
        });

        foreach (var type in new[]
        {
            typeof(CampusRoomSpatial),
            typeof(CampusRoomEquipment),
            typeof(CampusRoomImage),
            typeof(CampusSessionAttendance),
        })
        {
            foreach (var p in b.Entity(type).Metadata.GetProperties())
            {
                p.SetColumnName(System.Text.RegularExpressions.Regex.Replace(p.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
                if (p.ClrType == typeof(DateTime) || p.ClrType == typeof(DateTime?))
                    p.SetPrecision(0);
            }
        }

        // Explicit column override: snake_case regex turns "Is360Equirectangular" into "is360_equirectangular",
        // whereas SQL migration 20261221_add_campus_3d_map.sql defines "is_360_equirectangular".
        b.Entity<CampusRoomImage>()
            .Property(x => x.Is360Equirectangular)
            .HasColumnName("is_360_equirectangular");
    }
}
