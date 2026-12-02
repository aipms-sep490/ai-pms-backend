using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ReviewGateService
{
    public async Task<GateRoundConsensusDto> GetRoundScopeConsensus(long projectId, string gateCode, int? roundNumber, CancellationToken ct)
    {
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, true);
        await RequireProjectRead(projectId, scope, ct);
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == gateCode, ct)
            ?? throw new NotFoundException("ProjectGate", 0);

        var latestRound = await db.Set<ReviewGatePackage>().AsNoTracking()
            .Where(p => p.GateInstanceId == gate.Id)
            .Select(p => (int?)p.RoundNumber)
            .MaxAsync(ct) ?? 1;
        var targetRound = roundNumber ?? latestRound;
        return await BuildRoundConsensusAsync(projectId, gate, scope, targetRound, ct);
    }

    public Task<GateRoundConsensusDto> RecordRoundScopeDecision(
        long projectId,
        string gateCode,
        RecordRoundScopeDecisionRequest input,
        CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        var projectStatus = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.Status).SingleOrDefaultAsync(token)
            ?? throw new NotFoundException("Project", projectId);
        if (projectStatus != "ACTIVE")
            throw new ConflictException("Gate round scope decisions can only be recorded while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true);
        await RequireProjectRead(projectId, scope, token);

        var gate = await db.ProjectGateInstances
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == gateCode, token)
            ?? throw new NotFoundException("ProjectGate", 0);

        if (gate.Status == "FAILED" || (gate.Status == "PASSED" && gate.DecisionSource == "OVERRIDE"))
            throw new ConflictException("Cổng thẩm định đã kết thúc hoặc đã chốt quyết định bất biến, cần mở lại cổng trước khi thay đổi.", WorkflowErrorCodes.GateImmutableLocked);
        if (gate.Status is "LOCKED" or "PLANNED")
            throw new ConflictException("Cổng thẩm định chưa mở hoặc nhóm chưa gửi gói hồ sơ thẩm định.", WorkflowErrorCodes.GateNotInReview);

        var latestRound = await db.Set<ReviewGatePackage>().AsNoTracking()
            .Where(p => p.GateInstanceId == gate.Id)
            .Select(p => (int?)p.RoundNumber)
            .MaxAsync(token) ?? 0;

        if (latestRound == 0)
            throw new ConflictException("Nhóm sinh viên chưa gửi gói hồ sơ thẩm định cho cổng này.", WorkflowErrorCodes.GateNotInReview);

        if (input.RoundNumber != latestRound)
            throw new ConflictException(
                $"Stale review round {input.RoundNumber}. Latest active review round for {gateCode} is {latestRound}.",
                WorkflowErrorCodes.StaleReviewRound);

        if (input.Decision is not ("PASSED" or "REVISION_REQUIRED" or "OVERRIDDEN_PASS"))
            throw new ValidationException(new Dictionary<string, string[]> { ["decision"] = ["Unsupported round scope decision."] });

        var rawScope = input.Scope.Trim();
        var scopeToken = rawScope.StartsWith("MAJOR:", StringComparison.OrdinalIgnoreCase)
            ? rawScope["MAJOR:".Length..].Trim()
            : rawScope;

        var majorId = long.TryParse(scopeToken, out var parsed)
            ? parsed
            : await db.Majors.Where(x => x.Code == scopeToken || x.Name == scopeToken)
                .Select(x => (long?)x.Id).SingleOrDefaultAsync(token);

        var normalized = scopeToken.Equals("COMMON", StringComparison.OrdinalIgnoreCase)
            ? "COMMON"
            : majorId.HasValue && scope.MajorIds.Contains(majorId.Value)
                ? majorId.Value.ToString()
                : throw new ValidationException(new Dictionary<string, string[]> { ["scope"] = ["Scope is outside the frozen project scope."] });

        var actorDept = await db.Users.AsNoTracking()
            .Where(u => u.Id == Actor && u.Status == "ACTIVE" && u.Department != null && u.Department.IsActive
                && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"))
            .Select(u => u.DepartmentId)
            .SingleOrDefaultAsync(token);

        var isLeadStaff = scope.LeadDepartmentId.HasValue && actorDept == scope.LeadDepartmentId.Value;

        if (input.IsLeadOverride || input.Decision == "OVERRIDDEN_PASS")
        {
            if (!isLeadStaff)
                throw new ForbiddenException("Only LeadScope department staff may override another department's gate scope decision.", WorkflowErrorCodes.ScopeAccessDenied);
            if (string.IsNullOrWhiteSpace(input.Notes) || input.Notes.Trim().Length < 20)
                throw new ValidationException(new Dictionary<string, string[]> { ["notes"] = ["Lead override requires an audit reason of at least 20 characters."] });
        }
        else
        {
            await RequireScopeMutationAuthority(scope, normalized, token);
            if (input.Decision == "REVISION_REQUIRED" && string.IsNullOrWhiteSpace(input.Notes))
                throw new ValidationException(new Dictionary<string, string[]> { ["notes"] = ["Revision feedback notes are required."] });
            // TK-W2-06: Department scope sign-off cannot bypass the 2-reviewer panel to push gate PASSED.
            if (input.Decision == "PASSED" && gate.Sequence is >= 1 and <= 3)
            {
                var panelAssignments = await db.GateReviewerAssignments.AsNoTracking()
                    .Where(a => a.GateInstanceId == gate.Id && a.Status != "REVOKED")
                    .ToArrayAsync(token);
                var distinctReviewers = panelAssignments.Select(a => a.ReviewerId).Distinct().Count();
                if (distinctReviewers < 2 || panelAssignments.Any(a => a.LatestDecision != "PASSED"))
                {
                    throw new ConflictException(
                        "Gate 1–3 require both assigned reviewers to pass before recording a PASSED scope decision; use Lead Override for an audited exception.",
                        WorkflowErrorCodes.GateReviewPanelRequired);
                }
            }
        }

        var existing = await db.Set<ProjectGateRoundScopeDecision>()
            .SingleOrDefaultAsync(x => x.GateInstanceId == gate.Id && x.RoundNumber == latestRound && x.Scope == normalized, token);

        if (existing is not null && !input.IsLeadOverride && existing.Decision != "PENDING" && !string.IsNullOrWhiteSpace(input.ConcurrencyToken))
            CheckToken(existing.ConcurrencyToken, input.ConcurrencyToken);

        // Prevent ParticipatingScope from mutating or overriding a LeadScope COMMON/Lead-major decision
        if (existing is not null && !isLeadStaff && existing.DepartmentId == scope.LeadDepartmentId && existing.Decision != "PENDING")
            throw new ForbiddenException("ParticipatingScope cannot override a LeadScope decision.", WorkflowErrorCodes.ScopeAccessDenied);

        long? resolvedDeptId = normalized == "COMMON"
            ? scope.LeadDepartmentId
            : (scope.MajorDepartmentIds is not null && majorId.HasValue && scope.MajorDepartmentIds.TryGetValue(majorId.Value, out var dId)
                ? dId
                : actorDept);

        var effectiveDecision = input.IsLeadOverride && input.Decision == "PASSED" ? "OVERRIDDEN_PASS" : input.Decision;
        if (existing is null)
        {
            existing = new ProjectGateRoundScopeDecision
            {
                ProjectId = projectId,
                GateInstanceId = gate.Id,
                RoundNumber = latestRound,
                Scope = normalized,
                DepartmentId = resolvedDeptId,
                MajorId = normalized == "COMMON" ? null : majorId,
                Decision = effectiveDecision,
                Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
                DecidedBy = Actor,
                DecidedAt = Now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.Set<ProjectGateRoundScopeDecision>().Add(existing);
        }
        else
        {
            existing.Decision = effectiveDecision;
            existing.Notes = string.IsNullOrWhiteSpace(input.Notes) ? existing.Notes : input.Notes.Trim();
            existing.DecidedBy = Actor;
            existing.DecidedAt = Now;
            existing.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(token);

        var consensus = await BuildRoundConsensusAsync(projectId, gate, scope, latestRound, token);

        var previousGateStatus = gate.Status;
        if (consensus.AllRequiredScopesPassed)
        {
            gate.Status = "PASSED";
            gate.ReviewEligibility = "READY";
            gate.DecisionSource = consensus.Decisions.Any(d => d.Decision == "OVERRIDDEN_PASS") ? "OVERRIDE" : "REVIEW";
            gate.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(token);
            await OpenNextGate(gate, token);
            await NotifyPrimarySupervisorProcessScoringReadyAsync(gate, previousGateStatus, token);
        }
        else if (consensus.Decisions.Any(d => d.Decision == "REVISION_REQUIRED"))
        {
            gate.Status = "REVISION_REQUIRED";
            gate.ReviewEligibility = "BLOCKED";
            gate.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(token);
        }
        else
        {
            gate.Status = "IN_REVIEW";
            gate.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(token);
        }

        await audit.RecordAsync(new(Actor,
            input.IsLeadOverride ? "GATE_ROUND_SCOPE_LEAD_OVERRIDE" : "GATE_ROUND_SCOPE_DECIDED",
            "PROJECT_GATE",
            gate.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["gateCode"] = gate.Code,
                ["roundNumber"] = latestRound,
                ["scope"] = normalized,
                ["decision"] = effectiveDecision,
                ["allRequiredPassed"] = consensus.AllRequiredScopesPassed
            }), token);

        return consensus with { GateStatus = gate.Status };
    }, ct);

    private async Task SyncReviewerDecisionToRoundScopeAsync(
        GateReviewerAssignment row,
        int roundNumber,
        string decision,
        string notes,
        CancellationToken ct)
    {
        if (decision is not ("PASSED" or "REVISION_REQUIRED")) return;

        var scope = await ProjectAcademicScopeReader.ReadAsync(db, row.GateInstance.ProjectId, ct, requireFrozenScope: false);
        if (scope.MajorIds.Count < 2) return;

        var resolved = await ResolveAssignmentMajorScopeAsync(row, scope, ct);
        if (resolved is null) return;

        var (majorId, deptId) = resolved.Value;
        var scopeKey = majorId.ToString();
        var existing = await db.Set<ProjectGateRoundScopeDecision>()
            .SingleOrDefaultAsync(x => x.GateInstanceId == row.GateInstanceId && x.RoundNumber == roundNumber && x.Scope == scopeKey, ct);

        // Preserve explicit department staff vetoes (REVISION_REQUIRED) or audited overrides.
        if (existing is not null)
        {
            if (decision == "PASSED" && existing.Decision != "PENDING") return;
            if (decision == "REVISION_REQUIRED" && existing.Decision == "OVERRIDDEN_PASS") return;
        }

        var reviewerName = await db.Users.AsNoTracking()
            .Where(u => u.Id == row.ReviewerId)
            .Select(u => u.FullName)
            .SingleOrDefaultAsync(ct) ?? $"PB#{row.ReviewerId}";
        var formattedNote = $"[Phản biện · {reviewerName}] {notes}";
        if (formattedNote.Length > 1000) formattedNote = formattedNote[..1000];

        if (existing is null)
        {
            db.Set<ProjectGateRoundScopeDecision>().Add(new ProjectGateRoundScopeDecision
            {
                ProjectId = row.GateInstance.ProjectId,
                GateInstanceId = row.GateInstanceId,
                RoundNumber = roundNumber,
                Scope = scopeKey,
                DepartmentId = deptId,
                MajorId = majorId,
                Decision = decision,
                Notes = formattedNote,
                DecidedBy = Actor,
                DecidedAt = Now,
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        else
        {
            existing.Decision = decision;
            existing.Notes = formattedNote;
            existing.DecidedBy = Actor;
            existing.DecidedAt = Now;
            existing.ConcurrencyToken = Guid.NewGuid();
        }
    }

    private async Task<(long MajorId, long? DepartmentId)?> ResolveAssignmentMajorScopeAsync(
        GateReviewerAssignment row,
        ProjectAcademicScope scope,
        CancellationToken ct)
    {
        if (row.Scope is "COMMON" or "INDIVIDUAL")
            return null;
        if (row.MajorId.HasValue && scope.MajorIds.Contains(row.MajorId.Value))
        {
            long? deptId = null;
            if (scope.MajorDepartmentIds is not null && scope.MajorDepartmentIds.TryGetValue(row.MajorId.Value, out var d))
                deptId = d;
            return (row.MajorId.Value, deptId);
        }

        if (scope.MajorDepartmentIds is null || scope.MajorDepartmentIds.Count == 0)
            return null;

        var reviewerDeptId = await db.Users.AsNoTracking()
            .Where(u => u.Id == row.ReviewerId)
            .Select(u => u.DepartmentId)
            .SingleOrDefaultAsync(ct);

        if (!reviewerDeptId.HasValue) return null;

        var matchingMajors = scope.MajorIds
            .Where(mId => scope.MajorDepartmentIds.TryGetValue(mId, out var dId) && dId == reviewerDeptId.Value)
            .ToArray();

        return matchingMajors.Length == 1 ? (matchingMajors[0], reviewerDeptId.Value) : null;
    }

    private async Task<GateRoundConsensusDto> BuildRoundConsensusAsync(
        long projectId,
        ProjectGateInstance gate,
        ProjectAcademicScope scope,
        int roundNumber,
        CancellationToken ct)
    {
        var rows = await db.Set<ProjectGateRoundScopeDecision>().AsNoTracking()
            .Where(x => x.GateInstanceId == gate.Id && x.RoundNumber == roundNumber)
            .OrderBy(x => x.Scope)
            .ToListAsync(ct);

        var requiredScopes = scope.MajorIds.Count >= 2
            ? scope.MajorIds.Select(id => id.ToString()).ToArray()
            : ["COMMON"];

        var dtos = rows.Select(r => new RoundScopeDecisionDto(
            r.Id, r.GateInstanceId, r.RoundNumber, r.Scope, r.DepartmentId, r.MajorId,
            r.Decision, r.Notes, r.DecidedBy,
            r.DecidedAt.HasValue ? DateTime.SpecifyKind(r.DecidedAt.Value, DateTimeKind.Utc) : null,
            r.ConcurrencyToken.ToString("N"))).ToList();

        // For interdisciplinary gates on the latest active round, mirror any already-decided
        // major-specific reviewer verdict into missing POL-02 scope slots so reviewers & department
        // consensus stay consistent without requiring duplicate department sign-off.
        if (scope.MajorIds.Count >= 2)
        {
            var latestRound = await db.Set<ReviewGatePackage>().AsNoTracking()
                .Where(p => p.GateInstanceId == gate.Id)
                .Select(p => (int?)p.RoundNumber)
                .MaxAsync(ct) ?? 1;

            if (roundNumber == latestRound)
            {
                var explicitByScope = dtos.ToDictionary(d => d.Scope, StringComparer.OrdinalIgnoreCase);
                var missingScopes = requiredScopes
                    .Where(reqScope => !explicitByScope.TryGetValue(reqScope, out var d) || d.Decision == "PENDING")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (missingScopes.Count > 0)
                {
                    var decidedAssignments = await db.GateReviewerAssignments.AsNoTracking()
                        .Where(a => a.GateInstanceId == gate.Id
                            && a.Status != "REVOKED"
                            && a.Scope != "COMMON"
                            && a.Scope != "INDIVIDUAL"
                            && (a.LatestDecision == "PASSED" || a.LatestDecision == "REVISION_REQUIRED"))
                        .OrderByDescending(a => a.LatestDecision == "REVISION_REQUIRED")
                        .ThenByDescending(a => a.Id)
                        .ToArrayAsync(ct);

                    if (decidedAssignments.Length > 0)
                    {
                        var reviewerIds = decidedAssignments.Select(a => a.ReviewerId).Distinct().ToArray();
                        var reviewers = await db.Users.AsNoTracking()
                            .Where(u => reviewerIds.Contains(u.Id))
                            .Select(u => new { u.Id, u.FullName, u.DepartmentId })
                            .ToDictionaryAsync(u => u.Id, ct);

                        foreach (var assignment in decidedAssignments)
                        {
                            long? matchedMajorId = null;
                            long? matchedDeptId = null;

                            if (assignment.MajorId.HasValue && scope.MajorIds.Contains(assignment.MajorId.Value))
                            {
                                matchedMajorId = assignment.MajorId.Value;
                                if (scope.MajorDepartmentIds is not null && scope.MajorDepartmentIds.TryGetValue(matchedMajorId.Value, out var dId))
                                    matchedDeptId = dId;
                            }
                            else if (assignment.Scope != "COMMON"
                                && scope.MajorDepartmentIds is { Count: > 0 }
                                && reviewers.TryGetValue(assignment.ReviewerId, out var rev)
                                && rev.DepartmentId.HasValue)
                            {
                                var depts = scope.MajorIds
                                    .Where(mId => scope.MajorDepartmentIds.TryGetValue(mId, out var dId) && dId == rev.DepartmentId.Value)
                                    .ToArray();
                                if (depts.Length == 1)
                                {
                                    matchedMajorId = depts[0];
                                    matchedDeptId = rev.DepartmentId.Value;
                                }
                            }

                            if (!matchedMajorId.HasValue) continue;
                            var scopeKey = matchedMajorId.Value.ToString();
                            if (!missingScopes.Remove(scopeKey)) continue;

                            var reviewerName = reviewers.TryGetValue(assignment.ReviewerId, out var rInfo)
                                ? rInfo.FullName
                                : $"PB#{assignment.ReviewerId}";
                            var noteText = string.IsNullOrWhiteSpace(assignment.ReviewerNotes)
                                ? $"[Đồng bộ từ phản biện · {reviewerName}]"
                                : $"[Phản biện · {reviewerName}] {assignment.ReviewerNotes.Trim()}";
                            if (noteText.Length > 1000) noteText = noteText[..1000];

                            dtos.RemoveAll(d => string.Equals(d.Scope, scopeKey, StringComparison.OrdinalIgnoreCase) && d.Decision == "PENDING");
                            dtos.Add(new RoundScopeDecisionDto(
                                0,
                                gate.Id,
                                roundNumber,
                                scopeKey,
                                matchedDeptId,
                                matchedMajorId,
                                assignment.LatestDecision!,
                                noteText,
                                assignment.ReviewerId,
                                null,
                                string.Empty));
                        }
                    }
                }
            }
        }

        var allPassed = requiredScopes.All(reqScope =>
            dtos.Any(r => r.Scope == reqScope && r.Decision is "PASSED" or "OVERRIDDEN_PASS"));

        var revisionNotes = dtos
            .Where(r => r.Decision == "REVISION_REQUIRED" && !string.IsNullOrWhiteSpace(r.Notes))
            .Select(r => $"[{r.Scope}] {r.Notes!.Trim()}")
            .ToArray();
        var consolidated = revisionNotes.Length > 0 ? string.Join(" | ", revisionNotes) : null;

        return new GateRoundConsensusDto(projectId, gate.Code, roundNumber, gate.Status, allPassed, consolidated, dtos);
    }

    public Task<SlaSweepResultDto> SweepSlaNotifications(CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        _ = workingDayCalculator;
        var slaService = new DualDeptSlaService(db, clock);
        return await slaService.SweepAsync(Actor, token);
    }, ct);
}
