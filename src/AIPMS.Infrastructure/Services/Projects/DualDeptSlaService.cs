using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.ReviewGates.Abstractions;
using AIPMS.Application.Features.Semesters;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

/// <summary>
/// POL-02 / QD-02 Dual-Department SLA sweep service shared by DualDeptSlaWorker (background)
/// and the manual staff sweep endpoint. Evaluates strictly elapsed working days in GMT+7 using
/// each period's PeriodCalendar (default Mon–Fri bitmask 62) on the latest registration snapshot
/// and latest gate package round only.
/// </summary>
internal sealed class DualDeptSlaService(AipmsDbContext db, TimeProvider clock) : IDualDeptSlaService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private const int DefaultWorkingDaysMask = 62; // Mon..Fri

    public async Task<SlaSweepResultDto> SweepAsync(long? actorUserId, CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var nowVn = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToOffset(VietnamOffset);
        var events = new List<SlaEventSummaryDto>();
        var calendarCache = new Dictionary<long, (int Mask, PeriodHoliday[] Holidays)>();

        async Task<(int Mask, PeriodHoliday[] Holidays)> LoadCalendarAsync(long? periodId)
        {
            if (!periodId.HasValue || periodId.Value <= 0)
                return (DefaultWorkingDaysMask, []);
            if (calendarCache.TryGetValue(periodId.Value, out var cached))
                return cached;

            var cal = await db.Set<ProjectPeriodCalendar>().AsNoTracking()
                .SingleOrDefaultAsync(c => c.ProjectPeriodId == periodId.Value, ct);
            var resolved = cal is null
                ? (DefaultWorkingDaysMask, Array.Empty<PeriodHoliday>())
                : (cal.WorkingDaysOfWeek, PeriodCalendarService.ParseHolidaysJson(cal.HolidaysJson).ToArray());
            calendarCache[periodId.Value] = resolved;
            return resolved;
        }

        // 1. Project dual-department reviews (latest snapshot per project only) in SUBMITTED / UNDER_REVIEW
        var allSnapshotsWithPending = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Include(s => s.Decisions)
            .Where(s => s.Decisions.Any(d => d.Decision == "PENDING"))
            .ToListAsync(ct);

        if (allSnapshotsWithPending.Count > 0)
        {
            var snapProjectIds = allSnapshotsWithPending.Select(x => x.ProjectId).Distinct().ToArray();
            var latestSnapshotIds = (await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => snapProjectIds.Contains(s.ProjectId))
                .GroupBy(s => s.ProjectId)
                .Select(g => g.Max(x => x.Id))
                .ToListAsync(ct)).ToHashSet();

            var latestPendingSnapshots = allSnapshotsWithPending
                .Where(s => latestSnapshotIds.Contains(s.Id))
                .ToList();

            var projectInfoMap = await db.Projects.AsNoTracking()
                .Where(p => snapProjectIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Status, p.Code, p.Title })
                .ToDictionaryAsync(p => p.Id, ct);
            var snapDeptIds = latestPendingSnapshots
                .SelectMany(s => s.Decisions.Select(d => d.DepartmentId).Append(s.LeadDepartmentId))
                .Distinct()
                .ToArray();
            var deptNameMap = snapDeptIds.Length == 0
                ? new Dictionary<long, string>()
                : await db.Departments.AsNoTracking()
                    .Where(d => snapDeptIds.Contains(d.Id))
                    .ToDictionaryAsync(d => d.Id, d => d.Name, ct);

            foreach (var snap in latestPendingSnapshots)
            {
                if (!projectInfoMap.TryGetValue(snap.ProjectId, out var projInfo)
                    || projInfo.Status is not ("SUBMITTED" or "UNDER_REVIEW"))
                    continue;

                var (mask, holidays) = await LoadCalendarAsync(snap.ProjectPeriodId);
                var submittedVn = new DateTimeOffset(DateTime.SpecifyKind(snap.SubmittedAt, DateTimeKind.Utc))
                    .ToOffset(VietnamOffset);
                var reminderDue = WorkingDayMath.AddElapsedWorkingDays(submittedVn, 2, mask, holidays);
                var escalationDue = WorkingDayMath.AddElapsedWorkingDays(submittedVn, 3, mask, holidays);
                if (nowVn < reminderDue) continue;

                var projFull = NotificationDetailFormatter.FormatProject(projInfo.Code, projInfo.Title);
                var submittedLabel = $"{NotificationDetailFormatter.FormatVnDateTime(snap.SubmittedAt)} (Việt Nam, UTC+7)";

                foreach (var dec in snap.Decisions.Where(d => d.Decision == "PENDING"))
                {
                    var pendingDeptName = deptNameMap.GetValueOrDefault(dec.DepartmentId) ?? $"Khoa #{dec.DepartmentId}";
                    await TryEmitSlaAsync(
                        "PROJECT_REVIEW", snap.Id, 1, dec.DepartmentId, "REMINDER_48H",
                        NotificationDetailFormatter.Truncate($"Nhắc SLA 2 ngày làm việc: Hồ sơ đồ án {projInfo.Code} chờ thẩm định"),
                        NotificationDetailFormatter.BuildBody(
                            $"Khoa của bạn có hồ sơ đề cương đồ án {projFull} đã chờ thẩm định quá 2 ngày làm việc.",
                            [
                                ("Đồ án", projFull),
                                ("Đơn vị chờ phản hồi", pendingDeptName),
                                ("Thời điểm nộp hồ sơ", submittedLabel),
                                ("Mức cảnh báo SLA", "Nhắc hạn 2 ngày làm việc (48 giờ làm việc)")
                            ]),
                        actorUserId, nowUtc, events, ct);

                    if (nowVn >= escalationDue)
                    {
                        await TryEmitSlaAsync(
                            "PROJECT_REVIEW", snap.Id, 1, snap.LeadDepartmentId, "ESCALATION_72H",
                            NotificationDetailFormatter.Truncate($"Leo thang SLA 3 ngày làm việc: Hồ sơ đồ án {projInfo.Code} quá hạn đồng duyệt"),
                            NotificationDetailFormatter.BuildBody(
                                $"Đơn vị phối hợp chưa phản hồi hồ sơ đề cương đồ án {projFull} quá 3 ngày làm việc. Khoa chủ trì có thể xem xét kích hoạt quyền phê duyệt vượt quyền (Lead Override).",
                                [
                                    ("Đồ án", projFull),
                                    ("Đơn vị phối hợp chưa phản hồi", pendingDeptName),
                                    ("Thời điểm nộp hồ sơ", submittedLabel),
                                    ("Mức cảnh báo SLA", "Leo thang quá hạn 3 ngày làm việc (72 giờ làm việc)")
                                ]),
                            actorUserId, nowUtc, events, ct);
                    }
                }
            }
        }

        // 2. Open Review Gate packages — strictly MAX(RoundNumber) per GateInstanceId in SUBMITTED / IN_REVIEW
        var openGatePackages = await db.Set<ReviewGatePackage>().AsNoTracking()
            .Join(db.ProjectGateInstances.AsNoTracking().Where(g => g.Status == "SUBMITTED" || g.Status == "IN_REVIEW"),
                p => p.GateInstanceId, g => g.Id,
                (p, g) => new { Package = p, Gate = g })
            .ToListAsync(ct);

        var latestPackages = openGatePackages
            .GroupBy(x => x.Gate.Id)
            .Select(g => g.OrderByDescending(x => x.Package.RoundNumber).ThenByDescending(x => x.Package.Id).First())
            .ToList();

        if (latestPackages.Count > 0)
        {
            var gateProjectIds = latestPackages.Select(x => x.Gate.ProjectId).Distinct().ToArray();
            var latestProjectPeriods = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => gateProjectIds.Contains(s.ProjectId))
                .GroupBy(s => s.ProjectId)
                .Select(g => new
                {
                    ProjectId = g.Key,
                    PeriodId = g.OrderByDescending(x => x.Id).Select(x => (long?)x.ProjectPeriodId).FirstOrDefault()
                })
                .ToDictionaryAsync(x => x.ProjectId, x => x.PeriodId, ct);

            var gateProjects = await db.Projects.AsNoTracking()
                .Where(p => gateProjectIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Code, p.Title })
                .ToDictionaryAsync(p => p.Id, ct);

            foreach (var entry in latestPackages)
            {
                var periodId = latestProjectPeriods.GetValueOrDefault(entry.Gate.ProjectId);
                var (mask, holidays) = await LoadCalendarAsync(periodId);
                var submittedVn = new DateTimeOffset(DateTime.SpecifyKind(entry.Package.SubmittedAt, DateTimeKind.Utc))
                    .ToOffset(VietnamOffset);
                var reminderDue = WorkingDayMath.AddElapsedWorkingDays(submittedVn, 2, mask, holidays);
                var escalationDue = WorkingDayMath.AddElapsedWorkingDays(submittedVn, 3, mask, holidays);
                if (nowVn < reminderDue) continue;

                var projScope = await ProjectAcademicScopeReader.ReadAsync(db, entry.Gate.ProjectId, ct, requireFrozenScope: false);
                if (!projScope.LeadDepartmentId.HasValue) continue;

                var decidedScopes = await db.Set<ProjectGateRoundScopeDecision>().AsNoTracking()
                    .Where(d => d.GateInstanceId == entry.Gate.Id
                        && d.RoundNumber == entry.Package.RoundNumber
                        && d.Decision != "PENDING")
                    .Select(d => d.Scope)
                    .ToListAsync(ct);

                var targetDepts = new HashSet<long>();
                if (projScope.MajorDepartmentIds is { Count: > 0 })
                {
                    foreach (var kv in projScope.MajorDepartmentIds)
                        if (!decidedScopes.Contains(kv.Key.ToString()))
                            targetDepts.Add(kv.Value);
                }
                if (targetDepts.Count == 0) targetDepts.Add(projScope.LeadDepartmentId.Value);

                var gateProj = gateProjects.GetValueOrDefault(entry.Gate.ProjectId);
                var gateProjCode = gateProj?.Code ?? $"#{entry.Gate.ProjectId}";
                var gateProjFull = NotificationDetailFormatter.FormatProject(gateProj?.Code, gateProj?.Title, $"Đồ án #{entry.Gate.ProjectId}");
                var gateSubmittedLabel = $"{NotificationDetailFormatter.FormatVnDateTime(entry.Package.SubmittedAt)} (Việt Nam, UTC+7)";

                foreach (var deptId in targetDepts)
                {
                    await TryEmitSlaAsync(
                        "REVIEW_GATE", entry.Gate.Id, entry.Package.RoundNumber, deptId, "REMINDER_48H",
                        NotificationDetailFormatter.Truncate($"Nhắc SLA 2 ngày làm việc: Cổng {entry.Gate.Code} - Đồ án {gateProjCode}"),
                        NotificationDetailFormatter.BuildBody(
                            $"Hồ sơ cổng kiểm duyệt {entry.Gate.Code} (vòng nộp {entry.Package.RoundNumber}) của đồ án {gateProjFull} đang chờ phản hồi quá 2 ngày làm việc.",
                            [
                                ("Đồ án", gateProjFull),
                                ("Cổng kiểm duyệt", string.IsNullOrWhiteSpace(entry.Gate.Title) ? entry.Gate.Code : $"{entry.Gate.Code} – {entry.Gate.Title}"),
                                ("Vòng nộp", $"Vòng {entry.Package.RoundNumber}"),
                                ("Thời điểm nộp", gateSubmittedLabel),
                                ("Mức cảnh báo SLA", "Nhắc hạn 2 ngày làm việc (48 giờ làm việc)")
                            ]),
                        actorUserId, nowUtc, events, ct);

                    if (nowVn >= escalationDue)
                    {
                        await TryEmitSlaAsync(
                            "REVIEW_GATE", entry.Gate.Id, entry.Package.RoundNumber, projScope.LeadDepartmentId.Value, "ESCALATION_72H",
                            NotificationDetailFormatter.Truncate($"Leo thang SLA 3 ngày làm việc: Cổng {entry.Gate.Code} - Đồ án {gateProjCode}"),
                            NotificationDetailFormatter.BuildBody(
                                $"Cổng kiểm duyệt {entry.Gate.Code} (vòng nộp {entry.Package.RoundNumber}) của đồ án {gateProjFull} đã quá 3 ngày làm việc chưa đủ đồng thuận giữa các Khoa; đề nghị Khoa chủ trì kiểm tra và xử lý.",
                                [
                                    ("Đồ án", gateProjFull),
                                    ("Cổng kiểm duyệt", string.IsNullOrWhiteSpace(entry.Gate.Title) ? entry.Gate.Code : $"{entry.Gate.Code} – {entry.Gate.Title}"),
                                    ("Vòng nộp", $"Vòng {entry.Package.RoundNumber}"),
                                    ("Thời điểm nộp", gateSubmittedLabel),
                                    ("Mức cảnh báo SLA", "Leo thang quá hạn 3 ngày làm việc (72 giờ làm việc)")
                                ]),
                            actorUserId, nowUtc, events, ct);
                    }
                }
            }
        }

        // 3. Cross-discipline Task Handoff 48h Nudge (WAITING_FOR_IT / WAITING_FOR_MKT)
        var handoffCutoff = nowUtc.AddHours(-48);
        var staleHandoffTasks = await db.Tasks.AsNoTracking()
            .Where(t => t.DeletedAt == null
                && t.Status != "DONE" && t.Status != "CANCELLED"
                && (t.HandoffFlag == "WAITING_FOR_IT" || t.HandoffFlag == "WAITING_FOR_MKT")
                && (t.HandoffFlaggedAt ?? t.UpdatedAt) <= handoffCutoff)
            .Select(t => new { t.Id, t.Title, t.HandoffFlag, ProjectId = t.Milestone.ProjectId, TeamId = t.Milestone.Project.TeamId })
            .Take(200)
            .ToListAsync(ct);

        if (staleHandoffTasks.Count > 0)
        {
            var handoffTeamIds = staleHandoffTasks.Select(t => t.TeamId).Distinct().ToArray();
            var handoffProjectIds = staleHandoffTasks.Select(t => t.ProjectId).Distinct().ToArray();
            var memberLookup = (await db.TeamMembers.AsNoTracking()
                .Where(m => handoffTeamIds.Contains(m.TeamId) && m.LeftAt == null)
                .Select(m => new { m.TeamId, m.UserId })
                .ToArrayAsync(ct))
                .ToLookup(x => x.TeamId, x => x.UserId);
            var supervisorLookup = (await db.SupervisorAssignments.AsNoTracking()
                .Where(a => handoffProjectIds.Contains(a.ProjectId) && a.EndedAt == null)
                .Select(a => new { a.ProjectId, a.SupervisorProfile.UserId })
                .ToArrayAsync(ct))
                .ToLookup(x => x.ProjectId, x => x.UserId);

            foreach (var task in staleHandoffTasks)
            {
                var alreadyNudged = await db.Set<WorkflowSlaNotification>().AsNoTracking()
                    .AnyAsync(x => x.EntityType == "TASK_HANDOFF" && x.EntityId == task.Id && x.SlaTier == "HANDOFF_48H", ct);
                if (alreadyNudged) continue;

                db.Set<WorkflowSlaNotification>().Add(new WorkflowSlaNotification
                {
                    EntityType = "TASK_HANDOFF",
                    EntityId = task.Id,
                    RoundNumber = 1,
                    DepartmentId = 0,
                    SlaTier = "HANDOFF_48H",
                    SentAt = nowUtc
                });

                var recipients = memberLookup[task.TeamId].Concat(supervisorLookup[task.ProjectId]).Distinct().ToArray();
                if (recipients.Length > 0)
                {
                    var waitingLabel = task.HandoffFlag == "WAITING_FOR_IT" ? "nhánh CNTT" : "nhánh Marketing";
                    await V4WorkflowNotificationHelper.EmitAsync(
                        db, actorUserId, "TASK_HANDOFF_NUDGE",
                        $"Nhắc bàn giao chéo quá 48 giờ: {task.Title}",
                        $"Công việc \"{task.Title}\" đang chờ {waitingLabel} quá 48 giờ. Nhóm cần phối hợp tháo gỡ để tránh ảnh hưởng tiến độ chung.",
                        "TASK", task.Id, recipients, nowUtc, enqueueEmail: false, ct, excludeActor: false);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return new SlaSweepResultDto(
            events.Count(e => e.SlaTier == "REMINDER_48H"),
            events.Count(e => e.SlaTier == "ESCALATION_72H"),
            events);
    }

    private async Task TryEmitSlaAsync(
        string entityType,
        long entityId,
        int roundNumber,
        long departmentId,
        string slaTier,
        string title,
        string content,
        long? actorUserId,
        DateTime nowUtc,
        List<SlaEventSummaryDto> collector,
        CancellationToken ct)
    {
        var exists = collector.Any(e => e.EntityType == entityType && e.EntityId == entityId
                && e.RoundNumber == roundNumber && e.DepartmentId == departmentId && e.SlaTier == slaTier)
            || await db.Set<WorkflowSlaNotification>().AsNoTracking()
                .AnyAsync(x => x.EntityType == entityType && x.EntityId == entityId
                    && x.RoundNumber == roundNumber && x.DepartmentId == departmentId && x.SlaTier == slaTier, ct);
        if (exists) return;

        db.Set<WorkflowSlaNotification>().Add(new WorkflowSlaNotification
        {
            EntityType = entityType,
            EntityId = entityId,
            RoundNumber = roundNumber,
            DepartmentId = departmentId,
            SlaTier = slaTier,
            SentAt = nowUtc
        });

        var staffIds = await db.Users.AsNoTracking()
            .Where(u => u.Status == "ACTIVE" && u.DepartmentId == departmentId
                && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"))
            .Select(u => u.Id)
            .ToArrayAsync(ct);

        if (staffIds.Length > 0)
        {
            await V4WorkflowNotificationHelper.EmitAsync(
                db, actorUserId, $"SLA_{slaTier}", title, content, entityType, entityId,
                staffIds, nowUtc, enqueueEmail: true, ct, excludeActor: false);
        }

        collector.Add(new SlaEventSummaryDto(
            entityType, entityId, roundNumber, departmentId, slaTier,
            DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)));
    }
}
