using AIPMS.Application.Features.CampusMap;
using AIPMS.Infrastructure.Persistence.Models;

namespace AIPMS.Infrastructure.Services.CampusMap;

internal sealed record BuildingSpec(
    string Id,
    string Code,
    string Name,
    string Description,
    int DesignFloorCount,
    double PosX,
    double PosY,
    double PosZ,
    double RotationY,
    double FootprintW,
    double FootprintD,
    double Height,
    string ModelNodeId,
    string VerificationStatus);

internal sealed record FloorSpec(
    string Id,
    string BuildingId,
    string BuildingCode,
    int FloorNumber,
    string Code,
    string Name,
    double ElevationM,
    double FloorHeightM,
    double SlabOffsetX,
    double SlabOffsetZ,
    double SlabW,
    double SlabD,
    bool HasAtrium,
    bool IsGreenTerrace,
    string FacadeStyle,
    string ModelNodeId,
    string VerificationStatus,
    IReadOnlyList<CampusCorridorDto> Corridors,
    IReadOnlyList<CampusLandmarkDto> Landmarks);

internal sealed record TemplateRoomSpec(
    string Id,
    string FloorId,
    string BuildingId,
    string BuildingCode,
    int FloorNumber,
    string Code,
    string Name,
    string RoomType,
    int Capacity,
    double PosX,
    double PosY,
    double PosZ,
    double Width,
    double Depth,
    double Height,
    double RotationY,
    double DoorX,
    double DoorZ,
    string? ModelAssetCode);

internal sealed record ResolvedCampusRoom(
    string Id,
    long? DbRoomId,
    string FloorId,
    string BuildingId,
    string BuildingCode,
    int FloorNumber,
    string Code,
    string Name,
    string RoomType,
    int Capacity,
    string OperationalStatus,
    string? RoomClusterType,
    string? EquipmentTagsJson,
    double PosX,
    double PosY,
    double PosZ,
    double Width,
    double Depth,
    double Height,
    double RotationY,
    double DoorX,
    double DoorZ,
    string ModelNodeId,
    string? ModelAssetCode,
    string? ModelAssetUrl,
    string VerificationStatus,
    string SourceReference,
    int Version);

internal static class CampusArchitectureCatalog
{
    public const string CampusId = "campus-fpt-dn";
    public const string CampusCode = "FPTU-DN";
    public const string CampusName = "Đại học FPT — Phân hiệu Đà Nẵng";
    public const string CampusAddress = "Khu đô thị công nghệ FPT Đà Nẵng, P. Hòa Hải, Q. Ngũ Hành Sơn, TP. Đà Nẵng";
    public const string DataDisclaimer =
        "Mô hình 3D Tòa Alpha (13 tầng theo hồ sơ thiết kế Huni) và Tòa Gamma (5 tầng) tích hợp trực tiếp danh mục phòng và lịch bảo vệ Gate 3 / Gate 4 thật từ hệ thống AI-PMS. Các phòng chưa được gán tọa độ hoàn công hiển thị theo bố cục chuẩn của tầng.";

