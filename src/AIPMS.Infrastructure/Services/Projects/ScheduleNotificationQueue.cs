using System.Threading.Tasks;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal static class ScheduleNotificationQueue
{
    public static async Task Gate3(AipmsDbContext db, long actor, long projectId, long gateId,
        long scriptId, DateTime now, bool changed, CancellationToken ct)
    {
        var students = await db.TeamMembers.AsNoTracking().Where(m => m.Team.Project != null
            && m.Team.Project.Id == projectId && m.LeftAt == null).Select(m => m.UserId).ToArrayAsync(ct);
        var reviewers = await db.GateReviewerAssignments.AsNoTracking().Where(a => a.GateInstanceId == gateId
            && a.Status != "REVOKED").Select(a => a.ReviewerId).ToArrayAsync(ct);
        var supervisors = await db.SupervisorAssignments.AsNoTracking().Where(a => a.ProjectId == projectId
            && a.EndedAt == null).Select(a => a.SupervisorProfile.UserId).ToArrayAsync(ct);
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title }).FirstOrDefaultAsync(ct);
        var codeSuffix = string.IsNullOrWhiteSpace(project?.Code) ? "" : $" đồ án {project.Code}";
        var projectFull = project is null ? "của đồ án" : $"của đồ án {NotificationDetailFormatter.FormatProject(project.Code, project.Title)}";
        var rawTitle = changed
            ? $"Lịch Cổng kiểm duyệt 3 (G3){codeSuffix} đã thay đổi"
            : $"Lịch Cổng kiểm duyệt 3 (G3){codeSuffix} đã được công bố";
        var lead = changed
            ? $"Lịch Cổng kiểm duyệt 3 (G3) {projectFull} vừa được cập nhật. Vui lòng kiểm tra thời gian và địa điểm mới bên dưới."
            : $"Lịch Cổng kiểm duyệt 3 (G3) {projectFull} đã được công bố. Vui lòng chuẩn bị đầy đủ tài liệu và tham dự đúng giờ.";
        var details = await NotificationDetailFormatter.LoadGate3DetailsAsync(db, projectId, gateId, scriptId, ct);
        var content = details.Count > 0
            ? NotificationDetailFormatter.BuildBody(lead, details)
            : lead;
        await Queue(db, actor, students.Concat(reviewers).Concat(supervisors).Distinct().ToArray(),
            changed ? "REVIEW_GATE_3_SCHEDULE_CHANGED" : "REVIEW_GATE_3_SCHEDULED",
            NotificationDetailFormatter.Truncate(rawTitle),
            content, "GATE_SESSION_SCRIPT",
            scriptId, now, ct);
    }

    public static async Task Defense(AipmsDbContext db, long actor, long projectId,
        long committeeId, long sessionId, DateTime now, bool changed, CancellationToken ct)
    {
        var students = await db.TeamMembers.AsNoTracking().Where(m => m.Team.Project != null
            && m.Team.Project.Id == projectId && m.LeftAt == null).Select(m => m.UserId).ToArrayAsync(ct);
        var members = await db.Set<DefenseCommitteeMember>().AsNoTracking().Where(m => m.CommitteeId == committeeId)
            .Select(m => m.UserId).ToArrayAsync(ct);
        var supervisors = await db.SupervisorAssignments.AsNoTracking().Where(a => a.ProjectId == projectId
            && a.EndedAt == null).Select(a => a.SupervisorProfile.UserId).ToArrayAsync(ct);
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title }).FirstOrDefaultAsync(ct);
        var codeSuffix = string.IsNullOrWhiteSpace(project?.Code) ? "" : $" đồ án {project.Code}";
        var projectFull = project is null ? "của đồ án" : $"của đồ án {NotificationDetailFormatter.FormatProject(project.Code, project.Title)}";
        var rawTitle = changed
            ? $"Lịch bảo vệ{codeSuffix} đã thay đổi"
            : $"Lịch bảo vệ{codeSuffix} đã được công bố";
        var lead = changed
            ? $"Lịch bảo vệ {projectFull} vừa được cập nhật. Vui lòng kiểm tra thời gian, phòng bảo vệ và hội đồng mới bên dưới."
            : $"Lịch bảo vệ {projectFull} đã được công bố. Vui lòng chuẩn bị slide, sản phẩm demo và có mặt trước giờ bảo vệ ít nhất 15 phút.";
        var details = await NotificationDetailFormatter.LoadDefenseDetailsAsync(db, projectId, committeeId, sessionId, ct);
        var content = details.Count > 0
            ? NotificationDetailFormatter.BuildBody(lead, details)
            : lead;
        await Queue(db, actor, students.Concat(members).Concat(supervisors).Distinct().ToArray(),
            changed ? "DEFENSE_SCHEDULE_CHANGED" : "DEFENSE_SCHEDULED",
            NotificationDetailFormatter.Truncate(rawTitle),
            content, "DEFENSE_SESSION",
            sessionId, now, ct);
    }

    private static async Task Queue(AipmsDbContext db, long actor, long[] recipientIds,
        string type, string title, string content, string entityType, long entityId, DateTime now, CancellationToken ct)
    {
        var active = await db.Users.AsNoTracking().Where(u => recipientIds.Contains(u.Id) && u.Status == "ACTIVE")
            .Select(u => u.Id).ToArrayAsync(ct);
        if (active.Length == 0) return;
        var notification = new M.Notification { CreatedBy = actor, NotificationType = type,
            Title = title, Content = content, RelatedEntityType = entityType, RelatedEntityId = entityId,
            CreatedAt = now, UpdatedAt = now,
            NotificationRecipients = active.Select(id => new M.NotificationRecipient { UserId = id,
                CreatedAt = now, UpdatedAt = now, DeliveredAt = now }).ToArray() };
        db.Add(notification); await db.SaveChangesAsync(ct);
        db.AddRange(notification.NotificationRecipients.Select(r => new NotificationEmailDelivery {
            NotificationRecipientId = r.Id, NextAttemptAt = now }));
        await db.SaveChangesAsync(ct);
    }
}
