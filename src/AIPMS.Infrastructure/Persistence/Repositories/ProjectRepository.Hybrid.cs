using System.Data;
using System.Text.Json;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.Teams.DTOs;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Threading.Tasks;

namespace AIPMS.Infrastructure.Persistence.Repositories;

public sealed partial class ProjectRepository
{
    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        if (context.Database.CurrentTransaction is not null) return await action(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var result = await action(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (Exception exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            context.ChangeTracker.Clear();
            for (var cause = exception; cause is not null; cause = cause.InnerException)
                if (cause is DbUpdateConcurrencyException or SqlException { Number: 1205 or 2601 or 2627 })
                    throw new ConflictException("Project changed concurrently. Refresh and retry.");
            throw;
        }
    }

    private async Task<TeamAcademicScope?> GetTeamScopeAsync(long teamId, CancellationToken ct) =>
        (await context.Set<TeamAcademicConfiguration>().AsNoTracking().Include(c => c.Requirements)
            .SingleOrDefaultAsync(c => c.TeamId == teamId, ct))?.ToScope();

    private async Task<Project> LockProjectAsync(long projectId, CancellationToken ct)
    {
        var teamId = await context.Projects.Where(p => p.Id == projectId).Select(p => (long?)p.TeamId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);
        await context.Teams.FromSqlInterpolated($"SELECT * FROM dbo.teams WITH (UPDLOCK, HOLDLOCK) WHERE id = {teamId}").SingleAsync(ct);
        return await context.Projects.FromSqlInterpolated($"SELECT * FROM dbo.projects WITH (UPDLOCK, HOLDLOCK) WHERE id = {projectId}").SingleAsync(ct);
    }

    public async System.Threading.Tasks.Task LockProjectAndTopicAsync(long projectId, long topicId, CancellationToken ct)
    {
        var teamId = await context.Projects.Where(p => p.Id == projectId).Select(p => (long?)p.TeamId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);
        await context.Teams.FromSqlInterpolated($"SELECT * FROM dbo.teams WITH (UPDLOCK, HOLDLOCK) WHERE id = {teamId}").SingleAsync(ct);
        await context.Projects.FromSqlInterpolated($"SELECT * FROM dbo.projects WITH (UPDLOCK, HOLDLOCK) WHERE id = {projectId}").SingleAsync(ct);
        await context.TeamMembers.FromSqlInterpolated($"SELECT * FROM dbo.team_members WITH (UPDLOCK, HOLDLOCK) WHERE team_id = {teamId}").AsNoTracking().ToListAsync(ct);
        await context.Set<ProjectTopic>().FromSqlInterpolated($"SELECT * FROM dbo.project_topics WITH (UPDLOCK, HOLDLOCK) WHERE id = {topicId}").AsNoTracking().SingleOrDefaultAsync(ct);
    }

    private async System.Threading.Tasks.Task ValidateProjectMajorsAsync(long teamId, IReadOnlyList<long> majorIds, CancellationToken ct)
    {
        var scope = await GetTeamScopeAsync(teamId, ct);
        if (scope is not null && !majorIds.Order().SequenceEqual(scope.Requirements.Select(r => r.MajorId).Order()))
            throw new ConflictException("Project required majors must match the team's academic scope. Update the scope and proposal together before submitting.");
    }

    private async Task<ProjectPeriod?> ValidateGovernanceAsync(long teamId, IReadOnlyList<long> majorIds,
        string source, CancellationToken ct)
    {
        var semesterId = await context.Teams.Where(t => t.Id == teamId).Select(t => t.AcademicSemesterId).SingleAsync(ct);
        var window = await new TeamRepository(context).GetOpenWindowAsync(semesterId, Now, ct);
        // Registration guards retain their existing missing-window behavior for legacy repository callers.
        if (window is null) return null;
        var mode = (await GetTeamScopeAsync(teamId, ct))?.ProjectMode
            ?? (majorIds.Distinct().Count() > 1 ? "INTERDISCIPLINARY" : "SINGLE_MAJOR");
        if (!ProjectPeriodGovernancePolicy.Allows(window.AllowedProjectModes, mode))
            throw new ConflictException("PROJECT_MODE_NOT_ALLOWED_BY_PERIOD");
        if (!ProjectPeriodGovernancePolicy.Allows(window.AllowedProposalSources, source))
            throw new ConflictException("PROPOSAL_SOURCE_NOT_ALLOWED_BY_PERIOD");
        return await context.ProjectPeriods.SingleAsync(p => p.Id == window.PeriodId, ct);
    }

    private async System.Threading.Tasks.Task CaptureRegistrationAsync(Project project, long actorId, DateTime now, CancellationToken ct)
    {
        var projectRequirements = await ReadProjectRequirementsAsync(project.Id, ct);
        if (projectRequirements.Count > 0)
        {
            var members = await context.TeamMembers.Where(x => x.TeamId == project.TeamId && x.LeftAt == null)
                .Select(x => x.User.MajorId).ToListAsync(ct);
            var proposalMajorIds = await context.ProjectMajors.Where(x => x.ProjectId == project.Id).Select(x => x.MajorId).ToListAsync(ct);
            if (members.Any(m => projectRequirements.All(r => r.MajorId != m)) || projectRequirements.Any(r => !proposalMajorIds.Contains(r.MajorId)
                || members.Count(m => m == r.MajorId) < r.MinMembers || members.Count(m => m == r.MajorId) > r.MaxMembers))
                throw new ConflictException("Project major quotas are not satisfied by the active roster and proposal scope.");
        }
        if (await context.TeamMembers.AnyAsync(m => m.TeamId == project.TeamId && m.LeftAt == null
            && (m.User.AcademicProfileStatus != "VERIFIED" || m.User.Status != "ACTIVE"), ct))
            throw new ConflictException("Every active team member must have a verified academic profile before submission.");
        var projectMajorIds = await context.ProjectMajors.Where(m => m.ProjectId == project.Id).Select(m => m.MajorId).ToArrayAsync(ct);
        await ValidateGovernanceAsync(project.TeamId, projectMajorIds, project.ProposalSource, ct);
        var scope = await GetTeamScopeAsync(project.TeamId, ct);
        if (scope is null)
        {
            await CaptureLegacyRegistrationAsync(project, actorId, now, projectMajorIds, ct);
            return;
        }
        var teams = new TeamRepository(context);
        var team = await teams.GetAsync(project.TeamId, ct) ?? throw new NotFoundException("Team", project.TeamId);
        var window = await teams.GetOpenWindowAsync(team.SemesterId, now, ct);
        long resolvedPeriodId;
        long resolvedOrgId;
        if (window is not null)
        {
            resolvedPeriodId = window.PeriodId;
            resolvedOrgId = window.OrganizationId;
        }
        else if (string.Equals(project.Status, "REVISION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            // E2E-13: Allow REVISION_REQUIRED resubmission during active PROJECT_REVIEW using original registration period snapshot.
            var priorSnap = await context.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => s.ProjectId == project.Id)
                .OrderByDescending(s => s.Id)
                .Select(s => new { s.ProjectPeriodId })
                .FirstOrDefaultAsync(ct);
            var reviewOpen = priorSnap is not null && await context.ProjectPeriods.AsNoTracking().AnyAsync(pp =>
                pp.AcademicSemesterId == team.SemesterId
                && pp.PeriodType == "PROJECT_REVIEW"
                && pp.Status == "ACTIVE"
                && pp.StartAt <= now
                && pp.EndAt > now, ct);
            if (!reviewOpen || priorSnap is null)
                throw new ConflictException("Registration window is unavailable.", WorkflowErrorCodes.RegistrationWindowClosed);
            resolvedPeriodId = priorSnap.ProjectPeriodId;
            resolvedOrgId = await context.AcademicSemesters.AsNoTracking()
                .Where(s => s.Id == team.SemesterId)
                .Select(s => s.OrganizationId)
                .SingleAsync(ct);
        }
        else
        {
            throw new ConflictException("Registration window is unavailable.", WorkflowErrorCodes.RegistrationWindowClosed);
        }
        var period = await context.ProjectPeriods.SingleAsync(p => p.Id == resolvedPeriodId, ct);
        if (period.MinTeamSize is null && period.MaxTeamSize is null) throw new ConflictException("Team policy is not configured.");
        var min = period.MinTeamSize ?? 3; var max = period.MaxTeamSize ?? 5; var distinct = period.MinDistinctMajors ?? 1;
        var policy = new TeamFormationPolicy(min, max, 24, $"v-{period.Id}-{min}-{max}-{distinct}-g{period.PolicyVersion}", distinct);
        var errors = HybridTeamRules.EligibilityErrors(team.Members, policy, resolvedOrgId, scope);
        if (errors.Count != 0) throw new ConflictException(string.Join(", ", errors));
        await teams.ValidateAcademicScopeAsync(scope, resolvedOrgId, ct);
        if (scope.TrackCode == AcademicTrackCodes.ItMkt)
        {
            // E2E-10 (POL-05): Require explicit INT-* declaration (no silent published-blueprint bypass).
            var hasIntOutput = scope.HasIntegrationDeliverable
                || !string.IsNullOrWhiteSpace(project.IntegrationDeliverableSummary)
                || (!string.IsNullOrWhiteSpace(project.ExpectedOutput)
                    && project.ExpectedOutput.Contains("INT-", StringComparison.OrdinalIgnoreCase))
                || await context.ProjectTags.AnyAsync(pt => pt.ProjectId == project.Id
                    && pt.Tag.Name.StartsWith("INT-"), ct);
            if (!hasIntOutput && string.Equals(project.ProposalSource, "PUBLISHED_TOPIC", StringComparison.OrdinalIgnoreCase) && project.TopicId.HasValue)
            {
                var topicOutput = await context.Set<ProjectTopic>().AsNoTracking()
                    .Where(t => t.Id == project.TopicId.Value)
                    .Select(t => new { t.ExpectedOutput, t.Description })
                    .SingleOrDefaultAsync(ct);
                if (topicOutput is not null && (
                    (topicOutput.ExpectedOutput?.Contains("INT-", StringComparison.OrdinalIgnoreCase) ?? false)
                    || (topicOutput.Description?.Contains("INT-", StringComparison.OrdinalIgnoreCase) ?? false)))
                {
                    hasIntOutput = true;
                    if (string.IsNullOrWhiteSpace(project.IntegrationDeliverableSummary))
                        project.IntegrationDeliverableSummary = "INT-01: Sản phẩm tích hợp liên ngành IT × MKT (theo đề tài Bộ môn công bố)";
                }
            }
            if (!hasIntOutput)
                throw new AIPMS.Domain.Exceptions.DomainException(
                    "IT_MKT interdisciplinary proposals require at least one declared integration deliverable (INT-*) per POL-05.",
                    WorkflowErrorCodes.IntegrationDeliverableRequired);
        }
        if (!string.IsNullOrWhiteSpace(scope.TrackCode))
            project.TrackCode = scope.TrackCode;
        if (string.IsNullOrWhiteSpace(project.MktAttributionLimits) && !string.IsNullOrWhiteSpace(scope.MktAttributionLimitsNote))
            project.MktAttributionLimits = scope.MktAttributionLimitsNote;
        // BUG-12 (POL-04): Enforce Marketing attribution limits declaration for BOTH MKT_ONLY and IT_MKT tracks.
        if ((string.Equals(scope.TrackCode, AcademicTrackCodes.MktOnly, StringComparison.OrdinalIgnoreCase)
             || string.Equals(scope.TrackCode, AcademicTrackCodes.ItMkt, StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(project.MktAttributionLimits))
        {
            throw new AIPMS.Domain.Exceptions.DomainException(
                "Đề tài có chuyên ngành Marketing (MKT_ONLY hoặc IT_MKT) bắt buộc khai báo giải trình giới hạn quy kết và phạm vi đo lường trước khi gửi duyệt (POL-04).",
                WorkflowErrorCodes.AttributionLimitsRequired);
        }
        var majors = await context.ProjectMajors.Where(m => m.ProjectId == project.Id).Select(m => m.MajorId).ToArrayAsync(ct);
        await ValidateProjectMajorsAsync(project.TeamId, majors, ct);
        var requiredIds = scope.Requirements.Select(r => r.MajorId).ToArray();
        var departments = await context.Majors.Where(m => requiredIds.Contains(m.Id)).Select(m => m.DepartmentId).Distinct().OrderBy(id => id).ToArrayAsync(ct);
        var evidence = new RegistrationEvidence(TeamAcademicScopeDto.FromScope(scope), new(min, max, distinct, policy.Version),
            resolvedOrgId, period.StartAt, period.EndAt,
            team.Members.Select(m => new RegisteredMemberDto(m.UserId, m.FullName, m.MajorId!.Value, m.IsLeader)).ToArray(), departments,
            period.PolicyVersion, period.AllowedProjectModes, period.AllowedProposalSources, project.ProposalSource,
            await context.Majors.Where(m => requiredIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.DepartmentId, ct),
            await ReadProposalSnapshotAsync(project, ct), projectRequirements, await ReadResponsibilitiesAsync(project.TeamId, ct));
        context.Add(new ProjectRegistrationSnapshot
        {
            ProjectId = project.Id, ProjectPeriodId = period.Id, SubmittedBy = actorId, SubmittedAt = now,
            LeadDepartmentId = scope.LeadDepartmentId,
            SnapshotJson = JsonSerializer.Serialize(evidence),
            Decisions = scope.ProjectMode == "INTERDISCIPLINARY"
                ? departments.Select(id => new ProjectDepartmentDecision { DepartmentId = id }).ToList() : []
        });
        await CapturePolicyReferenceAsync(project.Id, now, ct);
    }

    private async System.Threading.Tasks.Task CaptureLegacyRegistrationAsync(Project project, long actorId, DateTime now,
        IReadOnlyList<long> majorIds, CancellationToken ct)
    {
        var semesterId = await context.Teams.Where(t => t.Id == project.TeamId).Select(t => t.AcademicSemesterId).SingleAsync(ct);
        var window = await new TeamRepository(context).GetOpenWindowAsync(semesterId, now, ct);
        if (window is null) return; // Older repository callers retain the registration guard's window contract.
        var period = await context.ProjectPeriods.SingleAsync(p => p.Id == window.PeriodId, ct);
        var departments = await context.Majors.Where(m => majorIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.DepartmentId, ct);
        var departmentIds = departments.Values.Distinct().ToArray();
        if (departmentIds.Length != 1)
            throw new ConflictException("Configure a lead department and academic scope before submitting a multi-department proposal.");
        var members = await context.TeamMembers.Where(m => m.TeamId == project.TeamId && m.LeftAt == null && m.User.MajorId != null)
            .Select(m => new RegisteredMemberDto(m.UserId, m.User.FullName, m.User.MajorId!.Value, m.IsLeader)).ToListAsync(ct);
        var mode = majorIds.Count > 1 ? "INTERDISCIPLINARY" : "SINGLE_MAJOR";
        var max = period.MaxTeamSize ?? 5;
        var scope = new TeamAcademicScopeDto(mode, mode == "SINGLE_MAJOR" ? majorIds.Single() : null,
            departmentIds[0], majorIds.Select(id => new MajorRequirementDto(id, 0, max, "Legacy project major")).ToArray(), Guid.Empty);
        var evidence = new RegistrationEvidence(scope, new(period.MinTeamSize ?? 3, max, period.MinDistinctMajors ?? 1,
                $"v-{period.Id}-{period.MinTeamSize ?? 3}-{max}-{period.MinDistinctMajors ?? 1}-g{period.PolicyVersion}"),
            window.OrganizationId, period.StartAt, period.EndAt, members, departmentIds,
            period.PolicyVersion, period.AllowedProjectModes, period.AllowedProposalSources, project.ProposalSource, departments,
            await ReadProposalSnapshotAsync(project, ct), await ReadProjectRequirementsAsync(project.Id, ct), await ReadResponsibilitiesAsync(project.TeamId, ct));
        context.Add(new ProjectRegistrationSnapshot { ProjectId = project.Id, ProjectPeriodId = period.Id,
            SubmittedBy = actorId, SubmittedAt = now, LeadDepartmentId = departmentIds[0], SnapshotJson = JsonSerializer.Serialize(evidence) });
        await CapturePolicyReferenceAsync(project.Id, now, ct);
    }

    private async System.Threading.Tasks.Task CapturePolicyReferenceAsync(long projectId, DateTime now, CancellationToken ct)
    {
        var snapshot = context.ChangeTracker.Entries<ProjectRegistrationSnapshot>().Single(e => e.State == EntityState.Added && e.Entity.ProjectId == projectId).Entity;
        await context.SaveChangesAsync(ct);
        await AIPMS.Infrastructure.Services.Projects.PolicyVersions.CaptureAsync(context, snapshot.ProjectPeriodId, "PROJECT_SUBMISSION", snapshot.Id, now, ct);
    }

    private Task<ProjectRegistrationSnapshot?> LatestRegistrationAsync(long projectId, CancellationToken ct) =>
        context.Set<ProjectRegistrationSnapshot>().Include(s => s.Decisions)
            .Where(s => s.ProjectId == projectId).OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);

    private async Task<IReadOnlyList<ProjectMajorRequirementDto>> ReadProjectRequirementsAsync(long projectId, CancellationToken ct) =>
        await context.ProjectMajorRequirements.AsNoTracking().Where(x => x.ProjectId == projectId).OrderBy(x => x.MajorId)
            .Select(x => new ProjectMajorRequirementDto(x.Id, x.MajorId, x.MinMembers, x.MaxMembers, x.Responsibility,
                x.ConcurrencyToken.ToString("N"))).ToArrayAsync(ct);

    private async Task<ProjectProposalSnapshotDto> ReadProposalSnapshotAsync(Project project, CancellationToken ct)
    {
        var dto = (await GetByIdAsync(project.Id, ct))!;
        return new(project.Title, project.Description, project.ProblemStatement, project.Objectives, project.ExpectedOutput,
            project.ProposalSource, project.TopicId, dto.Majors.Select(x => x.MajorId).Order().ToArray(), dto.Tags,
            project.IntegrationDeliverableSummary, project.MktAttributionLimits);
    }

    private async Task<IReadOnlyList<AIPMS.Application.Features.Disciplines.DTOs.ResponsibilityDto>> ReadResponsibilitiesAsync(long teamId, CancellationToken ct) =>
        await context.TeamMajorResponsibilities.AsNoTracking().Where(x => x.TeamId == teamId).OrderBy(x => x.MajorId).ThenBy(x => x.SortOrder)
            .Select(x => new AIPMS.Application.Features.Disciplines.DTOs.ResponsibilityDto(x.Id, x.MajorId, x.Content, x.SortOrder, x.ConcurrencyToken.ToString("N"))).ToArrayAsync(ct);

    private IQueryable<long> DepartmentProjectIds(long? departmentId)
    {
        var snapshots = context.Set<ProjectRegistrationSnapshot>();
        var latest = snapshots.Where(s => !snapshots.Any(newer => newer.ProjectId == s.ProjectId && newer.Id > s.Id));
        return context.Projects.Where(p =>
            ((p.Status == "DRAFT" || p.Status == "REVISION_REQUIRED" || !latest.Any(s => s.ProjectId == p.Id))
                && p.ProjectMajors.Any(m => m.Major.DepartmentId == departmentId))
            || (p.Status != "DRAFT" && p.Status != "REVISION_REQUIRED" && latest.Any(s => s.ProjectId == p.Id
                && (s.LeadDepartmentId == departmentId || s.Decisions.Any(d => d.DepartmentId == departmentId)))))
            .Select(p => p.Id);
    }

    public async Task<ProjectAcademicReviewDto> GetAcademicReviewAsync(long projectId, CancellationToken ct)
    {
        var project = await context.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        var snapshot = await LatestRegistrationAsync(projectId, ct);
        var rounds = await context.Set<ProjectRegistrationSnapshot>().AsNoTracking().Include(s => s.Decisions)
            .Where(s => s.ProjectId == projectId).OrderByDescending(s => s.Id).ToListAsync(ct);
        var deciderIds = (snapshot?.Decisions ?? Enumerable.Empty<ProjectDepartmentDecision>())
            .Concat(rounds.SelectMany(r => r.Decisions))
            .Where(d => d.DecidedBy.HasValue).Select(d => d.DecidedBy!.Value).Distinct().ToArray();
        var deciderNames = deciderIds.Length == 0 ? new Dictionary<long, string>()
            : await context.Users.AsNoTracking().Where(u => deciderIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var evidence = snapshot is null ? null : Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson);
        var dto = snapshot is null || evidence is null ? null : new RegistrationSnapshotDto(snapshot.Id, snapshot.ProjectPeriodId,
            snapshot.SubmittedBy, snapshot.SubmittedAt, evidence,
            snapshot.Decisions.OrderBy(d => d.DepartmentId).Select(d => new DepartmentDecisionDto(d.DepartmentId,
                d.Decision, d.DecidedBy, d.DecidedAt, d.Reason,
                d.DecidedBy.HasValue ? deciderNames.GetValueOrDefault(d.DecidedBy.Value) : null)).ToArray(),
            "FROZEN_REGISTRATION_SNAPSHOT",
            snapshot.IsLeadOverride, snapshot.OverrideReason, snapshot.OverriddenBy, snapshot.OverriddenAt, snapshot.ConsolidatedRevisionNotes);
        var scope = await GetTeamScopeAsync(project.TeamId, ct);
        var effectiveScope = project.Status is not ("DRAFT" or "REVISION_REQUIRED")
            ? dto?.Evidence?.Scope : scope is null ? null : TeamAcademicScopeDto.FromScope(scope);
        var history = rounds.Select(s => new RegistrationSnapshotDto(s.Id, s.ProjectPeriodId, s.SubmittedBy,
            s.SubmittedAt, Services.Projects.ProjectAcademicScopeReader.ReadHistoricalEvidence(s.SnapshotJson),
            s.Decisions.OrderBy(d => d.DepartmentId).Select(d => new DepartmentDecisionDto(d.DepartmentId,
                d.Decision, d.DecidedBy, d.DecidedAt, d.Reason,
                d.DecidedBy.HasValue ? deciderNames.GetValueOrDefault(d.DecidedBy.Value) : null)).ToArray(),
            Services.Projects.ProjectAcademicScopeReader.ParseEvidence(s.SnapshotJson) is null
                ? "UNKNOWN" : "FROZEN_REGISTRATION_SNAPSHOT",
            s.IsLeadOverride, s.OverrideReason, s.OverriddenBy, s.OverriddenAt, s.ConsolidatedRevisionNotes)).ToArray();

        var elapsedWorkingDays = 0;
        var slaState = "ON_TIME";
        var canLeadOverride = false;
        string? consolidatedNotes = snapshot?.ConsolidatedRevisionNotes;
        if (snapshot is not null && evidence is not null)
        {
            var submittedOffset = new DateTimeOffset(DateTime.SpecifyKind(snapshot.SubmittedAt, DateTimeKind.Utc));
            var nowOffset = new DateTimeOffset(DateTime.SpecifyKind(Now, DateTimeKind.Utc));
            elapsedWorkingDays = workingDayCalculator is not null
                ? workingDayCalculator.CountElapsedWorkingDays(submittedOffset, nowOffset, snapshot.ProjectPeriodId)
                : AIPMS.Application.Features.Semesters.WorkingDayMath.CountElapsedWorkingDays(submittedOffset, nowOffset, 62, []);
            var hasPending = snapshot.Decisions.Any(d => d.Decision == "PENDING");
            if (project.Status is "SUBMITTED" or "UNDER_REVIEW" && hasPending)
            {
                if (elapsedWorkingDays >= 3) slaState = "ESCALATED_3WD";
                else if (elapsedWorkingDays >= 2) slaState = "REMINDER_2WD";
            }
            var participatingDecisions = snapshot.Decisions
                .Where(d => d.DepartmentId != evidence.Scope.LeadDepartmentId)
                .ToArray();
            var hasDisagreement = participatingDecisions.Any(d => d.Decision is "REVISION_REQUIRED" or "REJECTED");
            var hasPendingParticipating = participatingDecisions.Any(d => d.Decision == "PENDING");
            canLeadOverride = project.Status == "UNDER_REVIEW"
                && evidence.Scope.ProjectMode == "INTERDISCIPLINARY"
                && ((hasPendingParticipating && elapsedWorkingDays >= 3) || hasDisagreement);

            if (string.IsNullOrWhiteSpace(consolidatedNotes))
            {
                var notesWithReason = snapshot.Decisions
                    .Where(d => d.Decision is "REVISION_REQUIRED" or "REJECTED" && !string.IsNullOrWhiteSpace(d.Reason))
                    .ToArray();
                if (notesWithReason.Length > 0)
                {
                    var dIds = notesWithReason.Select(d => d.DepartmentId).Distinct().ToArray();
                    var deptNames = await context.Departments.AsNoTracking()
                        .Where(d => dIds.Contains(d.Id))
                        .ToDictionaryAsync(d => d.Id, d => d.Name, ct);
                    consolidatedNotes = string.Join(" | ", notesWithReason.Select(d =>
                        $"[{deptNames.GetValueOrDefault(d.DepartmentId, $"Khoa #{d.DepartmentId}")}] {d.Reason!.Trim()}"));
                }
            }
        }

        return new(Convert.ToBase64String(project.RowVersion), effectiveScope, dto, history,
            consolidatedNotes, elapsedWorkingDays, slaState, canLeadOverride);
    }

    private async Task<long> RequireAcademicReviewerAsync(long actorId, CancellationToken ct)
    {
        var departmentId = await context.Users.Where(u => u.Id == actorId && u.Status == "ACTIVE"
                && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF") && u.Department != null
                && u.Department.IsActive && u.Department.Organization.IsActive)
            .Select(u => u.DepartmentId).SingleOrDefaultAsync(ct);
        return departmentId ?? throw new ForbiddenException("An active department staff assignment is required for academic decisions.");
    }

    private async System.Threading.Tasks.Task ValidateAcademicReviewTransitionAsync(Project project, string newStatus, long actorId, CancellationToken ct)
    {
        if (newStatus is not ("UNDER_REVIEW" or "REVISION_REQUIRED" or "REJECTED" or "APPROVED")) return;
        var departmentId = await RequireAcademicReviewerAsync(actorId, ct);
        var snapshot = await LatestRegistrationAsync(project.Id, ct)
            ?? throw new ConflictException("This proposal must be submitted with a current academic scope snapshot.");
        var evidence = Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson)
            ?? throw new ConflictException("ACADEMIC_SCOPE_UNKNOWN");
        if (departmentId != evidence.Scope.LeadDepartmentId)
            throw new ForbiddenException("Only the lead department can change the proposal review state; participating departments record their own decision.");
        if (newStatus == "APPROVED" && evidence.Scope.ProjectMode == "INTERDISCIPLINARY" && !snapshot.IsLeadOverride
            && (snapshot.Decisions.Count != evidence.DepartmentIds.Count || snapshot.Decisions.Any(d => d.Decision != "APPROVED")))
            throw new ConflictException("Every participating department must approve this submission before final approval.");
    }

    public async Task<ProjectAcademicReviewDto> RecordDepartmentDecisionAsync(long projectId, long actorId,
        DepartmentDecisionRequest request, CancellationToken ct)
    {
        if (context.Database.CurrentTransaction is null) throw new InvalidOperationException("Department decisions require a transaction.");
        var project = await LockProjectAsync(projectId, ct);
        if (project.Status != "UNDER_REVIEW") throw new ConflictException("Department decisions require UNDER_REVIEW.");
        if (Convert.ToBase64String(project.RowVersion) != request.ConcurrencyToken) throw new ConflictException("Project changed. Refresh and retry.");
        var snapshot = await LatestRegistrationAsync(projectId, ct);
        if (snapshot is null || snapshot.Id != request.SnapshotId) throw new ConflictException("The submission has changed. Review the latest snapshot.");
        if (Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson) is null)
            throw new ConflictException("ACADEMIC_SCOPE_UNKNOWN");
        var departmentId = await RequireAcademicReviewerAsync(actorId, ct);
        var decision = snapshot.Decisions.SingleOrDefault(d => d.DepartmentId == departmentId)
            ?? throw new ForbiddenException("Your department is not a required reviewer for this submission.");
        if (decision.Decision != "PENDING") throw new ConflictException("This department has already decided. Request a revision for a new review round.");
        if (request.Decision is not ("APPROVED" or "REVISION_REQUIRED" or "REJECTED")
            || (request.Decision is ("REJECTED" or "REVISION_REQUIRED") && string.IsNullOrWhiteSpace(request.Reason)))
            throw new ConflictException("A valid decision (APPROVED, REVISION_REQUIRED, REJECTED) and reason for revision/rejection are required.");
        decision.Decision = request.Decision; decision.Reason = request.Reason?.Trim();
        decision.DecidedBy = actorId; decision.DecidedAt = Now;
        // Touch the proposal even with a fixed test clock, so its rowversion arbitrates decisions and final approval.
        project.UpdatedAt = Now;
        context.Entry(project).Property(p => p.UpdatedAt).IsModified = true;
        await context.SaveChangesAsync(ct);

        if (departmentId != snapshot.LeadDepartmentId)
        {
            var leadStaffIds = await Services.Projects.V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(context, snapshot.LeadDepartmentId, ct);
            if (leadStaffIds.Length > 0)
            {
                var deptName = await context.Departments.AsNoTracking()
                    .Where(d => d.Id == departmentId).Select(d => d.Name).FirstOrDefaultAsync(ct) ?? $"Khoa #{departmentId}";
                await Services.Projects.V4WorkflowNotificationHelper.EmitAsync(
                    context, actorId, "PROJECT_DEPARTMENT_DECISION_RECORDED",
                    $"Khoa phối hợp đã gửi ý kiến thẩm định đề cương {project.Code}",
                    $"{deptName} đã ghi nhận ý kiến ({decision.Decision}) cho đề tài \"{project.Title}\"{(string.IsNullOrWhiteSpace(decision.Reason) ? "" : $": {decision.Reason}")}.",
                    "PROJECT", project.Id, leadStaffIds, Now, enqueueEmail: false, ct);
            }
        }

        return await GetAcademicReviewAsync(projectId, ct);
    }

    public async Task<string> ConsolidateRevisionNotesAsync(long projectId, string leadReason, CancellationToken ct)
    {
        var trimmedLead = leadReason.Trim();
        var snapshot = await LatestRegistrationAsync(projectId, ct);
        if (snapshot is null) return trimmedLead;

        var evidence = Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson);
        var leadDeptId = evidence?.Scope.LeadDepartmentId ?? snapshot.LeadDepartmentId;

        var deptIds = snapshot.Decisions.Select(d => d.DepartmentId).Append(leadDeptId).Distinct().ToArray();
        var deptNames = await context.Departments.AsNoTracking()
            .Where(d => deptIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.Name, ct);

        var parts = new List<string>();
        var leadName = deptNames.GetValueOrDefault(leadDeptId, "Khoa chủ trì");
        parts.Add($"[{leadName}] {trimmedLead}");

        foreach (var d in snapshot.Decisions
            .Where(x => x.DepartmentId != leadDeptId && x.Decision is "REVISION_REQUIRED" or "REJECTED" && !string.IsNullOrWhiteSpace(x.Reason))
            .OrderBy(x => x.DepartmentId))
        {
            var pName = deptNames.GetValueOrDefault(d.DepartmentId, $"Khoa #{d.DepartmentId}");
            parts.Add($"[{pName}] {d.Reason!.Trim()}");
        }

        var consolidated = parts.Count == 1 ? trimmedLead : string.Join(" | ", parts);
        snapshot.ConsolidatedRevisionNotes = consolidated;
        await context.SaveChangesAsync(ct);
        return consolidated;
    }

    public async Task<ProjectDto> LeadOverrideApproveAsync(
        long projectId,
        long actorUserId,
        string concurrencyToken,
        string reason,
        CancellationToken ct)
    {
        if (context.Database.CurrentTransaction is null) throw new InvalidOperationException("Lead override approval requires a transaction.");
        var trimmedReason = reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length < 20)
        {
            throw new AIPMS.Domain.Exceptions.DomainException(
                "Lead override reason must be at least 20 characters.",
                WorkflowErrorCodes.OverrideReasonTooShort);
        }

        var project = await LockProjectAsync(projectId, ct);
        if (project.Status != "UNDER_REVIEW")
            throw new ConflictException($"Lead override approval requires UNDER_REVIEW status (current: {project.Status}).");
        if (Convert.ToBase64String(project.RowVersion) != concurrencyToken)
            throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);

