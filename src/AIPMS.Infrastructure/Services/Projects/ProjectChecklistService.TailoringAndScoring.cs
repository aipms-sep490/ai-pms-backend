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
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ProjectChecklistService
{
    public async Task<ProjectGateChecklistDto> CreateProjectChecklistFromTemplateAsync(long projectId, string gateCode, long templateId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot initialize a tailored project checklist."
                    : "Only LeadScope department staff can initialize a tailored project checklist.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != scope.LeadDepartmentId)
            throw new ForbiddenException("Only LeadScope department staff can initialize a tailored project checklist.", WorkflowErrorCodes.ScopeAccessDenied);

        var tpl = await db.ReviewGateChecklistTemplates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == templateId, ct)
            ?? throw new NotFoundException("ReviewGateChecklistTemplate", templateId);
        if (tpl.Status != "PUBLISHED")
            throw new ConflictException("Master checklist template must be PUBLISHED before instantiating for a project.", WorkflowErrorCodes.BlueprintNotPublished);

        var normalizedGate = gateCode.Trim().ToUpperInvariant();
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == normalizedGate, ct)
            ?? throw new NotFoundException("ProjectGateInstance", normalizedGate);

        var maxVer = await db.ProjectGateChecklists.AsNoTracking()
            .Where(c => c.GateInstanceId == gate.Id)
            .MaxAsync(c => (int?)c.Version, ct) ?? 0;

        var now = Now;
        var checklist = new ProjectGateChecklist
        {
            ProjectId = projectId,
            GateInstanceId = gate.Id,
            TemplateId = tpl.Id,
            Version = maxVer + 1,
            Status = "DRAFT",
            AdvisorRecommendation = "PENDING",
            ReviewerRecommendation = "PENDING",
            Review3ConsensusStatus = "PENDING_RECOMMENDATIONS",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now,
            UpdatedAt = now
        };
        foreach (var def in ParseItems(tpl.ItemsJson))
        {
            checklist.Items.Add(new ProjectGateChecklistItem
            {
                ItemCode = def.ItemCode.Trim(),
                Section = def.Section.Trim(),
                TrackScope = def.TrackScope.Trim().ToUpperInvariant(),
                MajorId = def.MajorId,
                ConditionTag = string.IsNullOrWhiteSpace(def.ConditionTag) ? "NONE" : def.ConditionTag.Trim().ToUpperInvariant(),
                CoreQuestion = def.CoreQuestion.Trim(),
                Priority = def.Priority,
                Weight = def.Weight,
                IsApplicable = true
            });
        }
        db.ProjectGateChecklists.Add(checklist);
        await db.SaveChangesAsync(ct);
        return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);
    }

    internal static bool HasAllScope(IEnumerable<GateReviewerAssignment> assignments) =>
        assignments.Any(a => a.MajorId is null
            && (string.IsNullOrWhiteSpace(a.Scope)
                || a.Scope.Equals("COMMON", StringComparison.OrdinalIgnoreCase)
                || a.Scope.Equals("HYBRID", StringComparison.OrdinalIgnoreCase)
                || a.Scope.Equals("ALL", StringComparison.OrdinalIgnoreCase)));

    internal static bool IsItemAllowedForMajors(
        ProjectGateChecklistItem item,
        IReadOnlySet<long> allowedMajorIds,
        IReadOnlyList<(string? Code, string? Name)> allowedMajorInfos)
    {
        var trackScope = (item.TrackScope ?? string.Empty).Trim().ToUpperInvariant();
        if (trackScope is "COMMON" or "INTEGRATION")
            return true;
        if (item.MajorId.HasValue)
            return allowedMajorIds.Contains(item.MajorId.Value);
        if (trackScope is "IT" or "MKT")
            return DisciplineScopeResolver.MatchesAnyDiscipline(trackScope, allowedMajorInfos);
        return false;
    }

    internal static IReadOnlyList<ProjectGateChecklistItem> FilterItemsByMajors(
        IEnumerable<ProjectGateChecklistItem> items,
        IReadOnlySet<long> allowedMajorIds,
        IReadOnlyList<(string? Code, string? Name)> allowedMajorInfos) =>
        items.Where(i => IsItemAllowedForMajors(i, allowedMajorIds, allowedMajorInfos)).ToList();

    private async Task<IReadOnlyList<(string? Code, string? Name)>> LoadMajorInfosAsync(
        IReadOnlyCollection<long> majorIds,
        CancellationToken ct)
    {
        if (majorIds.Count == 0)
            return [];
        var rows = await db.Majors.AsNoTracking()
            .Where(m => majorIds.Contains(m.Id))
            .Select(m => new { m.Code, m.Name })
            .ToListAsync(ct);
        return rows.Select(m => ((string?)m.Code, (string?)m.Name)).ToList();
    }

    public async Task<ProjectGateChecklistDto> GetLatestChecklistAsync(long projectId, string gateCode, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        var normalizedGate = gateCode.Trim().ToUpperInvariant();
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == normalizedGate, ct)
            ?? throw new NotFoundException("ProjectGateInstance", normalizedGate);

        var checklist = await db.ProjectGateChecklists.AsNoTracking().Include(c => c.Items)
            .Where(c => c.GateInstanceId == gate.Id)
            .OrderByDescending(c => c.Version)
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("ProjectGateChecklist", gateCode);

        // 1. Admin: full read access (audit/system oversight)
        if (actor.IsAdmin)
            return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);

        // 2. Scoped Department Staff (LeadScope = all items; ParticipatingScope = COMMON/INTEGRATION + own department majors)
        if (actor.IsStaff)
        {
            var inScope = actor.DepartmentId.HasValue
                && (actor.DepartmentId == scope.LeadDepartmentId || scope.DepartmentIds.Contains(actor.DepartmentId.Value));
            if (inScope)
            {
                if (actor.DepartmentId == scope.LeadDepartmentId)
                    return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);

                var deptMajorRows = await db.Majors.AsNoTracking()
                    .Where(m => m.DepartmentId == actor.DepartmentId!.Value)
                    .Select(m => new { m.Id, m.Code, m.Name })
                    .ToListAsync(ct);
                var deptMajors = deptMajorRows.Select(m => m.Id).ToHashSet();
                var deptMajorInfos = deptMajorRows.Select(m => ((string?)m.Code, (string?)m.Name)).ToList();
                return await ToChecklistDtoAsync(checklist, gate.Code, FilterItemsByMajors(checklist.Items, deptMajors, deptMajorInfos), maskEvaluations: false, ct);
            }
        }

        // 3. Active Primary Supervisor (full) or Active Discipline Mentor (COMMON/INTEGRATION + assigned majors)
        var supAssignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == ActorId)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToListAsync(ct);
        if (supAssignments.Any(a => a.IsPrimary && a.AssignmentType == "PRIMARY"))
            return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);
        if (supAssignments.Count > 0)
        {
            var mentorMajors = supAssignments.Where(a => a.MajorId.HasValue).Select(a => a.MajorId!.Value).ToHashSet();
            var mentorMajorInfos = await LoadMajorInfosAsync(mentorMajors, ct);
            return await ToChecklistDtoAsync(checklist, gate.Code, FilterItemsByMajors(checklist.Items, mentorMajors, mentorMajorInfos), maskEvaluations: false, ct);
        }

        // 4. Gate Reviewer on this gate (must be non-REVOKED and within ValidFrom..ValidUntil)
        var reviewerAssignments = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gate.Id && a.ReviewerId == ActorId)
            .ToListAsync(ct);
        if (reviewerAssignments.Count > 0)
        {
            var now = Now;
            var activeReviewerAssignments = reviewerAssignments
                .Where(a => a.Status != "REVOKED"
                    && (a.ValidFrom == null || a.ValidFrom <= now)
                    && (a.ValidUntil == null || now <= a.ValidUntil))
                .ToList();
            if (activeReviewerAssignments.Count == 0)
                throw new ForbiddenException("Your gate reviewer assignment has been revoked or expired.", WorkflowErrorCodes.AssignmentRevoked);

            if (HasAllScope(activeReviewerAssignments))
                return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);

            var reviewerMajors = activeReviewerAssignments.Where(a => a.MajorId.HasValue).Select(a => a.MajorId!.Value).ToHashSet();
            var reviewerMajorInfos = await LoadMajorInfosAsync(reviewerMajors, ct);
            return await ToChecklistDtoAsync(checklist, gate.Code, FilterItemsByMajors(checklist.Items, reviewerMajors, reviewerMajorInfos), maskEvaluations: false, ct);
        }

        // 5. Active Team Member: PUBLISHED only, always masked (N6)
        var isMember = await db.TeamMembers.AsNoTracking()
            .AnyAsync(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.UserId == ActorId && m.LeftAt == null, ct);
        if (isMember)
        {
            if (checklist.Status != "PUBLISHED")
                throw new ForbiddenException("Students can only view PUBLISHED project checklists.", WorkflowErrorCodes.ScopeAccessDenied);
            return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: true, ct);
        }

        // 6. Fail-closed for all unrelated users (prevents IDOR & N6 leakage)
        throw new ForbiddenException("You do not have permission to view this project checklist.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    public async Task<ProjectGateChecklistDto> TailorChecklistAsync(long projectId, long checklistId, TailorProjectChecklistRequest request, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot tailor a project checklist."
                    : "Only LeadScope department staff can tailor a project checklist.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != scope.LeadDepartmentId)
            throw new ForbiddenException("Only LeadScope department staff can tailor a project checklist.", WorkflowErrorCodes.ScopeAccessDenied);

        var checklist = await db.ProjectGateChecklists.Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.Id == checklistId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateChecklist", checklistId);
        if (checklist.Status == "PUBLISHED")
            throw new ConflictException("Published project checklists are immutable. Create a new version instead.", WorkflowErrorCodes.ImmutableVersion);
        if (!Guid.TryParse(request.ConcurrencyToken, out var token) || token != checklist.ConcurrencyToken)
            throw new ConflictException("Project checklist was modified concurrently.", WorkflowErrorCodes.StaleConcurrencyToken);

        var byCode = checklist.Items.ToDictionary(i => i.ItemCode, StringComparer.OrdinalIgnoreCase);
        foreach (var patch in request.Items ?? [])
        {
            if (!byCode.TryGetValue(patch.ItemCode.Trim(), out var item))
                throw new DomainException($"Checklist item '{patch.ItemCode}' does not exist in Master template.", "UNKNOWN_CHECKLIST_ITEM");

            // Immutable core rule: cannot modify original weight or mark Mandatory item N/A
            if (patch.Weight.HasValue && patch.Weight.Value != item.Weight)
                throw new DomainException($"Cannot alter core weight of checklist item '{item.ItemCode}'.", "IMMUTABLE_CORE_CHECKLIST_ITEM");
            if (!patch.IsApplicable)
            {
                if (!string.Equals(item.Priority, "Conditional", StringComparison.OrdinalIgnoreCase))
                    throw new DomainException($"Only Conditional checklist items can be marked N/A. '{item.ItemCode}' is {item.Priority}.", "MANDATORY_ITEM_CANNOT_BE_NA");
                if (string.IsNullOrWhiteSpace(patch.NaReason))
                    throw new DomainException($"N/A reason is required for conditional item '{item.ItemCode}'.", "NA_REASON_REQUIRED");
            }

            item.IsApplicable = patch.IsApplicable;
            item.NaReason = patch.IsApplicable ? null : patch.NaReason?.Trim();
            item.TailoredCheckpoints = patch.TailoredCheckpoints?.Trim();
            item.TailoredEvidence = patch.TailoredEvidence?.Trim();
            item.ReviewerFocusPrompt = patch.ReviewerFocusPrompt?.Trim();
            item.SourceRef = patch.SourceRef?.Trim();
        }

        checklist.UpdatedAt = Now;
        checklist.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == checklist.GateInstanceId, ct);
        return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);
    }

    public async Task<ChecklistDiffPreviewDto> GetDiffPreviewAsync(long projectId, long checklistId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        var isScopedStaff = actor.IsStaff && actor.DepartmentId.HasValue
            && (actor.DepartmentId == scope.LeadDepartmentId || scope.DepartmentIds.Contains(actor.DepartmentId.Value));
        if (!actor.IsAdmin && !isScopedStaff)
            throw new ForbiddenException("Only scoped department staff or admin can preview checklist diffs.", WorkflowErrorCodes.ScopeAccessDenied);

        var checklist = await db.ProjectGateChecklists.AsNoTracking().Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.Id == checklistId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateChecklist", checklistId);

        IEnumerable<ProjectGateChecklistItem> visibleItems = checklist.Items;
        if (!actor.IsAdmin && actor.DepartmentId != scope.LeadDepartmentId)
        {
            var deptMajorRows = await db.Majors.AsNoTracking()
                .Where(m => m.DepartmentId == actor.DepartmentId!.Value)
                .Select(m => new { m.Id, m.Code, m.Name })
                .ToListAsync(ct);
            var deptMajors = deptMajorRows.Select(m => m.Id).ToHashSet();
            var deptMajorInfos = deptMajorRows.Select(m => ((string?)m.Code, (string?)m.Name)).ToList();
            visibleItems = FilterItemsByMajors(checklist.Items, deptMajors, deptMajorInfos);
        }

        var entries = visibleItems.OrderBy(i => i.Id).Select(i => new ChecklistDiffEntryDto(
            i.ItemCode, i.Section, i.Priority, i.IsApplicable, i.NaReason,
            !string.IsNullOrWhiteSpace(i.TailoredCheckpoints),
            !string.IsNullOrWhiteSpace(i.TailoredEvidence),
            !string.IsNullOrWhiteSpace(i.ReviewerFocusPrompt),
            i.CoreQuestion, i.TailoredCheckpoints, i.TailoredEvidence)).ToArray();
        return new ChecklistDiffPreviewDto(
            checklist.Id, checklist.Version, checklist.Status, entries.Length,
            entries.Count(e => e.IsApplicable),
            entries.Count(e => !e.IsApplicable),
            entries.Count(e => !e.IsApplicable || e.HasTailoredCheckpoints || e.HasTailoredEvidence || e.HasReviewerFocusPrompt),
            entries);
    }

    public async Task<ProjectGateChecklistDto> PublishChecklistAsync(long projectId, long checklistId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot publish a project checklist."
                    : "Only LeadScope department staff can publish a project checklist.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != scope.LeadDepartmentId)
            throw new ForbiddenException("Only LeadScope department staff can publish a project checklist.", WorkflowErrorCodes.ScopeAccessDenied);

        var checklist = await db.ProjectGateChecklists.Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.Id == checklistId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateChecklist", checklistId);
        if (checklist.Status == "PUBLISHED")
        {
            var g = await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.Id == checklist.GateInstanceId, ct);
            return await ToChecklistDtoAsync(checklist, g.Code, checklist.Items, maskEvaluations: false, ct);
        }

        var now = Now;
        checklist.Status = "PUBLISHED";
        checklist.PublishedBy = ActorId;
        checklist.PublishedAt = now;
        checklist.UpdatedAt = now;
        checklist.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var supervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var reviewerIds = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == checklist.GateInstanceId && a.Status != "REVOKED")
            .Select(a => a.ReviewerId)
            .Distinct()
            .ToArrayAsync(ct);
        var recipients = studentIds.Concat(supervisorAndMentorIds).Concat(reviewerIds).Distinct();
        await V4WorkflowNotificationHelper.EmitAsync(
            db, ActorId, "CHECKLIST_PUBLISHED",
            $"Review Checklist cá nhân hóa đã được phát hành (Đồ án #{projectId})",
            "Khoa đã phát hành phiên bản Review Checklist chính thức cho nhóm, GVHD, Mentor phụ và Phản biện Gate.",
            "PROJECT_GATE", checklist.GateInstanceId, recipients, now, enqueueEmail: false, ct);

        await auditTrail.RecordAsync(new AuditEntry(ActorId, "PROJECT_CHECKLIST_PUBLISHED", "PROJECT_GATE_CHECKLIST", checklist.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["gateInstanceId"] = checklist.GateInstanceId, ["version"] = checklist.Version }), ct);

        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == checklist.GateInstanceId, ct);
        return await ToChecklistDtoAsync(checklist, gate.Code, checklist.Items, maskEvaluations: false, ct);
    }

    public async Task<ProjectGateChecklistDto> SubmitAdvisoryEvaluationAsync(long projectId, long checklistId, SubmitAdvisoryEvaluationRequest request, CancellationToken ct = default)
    {
        var checklist = await db.ProjectGateChecklists.Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.Id == checklistId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateChecklist", checklistId);
        if (checklist.Status != "PUBLISHED")
            throw new ConflictException("Checklist must be PUBLISHED before recording advisory feedback.");

        var assignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == ActorId)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToListAsync(ct);
        if (assignments.Count == 0)
            throw new ForbiddenException("Only assigned primary supervisors or discipline mentors can submit advisory checklist feedback.");

        var isPrimary = assignments.Any(a => a.IsPrimary && a.AssignmentType == "PRIMARY");
        var mentorMajors = assignments.Where(a => a.MajorId.HasValue).Select(a => a.MajorId!.Value).ToHashSet();
        IReadOnlyList<(string? Code, string? Name)> mentorMajorInfos = isPrimary
            ? []
            : await LoadMajorInfosAsync(mentorMajors, ct);

        var byCode = checklist.Items.ToDictionary(i => i.ItemCode, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in request.Items ?? [])
        {
            if (!byCode.TryGetValue(entry.ItemCode.Trim(), out var item))
                throw new DomainException($"Unknown checklist item '{entry.ItemCode}'.", "UNKNOWN_CHECKLIST_ITEM");

            if (!isPrimary && !IsItemAllowedForMajors(item, mentorMajors, mentorMajorInfos))
                throw new ForbiddenException($"Discipline mentor cannot access or advise checklist item '{item.ItemCode}' outside their assigned majorScope.");

            item.AdvisoryStatus = entry.Status.Trim().ToUpperInvariant();
            item.AdvisoryNotes = entry.Notes?.Trim();
            item.AdvisoryBy = ActorId;
        }

        if (!string.IsNullOrWhiteSpace(request.AdvisorRecommendation))
        {
            var rec = request.AdvisorRecommendation.Trim().ToUpperInvariant();
            if (!isPrimary)
            {
                var currentRec = string.IsNullOrWhiteSpace(checklist.AdvisorRecommendation)
                    ? "PENDING"
                    : checklist.AdvisorRecommendation.Trim().ToUpperInvariant();
                if (rec != "PENDING" || currentRec != "PENDING")
                    throw new ForbiddenException("Only the primary supervisor can record the advisor defense recommendation.");
            }
            else
            {
                if (rec is not ("PENDING" or "RECOMMEND_DEFENSE" or "NOT_RECOMMENDED"))
                    throw new DomainException("Invalid advisor recommendation.", "INVALID_RECOMMENDATION");
                checklist.AdvisorRecommendation = rec;
                checklist.Review3ConsensusStatus = ComputeConsensus(checklist.AdvisorRecommendation, checklist.ReviewerRecommendation);
            }
        }

        checklist.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == checklist.GateInstanceId, ct);
        var visibleItems = isPrimary
            ? (IEnumerable<ProjectGateChecklistItem>)checklist.Items
            : FilterItemsByMajors(checklist.Items, mentorMajors, mentorMajorInfos);
        return await ToChecklistDtoAsync(checklist, gate.Code, visibleItems, maskEvaluations: false, ct);
    }

    public async Task<ProjectGateChecklistDto> SubmitReviewerEvaluationAsync(long projectId, long checklistId, SubmitReviewerEvaluationRequest request, CancellationToken ct = default)
    {
        var checklist = await db.ProjectGateChecklists
            .Include(c => c.Items).ThenInclude(i => i.Reviews)
            .Include(c => c.ReviewerDecisions)
            .SingleOrDefaultAsync(c => c.Id == checklistId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateChecklist", checklistId);
        if (checklist.Status != "PUBLISHED")
            throw new ConflictException("Checklist must be PUBLISHED before independent review scoring.");

        // Enforce unified D17 COI (active or former primary supervisor or discipline mentor)
        if (await AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, projectId, ActorId, ct))
            throw new ConflictException("A current or former primary supervisor or discipline mentor cannot score the independent GATE_REVIEWER checklist column (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);

        var now = Now;
        var reviewerAssignments = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == checklist.GateInstanceId && a.ReviewerId == ActorId
                && a.Status != "REVOKED"
                && (a.ValidFrom == null || a.ValidFrom <= now)
                && (a.ValidUntil == null || now <= a.ValidUntil))
            .ToArrayAsync(ct);
        if (reviewerAssignments.Length == 0)
            throw new ForbiddenException("An active GATE_REVIEWER assignment on this gate is required to score the independent checklist column.");

        var hasAllScope = HasAllScope(reviewerAssignments);
        var allowedReviewerMajors = reviewerAssignments.Where(a => a.MajorId.HasValue).Select(a => a.MajorId!.Value).ToHashSet();
        IReadOnlyList<(string? Code, string? Name)> allowedReviewerMajorInfos = hasAllScope
            ? []
            : await LoadMajorInfosAsync(allowedReviewerMajors, ct);

        var allParticipantIds = checklist.Items.SelectMany(i => i.Reviews.Select(r => r.ReviewerUserId))
            .Concat(checklist.Items.Where(i => i.ReviewerBy.HasValue).Select(i => i.ReviewerBy!.Value))
            .Append(ActorId)
            .Distinct()
            .ToArray();
        var participantNames = await db.Users.AsNoTracking()
            .Where(u => allParticipantIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var byCode = checklist.Items.ToDictionary(i => i.ItemCode, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in request.Items ?? [])
        {
            if (!byCode.TryGetValue(entry.ItemCode.Trim(), out var item))
                throw new DomainException($"Unknown checklist item '{entry.ItemCode}'.", "UNKNOWN_CHECKLIST_ITEM");
            if (!item.IsApplicable)
                throw new DomainException($"Item '{item.ItemCode}' is marked N/A and excluded from scoring.", "ITEM_NOT_APPLICABLE");
            if (!hasAllScope && !IsItemAllowedForMajors(item, allowedReviewerMajors, allowedReviewerMajorInfos))
                throw new ForbiddenException($"Reviewer cannot score checklist item '{item.ItemCode}' outside their assigned major scope.");
            if (entry.Score is not (0.0m or 0.5m or 1.0m))
                throw new DomainException("Reviewer score must be 1.0 (Met), 0.5 (Partial), or 0.0 (Not Met).", "INVALID_CHECKLIST_SCORE");

            var incomingNote = string.IsNullOrWhiteSpace(entry.Notes) ? null : entry.Notes.Trim();
            var matchingAssignment = reviewerAssignments.FirstOrDefault(a => item.MajorId.HasValue && a.MajorId == item.MajorId)
                ?? reviewerAssignments[0];

            // Backfill legacy scalar review on the fly if child table wasn't populated yet
            if (item.Reviews.Count == 0 && item.ReviewerBy.HasValue && item.ReviewerScore.HasValue)
            {
                var legacyScore = item.ReviewerScore.Value >= 0.75m ? 1.00m
                    : item.ReviewerScore.Value >= 0.25m ? 0.50m : 0.00m;
                item.Reviews.Add(new ProjectGateChecklistItemReview
                {
                    ChecklistItemId = item.Id,
                    ReviewerUserId = item.ReviewerBy.Value,
                    Score = legacyScore,
                    Notes = item.ReviewerNotes,
                    EvaluatedAt = checklist.UpdatedAt,
                    UpdatedAt = checklist.UpdatedAt
                });
            }

            var existingReview = item.Reviews.SingleOrDefault(r => r.ReviewerUserId == ActorId);
            if (existingReview is null)
            {
                item.Reviews.Add(new ProjectGateChecklistItemReview
                {
                    ChecklistItemId = item.Id,
                    ReviewerAssignmentId = matchingAssignment.Id,
                    ReviewerUserId = ActorId,
                    Score = entry.Score,
                    Notes = incomingNote,
                    EvaluatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                existingReview.ReviewerAssignmentId = matchingAssignment.Id;
                existingReview.Score = entry.Score;
                existingReview.Notes = incomingNote;
                existingReview.UpdatedAt = now;
            }

            // Recompute exact arithmetic mean across all distinct reviewers (idempotent on re-save!)
            var orderedReviews = item.Reviews
                .OrderBy(r => r.EvaluatedAt)
                .ThenBy(r => r.ReviewerUserId)
                .ToList();
            item.ReviewerScore = Math.Round(orderedReviews.Average(r => r.Score), 2, MidpointRounding.AwayFromZero);
            item.ReviewerBy = orderedReviews[0].ReviewerUserId;

            var notedReviews = orderedReviews.Where(r => !string.IsNullOrWhiteSpace(r.Notes)).ToList();
            if (notedReviews.Count == 0)
            {
                item.ReviewerNotes = null;
            }
            else if (notedReviews.Count == 1 && orderedReviews.Count == 1)
            {
                item.ReviewerNotes = notedReviews[0].Notes;
            }
            else
            {
                var combined = string.Join("\n", notedReviews.Select(r =>
                {
                    var label = participantNames.TryGetValue(r.ReviewerUserId, out var name) && !string.IsNullOrWhiteSpace(name)
                        ? name
                        : $"#{r.ReviewerUserId}";
                    return $"[Phản biện {label}]: {r.Notes}";
                }));
                item.ReviewerNotes = combined.Length > 2000 ? combined[..2000] : combined;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ReviewerRecommendation))
        {
            var rec = request.ReviewerRecommendation.Trim().ToUpperInvariant();
            if (rec is not ("PENDING" or "RECOMMEND_DEFENSE" or "NOT_RECOMMENDED"))
                throw new DomainException("Invalid reviewer recommendation.", "INVALID_RECOMMENDATION");

            var existingDecision = checklist.ReviewerDecisions.SingleOrDefault(d => d.ReviewerUserId == ActorId);
            if (existingDecision is null)
            {
                checklist.ReviewerDecisions.Add(new ProjectGateChecklistReviewerDecision
                {
                    ChecklistId = checklist.Id,
                    ReviewerUserId = ActorId,
                    Recommendation = rec,
                    UpdatedAt = now
                });
            }
            else
            {
                existingDecision.Recommendation = rec;
                existingDecision.UpdatedAt = now;
            }

            // Aggregate across all reviewers: ANY NOT_RECOMMENDED veto wins regardless of save order.
            var allRecs = checklist.ReviewerDecisions.Select(d => d.Recommendation).ToArray();
            checklist.ReviewerRecommendation = allRecs.Any(r => r == "NOT_RECOMMENDED")
                ? "NOT_RECOMMENDED"
                : allRecs.Any(r => r == "RECOMMEND_DEFENSE")
                    ? "RECOMMEND_DEFENSE"
                    : "PENDING";
            checklist.Review3ConsensusStatus = ComputeConsensus(checklist.AdvisorRecommendation, checklist.ReviewerRecommendation);
        }

        checklist.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == checklist.GateInstanceId, ct);
        var visibleItems = hasAllScope
            ? (IEnumerable<ProjectGateChecklistItem>)checklist.Items
            : FilterItemsByMajors(checklist.Items, allowedReviewerMajors, allowedReviewerMajorInfos);
        return await ToChecklistDtoAsync(checklist, gate.Code, visibleItems, maskEvaluations: false, ct);
    }
}
