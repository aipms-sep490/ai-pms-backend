namespace AIPMS.Infrastructure.Persistence.Models;

public sealed class CampusRoomSpatial
{
    public long Id { get; set; }
    public long? RoomId { get; set; }
    public string RoomCode { get; set; } = "";
    public string BuildingCode { get; set; } = "ALPHA";
    public int FloorNumber { get; set; } = 1;
    public string RoomType { get; set; } = "classroom";
    public double PosX { get; set; }
    public double PosY { get; set; }
    public double PosZ { get; set; }
    public double Width { get; set; } = 5.4;
    public double Depth { get; set; } = 5.8;
    public double Height { get; set; } = 3.1;
    public double RotationY { get; set; }
    public double DoorX { get; set; }
    public double DoorZ { get; set; }
    public string? ModelAssetCode { get; set; }
    public string VerificationStatus { get; set; } = "demo";
    public string SourceReference { get; set; } = "FPT Da Nang 3D Campus Spatial Catalog";
    public string? DraftJson { get; set; }
    public int Version { get; set; } = 1;
    public long? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class CampusRoomEquipment
{
    public long Id { get; set; }
    public string RoomCode { get; set; } = "";
    public long? RoomId { get; set; }
    public string Name { get; set; } = "";
    public string Category { get; set; } = "GENERAL";
    public int Quantity { get; set; } = 1;
    public string Status { get; set; } = "WORKING";
    public string Notes { get; set; } = "";
    public long? ReportedBy { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class CampusRoomImage
{
    public long Id { get; set; }
    public string RoomCode { get; set; } = "";
    public long? RoomId { get; set; }
    public string Url { get; set; } = "";
    public string Caption { get; set; } = "";
    public string CameraAngle { get; set; } = "front";
    public string SourceReference { get; set; } = "Campus Survey";
    public string VerificationStatus { get; set; } = "demo";
    public bool Is360Equirectangular { get; set; }
    public long? UploadedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CampusSessionAttendance
{
    public long Id { get; set; }
    public string SessionKind { get; set; } = "DEFENSE";
    public long SessionId { get; set; }
    public string RoomCode { get; set; } = "";
    public long UserId { get; set; }
    public string AttendeeType { get; set; } = "STUDENT";
    public string Status { get; set; } = "PENDING";
    public string Note { get; set; } = "";
    public DateTime? CheckedInAt { get; set; }
    public long? CheckedInBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}
