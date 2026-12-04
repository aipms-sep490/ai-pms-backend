using AIPMS.Application.Features.CampusMap;

namespace AIPMS.Infrastructure.Services.CampusMap;

internal sealed record NavGraphNode(
    string Id,
    string? BuildingId,
    string? FloorId,
    string? RoomId,
    string? RoomCode,
    string Code,
    string Label,
    string NodeType,
    double PosX,
    double PosY,
    double PosZ,
    bool IsAccessible,
    bool IsBlocked,
    string? QrCode);

internal sealed record NavGraphEdge(
    string FromId,
    string ToId,
    double WeightM,
    string EdgeType,
    bool IsAccessible);

internal static class CampusNavigationEngine
{
    private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);

    public static (IReadOnlyList<NavGraphNode> Nodes, IReadOnlyList<NavGraphEdge> Edges) BuildOrthogonalGraph(
        IReadOnlyList<ResolvedCampusRoom> rooms)
    {
        var nodes = new List<NavGraphNode>(512);
        var nodeMap = new Dictionary<string, NavGraphNode>(StringComparer.OrdinalIgnoreCase);
        var edges = new List<NavGraphEdge>(1024);
        var edgeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddNode(
            string id,
            string? bldgId,
            string? floorId,
            string? roomId,
            string? roomCode,
            string code,
            string label,
            string nodeType,
            double x,
            double y,
            double z,
            bool accessible = true,
            bool blocked = false,
            string? qr = null)
        {
            var n = new NavGraphNode(id, bldgId, floorId, roomId, roomCode, code, label, nodeType, x, y, z, accessible, blocked, qr);
            nodes.Add(n);
            nodeMap[id] = n;
        }

        void AddEdge(string fromId, string toId, string edgeType, double? weightOverride = null, bool accessible = true)
        {
            if (string.Equals(fromId, toId, StringComparison.OrdinalIgnoreCase)) return;
            var key = string.CompareOrdinal(fromId, toId) < 0 ? $"{fromId}__{toId}" : $"{toId}__{fromId}";
            if (!edgeKeys.Add(key)) return;
            if (!nodeMap.TryGetValue(fromId, out var a) || !nodeMap.TryGetValue(toId, out var b)) return;
            var dist = weightOverride ?? Math.Max(0.5, Math.Round(Hypot(b.PosX - a.PosX, b.PosZ - a.PosZ) * 10.0) / 10.0);
            edges.Add(new NavGraphEdge(fromId, toId, dist, edgeType, accessible));
        }

        // 1. Outdoor plaza orthogonal walkway
        AddNode("nav-gate-main", null, null, null, null, "QR-GATE-MAIN", "Cổng chính Đại học FPT Đà Nẵng", "GATE", 8, 0.2, 34, true, false, "FPTDN-GATE-01");
        AddNode("nav-plaza-south", null, null, null, null, "NODE-PLAZA-S", "Lối đi bộ Quảng trường FPT", "JUNCTION", 8, 0.2, 24);
        AddNode("nav-plaza-center", null, null, null, null, "QR-PLAZA-01", "Quảng trường chữ FPT University", "JUNCTION", 0, 0.2, 24, true, false, "FPTDN-PLAZA-01");
        AddNode("nav-plaza-east", null, null, null, null, "NODE-PLAZA-E", "Sân trước Tòa Alpha", "JUNCTION", 24, 0.2, 24);
        AddNode("nav-plaza-west", null, null, null, null, "NODE-PLAZA-W", "Sân trước Tòa Gamma", "JUNCTION", -24, 0.2, 24);
        AddNode("nav-alpha-entry", "bldg-alpha", null, null, null, "QR-ALPHA-LOBBY", "Sảnh chính Tòa Alpha", "ENTRANCE", 24, 0.2, 18, true, false, "FPTDN-ALPHA-00");
        AddNode("nav-gamma-entry", "bldg-gamma", null, null, null, "QR-GAMMA-LOBBY", "Sảnh chính Tòa Gamma", "ENTRANCE", -24, 0.2, 20, true, false, "FPTDN-GAMMA-00");

        AddEdge("nav-gate-main", "nav-plaza-south", "WALK");
        AddEdge("nav-plaza-south", "nav-plaza-center", "WALK");
        AddEdge("nav-plaza-south", "nav-plaza-east", "WALK");
        AddEdge("nav-plaza-center", "nav-plaza-west", "WALK");
        AddEdge("nav-plaza-east", "nav-alpha-entry", "WALK");
        AddEdge("nav-plaza-west", "nav-gamma-entry", "WALK");

        var roomsByFloor = rooms.GroupBy(r => r.FloorId).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var bldgMap = CampusArchitectureCatalog.Buildings.ToDictionary(b => b.Id);

        // 2. Alpha floors orthogonal ring + door projection taps
        string? prevAlphaElev = null, prevAlphaStair = null, alphaBridge = null;
        var alphaBldg = bldgMap["bldg-alpha"];
        foreach (var fl in CampusArchitectureCatalog.Floors.Where(f => f.BuildingId == "bldg-alpha").OrderBy(f => f.FloorNumber))
        {
            var f = fl.FloorNumber;
            var bx = alphaBldg.PosX + fl.SlabOffsetX;
            var bz = alphaBldg.PosZ + fl.SlabOffsetZ;
            var y = fl.ElevationM + 0.35;

            var elevId = $"nav-alpha-f{f}-elev";
            var stairId = $"nav-alpha-f{f}-stair";
            var corNId = $"nav-alpha-f{f}-cor-n";
            var corSId = $"nav-alpha-f{f}-cor-s";
            var nwId = $"nav-alpha-f{f}-nw";
            var neId = $"nav-alpha-f{f}-ne";
            var swId = $"nav-alpha-f{f}-sw";
            var seId = $"nav-alpha-f{f}-se";
            var hubWId = $"nav-alpha-f{f}-hub-w";
            var hubEId = $"nav-alpha-f{f}-hub-e";

            AddNode(elevId, "bldg-alpha", fl.Id, null, null, $"QR-AL-F{f}-ELEV", $"Thang máy Alpha Tầng {f}", "ELEVATOR", bx, y, bz - 7.8, true, false, $"FPTDN-AL-F{f}-E");
            AddNode(stairId, "bldg-alpha", fl.Id, null, null, $"QR-AL-F{f}-STAIR", $"Cầu thang bộ Alpha Tầng {f}", "STAIRS", bx - 3.2, y, bz + 7.8, false, false, $"FPTDN-AL-F{f}-S");
            AddNode(corNId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-CN", $"Hành lang Bắc Alpha Tầng {f}", "CORRIDOR", bx, y, bz - 6.2);
            AddNode(corSId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-CS", $"Hành lang Nam Alpha Tầng {f}", "CORRIDOR", bx - 3.2, y, bz + 6.2);
            AddNode(nwId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-NW", $"Góc Tây Bắc Hành lang Alpha Tầng {f}", "CORRIDOR", bx - 6.8, y, bz - 6.2);
            AddNode(neId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-NE", $"Góc Đông Bắc Hành lang Alpha Tầng {f}", "CORRIDOR", bx + 6.8, y, bz - 6.2);
            AddNode(swId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-SW", $"Góc Tây Nam Hành lang Alpha Tầng {f}", "CORRIDOR", bx - 6.8, y, bz + 6.2);
            AddNode(seId, "bldg-alpha", fl.Id, null, null, $"NODE-AL-F{f}-SE", $"Góc Đông Nam Hành lang Alpha Tầng {f}", "CORRIDOR", bx + 6.8, y, bz + 6.2);
            AddNode(hubWId, "bldg-alpha", fl.Id, null, null, $"QR-AL-F{f}-W", $"Hành lang Tây Alpha Tầng {f}", "CORRIDOR", bx - 6.8, y, bz);
            AddNode(hubEId, "bldg-alpha", fl.Id, null, null, $"QR-AL-F{f}-E", $"Hành lang Đông Alpha Tầng {f}", "CORRIDOR", bx + 6.8, y, bz);

            AddEdge(elevId, corNId, "WALK");
            AddEdge(stairId, corSId, "WALK");

            if (f == 1)
            {
                const string lobbyTap = "nav-alpha-f1-lobby-s";
                AddNode(lobbyTap, "bldg-alpha", fl.Id, null, null, "NODE-AL-F1-LS", "Sảnh lối vào Tầng 1 Alpha", "CORRIDOR", bx, y, bz + 6.2);
                AddEdge("nav-alpha-entry", lobbyTap, "WALK");
                AddEdge(swId, corSId, "WALK");
                AddEdge(corSId, lobbyTap, "WALK");
                AddEdge(lobbyTap, seId, "WALK");
            }
            else
            {
                AddEdge(swId, corSId, "WALK");
                AddEdge(corSId, seId, "WALK");
            }

            var westChain = new List<(string Id, double Z)> { (nwId, bz - 6.2), (hubWId, bz), (swId, bz + 6.2) };
            var eastChain = new List<(string Id, double Z)> { (neId, bz - 6.2), (hubEId, bz), (seId, bz + 6.2) };
            var northChain = new List<(string Id, double X)> { (nwId, bx - 6.8), (corNId, bx), (neId, bx + 6.8) };

            if (roomsByFloor.TryGetValue(fl.Id, out var flRooms))
            {
                foreach (var rm in flRooms)
                {
                    var localDx = rm.PosX + rm.DoorX;
                    var localDz = rm.PosZ + rm.DoorZ;
                    var wDx = bx + localDx;
                    var wDz = bz + localDz;
                    var doorId = $"nav-door-{rm.Id}";
                    var blocked = !string.Equals(rm.OperationalStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase);

                    AddNode(doorId, "bldg-alpha", fl.Id, rm.Id, rm.Code, $"DOOR-{rm.Code}", $"Cửa phòng {rm.Code}", "DOOR", wDx, y, wDz, true, blocked, $"FPTDN-RM-{rm.Code}");

                    var tapId = $"nav-tap-{rm.Id}";
                    if (localDz <= -7.0)
                    {
                        var clampedX = Math.Clamp(localDx, -6.8, 6.8);
                        if (Math.Abs(clampedX - -6.8) < 0.25) AddEdge(nwId, doorId, "WALK");
                        else if (Math.Abs(clampedX - 6.8) < 0.25) AddEdge(neId, doorId, "WALK");
                        else
                        {
                            AddNode(tapId, "bldg-alpha", fl.Id, null, null, $"TAP-{rm.Code}", $"Hành lang trước phòng {rm.Code}", "CORRIDOR", bx + clampedX, y, bz - 6.2);
                            northChain.Add((tapId, bx + clampedX));
                            AddEdge(tapId, doorId, "WALK");
                        }
                    }
                    else if (localDx < 0)
                    {
                        AddNode(tapId, "bldg-alpha", fl.Id, null, null, $"TAP-{rm.Code}", $"Hành lang Tây trước phòng {rm.Code}", "CORRIDOR", bx - 6.8, y, wDz);
                        westChain.Add((tapId, wDz));
                        AddEdge(tapId, doorId, "WALK");
                    }
                    else
                    {
                        AddNode(tapId, "bldg-alpha", fl.Id, null, null, $"TAP-{rm.Code}", $"Hành lang Đông trước phòng {rm.Code}", "CORRIDOR", bx + 6.8, y, wDz);
                        eastChain.Add((tapId, wDz));
                        AddEdge(tapId, doorId, "WALK");
                    }
                }
            }

            westChain.Sort((a, b) => a.Z.CompareTo(b.Z));
            for (var i = 0; i < westChain.Count - 1; i++) AddEdge(westChain[i].Id, westChain[i + 1].Id, "WALK");
            eastChain.Sort((a, b) => a.Z.CompareTo(b.Z));
            for (var i = 0; i < eastChain.Count - 1; i++) AddEdge(eastChain[i].Id, eastChain[i + 1].Id, "WALK");
            northChain.Sort((a, b) => a.X.CompareTo(b.X));
            for (var i = 0; i < northChain.Count - 1; i++) AddEdge(northChain[i].Id, northChain[i + 1].Id, "WALK");

            if (prevAlphaElev is not null) AddEdge(prevAlphaElev, elevId, "ELEVATOR", 4.0, true);
            if (prevAlphaStair is not null) AddEdge(prevAlphaStair, stairId, "STAIRS", 6.5, false);
            if (f == 3)
            {
                alphaBridge = "nav-alpha-f3-bridge";
                AddNode(alphaBridge, "bldg-alpha", fl.Id, null, null, "QR-SKYBRIDGE-AL", "Đầu cầu nối cam (Tòa Alpha Tầng 3)", "SKYBRIDGE", bx - 13.5, y, bz, true, false, "FPTDN-BRIDGE-AL");
                AddEdge(hubWId, alphaBridge, "WALK");
            }
            prevAlphaElev = elevId;
            prevAlphaStair = stairId;
        }

        // 3. Gamma floors straight corridor + orthogonal door taps
        string? prevGammaElev = null, prevGammaStair = null, gammaBridge = null;
        var gammaBldg = bldgMap["bldg-gamma"];
        foreach (var fl in CampusArchitectureCatalog.Floors.Where(f => f.BuildingId == "bldg-gamma").OrderBy(f => f.FloorNumber))
        {
            var f = fl.FloorNumber;
            var bx = gammaBldg.PosX + fl.SlabOffsetX;
            var bz = gammaBldg.PosZ + fl.SlabOffsetZ;
            var y = fl.ElevationM + 0.35;

            var elevId = $"nav-gamma-f{f}-elev";
            var tapWId = $"nav-gamma-f{f}-w";
            var midId = $"nav-gamma-f{f}-mid";
            var tapEId = $"nav-gamma-f{f}-e";
            var stairId = $"nav-gamma-f{f}-stair";

            AddNode(elevId, "bldg-gamma", fl.Id, null, null, $"QR-GM-F{f}-ELEV", $"Thang máy Gamma Tầng {f}", "ELEVATOR", bx - 12.5, y, bz, true, false, $"FPTDN-GM-F{f}-E");
            AddNode(tapWId, "bldg-gamma", fl.Id, null, null, $"NODE-GM-F{f}-W", $"Hành lang Tây Gamma Tầng {f}", "CORRIDOR", bx - 8.5, y, bz);
            AddNode(midId, "bldg-gamma", fl.Id, null, null, $"QR-GM-F{f}-MID", $"Hành lang giữa Gamma Tầng {f}", "CORRIDOR", bx, y, bz);
            AddNode(tapEId, "bldg-gamma", fl.Id, null, null, $"NODE-GM-F{f}-E", $"Hành lang Đông Gamma Tầng {f}", "CORRIDOR", bx + 8.5, y, bz);
            AddNode(stairId, "bldg-gamma", fl.Id, null, null, $"QR-GM-F{f}-STAIR", $"Cầu thang bộ Gamma Tầng {f}", "STAIRS", bx + 12.5, y, bz, false, false, $"FPTDN-GM-F{f}-S");

            AddEdge(elevId, tapWId, "WALK");
            AddEdge(tapWId, midId, "WALK");
            AddEdge(midId, tapEId, "WALK");
            AddEdge(tapEId, stairId, "WALK");

            if (f == 1) AddEdge("nav-gamma-entry", midId, "WALK");
            if (prevGammaElev is not null) AddEdge(prevGammaElev, elevId, "ELEVATOR", 4.0, true);
            if (prevGammaStair is not null) AddEdge(prevGammaStair, stairId, "STAIRS", 6.5, false);
            if (f == 3)
            {
                gammaBridge = "nav-gamma-f3-bridge";
                AddNode(gammaBridge, "bldg-gamma", fl.Id, null, null, "QR-SKYBRIDGE-GM", "Đầu cầu nối cam (Tòa Gamma Tầng 3)", "SKYBRIDGE", bx + 15.5, y, bz, true, false, "FPTDN-BRIDGE-GM");
                AddEdge(stairId, gammaBridge, "WALK");
            }

            if (roomsByFloor.TryGetValue(fl.Id, out var flRooms))
            {
                foreach (var rm in flRooms)
                {
                    var localDx = rm.PosX + rm.DoorX;
                    var localDz = rm.PosZ + rm.DoorZ;
                    var doorId = $"nav-door-{rm.Id}";
                    var blocked = !string.Equals(rm.OperationalStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase);

                    AddNode(doorId, "bldg-gamma", fl.Id, rm.Id, rm.Code, $"DOOR-{rm.Code}", $"Cửa phòng {rm.Code}", "DOOR", bx + localDx, y, bz + localDz, true, blocked, $"FPTDN-RM-{rm.Code}");
                    var tap = localDx < -4 ? tapWId : localDx > 4 ? tapEId : midId;
                    AddEdge(tap, doorId, "WALK");
                }
            }
            prevGammaElev = elevId;
            prevGammaStair = stairId;
        }

        if (alphaBridge is not null && gammaBridge is not null)
        {
            AddEdge(alphaBridge, gammaBridge, "SKYBRIDGE", 18.0, true);
        }

        return (nodes, edges);
    }

    public static CampusRouteResultDto FindRoute(
        IReadOnlyList<NavGraphNode> nodes,
        IReadOnlyList<NavGraphEdge> edges,
        string? startNodeId,
        string? startRoomIdOrCode,
        string? startQr,
        double? startX,
        double? startZ,
        string? targetRoomIdOrCode,
        string? routeProfileRaw,
        string? algorithmRaw)
    {
        var algorithm = string.Equals(algorithmRaw, "dijkstra", StringComparison.OrdinalIgnoreCase) ? "dijkstra" : "astar";
        var profile = routeProfileRaw?.Trim().ToLowerInvariant() switch
        {
            "accessible" => "accessible",
            "covered" => "covered",
            _ => "fastest",
        };

        CampusRouteResultDto Empty(string reason) => new(
            false, algorithm, profile, 0, 0, 0, 0, false, false, null, null, [], [], [], reason);

        var nodeMap = nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        NavGraphNode? startNode = null;
        if (!string.IsNullOrWhiteSpace(startQr))
        {
            startNode = nodes.FirstOrDefault(n => string.Equals(n.QrCode, startQr.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(startRoomIdOrCode))
        {
            var q = startRoomIdOrCode.Trim();
            startNode = nodes.FirstOrDefault(n =>
                string.Equals(n.RoomId, q, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.RoomCode, q, StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(startNodeId))
        {
            nodeMap.TryGetValue(startNodeId.Trim(), out startNode);
        }
        else if (startX.HasValue && startZ.HasValue)
        {
            startNode = nodes
                .Where(n => !n.IsBlocked && n.FloorId is null)
                .OrderBy(n => Hypot(n.PosX - startX.Value, n.PosZ - startZ.Value))
                .FirstOrDefault();
        }

        NavGraphNode? targetNode = null;
        if (!string.IsNullOrWhiteSpace(targetRoomIdOrCode))
        {
            var tq = targetRoomIdOrCode.Trim();
            targetNode = nodes.FirstOrDefault(n =>
                string.Equals(n.RoomId, tq, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.RoomCode, tq, StringComparison.OrdinalIgnoreCase));
        }

        if (startNode is null)
            return Empty("Không tìm thấy điểm xuất phát hợp lệ (vui lòng chọn cổng, sảnh, phòng gần nhất hoặc mã QR).");
        if (targetNode is null)
            return Empty("Phòng đích chưa có điểm kết nối trên sơ đồ 3D.");
        if (targetNode.IsBlocked)
            return Empty("Phòng đích hiện đang bảo trì hoặc tạm ngừng hoạt động.");

        var primary = RunSearch(nodes, nodeMap, edges, startNode, targetNode, algorithm, profile);
        if (!primary.Found)
            return Empty("Không tìm thấy tuyến đường hợp lệ giữa hai điểm đã chọn.");

        var alternatives = new List<CampusNavAlternativeDto>();
        var seen = new HashSet<string> { $"{primary.TotalDistanceM}-{primary.UsedElevator}-{primary.UsedSkybridge}" };
        var candidates = new[]
        {
            ("fastest", "Nhanh nhất", "⚡ Tối ưu thời gian"),
            ("accessible", "Đi thang máy", "♿ Không leo bộ"),
            ("covered", "Có mái che", "☔ Cầu nối cam"),
        };

        foreach (var (candProfile, label, badge) in candidates)
        {
            if (candProfile == profile) continue;
            var alt = RunSearch(nodes, nodeMap, edges, startNode, targetNode, algorithm, candProfile);
            if (!alt.Found) continue;
            if (candProfile == "covered" && !alt.UsedSkybridge) continue;
            var key = $"{alt.TotalDistanceM}-{alt.UsedElevator}-{alt.UsedSkybridge}";
            if (!seen.Add(key)) continue;
            if (alt.UsedElevator != primary.UsedElevator || alt.UsedSkybridge != primary.UsedSkybridge || Math.Abs(alt.TotalDistanceM - primary.TotalDistanceM) >= 3)
            {
                alternatives.Add(new CampusNavAlternativeDto(
                    candProfile, label, badge, alt.TotalDistanceM, alt.EstimatedMinutes, alt.EstimatedSeconds, alt.UsedElevator, alt.UsedSkybridge));
            }
        }

        return new CampusRouteResultDto(
            true,
            algorithm,
            profile,
            primary.TotalDistanceM,
            primary.EstimatedMinutes,
            primary.EstimatedSeconds,
            primary.FloorTransitions,
            primary.UsedElevator,
            primary.UsedSkybridge,
            startNode.Label,
            targetNode.Label,
            primary.Steps,
            primary.PathPoints,
            alternatives);
    }

    private sealed record SearchRun(
        bool Found,
        double TotalDistanceM,
        int EstimatedSeconds,
        int EstimatedMinutes,
        int FloorTransitions,
        bool UsedElevator,
        bool UsedSkybridge,
        IReadOnlyList<CampusNavStepDto> Steps,
        IReadOnlyList<CampusNavStepDto> PathPoints);

    private static double Dist3D(NavGraphNode a, NavGraphNode b) =>
        Math.Sqrt(Math.Pow(a.PosX - b.PosX, 2) + Math.Pow(a.PosY - b.PosY, 2) + Math.Pow(a.PosZ - b.PosZ, 2));

    private static int? ParseFloorNum(string? floorId)
    {
        if (string.IsNullOrWhiteSpace(floorId)) return null;
        var idx = floorId.LastIndexOf('-');
        return idx >= 0 && int.TryParse(floorId[(idx + 1)..], out var num) ? num : null;
    }

    private static string BldgShort(string? bldgId) =>
        bldgId == "bldg-alpha" ? "Tòa Alpha" : bldgId == "bldg-gamma" ? "Tòa Gamma" : "";

    private static string ClassifyTurn(NavGraphNode a, NavGraphNode b, NavGraphNode c)
    {
        var dx1 = b.PosX - a.PosX;
        var dz1 = b.PosZ - a.PosZ;
        var dx2 = c.PosX - b.PosX;
        var dz2 = c.PosZ - b.PosZ;
        var len1 = Hypot(dx1, dz1);
        var len2 = Hypot(dx2, dz2);
        if (len1 < 0.25 || len2 < 0.25) return "STRAIGHT";
        var ux1 = dx1 / len1;
        var uz1 = dz1 / len1;
        var ux2 = dx2 / len2;
        var uz2 = dz2 / len2;
        var cross = ux1 * uz2 - uz1 * ux2;
        var dot = ux1 * ux2 + uz1 * uz2;
        if (dot > 0.85 || Math.Abs(cross) < 0.34) return "STRAIGHT";
        return cross > 0 ? "RIGHT" : "LEFT";
    }

    private static SearchRun RunSearch(
        IReadOnlyList<NavGraphNode> nodes,
        Dictionary<string, NavGraphNode> nodeMap,
        IReadOnlyList<NavGraphEdge> edges,
        NavGraphNode startNode,
        NavGraphNode targetNode,
        string algorithm,
        string profile)
    {
        var accessibleOnly = profile == "accessible";
        var preferCovered = profile == "covered";
        var adj = new Dictionary<string, List<(string To, double DistM, double CostSec, string EdgeType)>>(StringComparer.OrdinalIgnoreCase);

        void Push(NavGraphNode from, NavGraphNode to, NavGraphEdge e)
        {
            var isOutdoor = from.FloorId is null && to.FloorId is null && e.EdgeType == "WALK";
            var costSec = e.EdgeType switch
            {
                "ELEVATOR" => 3.5,
                "STAIRS" => to.PosY > from.PosY ? 12.5 : 8.5,
                "SKYBRIDGE" => (e.WeightM / 1.25) * (preferCovered ? 0.65 : 0.95),
                _ => (e.WeightM / 1.25) * (isOutdoor && preferCovered ? 3.2 : 1.0),
            };
            if (!adj.TryGetValue(from.Id, out var list))
            {
                list = [];
                adj[from.Id] = list;
            }
            list.Add((to.Id, e.WeightM, costSec, e.EdgeType));
        }

        foreach (var e in edges)
        {
            if (accessibleOnly && (!e.IsAccessible || e.EdgeType == "STAIRS")) continue;
            if (!nodeMap.TryGetValue(e.FromId, out var from) || !nodeMap.TryGetValue(e.ToId, out var to)) continue;
            if (from.IsBlocked || to.IsBlocked) continue;
            if (accessibleOnly && (!from.IsAccessible || !to.IsAccessible)) continue;
            Push(from, to, e);
            Push(to, from, e);
        }

        var gScore = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [startNode.Id] = 0 };
        var distM = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [startNode.Id] = 0 };
        var prev = new Dictionary<string, (string NodeId, string EdgeType, double DistM)>(StringComparer.OrdinalIgnoreCase);
        var pq = new PriorityQueue<string, double>();
        var closed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        pq.Enqueue(startNode.Id, algorithm == "astar" ? Dist3D(startNode, targetNode) / 1.4 : 0);

        while (pq.TryDequeue(out var currentId, out _))
        {
            if (!closed.Add(currentId)) continue;
            if (string.Equals(currentId, targetNode.Id, StringComparison.OrdinalIgnoreCase)) break;
            if (!adj.TryGetValue(currentId, out var neighbors)) continue;

            var curG = gScore[currentId];
            var curD = distM[currentId];
            var prevEdge = prev.TryGetValue(currentId, out var pInfo) ? pInfo.EdgeType : null;

            foreach (var edge in neighbors)
            {
                if (closed.Contains(edge.To)) continue;
                var waitPenalty = edge.EdgeType == "ELEVATOR" && prevEdge != "ELEVATOR" ? (accessibleOnly ? 10.0 : 18.0) : 0.0;
                var tentative = curG + edge.CostSec + waitPenalty;
                if (!gScore.TryGetValue(edge.To, out var existing) || tentative < existing)
                {
                    gScore[edge.To] = tentative;
                    distM[edge.To] = curD + edge.DistM;
                    prev[edge.To] = (currentId, edge.EdgeType, edge.DistM);
                    var h = algorithm == "astar" ? Dist3D(nodeMap[edge.To], targetNode) / 1.4 : 0.0;
                    pq.Enqueue(edge.To, tentative + h);
                }
            }
        }

        if (!gScore.ContainsKey(targetNode.Id))
            return new SearchRun(false, 0, 0, 0, 0, false, false, [], []);

        var chain = new List<(NavGraphNode Node, string? EdgeType, double DistFromPrev)>();
        var cursor = targetNode.Id;
        while (cursor is not null)
        {
            var n = nodeMap[cursor];
            if (prev.TryGetValue(cursor, out var p))
            {
                chain.Add((n, p.EdgeType, Math.Round(p.DistM * 10.0) / 10.0));
                cursor = p.NodeId;
            }
            else
            {
                chain.Add((n, null, 0));
                cursor = null;
            }
        }
        chain.Reverse();

        var floorTransitions = 0;
        var usedElevator = false;
        var usedSkybridge = false;
        var pathPoints = new List<CampusNavStepDto>(chain.Count);

        for (var idx = 0; idx < chain.Count; idx++)
        {
            var item = chain[idx];
            if (idx > 0 && chain[idx - 1].Node.FloorId != item.Node.FloorId && item.Node.FloorId is not null && chain[idx - 1].Node.FloorId is not null)
                floorTransitions++;
            if (item.EdgeType == "ELEVATOR") usedElevator = true;
            if (item.EdgeType == "SKYBRIDGE") usedSkybridge = true;

            pathPoints.Add(new CampusNavStepDto(
                idx + 1, item.Node.Id, item.Node.Label, item.Node.NodeType,
                item.Node.BuildingId, item.Node.FloorId, item.EdgeType,
                idx == 0 ? "START" : idx == chain.Count - 1 ? "ARRIVE" : "STRAIGHT",
                item.DistFromPrev, item.Node.Label, [item.Node.PosX, item.Node.PosY, item.Node.PosZ]));
        }

        var steps = new List<CampusNavStepDto>();
        void PushStep(NavGraphNode n, string? edgeType, string maneuver, double d, string text)
        {
            steps.Add(new CampusNavStepDto(
                steps.Count + 1, n.Id, n.Label, n.NodeType, n.BuildingId, n.FloorId, edgeType, maneuver,
                Math.Round(d * 10.0) / 10.0, text, [n.PosX, n.PosY, n.PosZ]));
        }

        if (chain.Count > 0)
            PushStep(chain[0].Node, null, "START", 0, $"Xuất phát tại {chain[0].Node.Label}");

        var i = 1;
        while (i < chain.Count)
        {
            var cur = chain[i];
            if (cur.EdgeType is "ELEVATOR" or "STAIRS")
            {
                var mode = cur.EdgeType;
                var startRide = chain[i - 1].Node;
                var rideDist = 0.0;
                var hops = 0;
                var endIdx = i;
                while (endIdx < chain.Count && chain[endIdx].EdgeType == mode)
                {
                    rideDist += chain[endIdx].DistFromPrev;
                    hops++;
                    endIdx++;
                }
                var endRide = chain[endIdx - 1].Node;
                var fromF = ParseFloorNum(startRide.FloorId);
                var toF = ParseFloorNum(endRide.FloorId);
                var up = endRide.PosY >= startRide.PosY;
                var dirWord = up ? "lên" : "xuống";
                var bName = BldgShort(endRide.BuildingId);
                var span = fromF.HasValue && toF.HasValue ? $"từ Tầng {fromF} {dirWord} Tầng {toF} ({hops} tầng)" : $"{dirWord} {hops} tầng";
                var maneuver = mode == "ELEVATOR" ? (up ? "ELEVATOR_UP" : "ELEVATOR_DOWN") : (up ? "STAIRS_UP" : "STAIRS_DOWN");
                var text = mode == "ELEVATOR" ? $"Đi thang máy {bName} {span}" : $"Đi cầu thang bộ {bName} {span}";
                PushStep(endRide, mode, maneuver, rideDist, text);
                i = endIdx;
                continue;
            }

            if (cur.EdgeType == "SKYBRIDGE")
            {
                PushStep(cur.Node, "SKYBRIDGE", "SKYBRIDGE", cur.DistFromPrev,
                    $"Đi qua Cầu nối cam Tầng 3 sang {BldgShort(cur.Node.BuildingId)} ({cur.DistFromPrev}m)");
                i++;
                continue;
            }

            var segDist = cur.DistFromPrev;
            var segEndIdx = i;
            while (segEndIdx + 1 < chain.Count)
            {
                var next = chain[segEndIdx + 1];
                if (next.EdgeType != "WALK") break;
                var curEndNode = chain[segEndIdx].Node;
                if (curEndNode.NodeType is "ENTRANCE" or "GATE" or "SKYBRIDGE" or "DOOR") break;
                if (ClassifyTurn(chain[segEndIdx - 1].Node, curEndNode, next.Node) != "STRAIGHT") break;
                segEndIdx++;
                segDist += chain[segEndIdx].DistFromPrev;
            }

            var endItem = chain[segEndIdx];
            var isFinal = segEndIdx == chain.Count - 1;
            var rounded = Math.Round(segDist * 10.0) / 10.0;
            var turn = i >= 2 && chain[i - 1].EdgeType == "WALK"
                ? ClassifyTurn(chain[i - 2].Node, chain[i - 1].Node, chain[i].Node)
                : "STRAIGHT";

            string textOut;
            string maneuverOut;
            if (isFinal)
            {
                var sideHint = turn == "LEFT" ? " (bên trái)" : turn == "RIGHT" ? " (bên phải)" : "";
                textOut = $"Đến đích: {endItem.Node.Label}{sideHint} ({rounded}m)";
                maneuverOut = "ARRIVE";
            }
            else if (endItem.Node.NodeType is "ELEVATOR" or "STAIRS")
            {
                var prefix = turn == "LEFT" ? "Rẽ trái đi" : turn == "RIGHT" ? "Rẽ phải đi" : "Đi thẳng";
                textOut = $"{prefix} tới {endItem.Node.Label} ({rounded}m)";
                maneuverOut = turn;
            }
            else if (endItem.Node.NodeType == "ENTRANCE")
            {
                var prefix = turn == "LEFT" ? "Rẽ trái vào" : turn == "RIGHT" ? "Rẽ phải vào" : "Đi thẳng vào";
                textOut = $"{prefix} {endItem.Node.Label} ({rounded}m)";
                maneuverOut = turn;
            }
            else
            {
                var prefix = turn == "LEFT" ? "Rẽ trái dọc" : turn == "RIGHT" ? "Rẽ phải dọc" : "Đi thẳng theo";
                textOut = $"{prefix} {endItem.Node.Label} ({rounded}m)";
                maneuverOut = turn;
            }

            PushStep(endItem.Node, "WALK", maneuverOut, rounded, textOut);
            i = segEndIdx + 1;
        }

        var totalM = Math.Round(distM[targetNode.Id] * 10.0) / 10.0;
        var totalSec = Math.Max(15, (int)Math.Round(gScore[targetNode.Id]));
        var totalMin = Math.Max(1, (int)Math.Ceiling(totalSec / 60.0));
        return new SearchRun(true, totalM, totalSec, totalMin, floorTransitions, usedElevator, usedSkybridge, steps, pathPoints);
    }
}