        var actorDeptId = await RequireAcademicReviewerAsync(actorUserId, ct);
        var snapshot = await LatestRegistrationAsync(projectId, ct)
            ?? throw new ConflictException("This proposal must be submitted with a current academic scope snapshot.");
        var evidence = Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson)
            ?? throw new ConflictException("ACADEMIC_SCOPE_UNKNOWN");

        if (actorDeptId != evidence.Scope.LeadDepartmentId)
            throw new ForbiddenException("Only the lead department can perform a lead override approval.", WorkflowErrorCodes.ScopeAccessDenied);
        if (evidence.Scope.ProjectMode != "INTERDISCIPLINARY")
            throw new ConflictException("Lead override applies only to interdisciplinary proposals.");

        var participatingDecisions = snapshot.Decisions.Where(d => d.DepartmentId != evidence.Scope.LeadDepartmentId).ToArray();
        var hasDisagreement = participatingDecisions.Any(d => d.Decision is "REVISION_REQUIRED" or "REJECTED");
        var submittedOffset = new DateTimeOffset(DateTime.SpecifyKind(snapshot.SubmittedAt, DateTimeKind.Utc));
        var nowOffset = new DateTimeOffset(DateTime.SpecifyKind(Now, DateTimeKind.Utc));
        var elapsedWorkingDays = workingDayCalculator is not null
            ? workingDayCalculator.CountElapsedWorkingDays(submittedOffset, nowOffset, snapshot.ProjectPeriodId)
            : AIPMS.Application.Features.Semesters.WorkingDayMath.CountElapsedWorkingDays(submittedOffset, nowOffset, 62, []);

        if (!hasDisagreement && elapsedWorkingDays < 3)
        {
            throw new ConflictException(
                $"Lead override requires at least 3 elapsed working days (currently {elapsedWorkingDays} WD) or an explicit participating department disagreement.",
                WorkflowErrorCodes.LeadOverrideSlaNotElapsed);
        }

        var now = Now;
        snapshot.IsLeadOverride = true;
        snapshot.OverrideReason = trimmedReason;
        snapshot.OverriddenBy = actorUserId;
        snapshot.OverriddenAt = now;

        project.Status = "APPROVED";
        project.ApprovedAt = now;
        project.UpdatedAt = now;
        context.ProjectStatusHistories.Add(new ProjectStatusHistory
        {
            ProjectId = project.Id,
            OldStatus = "UNDER_REVIEW",
            NewStatus = "APPROVED",
            ChangedBy = actorUserId,
            Reason = $"[Lead Override] {trimmedReason}",
            ChangedAt = now
        });
        await context.SaveChangesAsync(ct);

        // Notify Participating Department staff & Team students (In-App + Email)
        var recipientIds = new List<long>();
        foreach (var deptId in evidence.DepartmentIds.Where(d => d != evidence.Scope.LeadDepartmentId))
            recipientIds.AddRange(await Services.Projects.V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(context, deptId, ct));
        recipientIds.AddRange(await Services.Projects.V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(context, project.Id, ct));

        var overrideActorName = await context.Users.AsNoTracking()
            .Where(u => u.Id == actorUserId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct);
        var overrideTeam = await context.Teams.AsNoTracking()
            .Where(t => t.Id == project.TeamId)
            .Select(t => new { t.Code, t.Name })
            .FirstOrDefaultAsync(ct);
        var overrideProjectFull = Services.Projects.NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        await Services.Projects.V4WorkflowNotificationHelper.EmitAsync(
            context, actorUserId, "PROJECT_PROPOSAL_LEAD_OVERRIDE",
            Services.Projects.NotificationDetailFormatter.Truncate($"Khoa chủ trì phê duyệt vượt quyền (Lead Override): {project.Code}"),
            Services.Projects.NotificationDetailFormatter.BuildBody(
                $"Đề tài đồ án {overrideProjectFull} đã được Khoa chủ trì phê duyệt theo cơ chế Lead Override (POL-02).",
                [
                    ("Đồ án", overrideProjectFull),
                    ("Nhóm thực hiện", Services.Projects.NotificationDetailFormatter.FormatTeam(overrideTeam?.Code, overrideTeam?.Name)),
                    ("Trạng thái mới", "Đã phê duyệt"),
                    ("Người phê duyệt", overrideActorName),
                    ("Thời điểm phê duyệt", $"{Services.Projects.NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                    ("Lý do", trimmedReason)
                ]),
            "PROJECT", project.Id, recipientIds, now, enqueueEmail: true, ct);

        return (await GetByIdAsync(project.Id, ct))!;
    }

    public async System.Threading.Tasks.Task NotifyProposalSubmittedAsync(long projectId, long actorUserId, CancellationToken ct)
    {
        var project = await context.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.Code, p.Title })
            .SingleOrDefaultAsync(ct);
        if (project is null) return;

        var deptIds = await GetProjectMajorDepartmentIdsAsync(projectId, ct);
        var staffIds = new List<long>();
        foreach (var deptId in deptIds.Distinct())
            staffIds.AddRange(await Services.Projects.V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(context, deptId, ct));

        if (staffIds.Count == 0) return;

        await Services.Projects.V4WorkflowNotificationHelper.EmitAsync(
            context, actorUserId, "PROJECT_SUBMITTED_FOR_REVIEW",
            $"Đề cương mới chờ thẩm định: {project.Code}",
            $"Nhóm đã nộp đề cương \"{project.Title}\" chờ Khoa xem xét và thẩm định.",
            "PROJECT", project.Id, staffIds, Now, enqueueEmail: false, ct);
    }
}
