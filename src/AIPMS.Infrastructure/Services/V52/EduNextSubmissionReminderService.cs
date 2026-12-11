using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.V52;

public sealed class EduNextSubmissionReminderService(
    AipmsDbContext db,
    IConfiguration config) : IEduNextReminderService
{
    internal static string BuildOccurrenceKey(long projectId, DateTime nowUtc) =>
        $"{IEduNextReminderService.NotificationType}:{projectId}:{nowUtc:yyyyMMdd}";

    public async Task<IReadOnlyList<long>> GetPendingProjectIdsAsync(long afterId, int batchSize, CancellationToken ct = default)
    {
        var take = Math.Clamp(batchSize, 1, 200);
        return await db.Projects.AsNoTracking()
            .Where(p => p.Id > afterId
                && p.Status == "FINAL_SUBMISSION"
                && db.Set<FinalSubmission>().Any(fs => fs.ProjectId == p.Id && fs.EdunextSubmittedAt == null))
            .OrderBy(p => p.Id)
            .Select(p => p.Id)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<bool> ProcessProjectAsync(long projectId, DateTime nowUtc, CancellationToken ct = default)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId && p.Status == "FINAL_SUBMISSION")
            .Select(p => new
            {
                p.Id,
                p.Code,
                p.Title,
                p.TeamId,
                SemesterId = p.Team.AcademicSemesterId,
                OrganizationId = p.Team.AcademicSemester.OrganizationId
            })
            .SingleOrDefaultAsync(ct);

        if (project is null) return false;

        var latestSubmission = await db.Set<FinalSubmission>().AsNoTracking()
            .Where(fs => fs.ProjectId == projectId)
            .OrderByDescending(fs => fs.Id)
            .Select(fs => new { fs.Id, fs.EdunextSubmittedAt })
            .FirstOrDefaultAsync(ct);

        if (latestSubmission is null || latestSubmission.EdunextSubmittedAt.HasValue)
            return false;

        var occurrenceKey = BuildOccurrenceKey(projectId, nowUtc);
        var alreadySent = await db.Set<ScheduledNotificationOccurrence>().AsNoTracking()
            .AnyAsync(x => x.ProjectId == projectId && x.OccurrenceKey == occurrenceKey, ct);
        if (alreadySent) return false;

        var leaderIds = await db.TeamMembers.AsNoTracking()
            .Where(tm => tm.TeamId == project.TeamId && tm.LeftAt == null && tm.IsLeader && tm.User.Status == "ACTIVE")
            .Select(tm => tm.UserId)
            .ToListAsync(ct);

        if (leaderIds.Count == 0)
        {
            leaderIds = await db.TeamMembers.AsNoTracking()
                .Where(tm => tm.TeamId == project.TeamId && tm.LeftAt == null && tm.User.Status == "ACTIVE")
                .Select(tm => tm.UserId)
                .ToListAsync(ct);
        }

        if (leaderIds.Count == 0) return false;

        var eduNextUrl = await db.ExternalPortalConfigs.AsNoTracking()
            .Where(c => c.OrganizationId == project.OrganizationId
                && c.AcademicSemesterId == project.SemesterId
                && c.PortalType == "EDUNEXT")
            .OrderByDescending(c => c.DepartmentId.HasValue)
            .ThenByDescending(c => c.UpdatedAt)
            .Select(c => c.Url)
            .FirstOrDefaultAsync(ct)
            ?? (config["ExternalPortals:EduNextUrl"] is { Length: > 0 } cfg ? cfg : "https://fu-edunext.fpt.edu.vn");

        var title = $"Nhắc nộp biên nhận EduNext — {project.Code}";
        var content = $"Đồ án \"{project.Title}\" ({project.Code}) đã xác nhận hồ sơ cuối kỳ nhưng chưa cập nhật biên nhận nộp trên cổng EduNext. Vui lòng hoàn tất nộp bài tại {eduNextUrl} và dán link biên nhận vào AI-PMS.";

        var notification = new M.Notification
        {
            NotificationType = IEduNextReminderService.NotificationType,
            Title = title.Length <= 255 ? title : title[..255],
            Content = content,
            RelatedEntityType = "PROJECT",
            RelatedEntityId = projectId,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        };

        foreach (var uid in leaderIds.Distinct())
        {
            notification.NotificationRecipients.Add(new M.NotificationRecipient
            {
                UserId = uid,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc,
                DeliveredAt = nowUtc
            });
        }

        var occurrence = new ScheduledNotificationOccurrence
        {
            ProjectId = projectId,
            OccurrenceKey = occurrenceKey,
            Notification = notification
        };

        db.Set<ScheduledNotificationOccurrence>().Add(occurrence);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
