using System.Threading.Tasks;
using AIPMS.Application.Features.Appeals;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ResultAppealService
{
    private async Task NotifyWindowOpened(long projectId, ResultAppealWindow window, IReadOnlyList<AppealWindowTarget> targets, CancellationToken ct)
    {
        var studentIds = targets.Where(t => t.StudentId.HasValue && t.StudentId.Value > 0)
            .Select(t => t.StudentId!.Value).Distinct().ToArray();
        if (studentIds.Length == 0) return;

        var recipients = await db.Users.AsNoTracking()
            .Where(u => studentIds.Contains(u.Id) && u.Status == "ACTIVE" && u.Id != Actor)
            .Select(u => u.Id).ToArrayAsync(ct);
        if (recipients.Length == 0) return;

        var projectInfo = await db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title, TeamCode = p.Team != null ? p.Team.Code : null, TeamName = p.Team != null ? p.Team.Name : null })
            .FirstOrDefaultAsync(ct);
        var actorName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var codeSuffix = string.IsNullOrWhiteSpace(projectInfo?.Code) ? "" : $" - Đồ án {projectInfo.Code}";
        var projectFull = NotificationDetailFormatter.FormatProject(projectInfo?.Code, projectInfo?.Title);
        var opensVn = NotificationDetailFormatter.FormatVnDateTime(window.OpensAt);
        var closesVn = NotificationDetailFormatter.FormatVnDateTime(window.ClosesAt);
        var rawTitle = $"Mở cửa sổ phúc khảo kết quả{codeSuffix}";
        var safeTitle = NotificationDetailFormatter.Truncate(rawTitle);
        var content = NotificationDetailFormatter.BuildBody(
            $"Khoa chủ trì đã mở cửa sổ phúc khảo / đính chính kết quả cho đồ án {projectFull}. Nếu cần gửi yêu cầu, vui lòng thực hiện trong thời hạn quy định bên dưới.",
            [
                ("Đồ án", projectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(projectInfo?.TeamCode, projectInfo?.TeamName)),
                ("Thời gian mở", $"{opensVn} (Việt Nam, UTC+7)"),
                ("Hạn chót gửi yêu cầu", $"{closesVn} (Việt Nam, UTC+7)"),
                ("Người mở cửa sổ", actorName)
            ]);

        var inbox = new M.Notification
        {
            CreatedBy = Actor,
            NotificationType = "APPEAL_WINDOW_OPENED",
            Title = safeTitle,
            Content = content,
            RelatedEntityType = "PROJECT",
            RelatedEntityId = projectId,
            CreatedAt = Now,
            UpdatedAt = Now,
            NotificationRecipients = recipients.Select(id => new M.NotificationRecipient
            {
                UserId = id, CreatedAt = Now, UpdatedAt = Now, DeliveredAt = Now
            }).ToArray()
        };
        db.Add(inbox);
        await db.SaveChangesAsync(ct);
        db.AddRange(inbox.NotificationRecipients.Select(r => new NotificationEmailDelivery { NotificationRecipientId = r.Id, NextAttemptAt = Now }));
        await db.SaveChangesAsync(ct);
    }

    private async Task Notify(ResultAppealRequest row, string action, CancellationToken ct)
    {
        var project = (await transactions.GetProjectAsync(row.ProjectId, ct))!;
        var ids = new HashSet<long>();
        if (action is "APPEAL_REQUESTED" or "APPEAL_REVIEWED" or "APPEAL_SUPERVISOR_ERRATA")
            ids.UnionWith(await db.Users.Where(u => u.Status == "ACTIVE" && u.DepartmentId == project.LeadDepartmentId
                && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")).Select(u => u.Id).ToArrayAsync(ct));
        // TK-W4-02/09: For PROCESS_20_ERRATA, notify active Primary Supervisor immediately upon request creation.
        if (action == "APPEAL_REQUESTED" && row.AppealKind == "PROCESS_20_ERRATA")
        {
            ids.UnionWith(await db.SupervisorAssignments.AsNoTracking()
                .Where(a => a.ProjectId == row.ProjectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY")
                .Select(a => a.SupervisorProfile.UserId).ToArrayAsync(ct));
        }
        if (action == "APPEAL_REVIEWER_ASSIGNED" && row.ReviewerId is long reviewer) ids.Add(reviewer);
        if (action == "APPEAL_DECIDED")
        {
            ids.Add(row.RequestedBy);
            if (row.Status == "ACCEPTED") ids.UnionWith(await db.Set<ResultRevision>().Where(r => r.BundleId == row.BundleId && r.StudentId != null)
                .Select(r => r.StudentId!.Value).ToArrayAsync(ct));
            // Notify active Primary Supervisor(s) and participating department staff (Handoff #13)
            ids.UnionWith(await db.SupervisorAssignments.AsNoTracking()
                .Where(a => a.ProjectId == row.ProjectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY")
                .Select(a => a.SupervisorProfile.UserId).ToArrayAsync(ct));
            var projectDeptIds = project.DepartmentIds.ToArray();
            if (projectDeptIds.Length > 0)
            {
                ids.UnionWith(await db.Users.AsNoTracking()
                    .Where(u => u.Status == "ACTIVE" && u.DepartmentId.HasValue && projectDeptIds.Contains(u.DepartmentId.Value)
                        && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"))
                    .Select(u => u.Id).ToArrayAsync(ct));
            }
        }
        ids.Remove(Actor);
        var recipients = await db.Users.Where(u => ids.Contains(u.Id) && u.Status == "ACTIVE").Select(u => u.Id).ToArrayAsync(ct);
        if (recipients.Length == 0) return;
        var projectInfo = await db.Projects.AsNoTracking().Where(p => p.Id == row.ProjectId)
            .Select(p => new { p.Code, p.Title, TeamCode = p.Team != null ? p.Team.Code : null, TeamName = p.Team != null ? p.Team.Name : null })
            .FirstOrDefaultAsync(ct);
        var actorName = await db.Users.AsNoTracking().Where(u => u.Id == Actor)
            .Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var codeSuffix = string.IsNullOrWhiteSpace(projectInfo?.Code) ? "" : $" - Đồ án {projectInfo.Code}";
        var projectFull = NotificationDetailFormatter.FormatProject(projectInfo?.Code, projectInfo?.Title);
        var appealKindLabel = string.Equals(row.AppealKind, "PROCESS_20_ERRATA", StringComparison.OrdinalIgnoreCase)
            ? "Đính chính điểm quá trình 20%"
            : "Phúc khảo điểm đánh giá (80%)";
        var statusLabel = row.Status switch
        {
            "ACCEPTED" => "Chấp thuận",
            "REJECTED" => "Từ chối",
            "REVIEWED" => "Đã hoàn tất thẩm định",
            "UNDER_REVIEW" => "Đang thẩm định",
            _ => "Đang xử lý"
        };
        var teamLabel = NotificationDetailFormatter.FormatTeam(projectInfo?.TeamCode, projectInfo?.TeamName);
        var nowVn = $"{NotificationDetailFormatter.FormatVnDateTime(Now)} (Việt Nam, UTC+7)";
        var (rawTitle, lead, actorFieldLabel) = action switch
        {
            "APPEAL_REQUESTED" => (
                $"Yêu cầu phúc khảo điểm mới{codeSuffix}",
                $"{(string.IsNullOrWhiteSpace(actorName) ? "Sinh viên" : actorName)} đã gửi yêu cầu phúc khảo / đính chính kết quả cho đồ án {projectFull}. Vui lòng kiểm tra và phân công xử lý.",
                "Người gửi yêu cầu"),
            "APPEAL_REVIEWER_ASSIGNED" => (
                $"Phân công xem xét phúc khảo{codeSuffix}",
                $"Bạn đã được phân công xem xét và đánh giá yêu cầu phúc khảo kết quả cho đồ án {projectFull}.",
                "Người phân công"),
            "APPEAL_REVIEWED" => (
                $"Đã hoàn tất đánh giá phúc khảo{codeSuffix}",
                $"{(string.IsNullOrWhiteSpace(actorName) ? "Giảng viên phản biện" : actorName)} đã hoàn tất thẩm định yêu cầu phúc khảo cho đồ án {projectFull}. Vui lòng xem xét và ra quyết định cuối cùng.",
                "Giảng viên thẩm định"),
            "APPEAL_SUPERVISOR_ERRATA" => (
                $"GVHD Chính đã phản hồi đính chính 20%{codeSuffix}",
                $"{(string.IsNullOrWhiteSpace(actorName) ? "GVHD Chính" : actorName)} đã gửi phản hồi đính chính điểm quá trình 20% cho đồ án {projectFull}. Vui lòng xem trước và phê duyệt.",
                "GVHD Chính phản hồi"),
            "APPEAL_DECIDED" => (
                $"Kết quả phúc khảo{(string.IsNullOrWhiteSpace(projectInfo?.Code) ? "" : $" đồ án {projectInfo.Code}")}: {statusLabel}",
                $"Yêu cầu phúc khảo kết quả cho đồ án {projectFull} đã có quyết định cuối cùng: {statusLabel}.",
                "Người ra quyết định"),
            _ => (
                $"Cập nhật yêu cầu phúc khảo{codeSuffix}",
                $"Yêu cầu phúc khảo kết quả cho đồ án {projectFull} có cập nhật mới.",
                "Người thực hiện")
        };
        var content = NotificationDetailFormatter.BuildBody(
            lead,
            [
                ("Đồ án", projectFull),
                ("Nhóm thực hiện", teamLabel),
                ("Loại yêu cầu", appealKindLabel),
                ("Trạng thái", statusLabel),
                (actorFieldLabel, actorName),
                ("Thời điểm cập nhật", nowVn)
            ]);
        var safeTitle = NotificationDetailFormatter.Truncate(rawTitle);
        var inbox = new M.Notification
        {
            CreatedBy = Actor, NotificationType = action, Title = safeTitle,
            Content = content, RelatedEntityType = "PROJECT", RelatedEntityId = row.ProjectId,
            CreatedAt = Now, UpdatedAt = Now, NotificationRecipients = recipients.Select(id => new M.NotificationRecipient
            {
                UserId = id, CreatedAt = Now, UpdatedAt = Now, DeliveredAt = Now
            }).ToArray()
        };
        db.Add(inbox); await db.SaveChangesAsync(ct);
        db.AddRange(inbox.NotificationRecipients.Select(r => new NotificationEmailDelivery { NotificationRecipientId = r.Id, NextAttemptAt = Now }));
        await db.SaveChangesAsync(ct);
    }
}
