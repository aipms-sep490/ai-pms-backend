using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ActionAggregators;
using AIPMS.Application.Features.ActionAggregators.Abstractions;
using AIPMS.Domain.Time;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class ActionAggregatorService(AipmsDbContext db, ICurrentUser current, TimeProvider clock)
    : IActionAggregatorService
{
    private long Actor => current.UserId ?? throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<StudentNextActionsDto> StudentNextActions(CancellationToken ct)
    {
        Require(AppRoles.Student);
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Team.TeamMembers.Any(m => m.UserId == Actor && m.LeftAt == null))
            .OrderByDescending(p => p.Id)
            .Select(p => new { p.Id, p.Code, p.Title, p.Status })
            .FirstOrDefaultAsync(ct);
        if (project is null) return new(Now, null, [], 0, false);
        var items = new List<ActionAggregatorItem>();
        var now = Now;
        var weekStart = VietnamWeekHelper.GetMonday(now);
        var weeklyFocusMap = await db.WeeklyFocusTasks.AsNoTracking()
            .Where(w => w.ProjectId == project.Id && w.WeekStartDate == weekStart)
            .ToDictionaryAsync(w => w.TaskId, w => w.PinnedByRole, ct);

        var taskCount = await db.Tasks.AsNoTracking()
            .LongCountAsync(t => t.DeletedAt == null && t.Milestone.ProjectId == project.Id && t.TaskAssignees.Any(a => a.UserId == Actor)
                && t.Status != "DONE" && t.Status != "CANCELLED", ct);
        var tasks = await db.Tasks.AsNoTracking()
            .Where(t => t.DeletedAt == null && t.Milestone.ProjectId == project.Id && t.TaskAssignees.Any(a => a.UserId == Actor)
                && t.Status != "DONE" && t.Status != "CANCELLED")
            .OrderByDescending(t => t.DueAt.HasValue && t.DueAt.Value < now)
            .ThenBy(t => !t.DueAt.HasValue)
            .ThenBy(t => t.DueAt).Take(20)
            .Select(t => new { t.Id, t.Title, t.Status, t.DueAt }).ToArrayAsync(ct);
        items.AddRange(tasks.Select(t =>
        {
            var isFocus = weeklyFocusMap.TryGetValue(t.Id, out var focusRole);
            var isHigh = (t.DueAt.HasValue && t.DueAt.Value < now) || (isFocus && focusRole != "STUDENT");
            return new ActionAggregatorItem("TASK", t.Id, project.Id, t.Title, t.Status,
                isHigh ? "HIGH" : "NORMAL", t.DueAt, $"/project/tasks?taskDetail={t.Id}", isFocus);
        }));
        var reports = await db.ProgressReports.AsNoTracking().Where(r => r.ProjectId == project.Id && r.SubmittedBy == Actor && r.Status == "DRAFT")
            .OrderByDescending(r => r.UpdatedAt).Take(10).Select(r => new { r.Id, r.ReportType }).ToArrayAsync(ct);
        items.AddRange(reports.Select(r => new ActionAggregatorItem("PROGRESS_REPORT", r.Id, project.Id,
            $"Hoàn tất báo cáo {r.ReportType}", r.ReportType, "NORMAL", null, $"/project/reports/{r.Id}")));
        var gates = await db.ProjectGateInstances.AsNoTracking().Where(g => g.ProjectId == project.Id && g.Status != "PASSED")
            .OrderBy(g => g.Sequence).Take(10).Select(g => new { g.Id, g.Code, g.Title, g.Status }).ToArrayAsync(ct);
        items.AddRange(gates.Select(g => new ActionAggregatorItem("REVIEW_GATE", g.Id, project.Id, g.Title, g.Status,
            g.Status == "BLOCKED" ? "HIGH" : "NORMAL", null, "/project/stages")));
        var milestones = await db.Milestones.AsNoTracking()
            .Where(m => m.ProjectId == project.Id && m.Status != "COMPLETED" && m.Status != "CANCELLED")
            .OrderByDescending(m => m.DueDate.HasValue && m.DueDate.Value < DateOnly.FromDateTime(now))
            .ThenBy(m => !m.DueDate.HasValue).ThenBy(m => m.DueDate).Take(20)
            .Select(m => new { m.Id, m.Title, m.Status, m.DueDate }).ToArrayAsync(ct);
        items.AddRange(milestones.Select(m => new ActionAggregatorItem("MILESTONE", m.Id, project.Id, m.Title, m.Status,
            m.DueDate.HasValue && m.DueDate.Value < DateOnly.FromDateTime(now) ? "HIGH" : "NORMAL",
            m.DueDate?.ToDateTime(TimeOnly.MinValue), $"/project/milestones/{m.Id}")));

        // V5.3 Bridge 4A: Open / Reopened published document annotations grouped by document
        var openAnnotations = await db.DocumentAnnotations.AsNoTracking()
            .Where(a => a.ProjectId == project.Id && a.Visibility == "PUBLISHED" && (a.Status == "OPEN" || a.Status == "REOPENED"))
            .Select(a => new { a.Id, a.TargetType, a.TargetId, a.FileVersion, a.Severity })
            .ToArrayAsync(ct);
        var annotationGroups = openAnnotations
            .GroupBy(a => new { a.TargetType, a.TargetId, a.FileVersion })
            .Take(20)
            .ToArray();
        var openFileIds = annotationGroups.Where(g => g.Key.TargetType == "PROJECT_FILE").Select(g => g.Key.TargetId).Distinct().ToArray();
        var openFileInfo = openFileIds.Length == 0
            ? new Dictionary<long, (string Name, long? ReportId)>()
            : (await db.Files.AsNoTracking()
                .Where(f => openFileIds.Contains(f.Id))
                .Select(f => new { f.Id, f.OriginalFileName, f.ProgressReportId })
                .ToArrayAsync(ct))
                .ToDictionary(f => f.Id, f => (Name: f.OriginalFileName, ReportId: f.ProgressReportId));
        foreach (var g in annotationGroups)
        {
            var firstId = g.Min(x => x.Id);
            var hasMustFix = g.Any(x => x.Severity == "MUST_FIX");
            (string Name, long? ReportId) fInfo = default;
            var hasFileInfo = g.Key.TargetType == "PROJECT_FILE" && openFileInfo.TryGetValue(g.Key.TargetId, out fInfo);
            var docLabel = hasFileInfo ? fInfo.Name : $"tài liệu #{g.Key.TargetId} (v{g.Key.FileVersion})";
            var route = g.Key.TargetType switch
            {
                "GATE_EVIDENCE" => $"/project/stages?openDoc={g.Key.TargetId}&annotationId={firstId}",
                "DELIVERABLE_VERSION" => $"/project/deliverables?openDoc={g.Key.TargetId}&annotationId={firstId}",
                _ when hasFileInfo && fInfo.ReportId.HasValue => $"/project/reports/{fInfo.ReportId.Value}?openFile={g.Key.TargetId}&annotationId={firstId}",
                _ => $"/project/files?openDoc={g.Key.TargetId}&annotationId={firstId}"
            };
            items.Add(new ActionAggregatorItem(
                "DOCUMENT_ANNOTATION_OPEN",
                firstId,
                project.Id,
                $"Cần sửa {g.Count()} góp ý trên {docLabel}",
                "OPEN",
                hasMustFix ? "HIGH" : "NORMAL",
                null,
                route));
        }

        // V5.3 Bridge 4B: Pending Supervisor Broadcasts
        var pendingBroadcasts = await db.SupervisorBroadcastTargets.AsNoTracking()
            .Where(t => t.ProjectId == project.Id && (t.Status == "UNREAD" || t.Status == "ACKNOWLEDGED" || t.Status == "NEEDS_REVISION"))
            .OrderBy(t => t.Broadcast.DueAt.HasValue ? 0 : 1)
            .ThenBy(t => t.Broadcast.DueAt)
            .Take(20)
            .Select(t => new { t.Id, t.BroadcastId, t.Status, t.Broadcast.Title, t.Broadcast.DueAt })
            .ToArrayAsync(ct);
        var soonCutoff = now.AddHours(24);
        items.AddRange(pendingBroadcasts.Select(b => new ActionAggregatorItem(
            "SUPERVISOR_BROADCAST_PENDING",
            b.Id,
            project.Id,
            $"Mốc kiểm tra chung: {b.Title}",
            b.Status,
            b.Status == "NEEDS_REVISION" || (b.DueAt.HasValue && b.DueAt.Value <= soonCutoff) ? "HIGH" : "NORMAL",
            b.DueAt,
            $"/project/home?broadcastId={b.BroadcastId}&targetId={b.Id}")));

        // V5.3 Bridge 4C: Open Project Action Items assigned to Actor
        var openActionItemsQuery = db.ProjectActionItems.AsNoTracking()
            .Where(a => a.ProjectId == project.Id && a.OwnerId == Actor && a.Status != "DONE" && a.Status != "CANCELLED");
        var openActionItemsCount = await openActionItemsQuery.LongCountAsync(ct);
        var openActionItems = await openActionItemsQuery
            .OrderBy(a => a.DueAt.HasValue ? 0 : 1)
            .ThenBy(a => a.DueAt)
            .Take(20)
            .Select(a => new { a.Id, a.SourceType, a.ProgressReportId, a.BroadcastTargetId, a.DocumentAnnotationId, a.Title, a.Status, a.DueAt })
            .ToArrayAsync(ct);
        items.AddRange(openActionItems.Select(a =>
        {
            var deepLink = a.SourceType switch
            {
                "PROGRESS_REPORT" when a.ProgressReportId.HasValue => $"/project/reports/{a.ProgressReportId.Value}",
                "SUPERVISOR_BROADCAST" => "/project/home",
                "DOCUMENT_ANNOTATION" => $"/project/files?annotationId={a.DocumentAnnotationId}",
                _ => $"/project/meetings?actionItemId={a.Id}"
            };
            return new ActionAggregatorItem(
                "ACTION_ITEM_OPEN",
                a.Id,
                project.Id,
                a.Title,
                a.Status,
                a.DueAt.HasValue && a.DueAt.Value < now ? "HIGH" : "NORMAL",
                a.DueAt,
                deepLink);
        }));

        var total = taskCount
            + await db.ProgressReports.LongCountAsync(r => r.ProjectId == project.Id && r.SubmittedBy == Actor && r.Status == "DRAFT", ct)
            + await db.ProjectGateInstances.LongCountAsync(g => g.ProjectId == project.Id && g.Status != "PASSED", ct)
            + await db.Milestones.LongCountAsync(m => m.ProjectId == project.Id && m.Status != "COMPLETED" && m.Status != "CANCELLED", ct)
            + annotationGroups.LongLength
            + pendingBroadcasts.LongLength
            + openActionItemsCount;
        var ordered = items
            .OrderByDescending(x => x.Severity == "HIGH")
            .ThenByDescending(x => x.IsWeeklyFocus == true)
            .ThenBy(x => !x.DueAt.HasValue)
            .ThenBy(x => x.DueAt)
            .Take(100)
            .ToArray();
        return new(Now, project.Id, ordered, total, total > ordered.Length);
    }

    public async Task<SupervisorTriageQueueDto> SupervisorTriage(CancellationToken ct)
    {
        Require(AppRoles.Lecturer);
        var now = Now;

        // TK-W2-14: Separate Hat 1 (PRIMARY_SUPERVISOR) and Hat 2 (DISCIPLINE_MENTOR) cleanly.
        var activeSupervisions = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.SupervisorProfile.UserId == Actor && a.EndedAt == null)
            .Select(a => new { a.ProjectId, a.AssignmentType, a.IsPrimary, a.MajorId })
            .ToArrayAsync(ct);

        var primaryProjectIds = activeSupervisions
            .Where(a => a.IsPrimary && a.AssignmentType == "PRIMARY")
            .Select(a => a.ProjectId)
            .Distinct()
            .ToArray();

        var mentorOnlyMap = activeSupervisions
            .Where(a => a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId.HasValue && !primaryProjectIds.Contains(a.ProjectId))
            .GroupBy(a => a.ProjectId)
            .ToDictionary(g => g.Key, g => g.First().MajorId!.Value);
        var mentorOnlyProjectIds = mentorOnlyMap.Keys.ToArray();
        var allSupervisedProjectIds = primaryProjectIds.Concat(mentorOnlyProjectIds).Distinct().ToArray();

        var items = new List<ActionAggregatorItem>();

        // 1. Progress reports awaiting review (Hat 1 + Hat 2 with role-accurate deep links)
        var reportCount = allSupervisedProjectIds.Length == 0
            ? 0L
            : await db.ProgressReports.AsNoTracking()
                .LongCountAsync(r => allSupervisedProjectIds.Contains(r.ProjectId) && r.Status == "SUBMITTED", ct);
        if (reportCount > 0)
        {
            var reports = await db.ProgressReports.AsNoTracking()
                .Where(r => allSupervisedProjectIds.Contains(r.ProjectId) && r.Status == "SUBMITTED")
                .OrderBy(r => r.SubmittedAt).Take(50)
                .Select(r => new { r.Id, r.ProjectId, r.ReportType, r.SubmittedAt })
                .ToArrayAsync(ct);
            items.AddRange(reports.Select(r =>
            {
                var link = primaryProjectIds.Contains(r.ProjectId)
                    ? $"/supervisor/projects/{r.ProjectId}/reports/{r.Id}"
                    : $"/mentor/projects/{r.ProjectId}/majors/{mentorOnlyMap[r.ProjectId]}/reports/{r.Id}";
                return new ActionAggregatorItem("PROGRESS_REVIEW", r.Id, r.ProjectId,
                    $"Duyệt báo cáo {r.ReportType}", "SUBMITTED", "HIGH", r.SubmittedAt, link);
            }));
        }

        // 2. Incoming supervisor invitations addressed directly to Actor (non-expired PENDING)
        var pendingRequestsQuery = db.SupervisorRequests.AsNoTracking()
            .Where(r => r.SupervisorProfile.UserId == Actor
                && r.Status == "PENDING"
                && (r.ExpiresAt == null || r.ExpiresAt > now));
        var requestCount = await pendingRequestsQuery.LongCountAsync(ct);
        if (requestCount > 0)
        {
            var requests = await pendingRequestsQuery
                .OrderBy(r => r.RequestedAt).Take(50)
                .Select(r => new { r.Id, r.ProjectId, r.AssignmentType, r.RequestedAt, r.ExpiresAt })
                .ToArrayAsync(ct);
            items.AddRange(requests.Select(r => new ActionAggregatorItem("SUPERVISOR_REQUEST", r.Id, r.ProjectId,
                $"Xử lý lời mời {r.AssignmentType}", "PENDING", "NORMAL", r.ExpiresAt ?? r.RequestedAt,
                $"/supervisor/workspace?tab=requests&requestId={r.Id}")));
        }

        // 3. Completed meetings awaiting unlocked notes sign-off (Hat 1 Primary only; checks NotesLockedAt == null)
        var meetingCount = primaryProjectIds.Length == 0
            ? 0L
            : await db.Meetings.AsNoTracking()
                .LongCountAsync(m => primaryProjectIds.Contains(m.ProjectId) && m.Status == "COMPLETED" && m.NotesLockedAt == null, ct);
        if (meetingCount > 0)
        {
            var meetings = await db.Meetings.AsNoTracking()
                .Where(m => primaryProjectIds.Contains(m.ProjectId) && m.Status == "COMPLETED" && m.NotesLockedAt == null)
                .OrderBy(m => m.StartAt).Take(50)
                .Select(m => new { m.Id, m.ProjectId, m.Title, m.StartAt })
                .ToArrayAsync(ct);
            items.AddRange(meetings.Select(m => new ActionAggregatorItem("MEETING_SIGN_OFF", m.Id, m.ProjectId,
                $"Khóa biên bản họp: {m.Title}", "COMPLETED", "NORMAL", m.StartAt,
                $"/supervisor/projects/{m.ProjectId}/meetings/{m.Id}")));
        }

        // 4. Hat 3: Assigned Gate Reviews (PENDING_REVIEW / IN_REVIEW within valid window; exclude pre-assigned future LOCKED gates)
        var gateAssignQuery = db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.ReviewerId == Actor
                && (a.Status == "PENDING_REVIEW" || a.Status == "IN_REVIEW")
                && a.GateInstance.Status != "LOCKED"
                && (a.ValidFrom == null || a.ValidFrom <= now)
                && (a.ValidUntil == null || now <= a.ValidUntil));
        var gateAssignCount = await gateAssignQuery.LongCountAsync(ct);
        if (gateAssignCount > 0)
        {
            var gateAssigns = await gateAssignQuery
                .OrderBy(a => a.GateInstance.ReviewWindowEndAt ?? a.GateInstance.WindowEnd ?? a.ValidUntil)
                .Take(50)
                .Select(a => new
                {
                    a.Id,
                    a.GateInstance.ProjectId,
                    a.GateInstance.Code,
                    a.GateInstance.Title,
                    a.Status,
                    DueAt = a.GateInstance.ReviewWindowEndAt ?? a.GateInstance.WindowEnd ?? a.ValidUntil
                })
                .ToArrayAsync(ct);
            items.AddRange(gateAssigns.Select(g => new ActionAggregatorItem("GATE_REVIEW_ASSIGNMENT", g.Id, g.ProjectId,
                $"Thẩm định Chặng {g.Code}: {g.Title}", g.Status, "HIGH", g.DueAt,
                $"/review/gate-assignments?assignmentId={g.Id}")));
        }

        // 5. AI-PMS V5.2: 80% Evaluation Assignments decommissioned.
        var evalCount = 0L;

        // 6. Blocked tasks > 48h (Hat 1 whole project; Hat 2 scoped to mentor's own major + COMMON/INTEGRATION)
        var blockedCutoff = now.AddHours(-48);
        var primaryBlockedCount = primaryProjectIds.Length == 0
            ? 0L
            : await db.Tasks.AsNoTracking()
                .LongCountAsync(t => t.DeletedAt == null && primaryProjectIds.Contains(t.Milestone.ProjectId)
                    && t.Status == "BLOCKED" && t.BlockedSinceAt.HasValue && t.BlockedSinceAt.Value <= blockedCutoff, ct);
        if (primaryBlockedCount > 0)
        {
            var primaryBlocked = await db.Tasks.AsNoTracking()
                .Where(t => t.DeletedAt == null && primaryProjectIds.Contains(t.Milestone.ProjectId)
                    && t.Status == "BLOCKED" && t.BlockedSinceAt.HasValue && t.BlockedSinceAt.Value <= blockedCutoff)
                .OrderBy(t => t.BlockedSinceAt).Take(30)
                .Select(t => new { t.Id, t.Milestone.ProjectId, t.Title, t.BlockedSinceAt })
                .ToArrayAsync(ct);
            items.AddRange(primaryBlocked.Select(t => new ActionAggregatorItem("TASK_BLOCKED_48H", t.Id, t.ProjectId,
                $"Task BLOCKED > 48h: {t.Title}", "BLOCKED", "HIGH", t.BlockedSinceAt,
                $"/supervisor/projects/{t.ProjectId}/tasks/{t.Id}")));
        }

        var mentorBlockedCount = 0L;
        if (mentorOnlyProjectIds.Length > 0)
        {
            var mentorCandidates = await db.Tasks.AsNoTracking()
                .Where(t => t.DeletedAt == null && mentorOnlyProjectIds.Contains(t.Milestone.ProjectId)
                    && t.Status == "BLOCKED" && t.BlockedSinceAt.HasValue && t.BlockedSinceAt.Value <= blockedCutoff)
                .OrderBy(t => t.BlockedSinceAt)
                .Select(t => new
                {
                    t.Id,
                    t.Milestone.ProjectId,
                    t.Title,
                    t.BlockedSinceAt
                })
                .ToArrayAsync(ct);

            var candidateTaskIds = mentorCandidates.Select(t => t.Id).ToArray();
            var taskMajorLookup = candidateTaskIds.Length == 0
                ? new Dictionary<long, long[]>()
                : (await db.TaskDisciplines.AsNoTracking()
                    .Where(d => candidateTaskIds.Contains(d.TaskId))
                    .Select(d => new { d.TaskId, d.MajorId })
                    .ToArrayAsync(ct))
                    .GroupBy(x => x.TaskId)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.MajorId).ToArray());

            var scopedMentorBlocked = mentorCandidates
                .Where(t =>
                {
                    var majors = taskMajorLookup.GetValueOrDefault(t.Id);
                    return majors is null || majors.Length == 0 || majors.Contains(mentorOnlyMap[t.ProjectId]);
                })
                .ToArray();
            mentorBlockedCount = scopedMentorBlocked.LongLength;
            items.AddRange(scopedMentorBlocked.Take(30).Select(t => new ActionAggregatorItem("TASK_BLOCKED_48H", t.Id, t.ProjectId,
                $"Task BLOCKED > 48h: {t.Title}", "BLOCKED", "HIGH", t.BlockedSinceAt,
                $"/mentor/projects/{t.ProjectId}/majors/{mentorOnlyMap[t.ProjectId]}/tasks/{t.Id}")));
        }

        // 7. Pending Final Confirmation approvals (Hat 1 Primary + Hat 2 Mentor MKT Check in V5.2)
        var pendingLockCount = primaryProjectIds.Length == 0
            ? 0L
            : await db.Set<FinalSubmissionDraft>().AsNoTracking()
                .LongCountAsync(d => primaryProjectIds.Contains(d.ProjectId) && d.LockWorkflowStatus == "PENDING_SUPERVISOR_LOCK", ct);
        if (pendingLockCount > 0)
        {
            var pendingLocks = await db.Set<FinalSubmissionDraft>().AsNoTracking()
                .Where(d => primaryProjectIds.Contains(d.ProjectId) && d.LockWorkflowStatus == "PENDING_SUPERVISOR_LOCK")
                .OrderBy(d => d.LockRequestedAt).Take(20)
                .Select(d => new { d.Id, d.ProjectId, d.LockRequestedAt })
                .ToArrayAsync(ct);
            items.AddRange(pendingLocks.Select(d => new ActionAggregatorItem("FINAL_LOCK_APPROVAL", d.Id, d.ProjectId,
                "Xác nhận phiên bản cuối", "PENDING_SUPERVISOR_LOCK", "HIGH", d.LockRequestedAt,
                $"/supervisor/projects/{d.ProjectId}/final-submission")));
        }

        // 7b. Mentor MKT Check pending reviews (V5.2) — strictly scoped to current SubmissionCycle & PENDING_MENTOR_CHECK
        var pendingMentorCheckQuery = db.FinalSubmissionDraftReviews.AsNoTracking()
            .Join(db.Set<FinalSubmissionDraft>().AsNoTracking(), r => r.DraftId, d => d.Id, (r, d) => new { r, d })
            .Where(x => x.r.ReviewerUserId == Actor
                && x.r.Decision == "PENDING"
                && x.d.LockWorkflowStatus == "PENDING_MENTOR_CHECK"
                && x.r.SubmissionCycle == x.d.SubmissionCycle);
        var pendingMentorCheckCount = await pendingMentorCheckQuery.LongCountAsync(ct);
        if (pendingMentorCheckCount > 0)
        {
            var pendingMentorChecks = await pendingMentorCheckQuery
                .OrderBy(x => x.d.LockRequestedAt).Take(20)
                .Select(x => new { x.r.Id, x.d.ProjectId, x.d.LockRequestedAt })
                .ToArrayAsync(ct);
            items.AddRange(pendingMentorChecks.Select(m => new ActionAggregatorItem("FINAL_MENTOR_CHECK", m.Id, m.ProjectId,
                "Kiểm tra phần chuyên môn MKT (Bàn giao cuối kỳ)", "PENDING_MENTOR_CHECK", "HIGH", m.LockRequestedAt,
                $"/mentor/projects/{m.ProjectId}/final-submission")));
        }

        // 8. AI-PMS V5.2: Legacy Defense Committees decommissioned.
        var committeeCount = 0L;

        // 9. V5.3 Pillar 1: Document Annotations resolved by students awaiting verification by Actor
        var resolvedAnnotations = await db.DocumentAnnotations.AsNoTracking()
            .Where(a => a.AuthorUserId == Actor && a.Visibility == "PUBLISHED" && a.Status == "RESOLVED_BY_STUDENT")
            .Select(a => new { a.Id, a.ProjectId, a.TargetType, a.TargetId, a.FileVersion, a.AuthorRole, a.ResolvedAt })
            .ToArrayAsync(ct);
        var resolvedGroups = resolvedAnnotations
            .GroupBy(a => new { a.ProjectId, a.TargetType, a.TargetId, a.FileVersion, a.AuthorRole })
            .Take(20)
            .ToArray();
        var resolvedFileIds = resolvedGroups.Where(g => g.Key.TargetType == "PROJECT_FILE").Select(g => g.Key.TargetId).Distinct().ToArray();
        var resolvedFileNames = resolvedFileIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Files.AsNoTracking()
                .Where(f => resolvedFileIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.OriginalFileName, ct);
        foreach (var g in resolvedGroups)
        {
            var firstId = g.Min(x => x.Id);
            var latestResolved = g.Max(x => x.ResolvedAt);
            var docName = g.Key.TargetType == "PROJECT_FILE" && resolvedFileNames.TryGetValue(g.Key.TargetId, out var resolvedName)
                ? resolvedName
                : $"tài liệu #{g.Key.TargetId}";
            var link = g.Key.AuthorRole == "STAGE_REVIEWER"
                ? $"/lecturer/stage-reviews?projectId={g.Key.ProjectId}&annotationId={firstId}"
                : primaryProjectIds.Contains(g.Key.ProjectId)
                    ? (g.Key.TargetType == "GATE_EVIDENCE"
                        ? $"/supervisor/projects/{g.Key.ProjectId}/review-gates?annotationId={firstId}"
                        : $"/supervisor/projects/{g.Key.ProjectId}/files?annotationId={firstId}")
                    : mentorOnlyMap.TryGetValue(g.Key.ProjectId, out var mId)
                        ? (g.Key.TargetType == "GATE_EVIDENCE"
                            ? $"/mentor/projects/{g.Key.ProjectId}/majors/{mId}/review-gates?annotationId={firstId}"
                            : $"/mentor/projects/{g.Key.ProjectId}/majors/{mId}/files?annotationId={firstId}")
                        : $"/lecturer/stage-reviews?projectId={g.Key.ProjectId}&annotationId={firstId}";
            items.Add(new ActionAggregatorItem(
                "ANNOTATION_REVISION_READY",
                firstId,
                g.Key.ProjectId,
                $"Xác nhận {g.Count()} lỗi SV báo đã sửa trên {docName}",
                "RESOLVED_BY_STUDENT",
                "HIGH",
                latestResolved,
                link));
        }

        // 10. V5.3 Pillar 3: Broadcast submissions awaiting lecturer verification
        var broadcastSubQuery = db.SupervisorBroadcastTargets.AsNoTracking()
            .Where(t => t.Broadcast.LecturerUserId == Actor && t.Status == "SUBMITTED");
        var broadcastSubCount = await broadcastSubQuery.LongCountAsync(ct);
        if (broadcastSubCount > 0)
        {
            var broadcastSubs = await broadcastSubQuery
                .OrderBy(t => t.RespondedAt)
                .Take(30)
                .Select(t => new { t.Id, t.BroadcastId, t.ProjectId, t.Broadcast.Title, t.Broadcast.DueAt, t.RespondedAt })
                .ToArrayAsync(ct);
            items.AddRange(broadcastSubs.Select(b => new ActionAggregatorItem(
                "BROADCAST_SUBMISSION_REVIEW",
                b.Id,
                b.ProjectId,
                $"Duyệt phản hồi mốc chung: {b.Title}",
                "SUBMITTED",
                b.DueAt.HasValue && b.DueAt.Value < now ? "HIGH" : "NORMAL",
                b.DueAt ?? b.RespondedAt,
                $"/lecturer/projects?tab=broadcasts&broadcastId={b.BroadcastId}")));
        }

        var ordered = items
            .OrderByDescending(x => x.Severity == "HIGH")
            .ThenBy(x => !x.DueAt.HasValue)
            .ThenBy(x => x.DueAt)
            .Take(100)
            .ToArray();
        var total = reportCount + requestCount + meetingCount + gateAssignCount + evalCount
            + primaryBlockedCount + mentorBlockedCount + pendingLockCount + pendingMentorCheckCount + committeeCount
            + resolvedGroups.LongLength + broadcastSubCount;
        return new(Now, ordered, total, total > ordered.Length);
    }

    public async Task<DepartmentUrgentActionsDto> DepartmentUrgent(long departmentId, CancellationToken ct)
    {
        Require(AppRoles.DepartmentStaff);
        var scope = await db.Users.AsNoTracking().Where(u => u.Id == Actor && u.DepartmentId == departmentId && u.Status == "ACTIVE").AnyAsync(ct);
        if (!scope && !current.Roles.Contains(AppRoles.Admin)) throw new ForbiddenException("Department scope is required.");
        var projectIds = db.ProjectMajors.AsNoTracking().Where(x => x.Major.DepartmentId == departmentId).Select(x => x.ProjectId).Distinct();
        var items = new List<ActionAggregatorItem>();
        var unassignedCount = await db.ProjectGateInstances.AsNoTracking().LongCountAsync(g => projectIds.Contains(g.ProjectId) && g.Status != "PASSED"
            && !g.Assignments.Any(a => a.RevokedAt == null && a.Status != "REVOKED"), ct);
        var unassigned = await db.ProjectGateInstances.AsNoTracking().Where(g => projectIds.Contains(g.ProjectId) && g.Status != "PASSED"
            && !g.Assignments.Any(a => a.RevokedAt == null && a.Status != "REVOKED"))
            .OrderBy(g => g.Sequence).Take(50).Select(g => new { g.Id, g.ProjectId, g.Title, g.Status }).ToArrayAsync(ct);
        items.AddRange(unassigned.Select(g => new ActionAggregatorItem("REVIEWER_ASSIGNMENT", g.Id, g.ProjectId,
            $"Chưa phân phản biện Chặng: {g.Title}", g.Status, "HIGH", null, "/department/projects/progress-matrix")));
        // AI-PMS V5.2: Result Appeals decommissioned.
        var ordered = items.OrderByDescending(x => x.Severity == "HIGH").ThenBy(x => !x.DueAt.HasValue).ThenBy(x => x.DueAt).Take(100).ToArray();
        var total = unassignedCount;
        return new(Now, departmentId, ordered, total, total > ordered.Length);
    }

    private void Require(string role)
    {
        if (!current.IsAuthenticated) throw new UnauthorizedException();
        if (!current.Roles.Contains(role) && !current.Roles.Contains(AppRoles.Admin)) throw new ForbiddenException();
    }
}
