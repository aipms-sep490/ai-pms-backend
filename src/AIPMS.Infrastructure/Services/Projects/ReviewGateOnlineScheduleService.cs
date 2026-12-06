using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicTracking;
using AIPMS.Application.Features.AcademicTracking.Abstractions;
using AIPMS.Application.Features.Semesters;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class ReviewGateOnlineScheduleService(
    AipmsDbContext db,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock) : IReviewGateOnlineScheduleService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue
        ? current.UserId.Value
        : throw new UnauthorizedException();

    private DateTimeOffset Now => clock.GetUtcNow();

    private static ValidationException Invalid(string message) =>
        new(new Dictionary<string, string[]> { ["reviewGateOnlineSchedule"] = [message] });

    private sealed record CandidateInfo(
        OnlineGateSlotGenerator.SchedulableCandidate Core,
        string GateTitle,
        long[] TeamMemberIds,
        long[] ReviewerIds,
        long[] PrimarySupervisorIds);

    private async Task<long> RequireDepartmentScopeAsync(long periodId, CancellationToken ct)
    {
        var organization = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.Id == periodId)
            .Select(p => (long?)p.AcademicSemester.OrganizationId)
            .SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("ProjectPeriod", periodId);

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == Actor && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.DepartmentId,
                Organization = u.Department == null ? (long?)null : u.Department.OrganizationId,
                ActiveDepartment = u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive,
                Staff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"),
                Admin = u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN")
            })
            .SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException();

        if (!user.Staff)
        {
            throw new ForbiddenException(
                user.Admin
                    ? "Quản trị viên hệ thống không có vai trò Cán bộ Khoa / Trưởng bộ môn không thể điều phối lịch thẩm định."
                    : "Chỉ Trưởng bộ môn / Cán bộ Khoa đang hoạt động mới có quyền xếp lịch họp Online Review Gate.",
                user.Admin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        }

        if (!user.ActiveDepartment || user.Organization != organization || !user.DepartmentId.HasValue)
            throw new ForbiddenException("Tài khoản không thuộc phạm vi Khoa/Tổ chức của kỳ đồ án này.", WorkflowErrorCodes.ScopeAccessDenied);

        return user.DepartmentId.Value;
    }

    private async Task<string> ComputeRevisionAsync(long periodId, int gateSequence, CancellationToken ct)
    {
        var gates = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.Sequence >= 1 && g.Sequence <= 3)
            .OrderBy(g => g.Id)
            .Select(g => new { g.Id, g.Status, g.ConcurrencyToken })
            .ToArrayAsync(ct);
        var scripts = await db.Set<GateSessionScript>().AsNoTracking()
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ProjectGateInstanceId, s.MeetingId, s.ConcurrencyToken })
            .ToArrayAsync(ct);
        var reviewers = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.Status != "REVOKED")
            .OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.GateInstanceId, a.ReviewerId, a.SessionRole, a.Status })
            .ToArrayAsync(ct);
        var payload = JsonSerializer.Serialize(new { periodId, gateSequence, gates, scripts, reviewers });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task AcquireScheduleLockAsync(CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        var result = await db.Database
            .SqlQueryRaw<int>("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=N'AI_PMS_DEFENSE_SCHEDULE', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @r AS Value;")
            .ToListAsync(ct);
        if (result.Single() < 0)
            throw new ConflictException("Hệ thống xếp lịch đang bận; vui lòng thử lại sau ít giây.", "DEFENSE_SCHEDULE_BUSY");
    }

    private async Task<long[]> ResolvePeriodProjectIdsAsync(long periodId, long departmentId, CancellationToken ct)
    {
        var snapshotIds = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => s.ProjectPeriodId == periodId && s.LeadDepartmentId == departmentId)
            .OrderByDescending(s => s.Id)
            .Select(s => s.ProjectId)
            .Distinct()
            .ToArrayAsync(ct);

        if (snapshotIds.Length > 0) return snapshotIds;

        // Fallback when periodId is an EVALUATION/EXECUTION period in the same semester whose snapshots live on another period of that semester.
        var semesterId = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.Id == periodId)
            .Select(p => (long?)p.AcademicSemesterId)
            .SingleOrDefaultAsync(ct);
        if (!semesterId.HasValue) return [];

        var semesterProjectIds = await db.Projects.AsNoTracking()
            .Where(p => p.Team.AcademicSemesterId == semesterId.Value)
            .Select(p => p.Id)
            .ToArrayAsync(ct);
        if (semesterProjectIds.Length == 0) return [];

        return await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => semesterProjectIds.Contains(s.ProjectId) && s.LeadDepartmentId == departmentId)
            .Select(s => s.ProjectId)
            .Distinct()
            .ToArrayAsync(ct);
    }

    private async Task<(Dictionary<long, CandidateInfo> Candidates, DefenseScheduleConflict[] Issues, int AlreadyScheduledCount)> LoadCandidatesAsync(
        long periodId,
        long departmentId,
        int gateSequence,
        bool onlySubmittedPackages,
        bool respectGateWindow,
        bool invitePrimarySupervisor,
        IReadOnlyList<long>? filterProjectIds,
        long? excludeGateIdFromAlreadyScheduled,
        CancellationToken ct)
    {
        var projectIds = await ResolvePeriodProjectIdsAsync(periodId, departmentId, ct);
        if (filterProjectIds is { Count: > 0 })
        {
            var filterSet = filterProjectIds.ToHashSet();
            projectIds = projectIds.Where(id => filterSet.Contains(id)).ToArray();
        }

        if (projectIds.Length == 0)
            return ([], [], 0);

        var projects = await db.Projects.AsNoTracking()
            .Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .Include(p => p.ProjectMajors)
            .Where(p => projectIds.Contains(p.Id))
            .OrderBy(p => p.Id)
            .ToArrayAsync(ct);

        var gates = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => projectIds.Contains(g.ProjectId) && (g.Sequence == gateSequence || g.Sequence == gateSequence - 1))
            .ToArrayAsync(ct);

        var targetGateIds = gates.Where(g => g.Sequence == gateSequence).Select(g => g.Id).ToArray();
        var publishedGateIds = (await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => targetGateIds.Contains(s.ProjectGateInstanceId) && s.PublishedAt != null)
            .Select(s => s.ProjectGateInstanceId)
            .ToArrayAsync(ct)).ToHashSet();

        if (excludeGateIdFromAlreadyScheduled.HasValue)
            publishedGateIds.Remove(excludeGateIdFromAlreadyScheduled.Value);

        var reviewerRows = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => targetGateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
            .Select(a => new { a.GateInstanceId, a.ReviewerId, a.SessionRole, a.MajorId })
            .ToArrayAsync(ct);

        var reviewerUserIds = reviewerRows.Select(r => r.ReviewerId).Distinct().ToArray();
        var activeReviewerUsers = await db.Users.AsNoTracking()
            .Where(u => reviewerUserIds.Contains(u.Id) && u.Status == "ACTIVE")
            .Select(u => new { u.Id, u.FullName, u.DepartmentId })
            .ToDictionaryAsync(u => u.Id, ct);

        // D17: Load ALL historical and current supervisor/mentor assignments for COI checks.
        var allSupervisors = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => projectIds.Contains(a.ProjectId))
            .Select(a => new { a.ProjectId, a.SupervisorProfile.UserId, a.EndedAt, a.IsPrimary, a.AssignmentType })
            .ToArrayAsync(ct);

        var results = new Dictionary<long, CandidateInfo>();
        var issues = new List<DefenseScheduleConflict>();
        var alreadyScheduled = 0;

        foreach (var project in projects)
        {
            var targetGate = gates.SingleOrDefault(g => g.ProjectId == project.Id && g.Sequence == gateSequence);
            if (targetGate is null)
            {
                issues.Add(new(project.Id, $"REVIEW_GATE_{gateSequence}_NOT_FOUND", project.Code, project.Title));
                continue;
            }

            if (publishedGateIds.Contains(targetGate.Id))
            {
                alreadyScheduled++;
                continue;
            }

            if (!string.Equals(project.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new(project.Id, WorkflowErrorCodes.ProjectNotActive, project.Code, project.Title));
                continue;
            }

            if (gateSequence > 1 && !gates.Any(g => g.ProjectId == project.Id && g.Sequence == gateSequence - 1 && g.Status == "PASSED"))
            {
                issues.Add(new(project.Id, $"REVIEW_GATE_{gateSequence - 1}_NOT_PASSED", project.Code, project.Title));
                continue;
            }

            if (targetGate.Status is "PASSED" or "FAILED" or "REJECTED")
            {
                issues.Add(new(project.Id, $"REVIEW_GATE_{gateSequence}_CLOSED", project.Code, project.Title));
                continue;
            }

            if (onlySubmittedPackages && !string.Equals(targetGate.Status, "IN_REVIEW", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new(project.Id, "REVIEW_GATE_PACKAGE_NOT_SUBMITTED", project.Code, project.Title));
                continue;
            }

            var effectiveEnd = targetGate.ReviewWindowEndAt ?? targetGate.WindowEnd;
            DateTimeOffset? windowStart = targetGate.WindowStart.HasValue
                ? new DateTimeOffset(OfflineGateEligibility.AsUtc(targetGate.WindowStart.Value))
                : null;
            DateTimeOffset? windowEnd = effectiveEnd.HasValue
                ? new DateTimeOffset(OfflineGateEligibility.AsUtc(effectiveEnd.Value))
                : null;

            if (respectGateWindow && (windowStart is null || windowEnd is null || windowEnd <= windowStart))
            {
                issues.Add(new(project.Id, $"REVIEW_GATE_{gateSequence}_WINDOW_REQUIRED", project.Code, project.Title));
                continue;
            }

            var assigned = reviewerRows
                .Where(r => r.GateInstanceId == targetGate.Id && activeReviewerUsers.ContainsKey(r.ReviewerId))
                .GroupBy(r => r.ReviewerId)
                .Select(g =>
                {
                    var preferred = g.OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2).First();
                    var u = activeReviewerUsers[g.Key];
                    return new { g.Key, u.FullName, u.DepartmentId, preferred.SessionRole, preferred.MajorId };
                })
                .OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2)
                .ThenBy(x => x.Key)
                .ToArray();

            if (assigned.Length != 2)
            {
                issues.Add(new(project.Id, "REVIEW_GATE_REVIEWERS_REQUIRED", project.Code, project.Title));
                continue;
            }

            var reviewerIds = assigned.Select(a => a.Key).ToArray();
            var coiSupervisors = allSupervisors
                .Where(s => s.ProjectId == project.Id)
                .Select(s => s.UserId)
                .Distinct()
                .ToArray();
            if (reviewerIds.Intersect(coiSupervisors).Any())
            {
                issues.Add(new(project.Id, "SUPERVISOR_CONFLICT_OF_INTEREST", project.Code, project.Title));
                continue;
            }

            var isInterdisciplinary = string.Equals(project.TrackCode, "IT_MKT", StringComparison.OrdinalIgnoreCase)
                || project.ProjectMajors.Count > 1;
            if (isInterdisciplinary)
            {
                var deptIds = assigned.Select(a => a.DepartmentId).Where(d => d.HasValue).Distinct().Count();
                var majorIds = assigned.Select(a => a.MajorId).Where(m => m.HasValue).Distinct().Count();
                if (assigned.All(a => a.DepartmentId.HasValue) && deptIds < 2 && majorIds < 2)
                {
                    issues.Add(new(project.Id, "INTERDISCIPLINARY_REVIEWERS_REQUIRED", project.Code, project.Title));
                    continue;
                }
            }

            var teamMemberIds = project.Team.TeamMembers
                .Where(m => m.LeftAt == null)
                .Select(m => m.UserId)
                .Distinct()
                .ToArray();
            var activePrimarySupervisors = allSupervisors
                .Where(s => s.ProjectId == project.Id && s.EndedAt == null && s.IsPrimary)
                .Select(s => s.UserId)
                .Distinct()
                .ToArray();

            var participantIds = teamMemberIds
                .Concat(reviewerIds)
                .Concat(invitePrimarySupervisor ? activePrimarySupervisors : [])
                .Distinct()
                .ToArray();

            var reviewerDtos = assigned
                .Select(a => new ReviewGateOnlineReviewerDto(a.Key, a.FullName, a.SessionRole))
                .ToArray();

            var core = new OnlineGateSlotGenerator.SchedulableCandidate(
                project.Id,
                project.Code,
                project.Title,
                project.Team.Name,
                targetGate.Id,
                targetGate.Code,
                targetGate.Sequence,
                isInterdisciplinary,
                windowStart,
                windowEnd,
                reviewerDtos,
                participantIds);

            results[project.Id] = new CandidateInfo(
                core,
                targetGate.Title,
                teamMemberIds,
                reviewerIds,
                activePrimarySupervisors);
        }

        return (results, issues.ToArray(), alreadyScheduled);
    }

    private async Task<List<OnlineGateSlotGenerator.BusyBlock>> LoadGlobalBusyBlocksAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        long? excludeGateId,
        long? excludeMeetingId,
        CancellationToken ct)
    {
        var busy = new List<OnlineGateSlotGenerator.BusyBlock>();

        // 1. All published GateSessionScripts (ONLINE and OFFLINE) overlapping [from, to].
        var scripts = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => s.PublishedAt != null
                && s.ScheduledStartAt < to
                && s.ScheduledEndAt > from
                && (!excludeGateId.HasValue || s.ProjectGateInstanceId != excludeGateId.Value))
            .Select(s => new { s.ProjectGateInstanceId, s.Mode, s.MeetingId, s.ScheduledStartAt, s.ScheduledEndAt })
            .ToArrayAsync(ct);

        if (scripts.Length > 0)
        {
            var scriptGateIds = scripts.Select(s => s.ProjectGateInstanceId).Distinct().ToArray();
            var scriptGates = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => scriptGateIds.Contains(g.Id))
                .Select(g => new { g.Id, g.ProjectId, g.Project.TeamId })
                .ToDictionaryAsync(g => g.Id, ct);
            var scriptTeamIds = scriptGates.Values.Select(g => g.TeamId).Distinct().ToArray();
            var scriptMembers = await db.TeamMembers.AsNoTracking()
                .Where(m => scriptTeamIds.Contains(m.TeamId) && m.LeftAt == null)
                .Select(m => new { m.TeamId, m.UserId })
                .ToArrayAsync(ct);
            var scriptReviewers = await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => scriptGateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
                .Select(a => new { a.GateInstanceId, a.ReviewerId })
                .ToArrayAsync(ct);

            foreach (var s in scripts)
            {
                if (!scriptGates.TryGetValue(s.ProjectGateInstanceId, out var g)) continue;
                var uids = scriptMembers.Where(m => m.TeamId == g.TeamId).Select(m => m.UserId)
                    .Concat(scriptReviewers.Where(r => r.GateInstanceId == s.ProjectGateInstanceId).Select(r => r.ReviewerId))
                    .Distinct()
                    .ToArray();
                busy.Add(new OnlineGateSlotGenerator.BusyBlock(
                    s.ScheduledStartAt,
                    s.ScheduledEndAt,
                    uids,
                    g.ProjectId,
                    s.ProjectGateInstanceId,
                    CountsTowardConcurrency: string.Equals(s.Mode, "ONLINE", StringComparison.OrdinalIgnoreCase)));
            }
        }

        // 2. All SCHEDULED DefenseSessions overlapping [from, to].
        var fromUtc = from.UtcDateTime;
        var toUtc = to.UtcDateTime;
        var defenses = await db.Set<DefenseSession>().AsNoTracking()
            .Where(d => d.Status == "SCHEDULED" && d.StartAt < toUtc && d.EndAt > fromUtc)
            .Select(d => new { d.ProjectId, d.CommitteeId, d.StartAt, d.EndAt })
            .ToArrayAsync(ct);

        if (defenses.Length > 0)
        {
            var committeeIds = defenses.Select(d => d.CommitteeId).Distinct().ToArray();
            var committeeMembers = await db.Set<DefenseCommitteeMember>().AsNoTracking()
                .Where(m => committeeIds.Contains(m.CommitteeId))
                .Select(m => new { m.CommitteeId, m.UserId })
                .ToArrayAsync(ct);
            var defProjectIds = defenses.Select(d => d.ProjectId).Distinct().ToArray();
            var defTeamMembers = await db.TeamMembers.AsNoTracking()
                .Where(m => m.Team.Project != null && defProjectIds.Contains(m.Team.Project.Id) && m.LeftAt == null)
                .Select(m => new { ProjectId = m.Team.Project!.Id, m.UserId })
                .ToArrayAsync(ct);

            foreach (var d in defenses)
            {
                var uids = committeeMembers.Where(m => m.CommitteeId == d.CommitteeId).Select(m => m.UserId)
                    .Concat(defTeamMembers.Where(m => m.ProjectId == d.ProjectId).Select(m => m.UserId))
                    .Distinct()
                    .ToArray();
                busy.Add(new OnlineGateSlotGenerator.BusyBlock(
                    new DateTimeOffset(OfflineGateEligibility.AsUtc(d.StartAt)),
                    new DateTimeOffset(OfflineGateEligibility.AsUtc(d.EndAt)),
                    uids,
                    d.ProjectId,
                    null,
                    CountsTowardConcurrency: false));
            }
        }

        // 3. All SCHEDULED regular Meetings overlapping [from, to] (excluding meetings already accounted for by scripts).
        var scriptMeetingIds = scripts.Where(s => s.MeetingId.HasValue).Select(s => s.MeetingId!.Value).ToHashSet();
        var meetings = await db.Meetings.AsNoTracking()
            .Where(m => m.Status == "SCHEDULED"
                && m.StartAt < toUtc
                && (m.EndAt ?? m.StartAt.AddMinutes(60)) > fromUtc
                && (!excludeMeetingId.HasValue || m.Id != excludeMeetingId.Value))
            .Select(m => new
            {
                m.Id,
                m.ProjectId,
                m.StartAt,
                EndAt = m.EndAt ?? m.StartAt.AddMinutes(60),
                Participants = m.MeetingParticipants.Select(p => p.UserId).ToArray()
            })
            .ToArrayAsync(ct);

        foreach (var m in meetings)
        {
            if (scriptMeetingIds.Contains(m.Id)) continue;
            busy.Add(new OnlineGateSlotGenerator.BusyBlock(
                new DateTimeOffset(OfflineGateEligibility.AsUtc(m.StartAt)),
                new DateTimeOffset(OfflineGateEligibility.AsUtc(m.EndAt)),
                m.Participants,
                m.ProjectId,
                null,
                CountsTowardConcurrency: false));
        }

        return busy;
    }

    private async Task<(int Mask, PeriodHoliday[] Holidays)> LoadCalendarAsync(long periodId, CancellationToken ct)
    {
        var row = await db.Set<ProjectPeriodCalendar>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.ProjectPeriodId == periodId, ct);
        return row is null
            ? (62, [])
            : (row.WorkingDaysOfWeek, JsonSerializer.Deserialize<PeriodHoliday[]>(row.HolidaysJson) ?? []);
    }

    private static bool IsWorkingDay(DateOnly date, int mask, PeriodHoliday[] holidays, bool includeNonWorkingDays) =>
        includeNonWorkingDays || (date.DayOfWeek != DayOfWeek.Sunday && WorkingDayMath.IsWorkingDay(date, mask, holidays));

    private static void ValidateGateSequence(int gateSequence)
    {
        if (gateSequence is < 1 or > 3)
            throw Invalid("Chỉ hỗ trợ xếp lịch họp trực tuyến cho Review Gate 1, 2 hoặc 3.");
    }

    public async Task<ReviewGateOnlinePreviewDto> PreviewAsync(long periodId, ReviewGateOnlinePreviewRequest input, CancellationToken ct = default)
    {
        var departmentId = await RequireDepartmentScopeAsync(periodId, ct);
        ValidateGateSequence(input.GateSequence);

        if (input.StartDate > input.EndDate
            || input.EndDate.DayNumber - input.StartDate.DayNumber > 31
            || input.EndDate.Year > 2200
            || input.SingleMajorDurationMinutes is < 15 or > 120
            || input.InterdisciplinaryDurationMinutes is < 15 or > 120
            || input.BufferMinutes is < 0 or > 30
            || input.MaxSessionsPerReviewerPerDay is < 1 or > 12
            || input.MaxConcurrentSessions is < 1 or > 50)
        {
            throw Invalid("Khoảng ngày tối đa 32 ngày; thời lượng 15–120 phút; nghỉ chuyển ca 0–30 phút; tối đa 1–12 ca/ngày/giảng viên.");
        }

        var todayVn = DateOnly.FromDateTime(Now.ToOffset(OnlineGateSlotGenerator.VietnamOffset).Date);
        if (input.EndDate < todayVn)
            throw Invalid("Ngày kết thúc xếp lịch phải từ hôm nay trở đi (giờ Việt Nam).");

        var (mask, holidays) = await LoadCalendarAsync(periodId, ct);
        var eligibleDates = new List<DateOnly>();
        for (var day = input.StartDate < todayVn ? todayVn : input.StartDate; day <= input.EndDate; day = day.AddDays(1))
        {
            if (IsWorkingDay(day, mask, holidays, input.IncludeNonWorkingDays))
                eligibleDates.Add(day);
        }

        var (candidates, preIssues, alreadyScheduled) = await LoadCandidatesAsync(
            periodId,
            departmentId,
            input.GateSequence,
            input.OnlySubmittedPackages,
            input.RespectGateWindow,
            input.InvitePrimarySupervisor,
            input.ProjectIds,
            excludeGateIdFromAlreadyScheduled: null,
            ct);

        var rangeStart = new DateTimeOffset(input.StartDate.ToDateTime(new TimeOnly(0, 0)), OnlineGateSlotGenerator.VietnamOffset);
        var rangeEnd = new DateTimeOffset(input.EndDate.AddDays(1).ToDateTime(new TimeOnly(0, 0)), OnlineGateSlotGenerator.VietnamOffset);
        var busy = await LoadGlobalBusyBlocksAsync(rangeStart, rangeEnd, excludeGateId: null, excludeMeetingId: null, ct);

        var earliestStart = Now.AddMinutes(15);
        var run = OnlineGateSlotGenerator.Schedule(
            candidates.Values.Select(c => c.Core).ToArray(),
            eligibleDates,
            busy,
            earliestStart,
            input.SingleMajorDurationMinutes,
            input.InterdisciplinaryDurationMinutes,
            input.BufferMinutes,
            input.MaxSessionsPerReviewerPerDay,
            input.MaxConcurrentSessions,
            input.IncludeEveningSlots,
            input.RespectGateWindow,
            input.Exclusions);

        var allConflicts = preIssues.Concat(run.Unscheduled).ToArray();
        var token = await ComputeRevisionAsync(periodId, input.GateSequence, ct);
        return new ReviewGateOnlinePreviewDto(
            input.GateSequence,
            $"G{input.GateSequence}",
            run.Allocations.Count,
            allConflicts.Length,
            alreadyScheduled,
            run.Allocations,
            run.ReviewerWorkloads,
            allConflicts,
            token);
    }

    public async Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> ApplyAsync(long periodId, ReviewGateOnlineApplyRequest input, CancellationToken ct = default)
    {
        var departmentId = await RequireDepartmentScopeAsync(periodId, ct);
        ValidateGateSequence(input.GateSequence);

        if (input.Allocations is null || input.Allocations.Count is < 1 or > 500
            || input.Allocations.Any(a => a is null)
            || input.Allocations.Select(a => a.ProjectId).Distinct().Count() != input.Allocations.Count
            || input.Allocations.Select(a => a.GateInstanceId).Distinct().Count() != input.Allocations.Count
            || input.MaxSessionsPerReviewerPerDay is < 1 or > 12
            || input.MaxConcurrentSessions is < 1 or > 50)
        {
            throw Invalid("Cần từ 1 đến 500 phiên hợp lệ, không trùng đồ án hoặc cổng kiểm duyệt.");
        }

        var isRelational = db.Database.IsRelational();
        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        await AcquireScheduleLockAsync(ct);

        var currentRevision = await ComputeRevisionAsync(periodId, input.GateSequence, ct);
        if (!string.Equals(input.ConcurrencyToken, currentRevision, StringComparison.Ordinal))
            throw new ConflictException("Dữ liệu lịch hoặc phân công vừa thay đổi; vui lòng bấm Xem trước lại.", "REVIEW_GATE_ONLINE_SCHEDULE_STALE");

        var (candidates, _, _) = await LoadCandidatesAsync(
            periodId,
            departmentId,
            input.GateSequence,
            onlySubmittedPackages: false,
            input.RespectGateWindow,
            input.InvitePrimarySupervisor,
            filterProjectIds: input.Allocations.Select(a => a.ProjectId).ToArray(),
            excludeGateIdFromAlreadyScheduled: null,
            ct);

        var minStart = input.Allocations.Min(a => a.StartAt);
        var maxEnd = input.Allocations.Max(a => a.EndAt);
        var busy = await LoadGlobalBusyBlocksAsync(minStart, maxEnd, excludeGateId: null, excludeMeetingId: null, ct);
        var (mask, holidays) = await LoadCalendarAsync(periodId, ct);

        var gateIds = input.Allocations.Select(a => a.GateInstanceId).ToArray();
        var existingScripts = (await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => gateIds.Contains(s.ProjectGateInstanceId))
            .ToArrayAsync(ct))
            .ToDictionary(s => s.ProjectGateInstanceId);

        var reviewerDailyCount = new Dictionary<(long ReviewerId, DateOnly Date), int>();
        var created = new List<(CandidateInfo Candidate, M.Meeting Meeting, GateSessionScript Script)>();
        var now = Now;
        var nowUtc = now.UtcDateTime;

        foreach (var alloc in input.Allocations.OrderBy(a => a.StartAt).ThenBy(a => a.ProjectId))
        {
            if (!candidates.TryGetValue(alloc.ProjectId, out var cand) || cand.Core.GateInstanceId != alloc.GateInstanceId)
                throw new ConflictException($"Đồ án #{alloc.ProjectId} không còn đủ điều kiện xếp lịch.", "REVIEW_GATE_ONLINE_ALLOCATION_INVALID");

            if (alloc.StartAt <= now || alloc.EndAt <= alloc.StartAt)
                throw Invalid("Thời gian họp phải nằm ở tương lai và giờ kết thúc sau giờ bắt đầu.");

            var sessionPeriod = OnlineGateSlotGenerator.ResolveSessionPeriod(alloc.StartAt, alloc.EndAt, input.IncludeEveningSlots);
            if (sessionPeriod is null)
                throw Invalid("Khung giờ họp phải kéo dài 15–120 phút và nằm trong giờ hành chính (08:00–11:30, 13:30–17:00 hoặc 18:30–21:00 nếu bật ca tối).");

            var vnDate = DateOnly.FromDateTime(alloc.StartAt.ToOffset(OnlineGateSlotGenerator.VietnamOffset).Date);
            if (!IsWorkingDay(vnDate, mask, holidays, input.IncludeNonWorkingDays))
                throw new ConflictException("Ngày họp không nằm trong ngày làm việc đã cấu hình.", "REVIEW_GATE_ONLINE_NON_WORKING_DAY");

            if (input.RespectGateWindow && cand.Core.WindowStart.HasValue && cand.Core.WindowEnd.HasValue
                && (alloc.StartAt < cand.Core.WindowStart.Value || alloc.EndAt > cand.Core.WindowEnd.Value))
            {
                throw new ConflictException($"Phiên họp của {cand.Core.ProjectCode} nằm ngoài cửa sổ thời gian của cổng {cand.Core.GateCode}.", $"REVIEW_GATE_{input.GateSequence}_OUTSIDE_WINDOW");
            }

            if (existingScripts.TryGetValue(alloc.GateInstanceId, out var existing) && existing.PublishedAt.HasValue)
                throw new ConflictException($"Cổng {cand.Core.GateCode} của {cand.Core.ProjectCode} đã được xếp lịch trước đó.", "REVIEW_GATE_ONLINE_ALREADY_SCHEDULED");

            // Check reviewer daily cap & cross-source busy conflicts.
            foreach (var rId in cand.ReviewerIds)
            {
                var dk = (rId, vnDate);
                if (reviewerDailyCount.GetValueOrDefault(dk) >= input.MaxSessionsPerReviewerPerDay)
                    throw new ConflictException("Vượt giới hạn số ca tối đa trong ngày của giảng viên phản biện.", "REVIEW_GATE_ONLINE_WORKLOAD_EXCEEDED");
            }

            var participantSet = cand.Core.ParticipantUserIds.ToHashSet();
            var concurrent = 0;
            foreach (var block in busy)
            {
                if (block.Start >= alloc.EndAt || block.End <= alloc.StartAt) continue;
                if (block.CountsTowardConcurrency)
                {
                    concurrent++;
                    if (concurrent >= input.MaxConcurrentSessions)
                        throw new ConflictException("Vượt giới hạn số phiên họp Online đồng thời tại cùng khung giờ.", "REVIEW_GATE_ONLINE_CONCURRENCY_LIMIT");
                }
                if (block.ProjectId == cand.Core.ProjectId || block.UserIds.Any(participantSet.Contains))
                    throw new ConflictException($"Xung đột lịch của đồ án {cand.Core.ProjectCode} (trùng giảng viên phản biện hoặc thành viên nhóm).", "REVIEW_GATE_ONLINE_SCHEDULE_CONFLICT");
            }

            var reviewerSummary = string.Join(", ", cand.Core.Reviewers.Select(r => $"{r.FullName} ({NotificationDetailFormatter.GateSessionRoleLabel(r.SessionRole)})"));
            var rawTitle = $"[{cand.Core.GateCode}] Phiên thẩm định trực tuyến — {cand.Core.ProjectCode}";
            var meetingTitle = rawTitle.Length > 200 ? rawTitle[..200] : rawTitle;
            var agenda = $"Phiên họp thẩm định trực tuyến {cand.Core.GateCode} ({cand.GateTitle}) cho đồ án {cand.Core.ProjectCode} – {cand.Core.ProjectTitle}.\nHội đồng phản biện: {reviewerSummary}.";

            var meeting = new M.Meeting
            {
                ProjectId = cand.Core.ProjectId,
                Title = meetingTitle,
                Agenda = agenda,
                StartAt = alloc.StartAt.UtcDateTime,
                EndAt = alloc.EndAt.UtcDateTime,
                Status = "SCHEDULED",
                MeetingDeliveryMode = "REMOTE",
                VideoChannel = "IN_APP_VIDEO",
                CreatedBy = Actor,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc,
                ConcurrencyToken = Guid.NewGuid(),
                MeetingParticipants = cand.Core.ParticipantUserIds
                    .Distinct()
                    .Select(uid => new M.MeetingParticipant
                    {
                        UserId = uid,
                        AttendanceStatus = "INVITED",
                        CreatedAt = nowUtc,
                        UpdatedAt = nowUtc
                    })
                    .ToList()
            };
            db.Meetings.Add(meeting);
            await db.SaveChangesAsync(ct);

            GateSessionScript script;
            if (existing is not null)
            {
                script = await db.Set<GateSessionScript>().SingleAsync(s => s.Id == existing.Id, ct);
                script.Mode = "ONLINE";
                script.RoomId = null;
                script.MeetingId = meeting.Id;
                script.LiveKitRoomName = null;
                script.LiveKitSessionId = null;
                script.ScheduledStartAt = alloc.StartAt;
                script.ScheduledEndAt = alloc.EndAt;
                script.PublishedAt = now;
                script.PublishedBy = Actor;
                script.UpdatedAt = now;
                script.ConcurrencyToken = Guid.NewGuid();
            }
            else
            {
                script = new GateSessionScript
                {
                    ProjectGateInstanceId = cand.Core.GateInstanceId,
                    Mode = "ONLINE",
                    RoomId = null,
                    MeetingId = meeting.Id,
                    ScheduledStartAt = alloc.StartAt,
                    ScheduledEndAt = alloc.EndAt,
                    PublishedAt = now,
                    PublishedBy = Actor,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ConcurrencyToken = Guid.NewGuid()
                };
                db.Set<GateSessionScript>().Add(script);
            }

            await db.SaveChangesAsync(ct);
            created.Add((cand, meeting, script));

            busy.Add(new OnlineGateSlotGenerator.BusyBlock(alloc.StartAt, alloc.EndAt, cand.Core.ParticipantUserIds, cand.Core.ProjectId, cand.Core.GateInstanceId, CountsTowardConcurrency: true));
            foreach (var rId in cand.ReviewerIds)
                reviewerDailyCount[(rId, vnDate)] = reviewerDailyCount.GetValueOrDefault((rId, vnDate)) + 1;
        }

        foreach (var (cand, meeting, script) in created)
        {
            await ScheduleNotificationQueue.GateOnline(
                db, Actor, cand.Core.ProjectId, cand.Core.GateInstanceId,
                cand.Core.GateCode, cand.Core.GateSequence, script.Id, meeting.Id,
                script.ScheduledStartAt, script.ScheduledEndAt, nowUtc,
                "SCHEDULED", null, ct);
        }

        await audit.RecordAsync(new(
            Actor,
            "REVIEW_GATE_ONLINE_SCHEDULE_PUBLISHED",
            "PROJECT_PERIOD",
            periodId,
            new Dictionary<string, object?>
            {
                ["gateSequence"] = input.GateSequence,
                ["gateIds"] = created.Select(x => x.Candidate.Core.GateInstanceId).ToArray(),
                ["meetingIds"] = created.Select(x => x.Meeting.Id).ToArray()
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return created.Select(x => ToDto(x.Candidate.Core, x.Script, x.Meeting, now)).ToArray();
    }

    public async Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> ListAsync(long periodId, int? gateSequence = null, CancellationToken ct = default)
    {
        var departmentId = await RequireDepartmentScopeAsync(periodId, ct);
        if (gateSequence.HasValue) ValidateGateSequence(gateSequence.Value);

        var projectIds = await ResolvePeriodProjectIdsAsync(periodId, departmentId, ct);
        if (projectIds.Length == 0) return [];

        var gatesQuery = db.ProjectGateInstances.AsNoTracking()
            .Where(g => projectIds.Contains(g.ProjectId) && g.Sequence >= 1 && g.Sequence <= 3);
        if (gateSequence.HasValue)
            gatesQuery = gatesQuery.Where(g => g.Sequence == gateSequence.Value);

        var gates = await gatesQuery
            .Select(g => new
            {
                g.Id,
                g.ProjectId,
                g.Code,
                g.Sequence,
                ProjectCode = g.Project.Code,
                ProjectTitle = g.Project.Title,
                TeamName = g.Project.Team != null ? g.Project.Team.Name : null
            })
            .ToArrayAsync(ct);

        if (gates.Length == 0) return [];

        var gateIds = gates.Select(g => g.Id).ToArray();
        var scripts = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => gateIds.Contains(s.ProjectGateInstanceId) && s.Mode == "ONLINE" && s.PublishedAt != null)
            .OrderBy(s => s.ScheduledStartAt)
            .ThenBy(s => s.Id)
            .ToArrayAsync(ct);

        if (scripts.Length == 0) return [];

        var meetingIds = scripts.Where(s => s.MeetingId.HasValue).Select(s => s.MeetingId!.Value).Distinct().ToArray();
        var meetings = meetingIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Meetings.AsNoTracking()
                .Where(m => meetingIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.Status, ct);

        var reviewerRows = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => gateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
            .Join(db.Users.AsNoTracking(), a => a.ReviewerId, u => u.Id, (a, u) => new { a.GateInstanceId, a.ReviewerId, u.FullName, a.SessionRole })
            .ToArrayAsync(ct);

        var gateById = gates.ToDictionary(g => g.Id);
        var now = Now;

        return scripts
            .Where(s => gateById.ContainsKey(s.ProjectGateInstanceId))
            .Select(s =>
            {
                var g = gateById[s.ProjectGateInstanceId];
                var reviewers = reviewerRows
                    .Where(r => r.GateInstanceId == g.Id)
                    .GroupBy(r => r.ReviewerId)
                    .Select(grp =>
                    {
                        var best = grp.OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2).First();
                        return new ReviewGateOnlineReviewerDto(best.ReviewerId, best.FullName, best.SessionRole);
                    })
                    .OrderBy(r => r.SessionRole == "CHAIR" ? 0 : r.SessionRole == "SECRETARY" ? 1 : 2)
                    .ThenBy(r => r.UserId)
                    .ToArray();

                string? meetingStatus = s.MeetingId.HasValue && meetings.TryGetValue(s.MeetingId.Value, out var ms) ? ms : null;
                var notStarted = s.ScheduledStartAt > now && !s.ActualStartAt.HasValue && s.Verdict == "PENDING"
                    && (meetingStatus is null or "SCHEDULED");

                return new ReviewGateOnlineScheduleDto(
                    s.Id,
                    g.Id,
                    g.Code,
                    g.Sequence,
                    g.ProjectId,
                    g.ProjectCode,
                    g.ProjectTitle,
                    g.TeamName,
                    s.MeetingId,
                    meetingStatus,
                    s.ScheduledStartAt,
                    s.ScheduledEndAt,
                    reviewers,
                    s.PublishedAt!.Value,
                    s.PublishedBy,
                    s.ConcurrencyToken.ToString("N"),
                    CanReschedule: notStarted,
                    CanCancel: notStarted);
            })
            .ToArray();
    }

    public async Task<ReviewGateOnlineScheduleDto> ChangeAsync(long periodId, long gateInstanceId, ReviewGateOnlineChangeRequest input, CancellationToken ct = default)
    {
        var departmentId = await RequireDepartmentScopeAsync(periodId, ct);
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 5 || input.Reason.Length > 2000
            || input.StartAt <= Now || input.EndAt <= input.StartAt)
        {
            throw Invalid("Cần khung giờ tương lai hợp lệ và lý do thay đổi tối thiểu 5 ký tự.");
        }

        var isRelational = db.Database.IsRelational();
        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        await AcquireScheduleLockAsync(ct);

        var gate = await db.ProjectGateInstances.AsNoTracking()
            .Include(g => g.Project).ThenInclude(p => p.Team)
            .SingleOrDefaultAsync(g => g.Id == gateInstanceId && g.Sequence >= 1 && g.Sequence <= 3, ct)
            ?? throw new NotFoundException("ProjectGate", gateInstanceId);

        var periodProjects = await ResolvePeriodProjectIdsAsync(periodId, departmentId, ct);
        if (!periodProjects.Contains(gate.ProjectId))
            throw new ForbiddenException();

        var script = await db.Set<GateSessionScript>()
            .SingleOrDefaultAsync(s => s.ProjectGateInstanceId == gate.Id && s.Mode == "ONLINE" && s.PublishedAt != null, ct)
            ?? throw new NotFoundException("GateOnlineSchedule", gate.Id);

        if (!Guid.TryParse(input.ConcurrencyToken, out var token) || token != script.ConcurrencyToken)
            throw new ConflictException("Lịch họp vừa thay đổi; vui lòng tải lại trước khi sửa.", "REVIEW_GATE_ONLINE_SCHEDULE_STALE");

        if (script.ScheduledStartAt <= Now || script.ActualStartAt.HasValue || script.Verdict != "PENDING")
            throw new ConflictException("Không thể đổi lịch phiên họp đã bắt đầu hoặc đã có kết luận.", "REVIEW_GATE_ONLINE_SESSION_STARTED");

        var sessionPeriod = OnlineGateSlotGenerator.ResolveSessionPeriod(input.StartAt, input.EndAt, input.IncludeEveningSlots);
        if (sessionPeriod is null)
            throw Invalid("Khung giờ họp phải kéo dài 15–120 phút và nằm trong giờ hành chính (08:00–11:30, 13:30–17:00 hoặc 18:30–21:00 nếu bật ca tối).");

        var vnDate = DateOnly.FromDateTime(input.StartAt.ToOffset(OnlineGateSlotGenerator.VietnamOffset).Date);
        var (mask, holidays) = await LoadCalendarAsync(periodId, ct);
        if (!IsWorkingDay(vnDate, mask, holidays, input.IncludeNonWorkingDays))
            throw new ConflictException("Ngày chọn không phải ngày làm việc đã cấu hình.", "REVIEW_GATE_ONLINE_NON_WORKING_DAY");

        if (input.RespectGateWindow && gate.WindowStart.HasValue && (gate.ReviewWindowEndAt ?? gate.WindowEnd) is DateTime winEnd)
        {
            var startLimit = new DateTimeOffset(OfflineGateEligibility.AsUtc(gate.WindowStart.Value));
            var endLimit = new DateTimeOffset(OfflineGateEligibility.AsUtc(winEnd));
            if (input.StartAt < startLimit || input.EndAt > endLimit)
                throw new ConflictException($"Khung giờ mới nằm ngoài cửa sổ thời gian cổng {gate.Code}.", $"REVIEW_GATE_{gate.Sequence}_OUTSIDE_WINDOW");
        }

        if (script.ScheduledStartAt == input.StartAt && script.ScheduledEndAt == input.EndAt)
            throw Invalid("Khung giờ mới phải khác khung giờ hiện tại.");

        var (candidates, _, _) = await LoadCandidatesAsync(
            periodId,
            departmentId,
            gate.Sequence,
            onlySubmittedPackages: false,
            respectGateWindow: false,
            invitePrimarySupervisor: false,
            filterProjectIds: [gate.ProjectId],
            excludeGateIdFromAlreadyScheduled: gate.Id,
            ct);

        if (!candidates.TryGetValue(gate.ProjectId, out var cand))
            throw new ConflictException("Nhóm hoặc hội đồng phản biện không còn đủ điều kiện đổi lịch.", "REVIEW_GATE_ONLINE_ALLOCATION_INVALID");

        var busy = await LoadGlobalBusyBlocksAsync(input.StartAt, input.EndAt, excludeGateId: gate.Id, excludeMeetingId: script.MeetingId, ct);
        var participantSet = cand.Core.ParticipantUserIds.ToHashSet();
        if (busy.Any(b => b.Start < input.EndAt && b.End > input.StartAt && (b.ProjectId == gate.ProjectId || b.UserIds.Any(participantSet.Contains))))
            throw new ConflictException("Khung giờ mới bị trùng lịch của giảng viên phản biện hoặc thành viên nhóm.", "REVIEW_GATE_ONLINE_SCHEDULE_CONFLICT");

        var now = Now;
        var nowUtc = now.UtcDateTime;
        script.ScheduledStartAt = input.StartAt;
        script.ScheduledEndAt = input.EndAt;
        script.UpdatedAt = now;
        script.ConcurrencyToken = Guid.NewGuid();

        M.Meeting? linkedMeeting = null;
        if (script.MeetingId.HasValue)
        {
            linkedMeeting = await db.Meetings.SingleOrDefaultAsync(m => m.Id == script.MeetingId.Value, ct);
            if (linkedMeeting is not null && linkedMeeting.Status == "SCHEDULED")
            {
                linkedMeeting.StartAt = input.StartAt.UtcDateTime;
                linkedMeeting.EndAt = input.EndAt.UtcDateTime;
                linkedMeeting.UpdatedAt = nowUtc;
                linkedMeeting.ConcurrencyToken = Guid.NewGuid();
            }
        }

        await db.SaveChangesAsync(ct);

        await ScheduleNotificationQueue.GateOnline(
            db, Actor, gate.ProjectId, gate.Id, gate.Code, gate.Sequence,
            script.Id, script.MeetingId, script.ScheduledStartAt, script.ScheduledEndAt,
            nowUtc, "CHANGED", input.Reason.Trim(), ct);

        await audit.RecordAsync(new(
            Actor,
            "REVIEW_GATE_ONLINE_SCHEDULE_CHANGED",
            "PROJECT_GATE",
            gate.Id,
            new Dictionary<string, object?>
            {
                ["reason"] = input.Reason.Trim(),
                ["startAt"] = input.StartAt,
                ["endAt"] = input.EndAt,
                ["meetingId"] = script.MeetingId
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return ToDto(cand.Core, script, linkedMeeting, now);
    }

    public async Task CancelAsync(long periodId, long gateInstanceId, ReviewGateOnlineCancelRequest input, CancellationToken ct = default)
    {
        var departmentId = await RequireDepartmentScopeAsync(periodId, ct);
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 5 || input.Reason.Length > 2000)
            throw Invalid("Cần nhập lý do hủy lịch tối thiểu 5 ký tự.");

        var isRelational = db.Database.IsRelational();
        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        await AcquireScheduleLockAsync(ct);

        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(g => g.Id == gateInstanceId && g.Sequence >= 1 && g.Sequence <= 3, ct)
            ?? throw new NotFoundException("ProjectGate", gateInstanceId);

        var periodProjects = await ResolvePeriodProjectIdsAsync(periodId, departmentId, ct);
        if (!periodProjects.Contains(gate.ProjectId))
            throw new ForbiddenException();

        var script = await db.Set<GateSessionScript>()
            .SingleOrDefaultAsync(s => s.ProjectGateInstanceId == gate.Id && s.Mode == "ONLINE" && s.PublishedAt != null, ct)
            ?? throw new NotFoundException("GateOnlineSchedule", gate.Id);

        if (!Guid.TryParse(input.ConcurrencyToken, out var token) || token != script.ConcurrencyToken)
            throw new ConflictException("Lịch họp vừa thay đổi; vui lòng tải lại trước khi hủy.", "REVIEW_GATE_ONLINE_SCHEDULE_STALE");

        if (script.ActualStartAt.HasValue || script.Verdict != "PENDING" || !string.IsNullOrWhiteSpace(script.LiveKitSessionId))
            throw new ConflictException("Không thể hủy lịch phiên họp đã diễn ra hoặc đã ghi nhận kết luận.", "REVIEW_GATE_ONLINE_SESSION_STARTED");

        var oldStart = script.ScheduledStartAt;
        var oldEnd = script.ScheduledEndAt;
        var linkedMeetingId = script.MeetingId;
        var nowUtc = Now.UtcDateTime;

        if (linkedMeetingId.HasValue)
        {
            var hasVideo = await db.MeetingVideoSessions.AsNoTracking()
                .AnyAsync(v => v.MeetingId == linkedMeetingId.Value && v.Status != "FAILED", ct);
            if (hasVideo)
                throw new ConflictException("Không thể hủy lịch vì phòng họp LiveKit đã được mở.", "REVIEW_GATE_ONLINE_SESSION_STARTED");

            var meeting = await db.Meetings.SingleOrDefaultAsync(m => m.Id == linkedMeetingId.Value, ct);
            if (meeting is not null && meeting.Status == "SCHEDULED")
            {
                meeting.Status = "CANCELLED";
                meeting.UpdatedAt = nowUtc;
                meeting.ConcurrencyToken = Guid.NewGuid();
            }
        }

        db.Set<GateSessionScript>().Remove(script);
        await db.SaveChangesAsync(ct);

        await ScheduleNotificationQueue.GateOnline(
            db, Actor, gate.ProjectId, gate.Id, gate.Code, gate.Sequence,
            script.Id, null, oldStart, oldEnd, nowUtc,
            "CANCELLED", input.Reason.Trim(), ct);

        await audit.RecordAsync(new(
            Actor,
            "REVIEW_GATE_ONLINE_SCHEDULE_CANCELLED",
            "PROJECT_GATE",
            gate.Id,
            new Dictionary<string, object?>
            {
                ["reason"] = input.Reason.Trim(),
                ["cancelledMeetingId"] = linkedMeetingId
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static ReviewGateOnlineScheduleDto ToDto(
        OnlineGateSlotGenerator.SchedulableCandidate core,
        GateSessionScript script,
        M.Meeting? meeting,
        DateTimeOffset now)
    {
        var meetingStatus = meeting?.Status;
        var notStarted = script.ScheduledStartAt > now && !script.ActualStartAt.HasValue && script.Verdict == "PENDING"
            && (meetingStatus is null or "SCHEDULED");
        return new ReviewGateOnlineScheduleDto(
            script.Id,
            core.GateInstanceId,
            core.GateCode,
            core.GateSequence,
            core.ProjectId,
            core.ProjectCode,
            core.ProjectTitle,
            core.TeamName,
            script.MeetingId,
            meetingStatus,
            script.ScheduledStartAt,
            script.ScheduledEndAt,
            core.Reviewers,
            script.PublishedAt!.Value,
            script.PublishedBy,
            script.ConcurrencyToken.ToString("N"),
            CanReschedule: notStarted,
            CanCancel: notStarted);
    }
}
