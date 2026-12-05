using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Projects;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Supervisors.Abstractions;
using AIPMS.Application.Features.Supervisors.DTOs;
using AIPMS.Application.Features.Supervisors.Models;
using AIPMS.Domain.Supervisors;
using AIPMS.Application.Features.Notifications.Events;
using MediatR;

namespace AIPMS.Application.Features.Supervisors.Services;

public sealed class SupervisorRequestWorkflow(ISupervisorRequestRepository repository,
    ISupervisorCandidateRepository candidates, ISupervisorProfileRepository profiles,
    SupervisorAccessService access, IProjectAccessService projectAccess, IAuditTrail audit, TimeProvider clock,
    IPublisher events)
{
    public Task<SupervisorRequestDto> SendAsync(long projectId, long profileId, string? message,
        string assignmentType, long? majorId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await access.EnsureCanReadAsync(token);
            await RequireLeaderAsync(actor, projectId, token);
            if (assignmentType is not ("PRIMARY" or "DISCIPLINE_MENTOR")
                || (assignmentType == "PRIMARY" ? majorId is not null : majorId is not > 0))
                throw new ConflictException("PRIMARY requires no majorId; DISCIPLINE_MENTOR requires a positive majorId.");
            await repository.LockSupervisorAndProjectAsync(profileId, projectId, token);
            var now = clock.GetUtcNow().UtcDateTime;
            await repository.ExpireOverdueAsync(now, token, projectId: projectId);
            var (_, policy) = await RequireEligibilityAsync(projectId, profileId, now, false, assignmentType == "PRIMARY", majorId, token);
            if (await repository.HasConflictingRoleAsync(projectId, profileId, assignmentType, token))
                throw new ConflictException(
                    assignmentType == "PRIMARY"
                        ? "Giảng viên này đang là Mentor chuyên ngành hoặc đã có lời mời Mentor chờ phản hồi trong đồ án này, không thể đồng thời mời làm GVHD chính."
                        : "Giảng viên này đang là GVHD chính hoặc đã có lời mời GVHD chính chờ phản hồi trong đồ án này, không thể đồng thời mời làm Mentor chuyên ngành.",
                    WorkflowErrorCodes.SupervisorRoleConflict);
            if (await repository.HasPendingAsync(projectId, profileId, token, assignmentType, majorId))
                throw new ConflictException("A pending request already exists for this project and supervisor.");
            var maxPending = policy.MaxPendingSupervisorRequestsPerSlot is >= 1 and <= 5 ? policy.MaxPendingSupervisorRequestsPerSlot : 2;
            var pendingCount = await repository.CountPendingForSlotAsync(projectId, assignmentType, majorId, token);
            if (pendingCount >= maxPending)
            {
                throw new ConflictException(
                    $"Maximum concurrent pending supervisor requests ({maxPending}) reached for this slot. Cancel an existing invitation or wait for a response.",
                    WorkflowErrorCodes.MaxPendingSupervisorRequestsReached);
            }
            var expiryDays = policy.SupervisorInvitationExpiryDays is >= 1 and <= 30 ? policy.SupervisorInvitationExpiryDays : 7;
            var request = await repository.CreateAsync(projectId, profileId, actor.UserId, message?.Trim(), now, token,
                assignmentType, majorId, expiryDays);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.SupervisorRequestSent,
                request.Id, actor.UserId, now), token);
            await AuditAsync("SUPERVISOR_REQUEST_SENT", actor.UserId, null, request, token);
            return request.ToDto();
        }, ct);

    public async Task<SupervisorRequestDto> CancelAsync(long requestId, CancellationToken ct)
    {
        await repository.ExpireOverdueAsync(clock.GetUtcNow().UtcDateTime, ct, requestId: requestId);
        return await repository.InTransactionAsync(async token =>
        {
            var actor = await access.EnsureCanReadAsync(token);
            await repository.LockRequestAsync(requestId, token);
            var request = await GetAsync(requestId, token);
            await RequireLeaderAsync(actor, request.ProjectId, token);
            if (request.Status == "CANCELLED") return request.ToDto();
            RequirePending(request);
            var now = clock.GetUtcNow().UtcDateTime;
            var result = await repository.RespondAsync(request.Id, "CANCELLED", null, now, token);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.SupervisorRequestCancelled,
                request.Id, actor.UserId, now), token);
            await AuditAsync("SUPERVISOR_REQUEST_CANCELLED", actor.UserId, request, result, token);
            return result.ToDto();
        }, ct);
    }

    public async Task<SupervisorRequestDto> RespondAsync(long requestId, bool accept, string? message, CancellationToken ct)
    {
        await repository.ExpireOverdueAsync(clock.GetUtcNow().UtcDateTime, ct, requestId: requestId);
        return await repository.InTransactionAsync(async token =>
        {
            var actor = await access.EnsureCanReadAsync(token);
            await repository.LockRequestAsync(requestId, token);
            var request = await GetAsync(requestId, token);
            if (actor.UserId != request.SupervisorUserId || !actor.HasActiveAcademicScope
                || !actor.Roles.Contains(AppRoles.Lecturer))
                throw new ForbiddenException("Only the requested lecturer can respond to this request.");

            var status = accept ? "ACCEPTED" : "REJECTED";
            // Replays return the existing decision, including after completion/end of assignment.
            if (request.Status == status)
            {
                if (accept && request.AssignmentId is null)
                    throw new ConflictException("The accepted request has no matching assignment.");
                return request.ToDto();
            }
            RequirePending(request);
            var now = clock.GetUtcNow().UtcDateTime;
            string? previousProjectStatus = null;
            if (accept)
            {
                await repository.LockSupervisorAndProjectAsync(request.SupervisorProfileId, request.ProjectId, token);
                now = clock.GetUtcNow().UtcDateTime;
                await repository.ExpireOverdueAsync(now, token, projectId: request.ProjectId);
                var (project, _) = await RequireEligibilityAsync(request.ProjectId, request.SupervisorProfileId, now,
                    true, request.AssignmentType == "PRIMARY", request.MajorId, token);
                if (await repository.HasActiveConflictingRoleAssignmentAsync(request.ProjectId, request.SupervisorProfileId, request.AssignmentType, token))
                    throw new ConflictException(
                        request.AssignmentType == "PRIMARY"
                            ? "Bạn đã đảm nhận vai trò Mentor chuyên ngành trong đồ án này nên không thể đồng thời nhận làm GVHD chính."
                            : "Bạn đã đảm nhận vai trò GVHD chính trong đồ án này nên không thể đồng thời nhận làm Mentor chuyên ngành.",
                        WorkflowErrorCodes.SupervisorRoleConflict);
                previousProjectStatus = project.Status;
                await repository.AssignAndActivateAsync(request, actor.UserId, now, token);
                IReadOnlyList<long>? primaryCoveredAfterAccept = request.AssignmentType == "PRIMARY"
                    ? (await candidates.GetProjectAsync(request.ProjectId, now, token))?.PrimaryCoveredMajorIds
                    : null;
                foreach (var other in (await repository.GetOtherPendingAsync(request.ProjectId, request.Id, token))
                    .Where(r => (r.AssignmentType == request.AssignmentType && r.MajorId == request.MajorId)
                        || (r.SupervisorProfileId == request.SupervisorProfileId && r.AssignmentType != request.AssignmentType)
                        || (request.AssignmentType == "PRIMARY"
                            && r.AssignmentType == "DISCIPLINE_MENTOR"
                            && r.MajorId.HasValue
                            && primaryCoveredAfterAccept is not null
                            && primaryCoveredAfterAccept.Contains(r.MajorId.Value))))
                {
                    var cancelled = await repository.RespondAsync(other.Id, "CANCELLED", null, now, token);
                    await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.SupervisorRequestCancelled,
                        other.Id, actor.UserId, now), token);
                    await AuditAsync("SUPERVISOR_REQUEST_CANCELLED", actor.UserId, other, cancelled, token, request.Id);
                }
            }
            var result = await repository.RespondAsync(request.Id, status, message?.Trim(), now, token);
            await events.Publish(new WorkflowNotificationEvent(accept ? WorkflowNotificationKind.SupervisorRequestAccepted
                : WorkflowNotificationKind.SupervisorRequestRejected, request.Id, actor.UserId, now), token);
            await AuditAsync(accept ? "SUPERVISOR_REQUEST_ACCEPTED" : "SUPERVISOR_REQUEST_REJECTED",
                actor.UserId, request, result, token);
            if (accept)
            {
                await audit.RecordAsync(new AuditEntry(actor.UserId, "SUPERVISOR_ASSIGNED", "SUPERVISOR_ASSIGNMENT",
                    result.AssignmentId, new Dictionary<string, object?> { ["requestId"] = request.Id,
                        ["projectId"] = request.ProjectId, ["supervisorProfileId"] = request.SupervisorProfileId }), token);
                if (request.AssignmentType == "PRIMARY" && previousProjectStatus is not ("DRAFT" or "REVISION_REQUIRED"))
                    await audit.RecordAsync(new AuditEntry(actor.UserId, "PROJECT_ACTIVATED", "PROJECT",
                        request.ProjectId, new Dictionary<string, object?> { ["requestId"] = request.Id,
                            ["assignmentId"] = result.AssignmentId, ["oldStatus"] = previousProjectStatus, ["newStatus"] = "ACTIVE" }), token);
            }
            return result.ToDto();
        }, ct);
    }

    public async Task<PagedResult<SupervisorRequestDto>> ListAsync(long? projectId, string? status,
        int page, int pageSize, CancellationToken ct)
    {
        var actor = await access.EnsureCanReadAsync(ct);
        if (projectId.HasValue)
        {
            if ((!actor.Roles.Contains(AppRoles.Admin) && !actor.HasActiveAcademicScope)
                || !await projectAccess.CanAccessAsync(actor.UserId, projectId.Value, ct))
                throw new ForbiddenException("You cannot view requests for this project.");
        }
        else if (!actor.Roles.Contains(AppRoles.Lecturer) || !actor.HasActiveAcademicScope)
            throw new ForbiddenException("Only lecturers can view their supervisor request inbox.");
        await repository.ExpireOverdueAsync(clock.GetUtcNow().UtcDateTime, ct, projectId: projectId);
        var result = await repository.SearchAsync(new(projectId, projectId.HasValue ? null : actor.UserId,
            status, page, pageSize), ct);
        return new(result.Items.Select(r => r.ToDto()).ToArray(), result.Page, result.PageSize, result.TotalCount);
    }

    private async Task RequireLeaderAsync(SupervisorAccount actor, long projectId, CancellationToken ct)
    {
        if (!actor.HasActiveAcademicScope || !actor.Roles.Contains(AppRoles.Student)
            || !await repository.IsTeamLeaderAsync(projectId, actor.UserId, ct))
            throw new ForbiddenException("Only the current student team leader can send or cancel supervisor requests.");
    }

    private async Task<(SupervisorCandidateProject Project, SupervisorSelectionPolicy Policy)> RequireEligibilityAsync(long projectId, long profileId, DateTime now,
        bool accepting, bool primary, long? majorId, CancellationToken ct)
    {
        var project = await candidates.GetProjectAsync(projectId, now, ct) ?? throw new NotFoundException("Project", projectId);
        // Keep a small compatibility window for projects that were approved
        // before D18 assignments were collected. A missing primary may still
        // be requested on ACTIVE; accepting it leaves the project ACTIVE.
        if (primary)
        {
            if (!SupervisorSelectionEligibility.CanRequestPrimary(project.Status, project.HasActiveAssignment, accepting)
                || !project.HasActiveSemester || project.DepartmentIds.Count == 0)
                throw new ConflictException("The project is not eligible for supervisor selection.");
        }
        else
        {
            if (!project.HasActiveSemester || project.DepartmentIds.Count == 0
                || project.Status is not ("DRAFT" or "REVISION_REQUIRED" or "ACTIVE"))
                throw new ConflictException("The project is not eligible for supervisor selection.");
            if (majorId is null || project.RequiredMajorIds is null || !project.RequiredMajorIds.Contains(majorId.Value))
                throw new ConflictException("The discipline mentor major must be required by the project.");
            if (!SupervisorSelectionEligibility.CanRequestMentor(project.Status, project.HasActiveAssignment, project.RequiredMajorIds, project.OccupiedMentorMajors, majorId))
                throw new ConflictException("The mentor slot is occupied or the project has no primary supervisor.");
        }
        var policies = await candidates.GetSelectionPoliciesAsync(project.AcademicSemesterId, now, ct, !primary);
        if (policies.Count != 1 || policies[0].MaxProjectsPerSupervisor is not > 0)
            throw new ConflictException("One active supervisor-selection period with a configured quota is required.");
        var profile = await profiles.GetAsync(profileId, ct) ?? throw new NotFoundException("SupervisorProfile", profileId);
        if (!profile.IsAvailable || !project.DepartmentIds.Contains(profile.DepartmentId))
            throw new ConflictException("The supervisor is unavailable or outside the project's academic scope.");
        if (!primary)
        {
            var major = project.MajorScopes?.SingleOrDefault(m => m.Id == majorId);
            if (major is null || major.DepartmentId != profile.DepartmentId
                || !profile.Expertise.Any(e => SupervisorExpertiseMatch.Matches(e.Name, major.Code, major.Name)))
                throw new ConflictException("A discipline mentor must belong to the major's department and have matching expertise.");
        }
        var workload = await repository.GetWorkloadAsync(profileId, project.AcademicSemesterId, ct, projectId);
        if (new SupervisorCapacity(workload.ProfileLimit, policies[0].MaxProjectsPerSupervisor!.Value,
                workload.ActiveProjects, workload.SemesterActiveProjects).RemainingSlots == 0)
            throw new ConflictException("The supervisor has reached the profile or semester capacity limit.", "SUPERVISOR_CAPACITY_FULL");
        return (project, policies[0]);
    }

    private async Task<SupervisorRequestModel> GetAsync(long id, CancellationToken ct) =>
        await repository.GetAsync(id, ct) ?? throw new NotFoundException("SupervisorRequest", id);

    private static void RequirePending(SupervisorRequestModel request)
    {
        if (request.Status != "PENDING") throw new ConflictException("The request has already been processed.");
    }

    private Task AuditAsync(string action, long actorId, SupervisorRequestModel? before,
        SupervisorRequestModel after, CancellationToken ct, long? acceptedRequestId = null) =>
        audit.RecordAsync(new AuditEntry(actorId, action, "SUPERVISOR_REQUEST", after.Id,
            new Dictionary<string, object?> { ["before"] = before?.ToDto(), ["after"] = after.ToDto(),
                ["acceptedRequestId"] = acceptedRequestId }), ct);
}