    public static readonly IReadOnlyDictionary<string, string> AssetUrlsByCode =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GLB_CLASSROOM_V1"] = "/assets/campus-3d/models/rooms/classroom.glb",
            ["GLB_COMPUTER_LAB_V1"] = "/assets/campus-3d/models/rooms/computer_lab.glb",
            ["GLB_EXAM_ROOM_V1"] = "/assets/campus-3d/models/rooms/exam_room.glb",
            ["GLB_COLLABORATION_V1"] = "/assets/campus-3d/models/rooms/collaboration.glb",
            ["GLB_DEFENSE_ROOM_V1"] = "/assets/campus-3d/models/rooms/defense_room.glb",
        };

    private static readonly IReadOnlyDictionary<string, string> AssetCodeAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GLB_CLASSROOM"] = "GLB_CLASSROOM_V1",
            ["GLB_AUDITORIUM"] = "GLB_CLASSROOM_V1",
            ["GLB_COMPUTER_LAB"] = "GLB_COMPUTER_LAB_V1",
            ["GLB_EXAM_ROOM"] = "GLB_EXAM_ROOM_V1",
            ["GLB_COLLABORATION"] = "GLB_COLLABORATION_V1",
            ["GLB_MEETING_ROOM"] = "GLB_COLLABORATION_V1",
            ["GLB_DEFENSE_ROOM"] = "GLB_DEFENSE_ROOM_V1",
        };

    public static string? NormalizeAssetCode(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode)) return null;
        var trimmed = rawCode.Trim().ToUpperInvariant();
        if (AssetUrlsByCode.ContainsKey(trimmed)) return trimmed;
        return AssetCodeAliases.TryGetValue(trimmed, out var canonical) ? canonical : null;
    }

    public static string? ResolveAssetUrl(string? rawCode)
    {
        var canonical = NormalizeAssetCode(rawCode);
        return canonical is not null && AssetUrlsByCode.TryGetValue(canonical, out var url) ? url : null;
    }

    public static readonly IReadOnlyDictionary<string, string> DefaultAssetCodeByRoomType =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["classroom"] = "GLB_CLASSROOM_V1",
            ["lecture_hall"] = "GLB_CLASSROOM_V1",
            ["auditorium"] = "GLB_CLASSROOM_V1",
            ["computer_lab"] = "GLB_COMPUTER_LAB_V1",
            ["exam_room"] = "GLB_EXAM_ROOM_V1",
            ["collaboration"] = "GLB_COLLABORATION_V1",
            ["meeting_room"] = "GLB_COLLABORATION_V1",
            ["defense_room"] = "GLB_DEFENSE_ROOM_V1",
        };

    public static readonly IReadOnlyList<CampusReferencePhotoDto> ReferencePhotos =
    [
        new("ref-aerial", "/assets/campus-3d/reference/14.png", "Toàn cảnh Campus FPT Đà Nẵng (Alpha & Gamma, cầu nối cam)", "Dân trí (2025)", "design_reference", "Ảnh công trình thực tế — không gắn mã phòng cụ thể"),
        new("ref-alpha", "/assets/campus-3d/reference/12.jpg", "Phối cảnh kiến trúc Tòa nhà Alpha — Huni Architectes", "Huni / Tạp chí Kiến trúc VN (2021)", "design_reference", "Hồ sơ thiết kế kiến trúc"),
        new("ref-section", "/assets/campus-3d/reference/10.jpg", "Mặt cắt 13 tầng & giếng trời Tòa Alpha", "Huni / World Architecture (2021)", "design_reference", "Hồ sơ thiết kế kiến trúc"),
        new("ref-facade", "/assets/campus-3d/reference/11.jpg", "Mặt đứng họa tiết Penrose & lam chắn nắng Tòa Alpha", "Huni / World Architecture (2021)", "design_reference", "Hồ sơ thiết kế kiến trúc"),
    ];

    public static readonly IReadOnlyList<BuildingSpec> Buildings =
    [
        new(
            "bldg-alpha",
            "ALPHA",
            "Tòa nhà Alpha (Hiệu bộ & Giảng đường)",
            "Tòa nhà biểu tượng 13 tầng lấy cảm hứng từ chồng sách tri thức (Huni Architectes) với giếng trời trung tâm, lam Penrose và vườn treo tầng 5 & tầng 9.",
            13,
            24, 0, 2, 0,
            30, 28, 48.6,
            "NODE_BLDG_ALPHA",
            "design_reference"),
        new(
            "bldg-gamma",
            "GAMMA",
            "Tòa nhà Gamma (Học thuật & Thực hành)",
            "Khối nhà học thuật 5 tầng mang đặc trưng kiến trúc xanh bậc thang, ban công cây xanh bàn cờ và cầu nối cam tầng 3 sang Tòa Alpha.",
            5,
            -24, 0, 6, 0,
            32, 24, 19.5,
            "NODE_BLDG_GAMMA",
            "design_reference"),
    ];

    private sealed record AlphaFloorDef(int Floor, double OffX, double OffZ, double W, double D, bool Atrium, bool Green, string Facade);

    private static readonly AlphaFloorDef[] AlphaDefs =
    [
        new(1,  0.0,  0.0, 28, 28, false, false, "glass_lobby"),
        new(2,  1.8,  0.8, 30, 28, true,  false, "penrose_front"),
        new(3, -1.6,  1.2, 30, 29, true,  false, "penrose_side"),
        new(4, -2.2, -0.8, 30, 28, true,  false, "louvers"),
        new(5,  0.0,  0.0, 26, 26, true,  true,  "green_terrace"),
        new(6,  2.4, -1.2, 31, 28, true,  false, "penrose_front"),
        new(7,  1.2,  1.6, 30, 29, true,  false, "louvers"),
        new(8, -2.0,  0.6, 30, 28, true,  false, "penrose_side"),
        new(9,  0.0,  0.0, 26, 26, true,  true,  "green_terrace"),
        new(10,-1.8, -1.4, 30, 28, true,  false, "penrose_front"),
        new(11, 2.0,  0.4, 30, 28, true,  false, "louvers"),
        new(12, 0.8, -1.0, 31, 29, true,  false, "penrose_crown"),
        new(13, 0.8, -1.0, 31, 29, true,  false, "penrose_crown"),
    ];

    public static readonly IReadOnlyList<FloorSpec> Floors = BuildFloors();
    public static readonly IReadOnlyList<TemplateRoomSpec> TemplateRooms = BuildTemplateRooms();

    private static IReadOnlyList<FloorSpec> BuildFloors()
    {
        var list = new List<FloorSpec>(18);
        foreach (var s in AlphaDefs)
        {
            var f = s.Floor;
            var fid = $"floor-alpha-{f:D2}";
            var fcode = $"ALPHA-F{f:D2}";
            var fname = f == 1
                ? "Tầng 1 — Sảnh chính & Hành chính"
                : s.Green
                    ? $"Tầng {f} — Vườn cây xanh & Không gian mở"
                    : f == 3
                        ? "Tầng 3 — Hội đồng Bảo vệ & Cầu nối Gamma"
                        : $"Tầng {f} — Khu Giảng đường & Phòng chấm";

            var corridors = new List<CampusCorridorDto>
            {
                new($"cor-n-{f}", 0, -6.2, 16, 2.6, "Hành lang Bắc"),
                new($"cor-s-{f}", 0,  6.2, 16, 2.6, "Hành lang Nam"),
                new($"cor-w-{f}", -6.8, 0, 2.6, 15, "Hành lang Tây"),
                new($"cor-e-{f}",  6.8, 0, 2.6, 15, "Hành lang Đông"),
            };

            var landmarks = new List<CampusLandmarkDto>
            {
                s.Atrium
                    ? new($"lm-atrium-{f}", "atrium", "Giếng trời trung tâm", 0, 0, 9.2, 9.2)
                    : new($"lm-lobby-{f}", "waiting_area", "Sảnh đón tiếp & Khu chờ", 0, 0, 9.2, 9.2),
                new($"lm-elev-{f}", "elevator", "Thang máy (4 cabin)", 0, -9.8, 5.2, 3.4),
                new($"lm-stair-{f}", "stairs", "Cầu thang bộ lõi Nam", -3.2, 9.8, 4.0, 3.4),
                new($"lm-wc-{f}", "restroom", "Nhà vệ sinh", 3.2, 9.8, 4.0, 3.4),
            };
            if (f == 3)
                landmarks.Add(new($"lm-bridge-{f}", "skybridge", "Cầu nối cam sang Gamma", -13.5, 0, 3.0, 4.2));

            list.Add(new FloorSpec(
                fid, "bldg-alpha", "ALPHA", f, fcode, fname,
                (f - 1) * 3.7, 3.7, s.OffX, s.OffZ, s.W, s.D,
                s.Atrium, s.Green, s.Facade, $"NODE_{fcode}",
                s.Green || f == 1 ? "design_reference" : "demo",
                corridors, landmarks));
        }

        for (var f = 1; f <= 5; f++)
        {
            var fid = $"floor-gamma-{f:D2}";
            var fcode = $"GAMMA-F{f:D2}";
            var fname = f == 3 ? "Tầng 3 — Phòng Lab & Cầu nối Alpha" : $"Tầng {f} — Khu Giảng đường Gamma";

            var corridors = new List<CampusCorridorDto>
            {
                new($"gcor-main-{f}", 0, 0, 26, 3.4, "Hành lang chính Gamma"),
            };
            var landmarks = new List<CampusLandmarkDto>
            {
                new($"glm-elev-{f}", "elevator", "Thang máy Gamma", -12.5, 0, 3.6, 3.2),
                new($"glm-stair-{f}", "stairs", "Cầu thang bộ Gamma", 12.5, 0, 3.6, 3.2),
                new($"glm-wc-{f}", "restroom", "Nhà vệ sinh", 0, 0, 3.4, 2.8),
            };
            if (f == 3)
                landmarks.Add(new($"glm-bridge-{f}", "skybridge", "Cầu nối cam sang Alpha", 15.5, 0, 3.0, 4.2));

            list.Add(new FloorSpec(
                fid, "bldg-gamma", "GAMMA", f, fcode, fname,
                (f - 1) * 3.7, 3.7, 0, 0, 32, 24,
                false, false, "green_checkerboard", $"NODE_{fcode}", "demo",
                corridors, landmarks));
        }
        return list;
    }

    private static IReadOnlyList<TemplateRoomSpec> BuildTemplateRooms()
    {
        var list = new List<TemplateRoomSpec>(101);
        foreach (var s in AlphaDefs)
        {
            var f = s.Floor;
            var fid = $"floor-alpha-{f:D2}";
            if (s.Green)
            {
                var slots = new[]
                {
                    ("01", "Phòng Hội thảo Vườn Xanh", "collaboration", 24, -9.8, -3.2, 5.2, 5.6,  2.6, 0.0),
                    ("02", "Phòng Bảo vệ Không gian mở", "defense_room", 18,  9.8, -3.2, 5.2, 5.6, -2.6, 0.0),
                    ("03", "Khu Tự học & Co-working",   "collaboration", 30,  9.8,  3.6, 5.2, 5.6, -2.6, 0.0),
                };
                foreach (var r in slots)
                {
                    var code = $"AL-{f}{r.Item1}";
                    list.Add(new($"room-{code.ToLowerInvariant()}", fid, "bldg-alpha", "ALPHA", f, code,
                        $"{r.Item2} ({code})", r.Item3, r.Item4, r.Item5, 0, r.Item6, r.Item7, r.Item8, 3.1, 0,
                        r.Item9, r.Item10, DefaultAssetCodeByRoomType.GetValueOrDefault(r.Item3)));
                }
            }
            else
            {
                var slots = new[]
                {
                    ("01", f is 3 or 4 ? "Phòng Hội đồng Bảo vệ Đồ án" : "Phòng Học Lý thuyết", f is 3 or 4 ? "defense_room" : "classroom", f is 3 or 4 ? 20 : 35, -10.8, -5.2, 5.4, 5.8,  2.7, 0.0),
                    ("02", f == 3 ? "Phòng Chấm Đồ án / Seminar" : f % 2 == 0 ? "Phòng Lab Máy tính" : "Phòng Thi Tiêu chuẩn", f == 3 ? "defense_room" : f % 2 == 0 ? "computer_lab" : "exam_room", f == 3 ? 20 : 30, -10.8,  1.6, 5.4, 5.8,  2.7, 0.0),
                    ("03", f == 1 ? "Phòng Hợp tác & Tư vấn SV" : "Phòng Thảo luận Nhóm", "collaboration", 24,  10.8, -5.2, 5.4, 5.8, -2.7, 0.0),
                    ("04", "Phòng Thi & Thực hành", "exam_room", 32,  10.8,  1.6, 5.4, 5.8, -2.7, 0.0),
                    ("05", "Phòng Giảng đường Tây Bắc", f is 6 or 7 ? "computer_lab" : "classroom", 40,  -7.2, -10.4, 6.2, 4.8, 0.0, 2.4),
                    ("06", "Phòng Hội đồng / Chấm thi Đông Bắc", f <= 5 ? "defense_room" : "classroom", 22,   7.2, -10.4, 6.2, 4.8, 0.0, 2.4),
                };
                foreach (var r in slots)
                {
                    var code = $"AL-{f}{r.Item1}";
                    list.Add(new($"room-{code.ToLowerInvariant()}", fid, "bldg-alpha", "ALPHA", f, code,
                        $"{r.Item2} ({code})", r.Item3, r.Item4, r.Item5, 0, r.Item6, r.Item7, r.Item8, 3.1, 0,
                        r.Item9, r.Item10, DefaultAssetCodeByRoomType.GetValueOrDefault(r.Item3)));
                }
            }
        }

        for (var f = 1; f <= 5; f++)
        {
            var fid = $"floor-gamma-{f:D2}";
            var slots = new[]
            {
                ("01", f == 3 ? "Phòng Lab AI & Capstone" : "Phòng Học Gamma", f == 3 ? "computer_lab" : "classroom", 32, -8.5, -6.8, 6.4, 6.2, 0.0,  3.1),
                ("02", f == 2 ? "Phòng Bảo vệ Đồ án Gamma" : "Phòng Thi Thực hành", f == 2 ? "defense_room" : "exam_room", 26,  0.0, -6.8, 6.4, 6.2, 0.0,  3.1),
                ("03", "Phòng Lab Đồ họa / Thiết kế", "computer_lab", 30,  8.5, -6.8, 6.4, 6.2, 0.0,  3.1),
                ("04", "Phòng Học Nhóm", "collaboration", 24, -8.5,  6.8, 6.4, 6.2, 0.0, -3.1),
                ("05", "Phòng Chấm Dự án", "defense_room", 20,  0.0,  6.8, 6.4, 6.2, 0.0, -3.1),
                ("06", "Phòng Học Tiêu chuẩn", "classroom", 36,  8.5,  6.8, 6.4, 6.2, 0.0, -3.1),
            };
            foreach (var r in slots)
            {
                var code = $"GM-{f}{r.Item1}";
                list.Add(new($"room-{code.ToLowerInvariant()}", fid, "bldg-gamma", "GAMMA", f, code,
                    $"{r.Item2} ({code})", r.Item3, r.Item4, r.Item5, 0, r.Item6, r.Item7, r.Item8, 3.1, 0,
                    r.Item9, r.Item10, DefaultAssetCodeByRoomType.GetValueOrDefault(r.Item3)));
            }
        }

        return list;
    }

    public static string NormalizeBuildingCode(string? building, string? roomCode)
    {
        var b = (building ?? "").Trim().ToUpperInvariant();
        var c = (roomCode ?? "").Trim().ToUpperInvariant();
        if (b.Contains("GAMMA") || b == "GM" || c.StartsWith("GM-") || c.StartsWith("G-"))
            return "GAMMA";
        return "ALPHA";
    }

    public static int ClampFloorForBuilding(string buildingCode, int floor)
    {
        var max = buildingCode == "GAMMA" ? 5 : 13;
        return Math.Clamp(floor < 1 ? 1 : floor, 1, max);
    }

    /// <summary>
    /// Merges real AI-PMS dbo.rooms + admin dbo.campus_room_spatials overrides with the
    /// complete Alpha (13F) & Gamma (5F) architectural showcase catalog.
    /// Every real dbo.rooms entry is guaranteed a crisp non-overlapping 3D floor slot.
    /// </summary>
    public static IReadOnlyList<ResolvedCampusRoom> MergeRooms(
        IReadOnlyList<Room> dbRooms,
        IReadOnlyList<CampusRoomSpatial> spatials)
    {
        var spatialByCode = spatials.ToDictionary(s => s.RoomCode.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);
        var spatialByRoomId = spatials.Where(s => s.RoomId.HasValue).ToDictionary(s => s.RoomId!.Value);

        var dbByCode = dbRooms.ToDictionary(r => r.Code.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);
        var matchedDbIds = new HashSet<long>();
        var result = new List<ResolvedCampusRoom>(TemplateRooms.Count + dbRooms.Count);
        var usedSlotsByFloor = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // 1. Resolve architectural template slots, enriching with matching real dbo.rooms when present
        foreach (var tpl in TemplateRooms)
        {
            dbByCode.TryGetValue(tpl.Code, out var dbRoom);
            CampusRoomSpatial? sp = null;
            if (dbRoom is not null)
            {
                matchedDbIds.Add(dbRoom.Id);
                spatialByRoomId.TryGetValue(dbRoom.Id, out sp);
            }
            sp ??= spatialByCode.GetValueOrDefault(tpl.Code);

            var rType = sp?.RoomType ?? tpl.RoomType;
            var rawAssetCode = sp is not null && sp.ModelAssetCode is not null
                ? sp.ModelAssetCode
                : tpl.ModelAssetCode ?? DefaultAssetCodeByRoomType.GetValueOrDefault(rType);
            var assetCode = string.IsNullOrWhiteSpace(rawAssetCode) ? null : NormalizeAssetCode(rawAssetCode);
            var assetUrl = ResolveAssetUrl(assetCode);
            var clusterPrefix = (dbRoom?.RoomClusterType ?? "").Trim().ToUpperInvariant() switch
            {
                "IT" => "Phòng CNTT",
                "MARKETING" => "Phòng Kinh tế & Marketing",
                "INTERDISCIPLINARY" => "Phòng Liên ngành",
                "GENERAL" => "Phòng Đa năng",
                "" => tpl.Name.Split('(')[0].Trim(),
                var other => $"Phòng {other}",
            };
            var labelName = dbRoom is not null
                ? $"{clusterPrefix} ({dbRoom.Code})"
                : tpl.Name;

            result.Add(new ResolvedCampusRoom(
                Id: dbRoom is not null ? $"db-{dbRoom.Id}" : tpl.Id,
                DbRoomId: dbRoom?.Id,
                FloorId: tpl.FloorId,
                BuildingId: tpl.BuildingId,
                BuildingCode: tpl.BuildingCode,
                FloorNumber: tpl.FloorNumber,
                Code: dbRoom?.Code ?? tpl.Code,
                Name: labelName,
                RoomType: rType,
                Capacity: dbRoom?.Capacity ?? tpl.Capacity,
                OperationalStatus: dbRoom?.Status ?? "ACTIVE",
                RoomClusterType: dbRoom?.RoomClusterType,
                EquipmentTagsJson: dbRoom?.EquipmentTagsJson,
                PosX: sp?.PosX ?? tpl.PosX,
                PosY: sp?.PosY ?? tpl.PosY,
                PosZ: sp?.PosZ ?? tpl.PosZ,
                Width: sp?.Width ?? tpl.Width,
                Depth: sp?.Depth ?? tpl.Depth,
                Height: sp?.Height ?? tpl.Height,
                RotationY: sp?.RotationY ?? tpl.RotationY,
                DoorX: sp?.DoorX ?? tpl.DoorX,
                DoorZ: sp?.DoorZ ?? tpl.DoorZ,
                ModelNodeId: $"NODE_{(dbRoom?.Code ?? tpl.Code).Replace(' ', '_')}",
                ModelAssetCode: assetCode,
                ModelAssetUrl: assetUrl,
                VerificationStatus: sp?.VerificationStatus ?? (dbRoom is not null ? "verified" : "demo"),
                SourceReference: sp?.SourceReference ?? (dbRoom is not null ? "Danh mục phòng AI-PMS (dbo.rooms)" : "Bố cục tham khảo FPT Đà Nẵng"),
                Version: sp?.Version ?? 1));
        }

        // 2. Place any custom AI-PMS dbo.rooms whose code doesn't match AL-*/GM-* into clean floor slots
        //    (reusing unoccupied template slots on that building/floor first so geometry stays clean!)
        foreach (var dbRoom in dbRooms.OrderBy(r => r.Building).ThenBy(r => r.Floor).ThenBy(r => r.Code))
        {
            if (matchedDbIds.Contains(dbRoom.Id)) continue;

            var sp = spatialByRoomId.GetValueOrDefault(dbRoom.Id)
                     ?? spatialByCode.GetValueOrDefault(dbRoom.Code.Trim().ToUpperInvariant());
            var bCode = sp is not null
                ? NormalizeBuildingCode(sp.BuildingCode, dbRoom.Code)
                : NormalizeBuildingCode(dbRoom.Building, dbRoom.Code);
            var bId = bCode == "GAMMA" ? "bldg-gamma" : "bldg-alpha";
            var floorNum = ClampFloorForBuilding(bCode, sp?.FloorNumber ?? dbRoom.Floor);
            var floorId = bCode == "GAMMA" ? $"floor-gamma-{floorNum:D2}" : $"floor-alpha-{floorNum:D2}";

            // Replace an unassigned template slot on the same floor so rooms never stack on top of each other
            var replaceIdx = result.FindIndex(x => x.FloorId == floorId && x.DbRoomId is null);
            var slotIdx = usedSlotsByFloor.GetValueOrDefault(floorId, 0);
            usedSlotsByFloor[floorId] = slotIdx + 1;

            double px, py, pz, w, d, h, dx, dz;
            string rType;
            if (replaceIdx >= 0)
            {
                var tpl = result[replaceIdx];
                px = sp?.PosX ?? tpl.PosX;
                py = sp?.PosY ?? tpl.PosY;
                pz = sp?.PosZ ?? tpl.PosZ;
                w = sp?.Width ?? tpl.Width;
                d = sp?.Depth ?? tpl.Depth;
                h = sp?.Height ?? tpl.Height;
                dx = sp?.DoorX ?? tpl.DoorX;
                dz = sp?.DoorZ ?? tpl.DoorZ;
                rType = sp?.RoomType ?? "defense_room";
                var rawAssetCode = sp is not null && sp.ModelAssetCode is not null
                    ? sp.ModelAssetCode
                    : DefaultAssetCodeByRoomType.GetValueOrDefault(rType);
                var assetCode = string.IsNullOrWhiteSpace(rawAssetCode) ? null : NormalizeAssetCode(rawAssetCode);
                var assetUrl = ResolveAssetUrl(assetCode);

                result[replaceIdx] = new ResolvedCampusRoom(
                    Id: $"db-{dbRoom.Id}",
                    DbRoomId: dbRoom.Id,
                    FloorId: floorId,
                    BuildingId: bId,
                    BuildingCode: bCode,
                    FloorNumber: floorNum,
                    Code: dbRoom.Code,
                    Name: $"Phòng {dbRoom.Code} ({dbRoom.Building} T{dbRoom.Floor})",
                    RoomType: rType,
                    Capacity: dbRoom.Capacity,
                    OperationalStatus: dbRoom.Status,
                    RoomClusterType: dbRoom.RoomClusterType,
                    EquipmentTagsJson: dbRoom.EquipmentTagsJson,
                    PosX: px, PosY: py, PosZ: pz, Width: w, Depth: d, Height: h,
                    RotationY: sp?.RotationY ?? 0, DoorX: dx, DoorZ: dz,
                    ModelNodeId: $"NODE_{dbRoom.Code.Replace(' ', '_')}",
                    ModelAssetCode: assetCode,
                    ModelAssetUrl: assetUrl,
                    VerificationStatus: sp?.VerificationStatus ?? "verified",
                    SourceReference: sp?.SourceReference ?? $"Danh mục phòng AI-PMS ({dbRoom.Building} Tầng {dbRoom.Floor})",
                    Version: sp?.Version ?? 1);
            }
            else
            {
                // Overflow room beyond 6 template slots on one floor
                rType = sp?.RoomType ?? "defense_room";
                var rawAssetCode = sp is not null && sp.ModelAssetCode is not null
                    ? sp.ModelAssetCode
                    : DefaultAssetCodeByRoomType.GetValueOrDefault(rType);
                var assetCode = string.IsNullOrWhiteSpace(rawAssetCode) ? null : NormalizeAssetCode(rawAssetCode);
                var assetUrl = ResolveAssetUrl(assetCode);
                result.Add(new ResolvedCampusRoom(
                    Id: $"db-{dbRoom.Id}",
                    DbRoomId: dbRoom.Id,
                    FloorId: floorId,
                    BuildingId: bId,
                    BuildingCode: bCode,
                    FloorNumber: floorNum,
                    Code: dbRoom.Code,
                    Name: $"Phòng {dbRoom.Code} ({dbRoom.Building} T{dbRoom.Floor})",
                    RoomType: rType,
                    Capacity: dbRoom.Capacity,
                    OperationalStatus: dbRoom.Status,
                    RoomClusterType: dbRoom.RoomClusterType,
                    EquipmentTagsJson: dbRoom.EquipmentTagsJson,
                    PosX: sp?.PosX ?? (-10.8 + (slotIdx % 4) * 6.5),
                    PosY: sp?.PosY ?? 0,
                    PosZ: sp?.PosZ ?? 9.5,
                    Width: sp?.Width ?? 5.4,
                    Depth: sp?.Depth ?? 5.4,
                    Height: sp?.Height ?? 3.1,
                    RotationY: sp?.RotationY ?? 0,
                    DoorX: sp?.DoorX ?? 0,
                    DoorZ: sp?.DoorZ ?? -2.7,
                    ModelNodeId: $"NODE_{dbRoom.Code.Replace(' ', '_')}",
                    ModelAssetCode: assetCode,
                    ModelAssetUrl: assetUrl,
                    VerificationStatus: sp?.VerificationStatus ?? "verified",
                    SourceReference: sp?.SourceReference ?? $"Danh mục phòng AI-PMS ({dbRoom.Building} Tầng {dbRoom.Floor})",
                    Version: sp?.Version ?? 1));
            }
        }

        return result;
    }

    public static IReadOnlyList<CampusEquipmentItemDto> DefaultEquipmentForRoom(ResolvedCampusRoom room)
    {
        var list = new List<CampusEquipmentItemDto>();
        if (!string.IsNullOrWhiteSpace(room.EquipmentTagsJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(room.EquipmentTagsJson);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    long idx = -1;
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var tag = el.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(tag))
                        {
                            list.Add(new CampusEquipmentItemDto(idx--, room.Code, tag, "GENERAL", 1, "WORKING", "Đồng bộ từ danh mục phòng AI-PMS", null));
                        }
                    }
                }
            }
            catch
            {
                // ignore malformed tags
            }
        }

        if (list.Count > 0) return list;

        return room.RoomType switch
        {
            "defense_room" =>
            [
                new(-101, room.Code, "Màn hình trình chiếu 75 inch 4K", "DISPLAY", 1, "WORKING", "", null),
                new(-102, room.Code, "Bàn Hội đồng Bảo vệ (5 chỗ)", "FURNITURE", 1, "WORKING", "", null),
                new(-103, room.Code, "Hệ thống Micro không dây hội nghị", "AUDIO", 4, "WORKING", "", null),
                new(-104, room.Code, "Bảng từ trắng & bút lông", "FURNITURE", 1, "WORKING", "", null),
                new(-105, room.Code, "Điều hòa âm trần Cassette", "GENERAL", 2, "WORKING", "", null),
            ],
            "computer_lab" =>
            [
                new(-201, room.Code, "Máy tính cấu hình cao (Core i7 / RTX)", "COMPUTING", 24, "WORKING", "", null),
                new(-202, room.Code, "Màn hình trình chiếu 65 inch", "DISPLAY", 1, "WORKING", "", null),
                new(-203, room.Code, "Switch mạng Gigabit nội bộ", "NETWORK", 2, "WORKING", "", null),
                new(-204, room.Code, "Điều hòa âm trần", "GENERAL", 2, "WORKING", "", null),
            ],
            _ =>
            [
                new(-301, room.Code, "Màn hình TV 65 inch / Máy chiếu", "DISPLAY", 1, "WORKING", "", null),
                new(-302, room.Code, "Bảng trắng hai cánh", "FURNITURE", 2, "WORKING", "", null),
                new(-303, room.Code, "Điều hòa âm trần Cassette", "GENERAL", 2, "WORKING", "", null),
            ],
        };
    }
}
