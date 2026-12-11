using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Projects.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class RiskAlertService(
    AipmsDbContext db,
    IProjectProgressDataReader progressReader,
    IProgressAnalysisService analysis,
    IOptions<RiskAlertSettings> options,
    IProjectHealthPulseCalculator? healthPulseCalculator = null,
    IMlProgressRiskPredictor? mlPredictor = null)
    : IRiskAlertService
{
    public async Task<IReadOnlyList<long>> GetProjectIdsAsync(long afterId, int limit, CancellationToken ct) =>
        await db.Projects.AsNoTracking().Where(p => p.Id > afterId && p.Status == "ACTIVE")
            .OrderBy(p => p.Id).Select(p => p.Id).Take(limit).ToListAsync(ct);

    public async Task ProcessProjectAsync(long projectId, DateTime nowUtc, CancellationToken ct)
    {
        if (nowUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC is required.", nameof(nowUtc));

        _ = options.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var project = await db.Projects.FromSqlInterpolated(
            $"SELECT * FROM dbo.projects WITH (UPDLOCK, HOLDLOCK) WHERE id = {projectId}")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (project is null || project.Status != "ACTIVE") return;

        var scope = await db.Teams.Where(t => t.Id == project.TeamId).Select(t => new
        {
            SemesterId = t.AcademicSemesterId,
            t.AcademicSemester.OrganizationId,
            t.AcademicSemester.Status,
            t.AcademicSemester.StartDate,
            t.AcademicSemester.EndDate,
            t.AcademicSemester.Organization.IsActive
        }).SingleAsync(ct);

        var today = DateOnly.FromDateTime(nowUtc);
        if (!scope.IsActive || scope.Status != "ACTIVE" || today < scope.StartDate || today > scope.EndDate) return;

        // TK-W2-13: Single unified 4-signal Health Pulse calculation
        var calculator = healthPulseCalculator ?? new ProjectHealthPulseCalculator(db);
        var pulse = await calculator.CalculateAsync(projectId, nowUtc, ct);
        if (pulse.Status is "INSUFFICIENT_DATA" or "GREEN") return;

        var riskLevel = HealthPulseMapping.ToRiskLevel(pulse.Status); // YELLOW -> MEDIUM, RED -> HIGH
        decimal riskScore = pulse.Status == "RED" ? 80m : 50m;

        var facts = await progressReader.GetProjectProgressFactsAsync(projectId, ct);
        var analyzed = facts is not null ? analysis.Analyze(facts, nowUtc, ct) : null;
        var summary = analyzed?.ProgressSummary;
        var overdueTasks = summary?.OverdueTasks ?? 0;
        var blockedTasks = pulse.Signals.BlockedOver48hCount;
        var unassignedTasks = summary?.UnassignedTasks ?? 0;
        var progressPercent = summary?.ProgressPercentage ?? 0.0;

        // AI-PMS V5.2: Combine Health Pulse + ONNX ML risk predictor (real 14 operational features matching ProgressRiskEnricher)
        if (mlPredictor is { IsAvailable: true } && analyzed is not null && summary is not null)
        {
            try
            {
                var snap = analyzed.FeatureSnapshot;
                var taskRows = await db.Tasks.AsNoTracking()
                    .Where(t => t.Milestone.ProjectId == projectId && t.DeletedAt == null)
                    .Select(t => new
                    {
                        t.Status,
                        t.DueAt,
                        t.UpdatedAt,
                        Returns = t.TaskStatusHistories.Count(h => h.OldStatus == "IN_REVIEW" && h.NewStatus == "IN_PROGRESS")
                    })
                    .ToArrayAsync(ct);

                var activeTasks = taskRows.Where(t => t.Status is not ("DONE" or "CANCELLED")).ToArray();
                var totalTasksCount = Math.Max(1, taskRows.Length);
                var activeCount = Math.Max(1, activeTasks.Length);
                var missingDeadlines = activeTasks.Count(t => t.DueAt == null);
                var staleCount = activeTasks.Count(t => t.UpdatedAt < nowUtc.AddDays(-7));
                var repeatedReturns = activeTasks.Count(t => t.Returns >= 2);
                var overdueActive = activeTasks.Count(t => t.DueAt < nowUtc);
                var blockedActive = activeTasks.Count(t => t.Status == "BLOCKED");

                var nearDeliverables = await db.Deliverables.AsNoTracking()
                    .Where(d => d.ProjectId == projectId && d.DueAt <= nowUtc.AddDays(7))
                    .Select(d => new { HasVersion = d.DeliverableVersions.Any() })
                    .ToArrayAsync(ct);
                var missingDeliverables = nearDeliverables.Count(d => !d.HasVersion);

                var activeMemberIds = await db.TeamMembers.AsNoTracking()
                    .Where(tm => tm.TeamId == project.TeamId && tm.LeftAt == null)
                    .Select(tm => tm.UserId)
                    .ToArrayAsync(ct);
                var missedMeetings = activeMemberIds.Length == 0
                    ? 0
                    : await db.Meetings.AsNoTracking()
                        .CountAsync(m => m.ProjectId == projectId && m.Status == "COMPLETED"
                            && m.StartAt >= nowUtc.AddDays(-30) && m.EndAt < nowUtc
                            && m.MeetingParticipants.Any(p => activeMemberIds.Contains(p.UserId) && p.AttendanceStatus == "ABSENT"), ct);

                var deadlineCoverage = activeTasks.Length == 0 ? 1.0 : (double)(activeTasks.Length - missingDeadlines) / activeTasks.Length;
                var taskCompletionRate = taskRows.Length == 0 ? (progressPercent / 100.0) : (double)summary.DoneTasks / totalTasksCount;
                var overdueRatio = snap.OverdueTaskRatio ?? (activeTasks.Length > missingDeadlines
                    ? (double)overdueActive / Math.Max(1, activeTasks.Length - missingDeadlines)
                    : 0.0);
                var blockedRatio = snap.BlockedTaskRatio ?? ((double)blockedActive / activeCount);

                var mlFeatures = new ProgressRiskMlFeatures(
                    OverdueTaskRatio: overdueRatio,
                    AverageTaskDelayDays: snap.AverageTaskDelayDays ?? 0.0,
                    BlockedTaskRatio: blockedRatio,
                    MilestoneCompletionRate: snap.MilestoneCompletionRate ?? 0.0,
                    MilestoneDelayDays: snap.MilestoneDelayDays ?? 0.0,
                    MilestoneNearDueCount: snap.MilestoneNearDueCount ?? 0,
                    MeetingFrequencyCount: snap.MeetingFrequencyCount ?? 0,
                    UnassignedTaskRatio: snap.UnassignedTaskRatio ?? 0.0,
                    StaleTaskRatio: activeTasks.Length == 0 ? 0.0 : (double)staleCount / activeCount,
                    MissingDeliverableRatio: nearDeliverables.Length == 0 ? 0.0 : (double)missingDeliverables / nearDeliverables.Length,
                    RepeatedReturnRatio: taskRows.Length == 0 ? 0.0 : (double)repeatedReturns / totalTasksCount,
                    MissedMeetingCount: missedMeetings,
                    DeadlineCoverageRatio: deadlineCoverage,
                    TaskCompletionRate: taskCompletionRate);

                var mlScore = mlPredictor.Predict(mlFeatures);
                if (mlScore is not null)
                {
                    var mlProb = (decimal)Math.Clamp(mlScore.RiskScore, 0.0, 100.0);
                    if (mlProb > riskScore) riskScore = Math.Round(mlProb, 2, MidpointRounding.AwayFromZero);
                    if ((mlScore.RiskLevel == "CRITICAL" || riskScore >= (decimal)options.Value.CriticalRiskScoreThreshold) && pulse.Status == "RED")
                        riskLevel = "CRITICAL";
                }
            }
            catch { /* Fallback cleanly to Health Pulse */ }
        }
        else if (pulse.Status == "RED" && (overdueTasks >= options.Value.OverdueTaskThreshold || blockedTasks >= options.Value.BlockedTaskThreshold))
        {
            riskLevel = "CRITICAL";
        }

        // TK-W2-13: Deduplicate risk_history (insert only when risk level changed OR >= 1 UTC day elapsed)
        var latestHistory = await db.Set<RiskHistory>().AsNoTracking()
            .Where(h => h.ProjectId == projectId)
            .OrderByDescending(h => h.RecordedAt)
            .ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);

        var shouldRecordHistory = latestHistory is null
            || !string.Equals(latestHistory.RiskLevel, riskLevel, StringComparison.OrdinalIgnoreCase)
            || latestHistory.RecordedAt.Date < nowUtc.Date;

        if (shouldRecordHistory)
        {
            db.Set<RiskHistory>().Add(new RiskHistory
            {
                ProjectId = projectId,
                RiskLevel = riskLevel,
                RiskScore = riskScore,
                OverdueTasks = overdueTasks,
                BlockedTasks = blockedTasks,
                UnassignedTasks = unassignedTasks,
                ProgressPercentage = (decimal)progressPercent,
                RecordedAt = nowUtc
            });
        }

        // Project department scope
        var projectDepartmentIds = await db.ProjectMajors.Where(m => m.ProjectId == projectId && m.Major.IsActive)
            .Select(m => m.Major.DepartmentId).Distinct().ToListAsync(ct);

        var eligible = db.Users.Where(u => u.Status == "ACTIVE" && u.Department != null
            && u.Department.IsActive && u.Department.Organization.IsActive
            && u.Department.OrganizationId == scope.OrganizationId);

        // Supervisors and mentors
        var supervisors = await eligible.Where(u => u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER")
            && db.SupervisorAssignments.Any(a => a.ProjectId == projectId && a.EndedAt == null
                && a.SupervisorProfile.UserId == u.Id))
            .Select(u => u.Id).ToListAsync(ct);

        // Department staff in project department scope
        var staff = await eligible.Where(u => u.DepartmentId != null
            && projectDepartmentIds.Contains(u.DepartmentId.Value)
            && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"))
            .Select(u => u.Id).ToListAsync(ct);

        // AI-PMS V5.2: Also notify Team Leader In-App when risk is HIGH or CRITICAL
        var leaders = riskLevel is "HIGH" or "CRITICAL"
            ? await db.TeamMembers.AsNoTracking()
                .Where(tm => tm.TeamId == project.TeamId && tm.IsLeader && tm.LeftAt == null)
                .Select(tm => tm.UserId).ToListAsync(ct)
            : new List<long>();

        var recipients = supervisors.Concat(staff).Concat(leaders).Distinct().ToArray();
        if (recipients.Length == 0)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return;
        }

        var key = FormattableString.Invariant($"RISK_ALERT:{projectId}:{nowUtc:yyyyMMdd}:{riskLevel}");
        var occurrence = await db.Set<ScheduledNotificationOccurrence>()
            .Include(o => o.Notification).ThenInclude(n => n.NotificationRecipients)
            .SingleOrDefaultAsync(o => o.ProjectId == projectId && o.OccurrenceKey == key, ct);

        if (occurrence is null)
        {
            var riskLevelLabel = RiskLevelLabel(riskLevel);
            var projectLabel = Services.Projects.NotificationDetailFormatter.FormatProject(project.Code, project.Title);
            var rawTitle = $"Cảnh báo rủi ro tiến độ đồ án {project.Code}: Mức độ {riskLevelLabel}";
            var title = Services.Projects.NotificationDetailFormatter.Truncate(rawTitle);
            var content = Services.Projects.NotificationDetailFormatter.BuildBody(
                $"Đồ án {projectLabel} đang có cảnh báo rủi ro tiến độ ở mức {riskLevelLabel}. Vui lòng kiểm tra nguyên nhân và có biện pháp hỗ trợ kịp thời.",
                [
                    ("Đồ án", projectLabel),
                    ("Mức độ rủi ro", $"{riskLevelLabel} (Health Pulse: {pulse.Status})"),
                    ("Công việc bị chặn > 48 giờ", $"{blockedTasks} công việc"),
                    ("Báo cáo tiến độ 14 ngày gần nhất", $"{pulse.Signals.WeeklyReportsLast14Days} báo cáo"),
                    ("Tóm tắt đánh giá", pulse.Summary),
                    ("Thời điểm ghi nhận", $"{Services.Projects.NotificationDetailFormatter.FormatVnDateTime(nowUtc)} (Việt Nam, UTC+7)")
                ]);
            occurrence = new ScheduledNotificationOccurrence
            {
                ProjectId = projectId,
                OccurrenceKey = key,
                Notification = new M.Notification
                {
                    NotificationType = "PROJECT_RISK_ALERT",
                    Title = title,
                    Content = content,
                    RelatedEntityType = "PROJECT",
                    RelatedEntityId = projectId,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                }
            };
            db.Set<ScheduledNotificationOccurrence>().Add(occurrence);
        }

        foreach (var userId in recipients.Where(id => occurrence.Notification.NotificationRecipients.All(r => r.UserId != id)))
        {
            occurrence.Notification.NotificationRecipients.Add(new M.NotificationRecipient
            {
                UserId = userId,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc,
                DeliveredAt = nowUtc
            });
        }

        await db.SaveChangesAsync(ct);

        // TK-W4-08: Enqueue SMTP email delivery only for critical/RED (HIGH) risk alerts, never spamming MEDIUM/YELLOW alerts.
        if (pulse.Status is "RED" or "CRITICAL" || riskLevel is "HIGH" or "CRITICAL")
        {
            var recipientIds = occurrence.Notification.NotificationRecipients.Select(r => r.Id).Where(id => id > 0).ToArray();
            if (recipientIds.Length > 0)
            {
                var existingEmails = await db.Set<NotificationEmailDelivery>()
                    .Where(d => recipientIds.Contains(d.NotificationRecipientId))
                    .Select(d => d.NotificationRecipientId)
                    .ToListAsync(ct);
                var missingEmails = recipientIds.Where(id => !existingEmails.Contains(id))
                    .Select(id => new NotificationEmailDelivery
                    {
                        NotificationRecipientId = id,
                        NextAttemptAt = nowUtc
                    }).ToArray();
                if (missingEmails.Length > 0)
                {
                    db.Set<NotificationEmailDelivery>().AddRange(missingEmails);
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await transaction.CommitAsync(ct);
    }

    internal static string RiskLevelLabel(string riskLevel) => riskLevel switch
    {
        "CRITICAL" => "Nghiêm trọng",
        "HIGH" => "Cao",
        "MEDIUM" => "Trung bình",
        "LOW" => "Thấp",
        _ => "Cần theo dõi"
    };
}
