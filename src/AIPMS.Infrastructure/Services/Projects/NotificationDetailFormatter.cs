using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal static class NotificationDetailFormatter
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public static string Truncate(string value, int maxLength = 255) =>
        value.Length <= maxLength ? value : value[..maxLength];

    public static string CleanInline(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();

    public static string FormatVnDateTime(DateTime utcTime) =>
        DateTime.SpecifyKind(utcTime, DateTimeKind.Utc)
            .Add(VietnamOffset)
            .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public static string FormatVnDateTime(DateTimeOffset time) =>
        time.ToOffset(VietnamOffset)
            .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public static string FormatVnDate(DateOnly date) =>
        date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public static string FormatVnTimeRange(DateTime startUtc, DateTime? endUtc)
    {
        var startVn = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc).Add(VietnamOffset);
        if (!endUtc.HasValue || endUtc.Value <= startUtc)
            return $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)";

        var endVn = DateTime.SpecifyKind(endUtc.Value, DateTimeKind.Utc).Add(VietnamOffset);
        return startVn.Date == endVn.Date
            ? $"{startVn.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}, {startVn.ToString("HH:mm", CultureInfo.InvariantCulture)} – {endVn.ToString("HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)"
            : $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} – {endVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)";
    }

    public static string FormatVnTimeRange(DateTimeOffset start, DateTimeOffset? end)
    {
        var startVn = start.ToOffset(VietnamOffset);
        if (!end.HasValue || end.Value <= start)
            return $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)";

        var endVn = end.Value.ToOffset(VietnamOffset);
        return startVn.Date == endVn.Date
            ? $"{startVn.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}, {startVn.ToString("HH:mm", CultureInfo.InvariantCulture)} – {endVn.ToString("HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)"
            : $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} – {endVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (Việt Nam, UTC+7)";
    }

    public static string FormatProject(string? code, string? title, string fallback = "đồ án của bạn")
    {
        var c = CleanInline(code);
        var t = CleanInline(title);
        if (c.Length == 0) return t.Length == 0 ? fallback : t;
        return t.Length == 0 ? c : $"{c} - {t}";
    }

    public static string? FormatTeam(string? code, string? name)
    {
        var c = CleanInline(code);
        var n = CleanInline(name);
        if (n.Length == 0) return c.Length == 0 ? null : c;
        if (c.Length == 0 || n.Contains(c, StringComparison.OrdinalIgnoreCase)) return n;
        return $"{n} ({c})";
    }

    public static string? FormatRoom(Room? room, string? fallbackRoomText)
    {
        if (room is not null && !string.IsNullOrWhiteSpace(room.Code))
        {
            var code = CleanInline(room.Code);
            var label = code.StartsWith("Phòng", StringComparison.OrdinalIgnoreCase) ? code : $"Phòng {code}";
            var details = new List<string>(2);
            var building = CleanInline(room.Building);
            if (building.Length > 0)
                details.Add(building.StartsWith("Tòa", StringComparison.OrdinalIgnoreCase) ? building : $"Tòa {building}");
            if (room.Floor > 0)
                details.Add($"Tầng {room.Floor}");
            return details.Count > 0 ? $"{label} ({string.Join(", ", details)})" : label;
        }

        var fallback = CleanInline(fallbackRoomText);
        if (fallback.Length == 0) return null;
        return fallback.StartsWith("Phòng", StringComparison.OrdinalIgnoreCase)
            || fallback.StartsWith("Room", StringComparison.OrdinalIgnoreCase)
            ? fallback
            : $"Phòng {fallback}";
    }

    public static string CommitteeRoleLabel(string? role) => (role ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "CHAIR" => "Chủ tịch",
        "SECRETARY" => "Thư ký",
        "REVIEWER" => "Phản biện",
        "MEMBER" => "Ủy viên",
        _ => "Thành viên"
    };

    public static string GateSessionRoleLabel(string? role) => (role ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "CHAIR" => "Chủ trì",
        "SECRETARY" => "Thư ký",
        _ => "Phản biện"
    };

    public static string ScopeLabel(string? scope, string? majorName = null, string? studentName = null) =>
        (scope ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "COMMON" => "Chung toàn đồ án",
            "MAJOR_SPECIFIC" => string.IsNullOrWhiteSpace(majorName) ? "Theo chuyên ngành" : $"Chuyên ngành {CleanInline(majorName)}",
            "INDIVIDUAL" => string.IsNullOrWhiteSpace(studentName) ? "Cá nhân sinh viên" : $"Cá nhân sinh viên ({CleanInline(studentName)})",
            _ => string.IsNullOrWhiteSpace(scope) ? "Toàn bộ đồ án" : CleanInline(scope)
        };

    public static string EvaluationStageLabel(string? stage, string? evaluationType = null)
    {
        var normalizedStage = (stage ?? string.Empty).Trim().ToUpperInvariant();
        if (normalizedStage == "COLD") return "Chấm phản biện kín (Chấm nguội)";
        if (normalizedStage == "DEFENSE") return "Chấm bảo vệ trước hội đồng";
        if (normalizedStage == "PROCESS") return "Chấm điểm quá trình (20%)";

        return (evaluationType ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "COLD" => "Chấm phản biện kín (Chấm nguội)",
            "DEFENSE" => "Chấm bảo vệ trước hội đồng",
            "SUPERVISOR" => "Đánh giá của giảng viên hướng dẫn",
            "REVIEWER" => "Đánh giá phản biện",
            _ => "Chấm đánh giá đồ án"
        };
    }

    public static string GateModeLabel(string? mode) => (mode ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "OFFLINE" => "Trực tiếp tại phòng",
        "ONLINE" => "Trực tuyến (Phòng họp video AI-PMS)",
        "HYBRID" => "Kết hợp trực tiếp & trực tuyến",
        _ => "Theo lịch công bố"
    };

    public static string SupervisorRoleLabel(string? assignmentType, bool isPrimary, string? majorName = null)
    {
        if (isPrimary || string.Equals(assignmentType, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            return "Giảng viên hướng dẫn chính";
        var major = CleanInline(majorName);
        return major.Length > 0
            ? $"Giảng viên hướng dẫn chuyên ngành ({major})"
            : "Giảng viên hướng dẫn chuyên ngành";
    }

    public static string BuildBody(string lead, IEnumerable<(string Label, string? Value)> bullets, string? closingNote = null)
    {
        var lines = new List<string> { lead.Trim() };
        foreach (var (label, value) in bullets)
        {
            var cleaned = CleanInline(value);
            if (cleaned.Length > 0)
                lines.Add($"• {label}: {cleaned}");
        }
        if (!string.IsNullOrWhiteSpace(closingNote))
            lines.Add(closingNote.Trim());
        return string.Join('\n', lines);
    }

    public static async Task<List<(string Label, string? Value)>> LoadDefenseDetailsAsync(
        AipmsDbContext db,
        long projectId,
        long? committeeId,
        long sessionId,
        CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                p.Code,
                p.Title,
                TeamCode = p.Team != null ? p.Team.Code : null,
                TeamName = p.Team != null ? p.Team.Name : null
            })
            .FirstOrDefaultAsync(ct);

        var session = await db.Set<DefenseSession>().AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Id, s.CommitteeId, s.StartAt, s.EndAt, s.Room, s.RoomId, s.Status, s.SlotDurationMinutes, s.CancellationReason })
            .FirstOrDefaultAsync(ct);

        var effectiveCommitteeId = committeeId ?? session?.CommitteeId;
        Room? room = null;
        if (session?.RoomId is long roomId)
            room = await db.Set<Room>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == roomId, ct);

        string? committeeName = null;
        string? membersSummary = null;
        if (effectiveCommitteeId is long cid && cid > 0)
        {
            committeeName = await db.Set<DefenseCommittee>().AsNoTracking()
                .Where(c => c.Id == cid)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(ct);

            var members = await db.Set<DefenseCommitteeMember>().AsNoTracking()
                .Where(m => m.CommitteeId == cid)
                .Join(db.Users.AsNoTracking(), m => m.UserId, u => u.Id, (m, u) => new { m.Role, u.FullName })
                .ToListAsync(ct);

            if (members.Count > 0)
            {
                membersSummary = string.Join(", ", members
                    .OrderBy(m => m.Role == "CHAIR" ? 0 : m.Role == "SECRETARY" ? 1 : 2)
                    .ThenBy(m => m.FullName)
                    .Select(m => $"{CleanInline(m.FullName)} ({CommitteeRoleLabel(m.Role)})"));
            }
        }

        var bullets = new List<(string Label, string? Value)>();
        if (project is not null)
            bullets.Add(("Đồ án", FormatProject(project.Code, project.Title)));
        var teamLabel = FormatTeam(project?.TeamCode, project?.TeamName);
        if (teamLabel is not null)
            bullets.Add(("Nhóm thực hiện", teamLabel));
        if (session is not null)
        {
            bullets.Add(("Thời gian", FormatVnTimeRange(session.StartAt, session.EndAt)));
            var roomDisplay = FormatRoom(room, session.Room);
            if (roomDisplay is not null)
                bullets.Add(("Phòng bảo vệ", roomDisplay));
            if (session.SlotDurationMinutes > 0)
                bullets.Add(("Thời lượng dự kiến", $"{session.SlotDurationMinutes} phút"));
        }
        if (!string.IsNullOrWhiteSpace(committeeName))
            bullets.Add(("Hội đồng bảo vệ", committeeName));
        if (!string.IsNullOrWhiteSpace(membersSummary))
            bullets.Add(("Thành viên hội đồng", membersSummary));

        return bullets;
    }

    public static async Task<List<(string Label, string? Value)>> LoadGate3DetailsAsync(
        AipmsDbContext db,
        long projectId,
        long gateId,
        long scriptId,
        CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                p.Code,
                p.Title,
                TeamCode = p.Team != null ? p.Team.Code : null,
                TeamName = p.Team != null ? p.Team.Name : null
            })
            .FirstOrDefaultAsync(ct);

        var script = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => s.Id == scriptId)
            .Select(s => new { s.Id, s.Mode, s.RoomId, s.ScheduledStartAt, s.ScheduledEndAt })
            .FirstOrDefaultAsync(ct);

        Room? room = null;
        if (script?.RoomId is long roomId)
            room = await db.Set<Room>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == roomId, ct);

        var reviewers = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gateId && a.Status != "REVOKED")
            .Join(db.Users.AsNoTracking(), a => a.ReviewerId, u => u.Id, (a, u) => new { a.SessionRole, u.FullName })
            .ToListAsync(ct);

        var reviewerSummary = reviewers.Count == 0
            ? null
            : string.Join(", ", reviewers
                .GroupBy(r => r.FullName)
                .Select(g => g.OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2).First())
                .OrderBy(r => r.SessionRole == "CHAIR" ? 0 : r.SessionRole == "SECRETARY" ? 1 : 2)
                .ThenBy(r => r.FullName)
                .Select(r => $"{CleanInline(r.FullName)} ({GateSessionRoleLabel(r.SessionRole)})"));

        var bullets = new List<(string Label, string? Value)>();
        if (project is not null)
            bullets.Add(("Đồ án", FormatProject(project.Code, project.Title)));
        var teamLabel = FormatTeam(project?.TeamCode, project?.TeamName);
        if (teamLabel is not null)
            bullets.Add(("Nhóm thực hiện", teamLabel));
        if (script is not null)
        {
            bullets.Add(("Thời gian", FormatVnTimeRange(script.ScheduledStartAt, script.ScheduledEndAt)));
            bullets.Add(("Hình thức", GateModeLabel(script.Mode)));
            var roomDisplay = FormatRoom(room, null)
                ?? (string.Equals(script.Mode, "ONLINE", StringComparison.OrdinalIgnoreCase)
                    ? "Phòng họp video trực tuyến trên AI-PMS"
                    : null);
            if (roomDisplay is not null)
                bullets.Add(("Phòng / Địa điểm", roomDisplay));
        }
        if (!string.IsNullOrWhiteSpace(reviewerSummary))
            bullets.Add(("Hội đồng thẩm định G3", reviewerSummary));

        return bullets;
    }

    public static async Task<List<(string Label, string? Value)>> LoadGateOnlineDetailsAsync(
        AipmsDbContext db,
        long projectId,
        long gateId,
        long scriptId,
        string? extraReason,
        CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                p.Code,
                p.Title,
                TeamCode = p.Team != null ? p.Team.Code : null,
                TeamName = p.Team != null ? p.Team.Name : null
            })
            .FirstOrDefaultAsync(ct);

        var gate = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.Id == gateId)
            .Select(g => new { g.Code, g.Title, g.Sequence })
            .FirstOrDefaultAsync(ct);

        var script = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => s.Id == scriptId)
            .Select(s => new { s.Id, s.Mode, s.ScheduledStartAt, s.ScheduledEndAt, s.MeetingId })
            .FirstOrDefaultAsync(ct);

        var reviewers = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gateId && a.Status != "REVOKED")
            .Join(db.Users.AsNoTracking(), a => a.ReviewerId, u => u.Id, (a, u) => new { a.SessionRole, u.FullName })
            .ToListAsync(ct);

        var reviewerSummary = reviewers.Count == 0
            ? null
            : string.Join(", ", reviewers
                .GroupBy(r => r.FullName)
                .Select(g => g.OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2).First())
                .OrderBy(r => r.SessionRole == "CHAIR" ? 0 : r.SessionRole == "SECRETARY" ? 1 : 2)
                .ThenBy(r => r.FullName)
                .Select(r => $"{CleanInline(r.FullName)} ({GateSessionRoleLabel(r.SessionRole)})"));

        var bullets = new List<(string Label, string? Value)>();
        if (project is not null)
            bullets.Add(("Đồ án", FormatProject(project.Code, project.Title)));
        var teamLabel = FormatTeam(project?.TeamCode, project?.TeamName);
        if (teamLabel is not null)
            bullets.Add(("Nhóm thực hiện", teamLabel));
        if (gate is not null)
            bullets.Add(("Cổng kiểm duyệt", string.IsNullOrWhiteSpace(gate.Title) ? gate.Code : $"{gate.Code} – {gate.Title}"));
        if (script is not null)
        {
            bullets.Add(("Thời gian họp", FormatVnTimeRange(script.ScheduledStartAt, script.ScheduledEndAt)));
            bullets.Add(("Hình thức", GateModeLabel(script.Mode)));
            bullets.Add(("Phòng họp", "Phòng họp video trực tuyến (LiveKit) trên AI-PMS"));
        }
        if (!string.IsNullOrWhiteSpace(reviewerSummary))
            bullets.Add(("Hội đồng phản biện", reviewerSummary));
        if (!string.IsNullOrWhiteSpace(extraReason))
            bullets.Add(("Lý do điều chỉnh", CleanInline(extraReason)));

        return bullets;
    }
}
