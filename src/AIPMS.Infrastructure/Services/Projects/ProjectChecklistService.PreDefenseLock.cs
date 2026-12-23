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
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.ProjectChecklists.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Mappers;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ProjectChecklistService
{
    public async Task<ExpandStudentRequirementsResultDto> ExpandEachStudentRequirementsAsync(long projectId, string gateCode, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot expand EACH_STUDENT gate requirements."
                    : "Only LeadScope department staff can expand EACH_STUDENT gate requirements.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != scope.LeadDepartmentId)
            throw new ForbiddenException("Only LeadScope department staff can expand EACH_STUDENT gate requirements.", WorkflowErrorCodes.ScopeAccessDenied);

        var normalizedGate = gateCode.Trim().ToUpperInvariant();
        var gate = await db.ProjectGateInstances.Include(g => g.Requirements)
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == normalizedGate, ct)
            ?? throw new NotFoundException("ProjectGateInstance", normalizedGate);

        var snapJson = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => s.ProjectId == projectId).OrderByDescending(s => s.Id).Select(s => s.SnapshotJson).FirstOrDefaultAsync(ct);
        var frozenMembers = snapJson is null ? [] : ProjectAcademicScopeReader.ParseEvidence(snapJson)?.Members ?? [];

        var activeIds = await db.TeamMembers.AsNoTracking()
            .Where(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.LeftAt == null)
            .Select(m => m.UserId).ToListAsync(ct);

        var targetStudents = frozenMembers.Count > 0
            ? frozenMembers.Where(m => activeIds.Count == 0 || activeIds.Contains(m.UserId)).Select(m => (m.UserId, (long?)m.MajorId)).ToList()
            : await db.TeamMembers.AsNoTracking()
                .Where(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.LeftAt == null)
                .Select(m => new { m.UserId, m.User.MajorId })
                .ToListAsync(ct).ContinueWith(t => t.Result.Select(x => (x.UserId, x.MajorId)).ToList(), ct);

        var templates = gate.Requirements
            .Where(r => r.TargetCardinality == "EACH_STUDENT" && r.TargetStudentId == null)
            .ToList();

        var created = 0;
        foreach (var tpl in templates)
        {
            foreach (var (studentId, majorId) in targetStudents)
            {
                var studentCode = $"{tpl.Code}-S{studentId}";
                if (gate.Requirements.Any(r => r.Code == studentCode || (r.TargetStudentId == studentId && r.CarryForwardFromCode == tpl.Code)))
                    continue;
                gate.Requirements.Add(new ProjectGateRequirement
                {
                    GateInstanceId = gate.Id,
                    Code = studentCode,
                    Title = $"{tpl.Title} (Student #{studentId})",
                    Type = tpl.Type,
                    Scope = "INDIVIDUAL",
                    MajorId = majorId,
                    TargetStudentId = studentId,
                    Required = tpl.Required,
                    VerificationStatus = "PENDING",
                    TargetCardinality = "EACH_STUDENT",
                    DeliveryStage = tpl.DeliveryStage,
                    FeedsCold = tpl.FeedsCold,
                    FeedsDefense = tpl.FeedsDefense,
                    InputKind = tpl.InputKind,
                    TemplateDocumentId = tpl.TemplateDocumentId,
                    CarryForwardFromCode = tpl.Code,
                    PolicyTag = tpl.PolicyTag,
                    RubricCriterionRef = tpl.RubricCriterionRef
                });
                created++;
            }
            // Mark the blueprint placeholder non-required once expanded so only concrete per-student slots gate submission
            tpl.Required = false;
        }
        await db.SaveChangesAsync(ct);
        return new ExpandStudentRequirementsResultDto(projectId, gate.Code, created, targetStudents.Count);
    }

    public async Task<WithdrawRosterMemberResultDto> WithdrawRosterMemberAsync(long projectId, WithdrawRosterMemberRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new DomainException("Withdrawal reason is required.", "REASON_REQUIRED");

        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot record a mid-semester student withdrawal."
                    : "Only LeadScope department staff can record a mid-semester student withdrawal.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != scope.LeadDepartmentId)
            throw new ForbiddenException("Only LeadScope department staff can record a mid-semester student withdrawal.", WorkflowErrorCodes.ScopeAccessDenied);

        var member = await db.TeamMembers
            .FirstOrDefaultAsync(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.UserId == request.StudentUserId && m.LeftAt == null, ct)
            ?? throw new NotFoundException("ActiveTeamMember", request.StudentUserId);

        M.TeamMember? replacementLeader = null;
        if (member.IsLeader)
        {
            var remainingMembers = await db.TeamMembers
                .Where(m => m.TeamId == member.TeamId && m.UserId != request.StudentUserId && m.LeftAt == null)
                .ToListAsync(ct);
            if (remainingMembers.Count > 0)
            {
                if (!request.ReplacementLeaderUserId.HasValue)
                    throw new ConflictException(
                        "Thành viên rút học đang là Trưởng nhóm. Vui lòng chỉ định Trưởng nhóm kế nhiệm (replacementLeaderUserId) trước khi rút học.",
                        WorkflowErrorCodes.LeaderReplacementRequired);
                replacementLeader = remainingMembers.SingleOrDefault(m => m.UserId == request.ReplacementLeaderUserId.Value)
                    ?? throw new ConflictException("Trưởng nhóm kế nhiệm phải là thành viên đang hoạt động còn lại trong nhóm.");
            }
        }

        var ownsTx = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        var now = Now;
        var wasLeader = member.IsLeader;
        member.LeftAt = now < member.JoinedAt ? member.JoinedAt : now;
        member.IsLeader = false;
        member.UpdatedAt = now;

        // Flush leader demotion before promoting replacement so the unique active-leader index stays satisfied.
        if (wasLeader && replacementLeader is not null)
        {
            await db.SaveChangesAsync(ct);
            replacementLeader.IsLeader = true;
            replacementLeader.UpdatedAt = now;
        }

        var gateReqs = await db.ProjectGateRequirements
            .Where(r => r.GateInstance.ProjectId == projectId && r.TargetStudentId == request.StudentUserId
                && r.VerificationStatus != "ACCEPTED" && r.VerificationStatus != "WAIVED_WITHDRAWN")
            .ToListAsync(ct);
        foreach (var req in gateReqs)
        {
            req.VerificationStatus = "WAIVED_WITHDRAWN";
            req.ReviewerFeedback = $"Waived due to mid-semester withdrawal: {request.Reason.Trim()}";
        }

        var coldItems = await db.Set<ColdChecklistItem>()
            .Where(c => c.StudentId == request.StudentUserId && db.Set<ColdPackage>().Any(p => p.Id == c.PackageId && p.ProjectId == projectId))
            .ToListAsync(ct);
        foreach (var item in coldItems)
            item.WaivedStatus = "WAIVED_WITHDRAWN";

        // Anti-deadlock valve #2 (V5.2): Waive withdrawn member in any open PeerRound; auto-EXEMPT if < 2 active remain
        var openPeerRounds = await db.Set<PeerRound>().Include(r => r.Members)
            .Where(r => r.ProjectId == projectId && r.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var peerRound in openPeerRounds)
        {
            var prm = peerRound.Members.SingleOrDefault(m => m.UserId == request.StudentUserId);
            if (prm is not null && !prm.IsWaived)
            {
                prm.IsWaived = true;
                prm.WaivedAt = now;
            }
            if (peerRound.Members.Count(m => !m.IsWaived) < 2)
            {
                peerRound.Status = "EXEMPT";
                peerRound.ClosedAt = now;
                peerRound.ConcurrencyToken = Guid.NewGuid();
            }
        }

        await db.SaveChangesAsync(ct);
        await auditTrail.RecordAsync(new AuditEntry(ActorId, "ROSTER_MEMBER_WITHDRAWN", "PROJECT", projectId,
            new Dictionary<string, object?>
            {
                ["studentUserId"] = request.StudentUserId,
                ["wasLeader"] = wasLeader,
                ["newLeaderUserId"] = replacementLeader?.UserId,
                ["reason"] = request.Reason.Trim(),
                ["waivedGateReqs"] = gateReqs.Count,
                ["waivedColdItems"] = coldItems.Count
            }), ct);

        if (replacementLeader is not null)
        {
            var notifyIds = (await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct))
                .Concat(await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct));
            var withdrawProject = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Code, p.Title, TeamCode = p.Team != null ? p.Team.Code : null, TeamName = p.Team != null ? p.Team.Name : null })
                .FirstOrDefaultAsync(ct);
            var withdrawNames = await db.Users.AsNoTracking()
                .Where(u => u.Id == request.StudentUserId || u.Id == replacementLeader.UserId || u.Id == ActorId)
                .Select(u => new { u.Id, u.FullName, u.StudentCode })
                .ToDictionaryAsync(u => u.Id, ct);
            var oldLeaderLabel = withdrawNames.TryGetValue(request.StudentUserId, out var ol)
                ? (string.IsNullOrWhiteSpace(ol.StudentCode) ? ol.FullName : $"{ol.FullName} ({ol.StudentCode})")
                : $"Sinh viên #{request.StudentUserId}";
            var newLeaderLabel = withdrawNames.TryGetValue(replacementLeader.UserId, out var nl)
                ? (string.IsNullOrWhiteSpace(nl.StudentCode) ? nl.FullName : $"{nl.FullName} ({nl.StudentCode})")
                : $"Sinh viên #{replacementLeader.UserId}";
            var withdrawProjectFull = NotificationDetailFormatter.FormatProject(withdrawProject?.Code, withdrawProject?.Title);
            var withdrawTitle = NotificationDetailFormatter.Truncate(
                $"Cập nhật Trưởng nhóm sau khi thành viên rút học{(string.IsNullOrWhiteSpace(withdrawProject?.Code) ? "" : $" ({withdrawProject.Code})")}");
            var withdrawContent = NotificationDetailFormatter.BuildBody(
                $"Khoa chủ trì đã ghi nhận thành viên rút học giữa kỳ và chuyển giao quyền Trưởng nhóm cho đồ án {withdrawProjectFull}.",
                [
                    ("Đồ án", withdrawProjectFull),
                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(withdrawProject?.TeamCode, withdrawProject?.TeamName)),
                    ("Trưởng nhóm cũ (rút học)", oldLeaderLabel),
                    ("Trưởng nhóm kế nhiệm", newLeaderLabel),
                    ("Người thực hiện", withdrawNames.TryGetValue(ActorId, out var act) ? act.FullName : null),
                    ("Thời điểm cập nhật", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                    ("Lý do", request.Reason.Trim())
                ]);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, ActorId, "TEAM_LEADER_TRANSFERRED_ON_WITHDRAWAL",
                withdrawTitle,
                withdrawContent,
                "PROJECT", projectId, notifyIds, now, enqueueEmail: true, ct);
        }

        if (tx is not null) await tx.CommitAsync(ct);

        return new WithdrawRosterMemberResultDto(projectId, request.StudentUserId, gateReqs.Count, coldItems.Count, now, replacementLeader?.UserId);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static void ValidateOptionalToken(Guid expected, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied)) return;
        if (!Guid.TryParse(supplied, out var parsed) || parsed != expected)
            throw new ConflictException("Final lock draft changed concurrently. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    private async Task<List<string>> ComputePreDefenseBlockersAsync(long projectId, FinalSubmissionDraft? draft, CancellationToken ct)
    {
        var blockers = new List<string>();
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null) return blockers;
        if (project.Status != "ACTIVE") blockers.Add(WorkflowErrorCodes.ProjectNotActive);

        var unpassedBlocking = await db.ProjectGateInstances.AsNoTracking()
            .AnyAsync(g => g.ProjectId == projectId && (g.Code == "G3" || g.Code == "R3" || g.BlocksDefense) && g.Status != "PASSED", ct);
        if (unpassedBlocking) blockers.Add(WorkflowErrorCodes.Gate3NotPassed);

        var requirements = await db.Set<FinalSubmissionRequirements>().AsNoTracking()
            .Include(r => r.Items)
            .SingleOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (requirements is not null && requirements.Items.Count > 0)
        {
            var draftVersionIds = draft?.Items.Select(i => i.DeliverableVersionId).ToArray() ?? [];
            if (draftVersionIds.Length == 0)
            {
                blockers.Add("EMPTY_PACKAGE");
            }
            else
            {
                var versions = await db.DeliverableVersions.AsNoTracking()
                    .Include(v => v.Files)
                    .Where(v => draftVersionIds.Contains(v.Id) && v.Deliverable.ProjectId == projectId)
                    .ToListAsync(ct);
                var eligibleByDeliverable = versions
                    .Where(v => v.Status is "SUBMITTED" or "ACCEPTED" && v.Files.Count > 0)
                    .Select(v => v.DeliverableId)
                    .ToHashSet();
                foreach (var req in requirements.Items)
                {
                    if (!eligibleByDeliverable.Contains(req.DeliverableId))
                        blockers.Add($"REQUIRED_DELIVERABLE_MISSING:{req.DeliverableId}");
                }
            }
        }

        // AI-PMS V5.2 (FPTU): Cold evaluation package requirement is decommissioned.
        return blockers;
    }

    public async Task<PreDefenseLockStatusDto> GetPreDefenseLockStatusAsync(long projectId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var project = await db.Projects.AsNoTracking()
            .Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .Include(p => p.ProjectMajors).ThenInclude(pm => pm.Major)
            .SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);

        var activeMember = project.Team.TeamMembers.FirstOrDefault(m => m.UserId == ActorId && m.LeftAt == null);
        var isMember = activeMember is not null;
        var supAssignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == ActorId)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToArrayAsync(ct);
        var isSupOrMentor = supAssignments.Length > 0;
        var isPrimarySup = supAssignments.Any(a => a.IsPrimary && a.AssignmentType == "PRIMARY");
        var isDeptStaff = actor.IsStaff && actor.DepartmentId.HasValue
            && project.ProjectMajors.Any(pm => pm.Major.DepartmentId == actor.DepartmentId.Value);
        if (!actor.IsAdmin && !isMember && !isSupOrMentor && !isDeptStaff)
            throw new ForbiddenException("You do not have access to this project's pre-defense lock status.");

        var draft = await db.Set<FinalSubmissionDraft>().AsNoTracking().Include(d => d.Items)
            .SingleOrDefaultAsync(d => d.ProjectId == projectId, ct);
        var finalSub = await db.Set<FinalSubmission>().AsNoTracking().SingleOrDefaultAsync(s => s.ProjectId == projectId, ct);

        var status = finalSub is not null ? "LOCKED" : (draft?.LockWorkflowStatus ?? "OPEN");
        var blockers = finalSub is not null ? new List<string>() : await ComputePreDefenseBlockersAsync(projectId, draft, ct);
        var hasG3Checklist = await db.Set<ProjectGateChecklist>().AsNoTracking()
            .AnyAsync(c => c.ProjectId == projectId && db.ProjectGateInstances.Any(g => g.Id == c.GateInstanceId && g.Code == "G3"), ct);

        string? draftNotes = null;
        IReadOnlyList<PreDefenseDraftItemDto>? draftItems = null;
        if (finalSub is null && draft is not null)
        {
            draftNotes = draft.Notes;
            var draftVersionIds = draft.Items.OrderBy(i => i.DeliverableVersionId).Select(i => i.DeliverableVersionId).ToArray();
            if (draftVersionIds.Length == 0)
            {
                draftItems = [];
            }
            else
            {
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
                var isLeadDeptStaff = isDeptStaff && actor.DepartmentId == scope.LeadDepartmentId;
                var fullAccess = actor.IsAdmin || isPrimarySup || isLeadDeptStaff || (isMember && activeMember!.IsLeader);
                HashSet<long>? allowedMajors = null;
                long? studentMajorId = null;
                if (!fullAccess)
                {
                    if (isMember)
                    {
                        studentMajorId = await db.Users.AsNoTracking()
                            .Where(u => u.Id == ActorId)
                            .Select(u => u.MajorId)
                            .SingleOrDefaultAsync(ct);
                    }
                    else
                    {
                        allowedMajors = [];
                        foreach (var a in supAssignments.Where(x => x.MajorId.HasValue))
                            allowedMajors.Add(a.MajorId!.Value);
                        if (isDeptStaff && actor.DepartmentId.HasValue)
                        {
                            foreach (var pm in project.ProjectMajors.Where(pm => pm.Major.DepartmentId == actor.DepartmentId.Value))
                                allowedMajors.Add(pm.MajorId);
                        }
                    }
                }

                var reqDeliverableIds = (await db.Set<FinalSubmissionRequirements>().AsNoTracking()
                    .Where(r => r.ProjectId == projectId)
                    .SelectMany(r => r.Items.Select(i => i.DeliverableId))
                    .ToListAsync(ct))
                    .ToHashSet();

                var versions = await db.DeliverableVersions.AsNoTracking()
                    .Include(v => v.Deliverable)
                    .Include(v => v.Files)
                    .Where(v => draftVersionIds.Contains(v.Id) && v.Deliverable.ProjectId == projectId)
                    .OrderBy(v => v.DeliverableId).ThenBy(v => v.Id)
                    .ToListAsync(ct);

                var visibleVersions = versions.Where(v =>
                {
                    if (fullAccess) return true;
                    var evScope = v.Deliverable.EvidenceScope;
                    if (evScope is null or "COMMON" or "INTEGRATION") return true;
                    if (isMember)
                    {
                        if (evScope == "INDIVIDUAL" && v.Deliverable.TargetStudentId.HasValue)
                            return v.Deliverable.TargetStudentId.Value == ActorId;
                        if (v.Deliverable.TargetMajorId.HasValue && studentMajorId.HasValue)
                            return v.Deliverable.TargetMajorId.Value == studentMajorId.Value;
                        return true;
                    }
                    return v.Deliverable.TargetMajorId.HasValue && allowedMajors is not null
                        && allowedMajors.Contains(v.Deliverable.TargetMajorId.Value);
                }).ToList();

                var uploaderIds = visibleVersions.SelectMany(v => v.Files).Select(f => f.UploadedBy).Distinct().ToArray();
                var uploaderNames = uploaderIds.Length == 0
                    ? new Dictionary<long, string>()
                    : await db.Users.AsNoTracking().Where(u => uploaderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

                draftItems = visibleVersions.Select(v => new PreDefenseDraftItemDto(
                    v.Id,
                    v.DeliverableId,
                    v.Deliverable.Title,
                    v.VersionNumber,
                    v.Status,
                    reqDeliverableIds.Contains(v.DeliverableId),
                    v.Files.OrderBy(f => f.Id)
                        .Select(f => f.ToDto(uploaderNames.GetValueOrDefault(f.UploadedBy)) with { CreatedAt = Utc(f.CreatedAt) })
                        .ToArray())).ToArray();
            }
        }

        string? lastReturnReason = null;
        DateTime? lastReturnedAt = null;
        if (finalSub is null && status == "OPEN")
        {
            var projectIdStr = projectId.ToString();
            var latestReturn = await db.AuditLogs.AsNoTracking()
                .Where(a => (a.Action == "FINAL_LOCK_RETURNED" || a.Action == "FINAL_MENTOR_RETURNED") && a.EntityType == "PROJECT" && a.EntityId == projectIdStr)
                .OrderByDescending(a => a.OccurredAt)
                .Select(a => new { a.DetailsJson, a.OccurredAt })
                .FirstOrDefaultAsync(ct);
            if (latestReturn is not null && (!draft?.LockRequestedAt.HasValue == true || latestReturn.OccurredAt >= draft!.LockRequestedAt!.Value))
            {
                lastReturnedAt = Utc(latestReturn.OccurredAt);
                if (!string.IsNullOrWhiteSpace(latestReturn.DetailsJson))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(latestReturn.DetailsJson);
                        if (doc.RootElement.TryGetProperty("notes", out var notesProp) && notesProp.ValueKind == System.Text.Json.JsonValueKind.String)
                            lastReturnReason = notesProp.GetString();
                    }
                    catch { /* ignore malformed audit payload */ }
                }
            }
        }

        var activeMemberCount = project.Team.TeamMembers.Count(m => m.LeftAt == null);

        string boxVotingStatus;
        if (activeMemberCount < 2)
        {
            boxVotingStatus = "EXEMPT";
        }
        else
        {
            var latestM4Round = await db.Set<PeerRound>().AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.TriggerStage == "MILESTONE_4")
                .OrderByDescending(r => r.Id)
                .Select(r => r.Status)
                .FirstOrDefaultAsync(ct);
            boxVotingStatus = latestM4Round ?? "NOT_OPENED";
        }

        IReadOnlyList<MentorFinalReviewDto>? mentorReviews = null;
        if (draft is not null && draft.SubmissionCycle > 0)
        {
            var rawReviews = await db.FinalSubmissionDraftReviews.AsNoTracking()
                .Where(r => r.DraftId == draft.Id && r.SubmissionCycle == draft.SubmissionCycle)
                .OrderBy(r => r.Id)
                .ToListAsync(ct);

            if (rawReviews.Count > 0)
            {
                var reviewerIds = rawReviews.Select(r => r.ReviewerUserId).Distinct().ToArray();
                var reviewerNames = await db.Users.AsNoTracking()
                    .Where(u => reviewerIds.Contains(u.Id))
                    .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
                var reviewMajorIds = rawReviews.Where(r => r.MajorId.HasValue).Select(r => r.MajorId!.Value).Distinct().ToArray();
                var reviewMajorCodes = reviewMajorIds.Length == 0
                    ? new Dictionary<long, string>()
                    : await db.Majors.AsNoTracking().Where(m => reviewMajorIds.Contains(m.Id))
                        .ToDictionaryAsync(m => m.Id, m => m.Code, ct);

                mentorReviews = rawReviews.Select(r => new MentorFinalReviewDto(
                    r.Id,
                    r.ReviewerUserId,
                    reviewerNames.GetValueOrDefault(r.ReviewerUserId, $"Mentor #{r.ReviewerUserId}"),
                    r.MajorId,
                    r.MajorId.HasValue ? reviewMajorCodes.GetValueOrDefault(r.MajorId.Value) : null,
                    r.Decision,
                    r.FeedbackNotes,
                    r.ReviewedAt.HasValue ? Utc(r.ReviewedAt.Value) : null,
                    r.ConcurrencyToken.ToString("N"))).ToArray();
            }
            else
            {
                mentorReviews = [];
            }
        }

        var edunextReceipt = finalSub is null
            ? null
            : new EdunextReceiptDto(
                finalSub.EdunextSubmissionUrl,
                finalSub.EdunextReceiptCode,
                finalSub.EdunextSubmittedAt.HasValue ? Utc(finalSub.EdunextSubmittedAt.Value) : null);

        var externalPortals = await V52.ExternalPortalUrlResolver.ResolveForProjectAsync(db, config, projectId, null, ct);

        return new PreDefenseLockStatusDto(
            projectId,
            project.Status,
            status,
            draft?.LockRequestedBy,
            draft?.LockRequestedAt.HasValue == true ? Utc(draft.LockRequestedAt.Value) : null,
            finalSub?.LockedBySupervisorId ?? draft?.LockedBySupervisorId,
            finalSub?.ForceLockedBy ?? draft?.ForceLockedBy,
            finalSub?.ForceLockReason ?? draft?.ForceLockReason,
            finalSub?.ColdManifestSha256,
            finalSub?.Id,
            null,
            draft?.ConcurrencyToken.ToString("N"),
            blockers,
            hasG3Checklist,
            lastReturnReason,
            lastReturnedAt,
            draftNotes,
            draftItems,
            activeMemberCount,
            draft?.SubmissionCycle ?? 0,
            boxVotingStatus,
            mentorReviews,
            edunextReceipt,
            externalPortals);
    }

    public async Task<PreDefenseLockStatusDto> RequestFinalLockAsync(long projectId, string? concurrencyToken = null, CancellationToken ct = default)
    {
        var project = await db.Projects.Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .SingleOrDefaultAsync(p => p.Id == projectId, ct) ?? throw new NotFoundException("Project", projectId);

        var isLeader = project.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null && m.IsLeader);
        if (!isLeader)
            throw new ForbiddenException("Only the active project team leader can request a 2-step Final Submission lock.");

        if (project.Status != "ACTIVE")
            throw new ConflictException("Project must be ACTIVE before requesting final lock.", WorkflowErrorCodes.ProjectNotActive);

        // Enforce Gate 3 PASSED (and all blocksDefense gates PASSED)
        var unpassedBlocking = await db.ProjectGateInstances.AsNoTracking()
            .AnyAsync(g => g.ProjectId == projectId && (g.Code == "G3" || g.Code == "R3" || g.BlocksDefense) && g.Status != "PASSED", ct);
        if (unpassedBlocking)
            throw new ConflictException("Gate 3 (and all defense-blocking gates) must be PASSED before requesting Final lock.", WorkflowErrorCodes.Gate3NotPassed);

        var draft = await db.Set<FinalSubmissionDraft>().Include(d => d.Items)
            .SingleOrDefaultAsync(d => d.ProjectId == projectId, ct);
        if (draft is not null)
            ValidateOptionalToken(draft.ConcurrencyToken, concurrencyToken);

        // AI-PMS V5.2: Require Milestone 4 Champion Box Voting done (CLOSED / CLOSED_BY_OVERRIDE / EXEMPT) for teams with >= 2 active members when PeerEvaluation is enabled
        var enforcePeerVoting = peerSettings?.Value.Enabled ?? true;
        var activeMemberCountForVoting = project.Team.TeamMembers.Count(m => m.LeftAt == null);
        if (enforcePeerVoting && activeMemberCountForVoting >= 2)
        {
            var latestM4PeerRound = await db.Set<PeerRound>().AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.TriggerStage == "MILESTONE_4")
                .OrderByDescending(r => r.Id)
                .FirstOrDefaultAsync(ct);
            if (latestM4PeerRound is null || latestM4PeerRound.Status is not ("CLOSED" or "CLOSED_BY_OVERRIDE" or "EXEMPT"))
                throw new ConflictException(
                    "Đánh giá chéo Mốc 4 (Champion Box Voting) phải hoàn tất trước khi gửi yêu cầu Xác nhận phiên bản cuối.",
                    WorkflowErrorCodes.PeerVotingRequired);
        }

        var blockers = await ComputePreDefenseBlockersAsync(projectId, draft, ct);
        if (blockers.Any(b => b == "EMPTY_PACKAGE" || b.StartsWith("REQUIRED_DELIVERABLE_MISSING:", StringComparison.Ordinal)))
            throw new ConflictException("Final submission draft does not satisfy configured required deliverables: " + string.Join(", ", blockers), WorkflowErrorCodes.FinalPackageRequired);

        var now = Now;
        if (draft is null)
        {
            var finalPeriod = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.AcademicSemesterId == project.Team.AcademicSemesterId && p.PeriodType == "FINAL_SUBMISSION")
                .OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct)
                ?? await db.ProjectPeriods.AsNoTracking().Where(p => p.AcademicSemesterId == project.Team.AcademicSemesterId).OrderByDescending(p => p.Id).FirstAsync(ct);
            draft = new FinalSubmissionDraft
            {
                ProjectId = projectId,
                ProjectPeriodId = finalPeriod.Id,
                CreatedBy = ActorId,
                UpdatedBy = ActorId,
                CreatedAt = now,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.Set<FinalSubmissionDraft>().Add(draft);
        }

        if (draft.LockWorkflowStatus == "LOCKED" || await db.Set<FinalSubmission>().AsNoTracking().AnyAsync(s => s.ProjectId == projectId, ct))
            throw new ConflictException("Final submission package is already confirmed.");

        // Check active Discipline Mentors (e.g. Mentor MKT in IT_MKT interdisciplinary projects)
        var activeMentors = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && !a.IsPrimary
                && (a.AssignmentType == "DISCIPLINE_MENTOR" || a.AssignmentType == "MENTOR"))
            .Select(a => new { a.Id, ReviewerUserId = a.SupervisorProfile.UserId, a.MajorId })
            .ToListAsync(ct);

        var ownsTx = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        draft.SubmissionCycle += 1;
        draft.LockWorkflowStatus = activeMentors.Count > 0 ? "PENDING_MENTOR_CHECK" : "PENDING_SUPERVISOR_LOCK";
        draft.LockRequestedBy = ActorId;
        draft.LockRequestedAt = now;
        draft.UpdatedBy = ActorId;
        draft.UpdatedAt = now;
        draft.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        foreach (var mentor in activeMentors)
        {
            db.FinalSubmissionDraftReviews.Add(new FinalSubmissionDraftReview
            {
                DraftId = draft.Id,
                SubmissionCycle = draft.SubmissionCycle,
                SupervisorAssignmentId = mentor.Id,
                ReviewerUserId = mentor.ReviewerUserId,
                MajorId = mentor.MajorId,
                Decision = "PENDING",
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        if (activeMentors.Count > 0) await db.SaveChangesAsync(ct);

        await auditTrail.RecordAsync(new AuditEntry(ActorId, "FINAL_LOCK_REQUESTED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["draftId"] = draft.Id, ["submissionCycle"] = draft.SubmissionCycle, ["workflowStatus"] = draft.LockWorkflowStatus }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        var notifySupervisorsAndMentors = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var reqActorName = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var reqProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var reqTitle = NotificationDetailFormatter.Truncate($"Yêu cầu Xác nhận phiên bản cuối - Đồ án {project.Code}");
        var reqContent = NotificationDetailFormatter.BuildBody(
            activeMentors.Count > 0
                ? $"Trưởng nhóm đã gửi hồ sơ cuối kỳ đồ án {reqProjectFull} (lượt {draft.SubmissionCycle}). Mời Mentor chuyên môn kiểm tra phần chuyên ngành trước khi GVHD Chính Xác nhận phiên bản cuối."
                : $"Trưởng nhóm đã gửi hồ sơ cuối kỳ đồ án {reqProjectFull} (lượt {draft.SubmissionCycle}) và mời GVHD Chính kiểm tra, Xác nhận phiên bản cuối.",
            [
                ("Đồ án", reqProjectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project.Team.Code, project.Team.Name)),
                ("Người gửi yêu cầu", reqActorName),
                ("Thời điểm gửi", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                ("Trạng thái hồ sơ", activeMentors.Count > 0 ? "Chờ Cố vấn chuyên ngành kiểm tra phần chuyên môn" : "Chờ GVHD Chính Xác nhận phiên bản cuối")
            ]);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, ActorId, "FINAL_LOCK_REQUESTED",
            reqTitle,
            reqContent,
            "PROJECT", projectId, notifySupervisorsAndMentors, now, enqueueEmail: true, ct);

        var activeMemberCount = project.Team.TeamMembers.Count(m => m.LeftAt == null);
        return new PreDefenseLockStatusDto(projectId, project.Status, draft.LockWorkflowStatus,
            draft.LockRequestedBy, draft.LockRequestedAt, draft.LockedBySupervisorId, draft.ForceLockedBy, draft.ForceLockReason, null, null, null,
            draft.ConcurrencyToken.ToString("N"), [], ActiveMemberCount: activeMemberCount, SubmissionCycle: draft.SubmissionCycle);
    }

    public async Task<PreDefenseLockStatusDto> MentorReviewFinalSubmissionAsync(long projectId, MentorFinalReviewRequest request, CancellationToken ct = default)
    {
        var decision = (request.Decision ?? "").Trim().ToUpperInvariant();
        if (decision is not ("APPROVE_MENTOR_CHECK" or "RETURN_TO_OPEN"))
            throw new DomainException("Decision must be APPROVE_MENTOR_CHECK or RETURN_TO_OPEN.", "INVALID_MENTOR_REVIEW_DECISION");

        var draft = await db.Set<FinalSubmissionDraft>().Include(d => d.Items)
            .SingleOrDefaultAsync(d => d.ProjectId == projectId, ct)
            ?? throw new NotFoundException("FinalSubmissionDraft", projectId);

        if (draft.LockWorkflowStatus != "PENDING_MENTOR_CHECK")
            throw new ConflictException("Final submission draft is not awaiting Mentor check.");

        var review = await db.FinalSubmissionDraftReviews
            .SingleOrDefaultAsync(r => r.DraftId == draft.Id && r.SubmissionCycle == draft.SubmissionCycle && r.ReviewerUserId == ActorId, ct)
            ?? throw new ForbiddenException("Only the assigned active Discipline Mentor can review this final submission.", WorkflowErrorCodes.ScopeAccessDenied);

        ValidateOptionalToken(review.ConcurrencyToken, request.ConcurrencyToken);

        var now = Now;
        var project = await db.Projects.AsNoTracking().Include(p => p.Team).SingleAsync(p => p.Id == projectId, ct);
        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var primaryIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: true, ct);

        if (decision == "RETURN_TO_OPEN")
        {
            if (string.IsNullOrWhiteSpace(request.Notes))
                throw new DomainException("Notes/reason is required when returning the submission to OPEN.", WorkflowErrorCodes.ReasonRequired);

            review.Decision = "RETURNED";
            review.FeedbackNotes = request.Notes.Trim();
            review.ReviewedAt = now;
            review.ConcurrencyToken = Guid.NewGuid();

            draft.LockWorkflowStatus = "OPEN";
            draft.UpdatedBy = ActorId;
            draft.UpdatedAt = now;
            draft.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);

            // V5.3 Pillar 1: Auto-publish Mentor's DRAFT annotations on final package files when returning to OPEN
            await DocumentAnnotationService.AutoPublishForProjectAuthorAsync(db, projectId, ActorId, now, ct);

            await auditTrail.RecordAsync(new AuditEntry(ActorId, "FINAL_MENTOR_RETURNED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["reviewId"] = review.Id, ["cycle"] = draft.SubmissionCycle, ["notes"] = review.FeedbackNotes }), ct);

            await V4WorkflowNotificationHelper.EmitAsync(db, ActorId, "FINAL_MENTOR_RETURNED",
                NotificationDetailFormatter.Truncate($"Mentor MKT yêu cầu bổ sung bản cuối - Đồ án {project.Code}"),
                $"Mentor chuyên môn đã trả lại hồ sơ cuối kỳ (lượt {draft.SubmissionCycle}) để nhóm chỉnh sửa: {review.FeedbackNotes}",
                "PROJECT", projectId, studentIds.Concat(primaryIds).Distinct(), now, enqueueEmail: true, ct);
        }
        else
        {
            review.Decision = "APPROVED";
            review.FeedbackNotes = request.Notes?.Trim();
            review.ReviewedAt = now;
            review.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);

            var allApproved = !await db.FinalSubmissionDraftReviews.AsNoTracking()
                .AnyAsync(r => r.DraftId == draft.Id && r.SubmissionCycle == draft.SubmissionCycle && r.Decision != "APPROVED", ct);

            if (allApproved)
            {
                draft.LockWorkflowStatus = "PENDING_SUPERVISOR_LOCK";
                draft.UpdatedBy = ActorId;
                draft.UpdatedAt = now;
                draft.ConcurrencyToken = Guid.NewGuid();
                await db.SaveChangesAsync(ct);

                await V4WorkflowNotificationHelper.EmitAsync(db, ActorId, "FINAL_MENTOR_APPROVED",
                    NotificationDetailFormatter.Truncate($"Mentor MKT đã duyệt phần chuyên môn - Mời GVHD Xác nhận ({project.Code})"),
                    $"Mentor chuyên môn đã hoàn tất kiểm tra phần MKT cho đồ án {project.Code}. Mời GVHD Chính Xác nhận phiên bản cuối.",
                    "PROJECT", projectId, primaryIds.Concat(studentIds).Distinct(), now, enqueueEmail: true, ct);
            }

            await auditTrail.RecordAsync(new AuditEntry(ActorId, "FINAL_MENTOR_APPROVED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["reviewId"] = review.Id, ["cycle"] = draft.SubmissionCycle, ["allApproved"] = allApproved }), ct);
        }

        return await GetPreDefenseLockStatusAsync(projectId, ct);
    }

    public async Task<EdunextReceiptDto> SaveEdunextReceiptAsync(long projectId, SaveEdunextReceiptRequest request, CancellationToken ct = default)
    {
        var isMember = await db.TeamMembers.AsNoTracking()
            .AnyAsync(tm => tm.Team.Project != null && tm.Team.Project.Id == projectId && tm.UserId == ActorId && tm.LeftAt == null, ct);
        var isPrimary = await db.SupervisorAssignments.AsNoTracking()
            .AnyAsync(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.SupervisorProfile.UserId == ActorId, ct);
        if (!isMember && !isPrimary)
            throw new ForbiddenException("Only team members or Primary Supervisor can record the EduNext submission receipt.", WorkflowErrorCodes.ScopeAccessDenied);

        var submission = await db.Set<FinalSubmission>().SingleOrDefaultAsync(s => s.ProjectId == projectId, ct)
            ?? throw new NotFoundException("FinalSubmission", projectId);

        if (string.IsNullOrWhiteSpace(request.SubmissionUrl) && string.IsNullOrWhiteSpace(request.ReceiptCode))
            throw new ValidationException(new Dictionary<string, string[]> { ["edunextReceipt"] = ["At least one of submissionUrl or receiptCode is required."] });

        if (!string.IsNullOrWhiteSpace(request.SubmissionUrl)
            && (!Uri.TryCreate(request.SubmissionUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new ValidationException(new Dictionary<string, string[]> { ["submissionUrl"] = ["EduNext submission URL must be a valid https:// URL."] });

        var now = Now;
        submission.EdunextSubmissionUrl = request.SubmissionUrl?.Trim();
        submission.EdunextReceiptCode = request.ReceiptCode?.Trim();
        submission.EdunextSubmittedAt = now;
        await db.SaveChangesAsync(ct);

        await auditTrail.RecordAsync(new AuditEntry(ActorId, "EDUNEXT_RECEIPT_RECORDED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["url"] = submission.EdunextSubmissionUrl, ["receiptCode"] = submission.EdunextReceiptCode }), ct);

        return new EdunextReceiptDto(submission.EdunextSubmissionUrl, submission.EdunextReceiptCode, submission.EdunextSubmittedAt);
    }

    public async Task<PreDefenseLockStatusDto> SupervisorDecideFinalLockAsync(long projectId, SupervisorFinalLockDecisionRequest request, CancellationToken ct = default)
    {
        var isPrimarySupervisor = await db.SupervisorAssignments.AsNoTracking()
            .AnyAsync(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY" && a.SupervisorProfile.UserId == ActorId, ct);
        if (!isPrimarySupervisor)
            throw new ForbiddenException("Only the active Primary Supervisor can confirm the Final Submission package.");

        var decision = (request.Decision ?? "").Trim().ToUpperInvariant();
        if (decision is not ("LOCK" or "RETURN_TO_OPEN"))
            throw new DomainException("Decision must be LOCK or RETURN_TO_OPEN.", "INVALID_LOCK_DECISION");

        var draft = await db.Set<FinalSubmissionDraft>().Include(d => d.Items)
            .SingleOrDefaultAsync(d => d.ProjectId == projectId, ct)
            ?? throw new NotFoundException("FinalSubmissionDraft", projectId);

        ValidateOptionalToken(draft.ConcurrencyToken, request.ConcurrencyToken);

        if (decision == "LOCK" && draft.LockWorkflowStatus == "PENDING_MENTOR_CHECK")
            throw new ConflictException(
                "Mentor chuyên môn MKT cần hoàn tất kiểm tra phần MKT trước khi GVHD Chính Xác nhận phiên bản cuối.",
                WorkflowErrorCodes.MentorMktReviewRequired);

        if (draft.LockWorkflowStatus is not ("PENDING_SUPERVISOR_LOCK" or "PENDING_MENTOR_CHECK"))
            throw new ConflictException("Final submission draft must be in PENDING_SUPERVISOR_LOCK status.");

        if (decision == "RETURN_TO_OPEN")
        {
            if (string.IsNullOrWhiteSpace(request.Notes))
                throw new DomainException("Notes/reason is required when returning the Final Submission package to OPEN.", WorkflowErrorCodes.ReasonRequired);

            draft.LockWorkflowStatus = "OPEN";
            draft.UpdatedBy = ActorId;
            draft.UpdatedAt = Now;
            draft.ConcurrencyToken = Guid.NewGuid();

            // Close any pending Mentor reviews in the current cycle so no dangling PENDING rows remain
            var danglingReviews = await db.FinalSubmissionDraftReviews
                .Where(r => r.DraftId == draft.Id && r.SubmissionCycle == draft.SubmissionCycle && r.Decision == "PENDING")
                .ToListAsync(ct);
            foreach (var dr in danglingReviews)
            {
                dr.Decision = "RETURNED";
                dr.FeedbackNotes = $"GVHD Chính đã mở lại hồ sơ để chỉnh sửa: {request.Notes.Trim()}";
                dr.ReviewedAt = Now;
                dr.ConcurrencyToken = Guid.NewGuid();
            }

            await db.SaveChangesAsync(ct);

            // V5.3 Pillar 1: Auto-publish Primary Supervisor's DRAFT annotations when returning final package to OPEN
            await DocumentAnnotationService.AutoPublishForProjectAuthorAsync(db, projectId, ActorId, Now, ct);

            await auditTrail.RecordAsync(new AuditEntry(ActorId, "FINAL_LOCK_RETURNED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["draftId"] = draft.Id, ["notes"] = request.Notes.Trim() }), ct);

            var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
            var proj = await db.Projects.AsNoTracking().Include(p => p.Team).SingleAsync(p => p.Id == projectId, ct);
            var returnActorName = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
            var returnProjectFull = NotificationDetailFormatter.FormatProject(proj.Code, proj.Title);
            var returnTitle = NotificationDetailFormatter.Truncate($"Mở lại hồ sơ cuối kỳ để chỉnh sửa - Đồ án {proj.Code}");
            var returnContent = NotificationDetailFormatter.BuildBody(
                $"GVHD Chính đã mở lại gói hồ sơ bàn giao cuối kỳ của đồ án {returnProjectFull} để nhóm bổ sung và hoàn thiện trước khi Xác nhận phiên bản cuối.",
                [
                    ("Đồ án", returnProjectFull),
                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(proj.Team?.Code, proj.Team?.Name)),
                    ("Giảng viên hướng dẫn", returnActorName),
                    ("Thời điểm phản hồi", $"{NotificationDetailFormatter.FormatVnDateTime(Now)} (Việt Nam, UTC+7)"),
                    ("Yêu cầu chỉnh sửa", request.Notes!.Trim())
                ]);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, ActorId, "FINAL_LOCK_RETURNED",
                returnTitle,
                returnContent,
                "PROJECT", projectId, studentIds, Now, enqueueEmail: true, ct);

            return new PreDefenseLockStatusDto(projectId, proj.Status, draft.LockWorkflowStatus,
                draft.LockRequestedBy, draft.LockRequestedAt, null, null, null, null, null, null,
                draft.ConcurrencyToken.ToString("N"), [], ActiveMemberCount: studentIds.Length, SubmissionCycle: draft.SubmissionCycle);
        }

        return await CommitUnifiedFinalAndColdLockAsync(projectId, draft, lockedBySupervisorId: ActorId, forceLockedBy: null, forceReason: null, ct);
    }

    public async Task<PreDefenseLockStatusDto> ForceLockFinalAsync(long projectId, ForceLockFinalRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new DomainException("Force-lock requires an explicit audit reason.", WorkflowErrorCodes.ReasonRequired);

        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (actor.IsAdmin && !actor.IsStaff)
            throw new ForbiddenException("System Administrators cannot force-lock academic submissions; only LeadScope Department Staff may force-lock.", WorkflowErrorCodes.AdminNotAcademicAuthority);
        if (!(actor.IsStaff && actor.DepartmentId == scope.LeadDepartmentId))
            throw new ForbiddenException("Only LeadScope department staff can force-lock a Final Submission.", WorkflowErrorCodes.ScopeAccessDenied);

        var project = await db.Projects.Include(p => p.Team).SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Project must be ACTIVE before force-locking final submission.", WorkflowErrorCodes.ProjectNotActive);

        var unpassedBlocking = await db.ProjectGateInstances.AsNoTracking()
            .AnyAsync(g => g.ProjectId == projectId && (g.Code == "G3" || g.Code == "R3" || g.BlocksDefense) && g.Status != "PASSED", ct);
        if (unpassedBlocking)
            throw new ConflictException("Gate 3 (and all defense-blocking gates) must be PASSED before force-locking Final submission.", WorkflowErrorCodes.Gate3NotPassed);

        var draft = await db.Set<FinalSubmissionDraft>().Include(d => d.Items)
            .SingleOrDefaultAsync(d => d.ProjectId == projectId, ct);
        if (draft is not null)
            ValidateOptionalToken(draft.ConcurrencyToken, request.ConcurrencyToken);

        var now = Now;
        if (draft is null)
        {
            var finalPeriod = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.AcademicSemesterId == project.Team.AcademicSemesterId && p.PeriodType == "FINAL_SUBMISSION")
                .OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct)
                ?? await db.ProjectPeriods.AsNoTracking().Where(p => p.AcademicSemesterId == project.Team.AcademicSemesterId).OrderByDescending(p => p.Id).FirstAsync(ct);
            draft = new FinalSubmissionDraft
            {
                ProjectId = projectId,
                ProjectPeriodId = finalPeriod.Id,
                CreatedBy = ActorId,
                UpdatedBy = ActorId,
                CreatedAt = now,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.Set<FinalSubmissionDraft>().Add(draft);
            await db.SaveChangesAsync(ct);
        }

        return await CommitUnifiedFinalAndColdLockAsync(projectId, draft, lockedBySupervisorId: null, forceLockedBy: ActorId, forceReason: request.Reason.Trim(), ct);
    }

    private async Task<PreDefenseLockStatusDto> CommitUnifiedFinalAndColdLockAsync(
        long projectId,
        FinalSubmissionDraft draft,
        long? lockedBySupervisorId,
        long? forceLockedBy,
        string? forceReason,
        CancellationToken ct)
    {
        var ownsTx = db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        await db.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.projects WITH (XLOCK, HOLDLOCK) WHERE id = {projectId}").ToListAsync(ct);

        var project = await db.Projects.SingleAsync(p => p.Id == projectId, ct);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Project must be ACTIVE to lock Final Submission.", WorkflowErrorCodes.ProjectNotActive);
        var now = Now;

        // Compute deterministic unified Cold + Final SHA-256 manifest
        var coldPkg = await db.Set<ColdPackage>().SingleOrDefaultAsync(c => c.ProjectId == projectId, ct);
        var coldFiles = coldPkg is null
            ? []
            : await db.Set<ColdSubmissionFile>().AsNoTracking()
                .Where(f => db.Set<ColdSubmission>().Any(s => s.Id == f.SubmissionId && db.Set<ColdChecklistItem>().Any(i => i.Id == s.ChecklistItemId && i.PackageId == coldPkg.Id)))
                .OrderBy(f => f.FileId).Select(f => $"{f.FileId}:{f.Sha256}").ToListAsync(ct);
        var draftVersionIds = draft.Items.OrderBy(i => i.DeliverableVersionId).Select(i => i.DeliverableVersionId).ToArray();
        var manifestInput = $"PROJECT:{projectId}|DRAFT:{string.Join(",", draftVersionIds)}|COLD:{string.Join(",", coldFiles)}";
        var manifestSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestInput))).ToLowerInvariant();

        // Freeze ColdPackage AND latest ColdSubmissions for all non-waived items
        if (coldPkg is not null && coldPkg.Status == "OPEN")
        {
            coldPkg.Status = "LOCKED";
            coldPkg.LockedBy = ActorId;
            coldPkg.LockedAt = now;
            coldPkg.ConcurrencyToken = Guid.NewGuid();

            var nonWaivedItemIds = await db.Set<ColdChecklistItem>().AsNoTracking()
                .Where(i => i.PackageId == coldPkg.Id && (i.WaivedStatus == null || i.WaivedStatus != "WAIVED_WITHDRAWN"))
                .Select(i => i.Id).ToArrayAsync(ct);
            if (nonWaivedItemIds.Length > 0)
            {
                var latestColdSubs = await db.Set<ColdSubmission>()
                    .Where(s => nonWaivedItemIds.Contains(s.ChecklistItemId)
                        && !db.Set<ColdSubmission>().Any(newer => newer.ChecklistItemId == s.ChecklistItemId && newer.Version > s.Version))
                    .ToListAsync(ct);
                foreach (var cs in latestColdSubs)
                {
                    if (cs.Status == "SUBMITTED")
                    {
                        cs.Status = "LOCKED";
                        cs.LockedAt = now;
                        cs.ConcurrencyToken = Guid.NewGuid();
                    }
                }
            }
        }

        // Build complete FinalSubmissionItem snapshot rows from draft.Items (unified manifest parity with legacy 1-step)
        var reqRecord = await db.Set<FinalSubmissionRequirements>().AsNoTracking()
            .Include(r => r.Items)
            .SingleOrDefaultAsync(r => r.ProjectId == projectId, ct);
        var requiredDeliverableIds = reqRecord?.Items.Select(i => i.DeliverableId).ToHashSet() ?? new HashSet<long>();
        var snapshotItems = new List<FinalSubmissionItem>();
        if (draftVersionIds.Length > 0)
        {
            var versions = await db.DeliverableVersions.AsNoTracking()
                .Include(v => v.Deliverable)
                .Include(v => v.Files)
                .Where(v => draftVersionIds.Contains(v.Id) && v.Deliverable.ProjectId == projectId)
                .OrderBy(v => v.Id)
                .ToListAsync(ct);
            var uploaderIds = versions.SelectMany(v => v.Files).Select(f => f.UploadedBy).Distinct().ToArray();
            var uploaderNames = uploaderIds.Length == 0
                ? new Dictionary<long, string>()
                : await db.Users.AsNoTracking().Where(u => uploaderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

            foreach (var v in versions)
            {
                var snapFiles = v.Files.OrderBy(f => f.Id).Select(f => new AIPMS.Application.Features.FinalSubmissions.Models.FinalSnapshotFile(
                    f.ToDto(uploaderNames.GetValueOrDefault(f.UploadedBy)) with { CreatedAt = Utc(f.CreatedAt) },
                    f.StoragePath,
                    v.Deliverable.EvidenceScope,
                    v.Deliverable.TargetMajorId,
                    v.Deliverable.TargetStudentId)).ToArray();

                snapshotItems.Add(new FinalSubmissionItem
                {
                    DeliverableVersionId = v.Id,
                    DeliverableId = v.DeliverableId,
                    Title = v.Deliverable.Title,
                    VersionNumber = v.VersionNumber,
                    StatusAtSubmission = v.Status is "ACCEPTED" ? "ACCEPTED" : "SUBMITTED",
                    WasRequired = requiredDeliverableIds.Contains(v.DeliverableId),
                    FilesJson = JsonSerializer.Serialize(snapFiles)
                });
            }
        }

        // Create or update FinalSubmission snapshot
        var existingSub = await db.Set<FinalSubmission>().Include(s => s.Items).SingleOrDefaultAsync(s => s.ProjectId == projectId, ct);
        if (existingSub is null)
        {
            var period = await db.ProjectPeriods.AsNoTracking().SingleAsync(p => p.Id == draft.ProjectPeriodId, ct);
            existingSub = new FinalSubmission
            {
                ProjectId = projectId,
                ProjectPeriodId = draft.ProjectPeriodId,
                SubmittedBy = draft.LockRequestedBy ?? ActorId,
                SubmittedAt = now,
                Deadline = period.EndAt,
                Notes = draft.Notes,
                DraftConcurrencyToken = draft.ConcurrencyToken,
                RequirementsConcurrencyToken = reqRecord?.ConcurrencyToken ?? Guid.NewGuid(),
                LockedBySupervisorId = lockedBySupervisorId,
                ForceLockedBy = forceLockedBy,
                ForceLockReason = forceReason,
                ColdManifestSha256 = manifestSha,
                Items = snapshotItems
            };
            db.Set<FinalSubmission>().Add(existingSub);
        }
        else
        {
            existingSub.LockedBySupervisorId = lockedBySupervisorId ?? existingSub.LockedBySupervisorId;
            existingSub.ForceLockedBy = forceLockedBy ?? existingSub.ForceLockedBy;
            existingSub.ForceLockReason = forceReason ?? existingSub.ForceLockReason;
            existingSub.ColdManifestSha256 = manifestSha;
            if (existingSub.Items.Count == 0 && snapshotItems.Count > 0)
            {
                foreach (var si in snapshotItems) existingSub.Items.Add(si);
            }
        }

        draft.LockWorkflowStatus = "LOCKED";
        draft.LockedBySupervisorId = lockedBySupervisorId;
        draft.ForceLockedBy = forceLockedBy;
        draft.ForceLockReason = forceReason;
        draft.UpdatedBy = ActorId;
        draft.UpdatedAt = now;
        draft.ConcurrencyToken = Guid.NewGuid();

        // Transition project to FINAL_SUBMISSION + record ProjectStatusHistory (independent of DefenseSession!)
        project.Status = "FINAL_SUBMISSION";
        project.UpdatedAt = now;
        db.ProjectStatusHistories.Add(new M.ProjectStatusHistory
        {
            ProjectId = projectId,
            OldStatus = "ACTIVE",
            NewStatus = "FINAL_SUBMISSION",
            ChangedBy = ActorId,
            ChangedAt = now,
            Reason = forceLockedBy.HasValue
                ? $"Final package force-locked by Lead Department: {forceReason}"
                : "Final package signed and locked by Primary Supervisor (2-step Pre-Defense lock)"
        });

        await db.SaveChangesAsync(ct);
        await PolicyVersions.CaptureAsync(db, draft.ProjectPeriodId, "FINAL_SUBMISSION", existingSub.Id, now, ct);

        await auditTrail.RecordAsync(new AuditEntry(ActorId,
            forceLockedBy.HasValue ? "FINAL_SUBMISSION_FORCE_LOCKED" : "FINAL_SUBMISSION_SUPERVISOR_LOCKED",
            "FINAL_SUBMISSION", existingSub.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["coldManifestSha256"] = manifestSha, ["itemCount"] = existingSub.Items.Count, ["forceReason"] = forceReason }), ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var lockScope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        var deptStaffIds = new List<long>();
        foreach (var deptId in lockScope.DepartmentIds.Distinct())
            deptStaffIds.AddRange(await V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(db, deptId, ct));
        var supervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var lockActorName = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var lockTeam = await db.Teams.AsNoTracking().Where(t => t.Id == project.TeamId).Select(t => new { t.Code, t.Name }).FirstOrDefaultAsync(ct);
        var lockProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var portals = await V52.ExternalPortalUrlResolver.ResolveForProjectAsync(db, config, projectId, lockScope.LeadDepartmentId, ct);
        var lockTitle = NotificationDetailFormatter.Truncate($"Đã xác nhận phiên bản cuối - Mời nộp lên EduNext ({project.Code})");
        var lockLead = forceLockedBy.HasValue
            ? $"Khoa chủ trì đã xác nhận cưỡng chế gói bàn giao cuối kỳ của đồ án {lockProjectFull}. Nhóm vui lòng tải gói sản phẩm đã niêm phong (SHA-256) và nộp chính thức lên cổng EduNext của Trường."
            : $"GVHD Chính đã kiểm tra và Xác nhận phiên bản cuối của đồ án {lockProjectFull}. Nhóm vui lòng tải gói sản phẩm đã niêm phong (SHA-256), nộp chính thức lên cổng EduNext và cập nhật biên nhận nộp vào AI-PMS.";
        var lockContent = NotificationDetailFormatter.BuildBody(
            lockLead,
            [
                ("Đồ án", lockProjectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(lockTeam?.Code, lockTeam?.Name)),
                ("Hình thức xác nhận", forceLockedBy.HasValue ? "Xác nhận cưỡng chế bởi Khoa chủ trì" : "Xác nhận phiên bản cuối bởi GVHD Chính"),
                ("Người thực hiện", lockActorName),
                ("Hạng mục bàn giao đã niêm phong", $"{existingSub.Items.Count} hạng mục bàn giao"),
                ("Cổng nộp chính thức (EduNext)", portals.EduNextUrl),
                ("Bước tiếp theo", $"Tải gói bàn giao, nộp lên EduNext tại {portals.EduNextUrl} và dán link/mã biên nhận vào AI-PMS"),
                ("Thời điểm xác nhận", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                ("Lý do", forceLockedBy.HasValue ? forceReason : null)
            ]);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, ActorId, "FINAL_SUBMISSION_LOCKED",
            lockTitle,
            lockContent,
            "PROJECT", projectId, studentIds.Concat(deptStaffIds).Concat(supervisorAndMentorIds), now, enqueueEmail: true, ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return new PreDefenseLockStatusDto(projectId, project.Status, draft.LockWorkflowStatus,
            draft.LockRequestedBy, draft.LockRequestedAt, draft.LockedBySupervisorId, draft.ForceLockedBy, draft.ForceLockReason,
            manifestSha, existingSub.Id, null, draft.ConcurrencyToken.ToString("N"), [], ActiveMemberCount: studentIds.Length,
            SubmissionCycle: draft.SubmissionCycle,
            EdunextReceipt: new EdunextReceiptDto(existingSub.EdunextSubmissionUrl, existingSub.EdunextReceiptCode, existingSub.EdunextSubmittedAt),
            ExternalPortals: portals);
    }

    public async Task<PreDefenseLockStatusDto> ReopenFinalLockAsync(long projectId, ReopenFinalLockRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 10)
            throw new DomainException("Reopening a locked Final Submission requires an audit reason of at least 10 characters.", WorkflowErrorCodes.ReasonRequired);

        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (actor.IsAdmin && !actor.IsStaff)
            throw new ForbiddenException("System Administrators cannot reopen academic final submissions; only LeadScope Department Staff may reopen.", WorkflowErrorCodes.AdminNotAcademicAuthority);
        if (!(actor.IsStaff && actor.DepartmentId == scope.LeadDepartmentId))
            throw new ForbiddenException("Only LeadScope department staff can reopen a locked Final Submission.", WorkflowErrorCodes.ScopeAccessDenied);

        var ownsTx = db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        await db.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.projects WITH (XLOCK, HOLDLOCK) WHERE id = {projectId}").ToListAsync(ct);

        var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "FINAL_SUBMISSION")
            throw new ConflictException("Only projects in FINAL_SUBMISSION status can reopen the final lock.");

        var finalSub = await db.Set<FinalSubmission>().Include(s => s.Items)
            .SingleOrDefaultAsync(s => s.ProjectId == projectId, ct)
            ?? throw new NotFoundException("FinalSubmission", projectId);

        var draft = await db.Set<FinalSubmissionDraft>().SingleOrDefaultAsync(d => d.ProjectId == projectId, ct);
        if (draft is not null)
            ValidateOptionalToken(draft.ConcurrencyToken, request.ConcurrencyToken);

        // Guard: Block reopen if ANY evaluation, active assignment, or result already exists
        var hasEvalStarted = await db.Set<EvaluationAssignment>().AsNoTracking()
                .AnyAsync(a => a.ProjectId == projectId && a.Status != "REVOKED", ct)
            || await db.Evaluations.AsNoTracking().AnyAsync(e => e.ProjectId == projectId, ct)
            || await db.Set<ProjectResult>().AsNoTracking().AnyAsync(r => r.ProjectId == projectId, ct)
            || await db.Set<StudentResult>().AsNoTracking().AnyAsync(r => r.ProjectId == projectId, ct);
        if (hasEvalStarted)
            throw new ConflictException(
                "Cannot reopen Final Submission because evaluator assignments, evaluations, or results already exist for this project.",
                WorkflowErrorCodes.EvaluationAlreadyStarted);

        var now = Now;
        var reason = request.Reason.Trim();

        // Remove locked snapshot rows & reopen ColdPackage/ColdSubmissions + Draft + Project ACTIVE
        if (finalSub.Items.Count > 0)
            db.Set<FinalSubmissionItem>().RemoveRange(finalSub.Items);
        db.Set<FinalSubmission>().Remove(finalSub);

        var coldPkg = await db.Set<ColdPackage>().SingleOrDefaultAsync(c => c.ProjectId == projectId, ct);
        if (coldPkg is not null && coldPkg.Status == "LOCKED")
        {
            coldPkg.Status = "OPEN";
            coldPkg.LockedBy = null;
            coldPkg.LockedAt = null;
            coldPkg.ConcurrencyToken = Guid.NewGuid();

            var lockedSubs = await db.Set<ColdSubmission>()
                .Where(s => s.Status == "LOCKED" && db.Set<ColdChecklistItem>().Any(i => i.Id == s.ChecklistItemId && i.PackageId == coldPkg.Id))
                .ToListAsync(ct);
            foreach (var ls in lockedSubs)
            {
                ls.Status = "SUBMITTED";
                ls.LockedAt = null;
                ls.ConcurrencyToken = Guid.NewGuid();
            }
        }

        if (draft is not null)
        {
            draft.LockWorkflowStatus = "OPEN";
            draft.LockedBySupervisorId = null;
            draft.ForceLockedBy = null;
            draft.ForceLockReason = null;
            draft.UpdatedBy = ActorId;
            draft.UpdatedAt = now;
            draft.ConcurrencyToken = Guid.NewGuid();
        }

        project.Status = "ACTIVE";
        project.UpdatedAt = now;
        db.ProjectStatusHistories.Add(new M.ProjectStatusHistory
        {
            ProjectId = projectId,
            OldStatus = "FINAL_SUBMISSION",
            NewStatus = "ACTIVE",
            ChangedBy = ActorId,
            ChangedAt = now,
            Reason = $"Final submission reopened by Lead Department: {reason}"
        });

        await db.SaveChangesAsync(ct);
        await auditTrail.RecordAsync(new AuditEntry(ActorId, "FINAL_SUBMISSION_REOPENED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["previousFinalSubmissionId"] = finalSub.Id, ["reason"] = reason }), ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var deptStaffIds = new List<long>();
        foreach (var deptId in scope.DepartmentIds.Distinct())
            deptStaffIds.AddRange(await V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(db, deptId, ct));
        var supervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var reopenActorName = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var reopenTeam = await db.Teams.AsNoTracking().Where(t => t.Id == project.TeamId).Select(t => new { t.Code, t.Name }).FirstOrDefaultAsync(ct);
        var reopenProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var reopenTitle = NotificationDetailFormatter.Truncate($"Mở lại hồ sơ bàn giao cuối kỳ - Đồ án {project.Code}");
        var reopenContent = NotificationDetailFormatter.BuildBody(
            $"Khoa chủ trì đã mở lại hồ sơ bàn giao cuối kỳ của đồ án {reopenProjectFull} để nhóm bổ sung và hoàn thiện phiên bản cuối.",
            [
                ("Đồ án", reopenProjectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(reopenTeam?.Code, reopenTeam?.Name)),
                ("Trạng thái mới", "Đang thực hiện (Mở chỉnh sửa hồ sơ cuối kỳ)"),
                ("Người thực hiện", reopenActorName),
                ("Thời điểm mở lại", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                ("Lý do", reason)
            ]);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, ActorId, "FINAL_SUBMISSION_REOPENED",
            reopenTitle,
            reopenContent,
            "PROJECT", projectId, studentIds.Concat(deptStaffIds).Concat(supervisorAndMentorIds), now, enqueueEmail: true, ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return new PreDefenseLockStatusDto(projectId, project.Status, "OPEN",
            draft?.LockRequestedBy, draft?.LockRequestedAt, null, null, null, null, null, coldPkg?.Id,
            draft?.ConcurrencyToken.ToString("N"), [], ActiveMemberCount: studentIds.Length);
    }
}
