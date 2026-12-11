using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Teams.Abstractions;
using AIPMS.Application.Features.Teams.Commands;
using AIPMS.Application.Features.Teams.DTOs;
using AIPMS.Application.Features.Teams.Models;
using AIPMS.Domain.Teams;
using AIPMS.Application.Features.Notifications.Events;
using MediatR;

namespace AIPMS.Application.Features.Teams.Services;

public sealed class TeamWorkflow(
    ITeamRepository repository, ITeamFormationPolicyProvider policies,
    ICurrentUser currentUser, IAuditTrail audit, TimeProvider clock, IPublisher events,
    ITeamRosterMutationGuard? rosterGuard = null)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private async Task<TeamParticipant> ActorAsync(CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
            throw new UnauthorizedException();
        if (!currentUser.Roles.Contains(AppRoles.Student))
            throw new ForbiddenException("Only students can use team membership operations.");
        return await repository.GetStudentAsync(currentUser.UserId.Value, ct)
            ?? throw new ForbiddenException("An active student account is required.");
    }

    private async Task<TeamSnapshot> TeamAsync(long id, CancellationToken ct) =>
        await repository.GetAsync(id, ct) ?? throw new NotFoundException("Team", id);

    private static void RequireMember(TeamSnapshot team, long actorId, bool leader = false)
    {
        if (!team.Members.Any(m => m.UserId == actorId && (!leader || m.IsLeader)))
            throw new ForbiddenException(leader
                ? "Only the current team leader can perform this action."
                : "Only active team members can view this team.");
    }

    public const string UnsupportedHybridPolicyMessage =
        "Interdisciplinary team formation requires Hybrid policy configuration (ProjectMode / PrimaryMajor / major quotas / department scope). Supply academicScope when creating the team or configure an existing editable team.";

    private static void EnsureFoundationPolicySupported(TeamFormationPolicy policy)
    {
        if (policy.MinDistinctMajors > 1)
            throw new ConflictException(UnsupportedHybridPolicyMessage);
    }

    private async Task<(TeamRegistrationWindow Window, TeamFormationPolicy Policy)> ContextAsync(
        long semesterId, CancellationToken ct, bool legacy = true)
    {
        var window = await repository.GetOpenWindowAsync(semesterId, Now, ct);
        if (window is null)
        {
            if (await repository.HasExpiredRegistrationWindowAsync(semesterId, Now, ct))
                throw new ConflictException("The registration window has closed (N1).", WorkflowErrorCodes.RegistrationWindowClosed);
            throw new ConflictException("No unambiguous active registration window exists in this semester.");
        }
        var policy = await policies.GetAsync(window.PeriodId, ct);
        if (policy is null || !policy.IsValid)
            throw new ConflictException("Team formation policy is not configured for this registration period (BE-12).");
        if (legacy) EnsureFoundationPolicySupported(policy);
        return (window, policy);
    }

    private async Task<(TeamRegistrationWindow Window, TeamFormationPolicy Policy)> MutableAsync(
        TeamSnapshot team, CancellationToken ct)
    {
        if (rosterGuard is not null)
        {
            rosterGuard.ValidateRosterMutable(team.Status, team.ProjectStatuses);
        }
        else if (team.Status is not ("FORMING" or "ELIGIBLE")
            || team.ProjectStatuses.Any(TeamRules.ProjectLocksRoster))
        {
            throw new ConflictException("The team roster is locked by team or project status.");
        }
        var result = await ContextAsync(team.SemesterId, ct, team.AcademicScope is null);
        if (team.AcademicScope is not null)
            await repository.ValidateAcademicScopeAsync(team.AcademicScope, result.Window.OrganizationId, ct);
        return result;
    }

    private static void RequireEligibleStudent(TeamParticipant student, long organizationId)
    {
        if (!student.IsEligibleStudent || student.MajorId is null || student.OrganizationId != organizationId)
            throw new ConflictException("The student must have an active academic profile in the semester's organization.");
    }

    private async Task RequireQualificationAsync(
        TeamParticipant student,
        long semesterId,
        TeamFormationPolicy policy,
        CancellationToken ct)
    {
        if (!policy.RequireStudentQualification) return;

        var qualification = await repository.GetQualificationEligibilityAsync(
            student.UserId, semesterId, Now, ct);
        if (!qualification.Required || !qualification.Eligible)
            throw new ConflictException(qualification.IssueCode
                ?? "The student's required project qualification is not verified.",
                qualification.IssueCode ?? "QUALIFICATION_REQUIRED");
    }

    private async Task RequireNoTeamAsync(long semesterId, long userId, CancellationToken ct)
    {
        if (await repository.GetCurrentTeamIdAsync(semesterId, userId, ct) is not null)
            throw new ConflictException("The student already belongs to an active team in this semester.", WorkflowErrorCodes.StudentAlreadyInTeam);
    }

    private async Task<TeamDto> MapAsync(TeamSnapshot team, CancellationToken ct)
    {
        var reasons = new List<string>();
        var window = await repository.GetOpenWindowAsync(team.SemesterId, Now, ct);
        var policy = window is null ? null : await policies.GetAsync(window.PeriodId, ct);
        if (window is null) reasons.Add("REGISTRATION_WINDOW_UNAVAILABLE");
        if (policy is null || !policy.IsValid) reasons.Add("TEAM_POLICY_UNCONFIGURED");
        if (team.AcademicScope is null && policy is not null && policy.MinDistinctMajors > 1) reasons.Add("UNSUPPORTED_HYBRID_POLICY");
        if (team.Status is not ("FORMING" or "ELIGIBLE")
            || team.ProjectStatuses.Any(TeamRules.ProjectLocksRoster)) reasons.Add("ROSTER_LOCKED");
        var locked = reasons.Count > 0;
        if (window is not null && !ProjectPeriodGovernancePolicy.Allows(window.AllowedProjectModes, team.AcademicScope?.ProjectMode ?? "SINGLE_MAJOR"))
            reasons.Add("PROJECT_MODE_NOT_ALLOWED_BY_PERIOD");
        if (window is not null && policy is { IsValid: true })
            reasons.AddRange(await EligibilityErrorsAsync(team, policy, window.OrganizationId, ct));
        var memberDtos = new List<TeamMemberDto>(team.Members.Count);
        foreach (var member in team.Members)
        {
            StudentQualificationEligibility? qualification = null;
            if (policy is { RequireStudentQualification: true })
                qualification = await repository.GetQualificationEligibilityAsync(
                    member.UserId, team.SemesterId, Now, ct);
            memberDtos.Add(member.ToDto(qualification));
        }

        return new TeamDto(team.Id, team.SemesterId, team.Code, team.Name, team.Description,
            team.Status, memberDtos,
            new TeamEligibilityDto(reasons.Count == 0, locked,
                window?.PeriodId, policy?.Version, reasons.Distinct().ToArray()), team.AcademicScope is null ? null : TeamAcademicScopeDto.FromScope(team.AcademicScope));
    }

    private async Task<TeamDto> SaveEligibilityAsync(long teamId, CancellationToken ct)
    {
        var team = await TeamAsync(teamId, ct);
        var (window, policy) = await MutableAsync(team, ct);
        var status = (await EligibilityErrorsAsync(team, policy, window.OrganizationId, ct)).Count == 0
            ? "ELIGIBLE" : "FORMING";
        await repository.UpdateAsync(team.Id, team.Name, team.Description, status, Now, ct);
        return await MapAsync(team with { Status = status }, ct);
    }

    private async Task<IReadOnlyList<string>> EligibilityErrorsAsync(
        TeamSnapshot team,
        TeamFormationPolicy policy,
        long organizationId,
        CancellationToken ct)
    {
        var errors = new List<string>(
            team.AcademicScope is null
                ? TeamRules.EligibilityErrors(team.Members, policy, organizationId)
                : HybridTeamRules.EligibilityErrors(team.Members, policy, organizationId, team.AcademicScope));

        if (policy.RequireStudentQualification)
        {
            foreach (var member in team.Members)
            {
                var qualification = await repository.GetQualificationEligibilityAsync(
                    member.UserId, team.SemesterId, Now, ct);
                if (!qualification.Required || !qualification.Eligible)
                    errors.Add(qualification.IssueCode ?? "QUALIFICATION_REQUIRED");
            }
        }

        return errors.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void RequireMode(TeamRegistrationWindow window, string mode)
    {
        if (!ProjectPeriodGovernancePolicy.Allows(window.AllowedProjectModes, mode))
            throw new ConflictException("PROJECT_MODE_NOT_ALLOWED_BY_PERIOD", WorkflowErrorCodes.ProjectModeNotAllowedByPeriod);
    }

    private async Task SaveScopeAsync(TeamSnapshot team, TeamAcademicScopeRequest request,
        TeamRegistrationWindow window, TeamFormationPolicy policy, CancellationToken ct)
    {
        var scope = request.ToScope();
        if (!string.IsNullOrWhiteSpace(scope.TrackCode))
        {
            var normalizedTrack = AcademicTrackCodes.Normalize(scope.TrackCode);
            if (normalizedTrack is null)
                throw new ConflictException($"Invalid TrackCode '{scope.TrackCode}'.", WorkflowErrorCodes.TrackModeMismatch);
            var expectedMode = normalizedTrack == AcademicTrackCodes.ItMkt ? "INTERDISCIPLINARY" : "SINGLE_MAJOR";
            if (!string.Equals(scope.ProjectMode, expectedMode, StringComparison.OrdinalIgnoreCase))
                throw new ConflictException(
                    $"TrackCode '{normalizedTrack}' requires ProjectMode '{expectedMode}', got '{scope.ProjectMode}'.",
                    WorkflowErrorCodes.TrackModeMismatch);
            scope = scope with { TrackCode = normalizedTrack };
        }
        RequireMode(window, scope.ProjectMode);
        var errors = HybridTeamRules.EligibilityErrors(team.Members, policy, window.OrganizationId, scope, false);
        if (errors.Count != 0) throw new ConflictException(string.Join(", ", errors), errors[0]);
        await repository.ValidateAcademicScopeAsync(scope, window.OrganizationId, ct);
        await repository.SetAcademicScopeAsync(team.Id, scope, request.ConcurrencyToken, ct);
    }

    public Task<TeamDto> SetScopeAsync(SetTeamAcademicScopeCommand request, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var team = await TeamAsync(request.TeamId, token);
            RequireMember(team, actor.UserId, true);
            if (team.Status is not ("FORMING" or "ELIGIBLE") || team.ProjectStatuses.Any(TeamRules.ProjectLocksRoster))
                throw new ConflictException("Academic scope is locked by team or project status.");
            var (window, policy) = await ContextAsync(team.SemesterId, token, false);
            await SaveScopeAsync(team, request.Scope, window, policy, token);
            var result = await SaveEligibilityAsync(team.Id, token);
            await AuditAsync("TEAM_ACADEMIC_SCOPE_UPDATED", team.Id, actor.UserId, null, token);
            return result;
        }, ct);

    private async Task AuditAsync(string action, long teamId, long actorId, long? subjectId,
        CancellationToken ct)
    {
        var team = await TeamAsync(teamId, ct);
        var window = await repository.GetOpenWindowAsync(team.SemesterId, Now, ct);
        var policy = window is null ? null : await policies.GetAsync(window.PeriodId, ct);
        await audit.RecordAsync(new AuditEntry(actorId, action, "TEAM", teamId,
            new Dictionary<string, object?>
            {
                ["subjectId"] = subjectId,
                ["academicSemesterId"] = team.SemesterId,
                ["registrationPeriodId"] = window?.PeriodId,
                ["policyVersion"] = policy?.Version,
                ["academicScope"] = team.AcademicScope,
                ["status"] = team.Status
            }), ct);
    }

    public async Task<TeamDto> GetAsync(long teamId, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
            throw new UnauthorizedException();
        var userId = currentUser.UserId.Value;
        var canView = await repository.CanUserViewTeamAsync(teamId, userId, Now, ct);
        if (!canView)
            throw new ForbiddenException("You are not authorized to view this team.");

        var team = await TeamAsync(teamId, ct);
        if (currentUser.Roles.Contains(AppRoles.Student) && !currentUser.Roles.Contains(AppRoles.Admin))
            RequireMember(team, userId);
        return await MapAsync(team, ct);
    }

    private static void RequireSameMajorAsLeader(
        TeamSnapshot team, TeamParticipant student, long organizationId, TeamFormationPolicy? policy = null)
    {
        if (team.AcademicScope is not null && policy is not null)
        {
            var members = team.Members.Any(m => m.UserId == student.UserId) ? team.Members : [.. team.Members, student];
            var errors = HybridTeamRules.EligibilityErrors(members, policy, organizationId, team.AcademicScope, false);
            if (errors.Count != 0)
            {
                if (errors.Any(e => e.Equals("MEMBER_MAJOR_NOT_ALLOWED", StringComparison.OrdinalIgnoreCase)))
                    throw new ConflictException(string.Join(", ", errors), WorkflowErrorCodes.MajorNotInTeamScope);
                if (errors.Any(e => e.Contains("MAX_MEMBERS", StringComparison.OrdinalIgnoreCase)
                    || e.Contains("QUOTA", StringComparison.OrdinalIgnoreCase)
                    || e.Equals("TOO_MANY_MEMBERS", StringComparison.OrdinalIgnoreCase)))
                    throw new ConflictException(string.Join(", ", errors), WorkflowErrorCodes.MajorQuotaFull);
                throw new ConflictException(string.Join(", ", errors), errors[0]);
            }
            return;
        }
        var leaders = team.Members.Where(m => m.IsLeader).ToArray();
        if (leaders.Length != 1)
            throw new ConflictException("The team must have exactly one active leader.");
        var leader = leaders[0];
        RequireEligibleStudent(leader, organizationId);
        if (policy is not null)
            EnsureFoundationPolicySupported(policy);
        if (!TeamRules.HasSameMajor(student, leader)
            || team.Members.Any(m => !TeamRules.HasSameMajor(m, leader)))
            throw new ConflictException("All team members must belong to the same major as the team leader.");
    }

    public async Task ValidateRegistrationAsync(long teamId, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        var team = await TeamAsync(teamId, ct);
        RequireMember(team, actor.UserId, true);
        var (window, policy) = await MutableAsync(team, ct);
        var reasons = await EligibilityErrorsAsync(team, policy, window.OrganizationId, ct);
        if (reasons.Count != 0)
            throw new ConflictException("The team is no longer eligible to register: " + string.Join(", ", reasons));

        // The stored status is a cache, not the source of truth for registration.
        if (team.Status != "ELIGIBLE")
        {
            await repository.UpdateAsync(team.Id, team.Name, team.Description, "ELIGIBLE", Now, ct);
            await AuditAsync("TEAM_ELIGIBILITY_REFRESHED", team.Id, actor.UserId, null, ct);
        }
    }

    public async Task<TeamDto?> CurrentAsync(long semesterId, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        var id = await repository.GetCurrentTeamIdAsync(semesterId, actor.UserId, ct);
        return id is null ? null : await MapAsync(await TeamAsync(id.Value, ct), ct);
    }

    public Task<TeamDto> CreateAsync(CreateTeamCommand request, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var (window, policy) = await ContextAsync(request.AcademicSemesterId, token, request.AcademicScope is null);
            RequireMode(window, request.AcademicScope?.ProjectMode ?? "SINGLE_MAJOR");
            RequireEligibleStudent(actor, window.OrganizationId);
            await RequireQualificationAsync(actor, request.AcademicSemesterId, policy, token);
            await RequireNoTeamAsync(request.AcademicSemesterId, actor.UserId, token);
            var now = Now;
            var id = await repository.CreateAsync(request.AcademicSemesterId,
                request.Code.Trim().ToUpperInvariant(), request.Name.Trim(),
                request.Description?.Trim(), actor.UserId, now, token);
            await repository.AddMemberAsync(id, request.AcademicSemesterId, actor.UserId, true, now, token);
            if (request.AcademicScope is not null)
                await SaveScopeAsync(await TeamAsync(id, token), request.AcademicScope, window, policy, token);
            var result = await SaveEligibilityAsync(id, token);
            await AuditAsync("TEAM_CREATED", id, actor.UserId, actor.UserId, token);
            return result;
        }, ct);

    public Task<TeamDto> UpdateAsync(UpdateTeamCommand request, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var team = await TeamAsync(request.TeamId, token);
            RequireMember(team, actor.UserId, true);
            await MutableAsync(team, token);
            await repository.UpdateAsync(team.Id, request.Name.Trim(), request.Description?.Trim(), team.Status, Now, token);
            var result = await SaveEligibilityAsync(team.Id, token);
            await AuditAsync("TEAM_UPDATED", team.Id, actor.UserId, null, token);
            return result;
        }, ct);

    public Task<TeamDto> RefreshAsync(long teamId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var team = await TeamAsync(teamId, token);
            RequireMember(team, actor.UserId, true);
            var result = await SaveEligibilityAsync(teamId, token);
            await AuditAsync("TEAM_ELIGIBILITY_REFRESHED", teamId, actor.UserId, null, token);
            return result;
        }, ct);

    public async Task<TeamInvitationCandidateScope> GetInvitationCandidateScopeAsync(long teamId, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        var team = await TeamAsync(teamId, ct);
        RequireMember(team, actor.UserId, true);
        var (window, policy) = await MutableAsync(team, ct);
        RequireEligibleStudent(actor, window.OrganizationId);
        await RequireQualificationAsync(actor, team.SemesterId, policy, ct);
        RequireSameMajorAsLeader(team, actor, window.OrganizationId, policy);
        if (team.Members.Count >= policy.MaxMembers)
            throw new ConflictException("The team has reached its member limit.");
        var allowedMajors = team.AcademicScope?.Requirements
            .Where(r => team.Members.Count(m => m.MajorId == r.MajorId) < r.MaxMembers).Select(r => r.MajorId).ToArray();
        return new(team.Id, team.SemesterId, actor.MajorId!.Value, window.OrganizationId, Now, allowedMajors,
            policy.RequireStudentQualification, policy.RequiredQualificationType,
            policy.RequireCertificate, policy.CheckQualificationExpiration);
    }

    public Task<TeamInvitationDto> InviteAsync(InviteTeamMemberCommand request, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var team = await TeamAsync(request.TeamId, token);
            RequireMember(team, actor.UserId, true);
            var (window, policy) = await MutableAsync(team, token);
            var invited = await repository.GetStudentAsync(request.InvitedUserId, token)
                ?? throw new NotFoundException("Student", request.InvitedUserId);
            RequireEligibleStudent(invited, window.OrganizationId);
            await RequireQualificationAsync(invited, team.SemesterId, policy, token);
            RequireSameMajorAsLeader(team, invited, window.OrganizationId, policy);
            await RequireNoTeamAsync(team.SemesterId, invited.UserId, token);
            if (team.Members.Count >= policy.MaxMembers)
                throw new ConflictException("The team has reached its member limit.");
            var pending = await repository.GetPendingInvitationAsync(team.Id, invited.UserId, token);
            var now = Now;
            if (pending is not null)
            {
                if (!TeamRules.IsInvitationExpired(pending.ExpiresAt, now))
                    throw new ConflictException("A pending invitation already exists.");
                await repository.RespondAsync(pending.Id, "EXPIRED", now, token);
            }
            var expiry = now.AddHours(policy.InvitationHours);
            if (expiry > window.EndAt) expiry = window.EndAt;
            var result = await repository.InviteAsync(team.Id, invited.UserId, actor.UserId,
                request.Message?.Trim(), expiry, now, token);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.TeamInvitationSent,
                result.Id, actor.UserId, now), token);
            await AuditAsync("TEAM_INVITED", team.Id, actor.UserId, invited.UserId, token);
            return result.ToDto();
        }, ct);

    public Task<TeamDto> AcceptAsync(long invitationId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var invitation = await OwnInvitationAsync(invitationId, actor.UserId, token);
            var team = await TeamAsync(invitation.TeamId, token);
            var (window, policy) = await MutableAsync(team, token);
            RequireEligibleStudent(actor, window.OrganizationId);
            await RequireQualificationAsync(actor, team.SemesterId, policy, token);
            RequireSameMajorAsLeader(team, actor, window.OrganizationId, policy);
            await RequireNoTeamAsync(team.SemesterId, actor.UserId, token);
            if (team.Members.Count >= policy.MaxMembers)
                throw new ConflictException("The team has reached its member limit.");
            var now = Now;
            await repository.AddMemberAsync(team.Id, team.SemesterId, actor.UserId, false, now, token);
            await repository.RespondAsync(invitation.Id, "ACCEPTED", now, token);
            var result = await SaveEligibilityAsync(team.Id, token);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.TeamInvitationAccepted,
                invitation.Id, actor.UserId, now), token);
            await AuditAsync("TEAM_INVITATION_ACCEPTED", team.Id, actor.UserId, invitation.Id, token);
            return result;
        }, ct);

    private async Task<TeamInvitationData> OwnInvitationAsync(long id, long actorId, CancellationToken ct)
    {
        var invitation = await repository.GetInvitationAsync(id, ct)
            ?? throw new NotFoundException("Team invitation", id);
        if (invitation.InvitedUserId != actorId)
            throw new ForbiddenException("Only the invitation recipient can respond.");
        if (invitation.Status != "PENDING" || TeamRules.IsInvitationExpired(invitation.ExpiresAt, Now))
            throw new ConflictException("The invitation is expired or has already been processed.");
        return invitation;
    }

    public Task<bool> RejectAsync(long invitationId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var invitation = await OwnInvitationAsync(invitationId, actor.UserId, token);
            var now = Now;
            await repository.RespondAsync(invitation.Id, "REJECTED", now, token);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.TeamInvitationRejected,
                invitation.Id, actor.UserId, now), token);
            await AuditAsync("TEAM_INVITATION_REJECTED", invitation.TeamId, actor.UserId, invitation.Id, token);
            return true;
        }, ct);

    public Task<bool> CancelAsync(long invitationId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var invitation = await repository.GetInvitationAsync(invitationId, token)
                ?? throw new NotFoundException("Team invitation", invitationId);
            RequireMember(await TeamAsync(invitation.TeamId, token), actor.UserId, true);
            if (invitation.Status != "PENDING" || TeamRules.IsInvitationExpired(invitation.ExpiresAt, Now))
                throw new ConflictException("The invitation is expired or has already been processed.");
            var now = Now;
            await repository.RespondAsync(invitationId, "CANCELLED", now, token);
            await events.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.TeamInvitationCancelled,
                invitationId, actor.UserId, now), token);
            await AuditAsync("TEAM_INVITATION_CANCELLED", invitation.TeamId, actor.UserId, invitationId, token);
            return true;
        }, ct);

    public Task<bool> RemoveAsync(long teamId, long? memberId, CancellationToken ct) =>
        repository.InTransactionAsync(async token =>
        {
            var actor = await ActorAsync(token);
            var team = await TeamAsync(teamId, token);
            var targetId = memberId ?? actor.UserId;
            RequireMember(team, actor.UserId, targetId != actor.UserId);
            await MutableAsync(team, token);
            var member = team.Members.SingleOrDefault(m => m.UserId == targetId)
                ?? throw new NotFoundException("Team member", targetId);
            if (member.IsLeader)
                throw new ConflictException("The leader must transfer leadership before leaving.");
            await repository.RemoveMemberAsync(teamId, targetId, Now, token);
            await SaveEligibilityAsync(teamId, token);
            await AuditAsync(targetId == actor.UserId ? "TEAM_LEFT" : "TEAM_MEMBER_REMOVED",
                teamId, actor.UserId, targetId, token);
            return true;
        }, ct);

    public Task<TeamDto> TransferAsync(TransferTeamLeaderCommand request, CancellationToken ct) =>
        repository.InTransactionAsync(token => TransferWithinTransactionAsync(request, token), ct);

    internal async Task<TeamDto> TransferWithinTransactionAsync(TransferTeamLeaderCommand request, CancellationToken token)
    {
        var actor = await ActorAsync(token);
        var team = await TeamAsync(request.TeamId, token);
        RequireMember(team, actor.UserId, true);
        if (team.ProjectStatuses.Count != 0)
            throw new ConflictException("A project team must request mentor approval to change its leader.");
        var (window, policy) = await MutableAsync(team, token);
        var member = team.Members.SingleOrDefault(m => m.UserId == request.NewLeaderUserId)
            ?? throw new ConflictException("The new leader must be an active member of this team.");
        RequireEligibleStudent(member, window.OrganizationId);
        // Direct (pre-project) handover is still a command boundary. Do not trust
        // eligibility calculated when the member joined the team.
        await RequireQualificationAsync(member, team.SemesterId, policy, token);
        RequireSameMajorAsLeader(team, member, window.OrganizationId, policy);
        if (member.UserId == actor.UserId)
            throw new ConflictException("This student is already the leader.");
        await repository.TransferLeaderAsync(team.Id, actor.UserId, member.UserId, Now, token);
        var result = await SaveEligibilityAsync(team.Id, token);
        await AuditAsync("TEAM_LEADER_TRANSFERRED", team.Id, actor.UserId, member.UserId, token);
        return result;
    }

    public async Task<PagedResult<TeamInvitationDto>> InvitationsAsync(
        long? teamId, int page, int pageSize, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (teamId is not null) RequireMember(await TeamAsync(teamId.Value, ct), actor.UserId, true);
        var result = await repository.GetInvitationsAsync(actor.UserId, teamId, page, pageSize, ct);
        var now = Now;
        var items = result.Items.Select(i =>
            (i.Status == "PENDING" && TeamRules.IsInvitationExpired(i.ExpiresAt, now)
                ? i with { Status = "EXPIRED" } : i).ToDto()).ToArray();
        return new PagedResult<TeamInvitationDto>(items, result.Page, result.PageSize, result.TotalCount);
    }
}
