using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Projects.DTOs;

using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Mappers;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Repositories;

public sealed partial class ProjectRepository(
    AipmsDbContext context,
    TimeProvider? timeProvider = null,
    AIPMS.Application.Abstractions.Projects.IProjectActivationService? activationService = null,
    AIPMS.Application.Features.Semesters.Abstractions.IWorkingDayCalculator? workingDayCalculator = null) : IProjectRepository
{
    private static readonly string[] ActiveStatuses = 
    [
        "DRAFT", "SUBMITTED", "UNDER_REVIEW", "REVISION_REQUIRED", 
        "APPROVED", "SUPERVISOR_PENDING", "ACTIVE", "FINAL_SUBMISSION"
    ];

    public async Task<ProjectDto?> GetByIdAsync(long id, CancellationToken cancellationToken)
    {
        var entity = await context.Projects
            .AsNoTracking()
            .Include(static p => p.Team)
            .Include(static p => p.CreatedByNavigation)
            .Include(static p => p.ProjectMajors)
                .ThenInclude(static pm => pm.Major)
            .Include(static p => p.ProjectTags)
                .ThenInclude(static pt => pt.Tag)
            .Include(static p => p.Topic)
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (entity is null) return null;
        if (entity.Status is not ("DRAFT" or "REVISION_REQUIRED"))
        {
            var snapshot = await LatestRegistrationAsync(entity.Id, cancellationToken);
            var frozen = snapshot is null ? null : Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson);
            return entity.ToDto() with { AcademicScope = frozen?.Scope,
                AcademicScopeProvenance = frozen is null ? "UNKNOWN" : "FROZEN_REGISTRATION_SNAPSHOT" };
        }
        var scope = await GetTeamScopeAsync(entity.TeamId, cancellationToken);
        return entity.ToDto() with { AcademicScope = scope is null ? null : AIPMS.Application.Features.Teams.DTOs.TeamAcademicScopeDto.FromScope(scope),
            AcademicScopeProvenance = scope is null ? "UNKNOWN" : "CURRENT_CONFIGURATION" };
    }

    public Task<PagedResult<ProjectSummaryDto>> GetProjectsAsync(
        string? status,
        long? teamId,
        long? semesterId,
        long? majorId,
        string? tag,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken) =>
        GetProjectsCoreAsync(null, status, teamId, semesterId, majorId, tag, search, page, pageSize, cancellationToken);

    public Task<PagedResult<ProjectSummaryDto>> GetVisibleProjectsAsync(long userId, string? status, long? teamId,
        long? semesterId, long? majorId, string? tag, string? search, int page, int pageSize, CancellationToken ct) =>
        GetProjectsCoreAsync(userId, status, teamId, semesterId, majorId, tag, search, page, pageSize, ct);

    private async Task<PagedResult<ProjectSummaryDto>> GetProjectsCoreAsync(long? userId, string? status, long? teamId,
        long? semesterId, long? majorId, string? tag, string? search, int page, int pageSize, CancellationToken cancellationToken)
    {
        var query = context.Projects
            .AsNoTracking()
            .Include(static p => p.Team)
            .Include(static p => p.ProjectMajors)
                .ThenInclude(static pm => pm.Major)
            .Include(static p => p.ProjectTags)
                .ThenInclude(static pt => pt.Tag)
            .AsQueryable();

        if (userId is long actorId)
        {
            var actor = await context.Users.AsNoTracking().Where(u => u.Id == actorId && u.Status == "ACTIVE")
                .Select(u => new { u.DepartmentId,
                    Admin = u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                    Staff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF") && u.Department != null
                        && u.Department.IsActive && u.Department.Organization.IsActive }).SingleOrDefaultAsync(cancellationToken);
            if (actor is null) throw new ForbiddenException("An active account is required.");
            var departmentProjects = DepartmentProjectIds(actor.DepartmentId);
            var utcNow = Now;
            if (!actor.Admin)
                query = query.Where(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null)
                    || context.SupervisorAssignments.Any(a => a.ProjectId == p.Id && a.EndedAt == null && a.SupervisorProfile.UserId == actorId)
                    || context.SupervisorRequests.Any(r => r.ProjectId == p.Id && r.SupervisorProfile.UserId == actorId
                        && r.Status == "PENDING" && (r.ExpiresAt == null || r.ExpiresAt > utcNow))
                    || (actor.Staff && departmentProjects.Contains(p.Id)));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(p => p.Status == status);
        }

        if (teamId.HasValue)
        {
            query = query.Where(p => p.TeamId == teamId.Value);
        }

        if (semesterId.HasValue)
        {
            query = query.Where(p => p.Team.AcademicSemesterId == semesterId.Value);
        }

        if (majorId.HasValue)
        {
            query = query.Where(p => p.ProjectMajors.Any(pm => pm.MajorId == majorId.Value));
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            var normalizedTag = Normalize(tag);
            query = query.Where(p => p.ProjectTags.Any(pt => pt.Tag.NormalizedName == normalizedTag));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(p => p.Code.Contains(search) || p.Title.Contains(search));
        }

        var totalCount = await query.LongCountAsync(cancellationToken);
        var entities = await query
            .OrderByDescending(static p => p.CreatedAt)
            .ThenBy(static p => p.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var dtos = entities.Select(static p => p.ToSummaryDto()).ToArray();

        return new PagedResult<ProjectSummaryDto>(dtos, page, pageSize, totalCount);
    }

    public async Task<PagedResult<ProjectSummaryDto>> GetReviewQueueAsync(
        long? departmentId,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Projects
            .AsNoTracking()
            .Include(static p => p.Team)
            .Include(static p => p.ProjectMajors)
                .ThenInclude(static pm => pm.Major)
            .Include(static p => p.ProjectTags)
                .ThenInclude(static pt => pt.Tag)
            .Where(static p => p.Status == "SUBMITTED" || p.Status == "UNDER_REVIEW");

        if (departmentId.HasValue)
        {
            var departmentProjects = DepartmentProjectIds(departmentId);
            query = query.Where(p => departmentProjects.Contains(p.Id));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(p => p.Code.Contains(search) || p.Title.Contains(search));
        }

        var totalCount = await query.LongCountAsync(cancellationToken);
        var entities = await query
            .OrderByDescending(static p => p.CreatedAt)
            .ThenBy(static p => p.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var dtos = entities.Select(static p => p.ToSummaryDto()).ToArray();

        return new PagedResult<ProjectSummaryDto>(dtos, page, pageSize, totalCount);
    }

    public Task<bool> HasActiveProjectAsync(long teamId, CancellationToken cancellationToken) =>
        context.Projects.AnyAsync(p => p.TeamId == teamId && ActiveStatuses.Contains(p.Status), cancellationToken);

    public async Task<long?> GetActiveRegistrationSemesterIdAsync(long userId, DateTime currentUtc, CancellationToken cancellationToken)
    {
        var user = await context.Users
            .AsNoTracking()
            .Include(u => u.Department)
            .Include(u => u.Major)
                .ThenInclude(m => m!.Department!)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user is null) return null;

        long? orgId = user.Department?.OrganizationId ?? user.Major?.Department?.OrganizationId;
        if (orgId is null) return null;

        var periods = await context.ProjectPeriods
            .AsNoTracking()
            .Where(pp => pp.AcademicSemester.OrganizationId == orgId.Value
                      && pp.AcademicSemester.Status == "ACTIVE"
                      && pp.PeriodType == "REGISTRATION"
                      && pp.Status == "ACTIVE"
                      && pp.StartAt <= currentUtc
                      && pp.EndAt > currentUtc)
            .ToListAsync(cancellationToken);

        if (periods.Count == 0)
        {
            return null;
        }

        if (periods.Select(pp => pp.AcademicSemesterId).Distinct().Count() > 1)
        {
            throw new ConflictException("Ambiguous active registration periods detected across multiple semesters.");
        }

        return periods[0].AcademicSemesterId;
    }

    public async Task<long?> GetUserActiveTeamIdAsync(long userId, long semesterId, CancellationToken cancellationToken)
    {
        var teamIds = await context.TeamMembers
            .AsNoTracking()
            .Where(tm => tm.UserId == userId 
                      && tm.LeftAt == null 
                      && tm.IsLeader == true
                      && tm.Team.AcademicSemesterId == semesterId 
                      && (tm.Team.Status == "FORMING" || tm.Team.Status == "ELIGIBLE"))
            .Select(static tm => tm.TeamId)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (teamIds.Count == 0)
        {
            return null;
        }

        if (teamIds.Count > 1)
        {
            throw new ConflictException("Ambiguous active teams detected for the user in this semester.");
        }

        return teamIds[0];
    }

    public Task<bool> IsTeamLeaderAsync(long teamId, long userId, CancellationToken cancellationToken) =>
        context.TeamMembers
            .AsNoTracking()
            .AnyAsync(tm => tm.TeamId == teamId && tm.UserId == userId && tm.IsLeader && tm.LeftAt == null, cancellationToken);

    public async Task<ProjectDto> CreateDraftAsync(
        long teamId,
        long userId,
        string title,
        string? description,
        string? objectives,
        string? problemStatement,
        string? expectedOutput,
        IReadOnlyList<long> majorIds,
        string domain,
        IReadOnlyList<string> technologies,
        IReadOnlyList<string> keywords,
        CancellationToken cancellationToken,
        long? topicId = null,
        string? integrationDeliverableSummary = null,
        string? mktAttributionLimits = null)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            await ValidateProjectMajorsAsync(teamId, majorIds, cancellationToken);
            await ValidateGovernanceAsync(teamId, majorIds, topicId.HasValue ? "PUBLISHED_TOPIC" : "STUDENT_PROPOSAL", cancellationToken);
            var teamScopeConfig = await context.Set<TeamAcademicConfiguration>().AsNoTracking()
                .SingleOrDefaultAsync(c => c.TeamId == teamId, cancellationToken);
            var resolvedTrackCode = AIPMS.Domain.Teams.AcademicTrackCodes.Normalize(teamScopeConfig?.TrackCode);
            if (resolvedTrackCode is null)
            {
                if (majorIds.Count > 1 || teamScopeConfig?.ProjectMode == "INTERDISCIPLINARY")
                {
                    resolvedTrackCode = AIPMS.Domain.Teams.AcademicTrackCodes.ItMkt;
                }
                else if (majorIds.Count == 1)
                {
                    var majorMeta = await context.Majors.AsNoTracking()
                        .Where(m => m.Id == majorIds[0])
                        .Select(m => new { m.Code, m.Name, DeptCode = m.Department.Code, DeptName = m.Department.Name })
                        .SingleOrDefaultAsync(cancellationToken);
                    if (majorMeta is not null)
                    {
                        var isMkt = AIPMS.Infrastructure.Services.Projects.DisciplineScopeResolver.MatchesDiscipline("MKT", majorMeta.Code, majorMeta.Name)
                            || (!AIPMS.Infrastructure.Services.Projects.DisciplineScopeResolver.MatchesDiscipline("IT", majorMeta.Code, majorMeta.Name)
                                && AIPMS.Infrastructure.Services.Projects.DisciplineScopeResolver.MatchesDiscipline("MKT", majorMeta.DeptCode, majorMeta.DeptName));
                        resolvedTrackCode = isMkt
                            ? AIPMS.Domain.Teams.AcademicTrackCodes.MktOnly
                            : AIPMS.Domain.Teams.AcademicTrackCodes.ItOnly;
                    }
                }
            }
            var utcNow = Now;
            var project = new Project
            {
                TeamId = teamId,
                Code = "PRJ-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                Title = title.Trim(),
                Description = description?.Trim(),
                Objectives = objectives?.Trim(),
                Status = "DRAFT",
                RegisteredAt = utcNow,
                CreatedBy = userId,
                CreatedAt = utcNow,
                UpdatedAt = utcNow,
                ProblemStatement = problemStatement?.Trim(),
                ExpectedOutput = expectedOutput?.Trim(),
                TrackCode = resolvedTrackCode,
                IntegrationDeliverableSummary = string.IsNullOrWhiteSpace(integrationDeliverableSummary) ? null : integrationDeliverableSummary.Trim(),
                MktAttributionLimits = string.IsNullOrWhiteSpace(mktAttributionLimits) ? null : mktAttributionLimits.Trim()
            };

            context.Projects.Add(project);

            // Associate majors
            foreach (var majorId in majorIds)
            {
                context.ProjectMajors.Add(new ProjectMajor
                {
                    Project = project,
                    MajorId = majorId,
                    CreatedAt = utcNow
                });
            }

            // Associate tags
            var tags = await GetOrCreateTagsInternalAsync(domain, technologies, keywords, utcNow, cancellationToken);
            foreach (var tag in tags)
            {
                context.ProjectTags.Add(new ProjectTag
                {
                    Project = project,
                    Tag = tag,
                    CreatedAt = utcNow
                });
            }

            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);

            return (await GetByIdAsync(project.Id, cancellationToken))!;
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is Microsoft.Data.SqlClient.SqlException sqlException 
                  && (sqlException.Number == 2601 || sqlException.Number == 2627)
                  && sqlException.Message.Contains("uq_projects_active_team"))
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw new ConflictException("The team already has an active or unfinished project proposal.");
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ProjectDto> UpdateDraftAsync(
        long projectId,
        string concurrencyToken,
        string title,
        string? description,
        string? objectives,
        string? problemStatement,
        string? expectedOutput,
        IReadOnlyList<long> majorIds,
        string domain,
        IReadOnlyList<string> technologies,
        IReadOnlyList<string> keywords,
        CancellationToken cancellationToken,
        string? integrationDeliverableSummary = null,
        string? mktAttributionLimits = null)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            await LockProjectAsync(projectId, cancellationToken);
            var project = await context.Projects
                .Include(static p => p.ProjectMajors)
                .Include(static p => p.ProjectTags)
                .SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                ?? throw new NotFoundException("Project", projectId);

            var existingToken = Convert.ToBase64String(project.RowVersion);
            if (existingToken != concurrencyToken)
            {
                throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
            }

            if (project.Status is not ("DRAFT" or "REVISION_REQUIRED"))
                throw new ConflictException("Only an editable proposal can be updated.");
            if (await context.ProjectMajorRequirements.AnyAsync(x => x.ProjectId == projectId && !majorIds.Contains(x.MajorId), cancellationToken))
                throw new ConflictException("Remove the project major requirement before removing that major from the proposal.");
            await ValidateProjectMajorsAsync(project.TeamId, majorIds, cancellationToken);
            await ValidateGovernanceAsync(project.TeamId, majorIds, project.ProposalSource, cancellationToken);
            var utcNow = Now;
            project.Title = title.Trim();
            project.Description = description?.Trim();
            project.Objectives = objectives?.Trim();
            project.ProblemStatement = problemStatement?.Trim();
            project.ExpectedOutput = expectedOutput?.Trim();
            if (integrationDeliverableSummary is not null)
                project.IntegrationDeliverableSummary = string.IsNullOrWhiteSpace(integrationDeliverableSummary) ? null : integrationDeliverableSummary.Trim();
            if (mktAttributionLimits is not null)
                project.MktAttributionLimits = string.IsNullOrWhiteSpace(mktAttributionLimits) ? null : mktAttributionLimits.Trim();
            project.UpdatedAt = utcNow;

            // Update majors
            context.ProjectMajors.RemoveRange(project.ProjectMajors);
            foreach (var majorId in majorIds)
            {
                context.ProjectMajors.Add(new ProjectMajor
                {
                    Project = project,
                    MajorId = majorId,
                    CreatedAt = utcNow
                });
            }

            // Update tags
            context.ProjectTags.RemoveRange(project.ProjectTags);
            var tags = await GetOrCreateTagsInternalAsync(domain, technologies, keywords, utcNow, cancellationToken);
            foreach (var tag in tags)
            {
                context.ProjectTags.Add(new ProjectTag
                {
                    Project = project,
                    Tag = tag,
                    CreatedAt = utcNow
                });
            }

            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);

            return (await GetByIdAsync(project.Id, cancellationToken))!;
        }
        catch (DbUpdateConcurrencyException)
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is Microsoft.Data.SqlClient.SqlException sqlException 
                  && (sqlException.Number == 2601 || sqlException.Number == 2627)
                  && sqlException.Message.Contains("uq_projects_active_team"))
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw new ConflictException("The team already has an active or unfinished project proposal.");
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ProjectDto> SelectTopicAsync(
        long projectId,
        long topicId,
        string concurrencyToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(concurrencyToken))
        {
            throw new ArgumentException("Concurrency token is required.", nameof(concurrencyToken));
        }

        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            await LockProjectAndTopicAsync(projectId, topicId, cancellationToken);
            var project = await context.Projects
                .Include(static p => p.ProjectMajors)
                .Include(static p => p.ProjectTags)
                .SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                ?? throw new NotFoundException("Project", projectId);

            var existingToken = Convert.ToBase64String(project.RowVersion);
            if (existingToken != concurrencyToken)
            {
                throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
            }

            if (project.Status is not ("DRAFT" or "REVISION_REQUIRED"))
                throw new ConflictException("Only an editable proposal can be updated.");

            var topic = await context.Set<ProjectTopic>().AsNoTracking()
                .Include(t => t.Requirements)
                .SingleOrDefaultAsync(t => t.Id == topicId, cancellationToken)
                ?? throw new NotFoundException("Topic", topicId);

            if (topic.Status != "PUBLISHED")
            {
                throw new ConflictException("Only published topics can be selected.");
            }

            var selectedCount = await context.Projects.CountAsync(
                p => p.TopicId == topicId && p.Id != projectId && p.Status != "REJECTED",
                cancellationToken);
            if (selectedCount >= topic.MaxTeams)
            {
                throw new ConflictException(
                    $"This topic has reached its maximum team capacity ({topic.MaxTeams}).",
                    WorkflowErrorCodes.TopicCapacityFull);
            }

            var utcNow = Now;
            project.TopicId = topicId;
            project.ProposalSource = "PUBLISHED_TOPIC";
            project.Title = topic.Title.Trim();
            if (!string.IsNullOrWhiteSpace(topic.Description)) project.Description = topic.Description.Trim();
            if (!string.IsNullOrWhiteSpace(topic.ProblemStatement)) project.ProblemStatement = topic.ProblemStatement.Trim();
            if (!string.IsNullOrWhiteSpace(topic.Objectives)) project.Objectives = topic.Objectives.Trim();
            if (!string.IsNullOrWhiteSpace(topic.ExpectedOutput)) project.ExpectedOutput = topic.ExpectedOutput.Trim();
            if (!string.IsNullOrWhiteSpace(topic.TrackCode)) project.TrackCode = topic.TrackCode.Trim().ToUpperInvariant();

            if (!string.IsNullOrWhiteSpace(topic.Domain))
            {
                var topicTechs = System.Text.Json.JsonSerializer.Deserialize<string[]>(topic.TechnologiesJson) ?? [];
                var topicKeywords = System.Text.Json.JsonSerializer.Deserialize<string[]>(topic.KeywordsJson) ?? [];
                context.ProjectTags.RemoveRange(project.ProjectTags);
                var tags = await GetOrCreateTagsInternalAsync(topic.Domain, topicTechs, topicKeywords, utcNow, cancellationToken);
                foreach (var tag in tags)
                {
                    context.ProjectTags.Add(new ProjectTag
                    {
                        Project = project,
                        Tag = tag,
                        CreatedAt = utcNow
                    });
                }
            }
            project.UpdatedAt = utcNow;

            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);

            return (await GetByIdAsync(project.Id, cancellationToken))!;
        }
        catch (DbUpdateConcurrencyException)
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ProjectDto> DeselectTopicAsync(long projectId, CancellationToken cancellationToken)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            await LockProjectAsync(projectId, cancellationToken);
            var project = await context.Projects.SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                ?? throw new NotFoundException("Project", projectId);

            if (project.Status is not ("DRAFT" or "REVISION_REQUIRED"))
                throw new ConflictException("Topic can only be deselected while the project is in DRAFT or REVISION_REQUIRED status.");

            project.TopicId = null;
            project.ProposalSource = "STUDENT_PROPOSAL";
            project.UpdatedAt = Now;
            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return (await GetByIdAsync(project.Id, cancellationToken))!;
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public Task<int> CountNonRejectedTopicSelectionsAsync(long topicId, long? excludeProjectId, CancellationToken cancellationToken) =>
        context.Projects.AsNoTracking()
            .CountAsync(p => p.TopicId == topicId && p.Id != excludeProjectId && p.Status != "REJECTED", cancellationToken);

    public async System.Threading.Tasks.Task LockTopicAsync(long topicId, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null) return;
        await context.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.project_topics WITH (UPDLOCK, HOLDLOCK) WHERE id = {topicId}")
            .ToListAsync(cancellationToken);
    }

    public async Task<ProjectDto> UpdateStatusAsync(
        long projectId,
        string concurrencyToken,
        string oldStatus,
        string newStatus,
        long actorUserId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            await LockProjectAsync(projectId, cancellationToken);
            var project = await context.Projects
                .SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                ?? throw new NotFoundException("Project", projectId);

            var existingToken = Convert.ToBase64String(project.RowVersion);
            if (existingToken != concurrencyToken)
            {
                throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
            }

            if (project.Status != oldStatus) throw new ConflictException("Project status changed. Refresh and retry.");
            if (newStatus == "ACTIVE") await AIPMS.Infrastructure.Services.Projects.WorkingAgreementGuard.EnsureActivation(context, projectId, cancellationToken);
            await ValidateAcademicReviewTransitionAsync(project, newStatus, actorUserId, cancellationToken);
            var utcNow = Now;
            if (newStatus == "SUBMITTED") await CaptureRegistrationAsync(project, actorUserId, utcNow, cancellationToken);
            project.Status = newStatus;
            project.UpdatedAt = utcNow;

            if (newStatus == "SUBMITTED")
            {
                project.SubmittedAt = utcNow;
            }
            else if (newStatus == "APPROVED")
            {
                project.ApprovedAt = utcNow;
            }
            else if (newStatus == "COMPLETED")
            {
                project.CompletedAt ??= utcNow;
            }

            // Write status history
            var history = new ProjectStatusHistory
            {
                ProjectId = projectId,
                OldStatus = oldStatus,
                NewStatus = newStatus,
                ChangedBy = actorUserId,
                Reason = reason,
                ChangedAt = utcNow
            };
            context.ProjectStatusHistories.Add(history);

            if (newStatus == "ACTIVE")
            {
                await context.SaveChangesAsync(cancellationToken);
                await (activationService ?? new AIPMS.Infrastructure.Services.Projects.ProjectActivationService(context)).ApplyMilestoneTemplateAsync(projectId, actorUserId, utcNow, cancellationToken);
            }

            if (newStatus == "REVISION_REQUIRED")
            {
                var team = await context.Teams.SingleOrDefaultAsync(t => t.Id == project.TeamId, cancellationToken);
                if (team is not null && team.Status == "LOCKED")
                {
                    var hasOtherLockingProject = await context.Projects.AnyAsync(
                        p => p.TeamId == project.TeamId && p.Id != project.Id && (p.Status != "DRAFT" && p.Status != "REVISION_REQUIRED" && p.Status != "REJECTED"),
                        cancellationToken);
                    if (!hasOtherLockingProject)
                    {
                        team.Status = "FORMING";
                        team.UpdatedAt = utcNow;
                    }
                }
            }
            else if (newStatus == "REJECTED")
            {
                var acceptedRequests = await context.SupervisorRequests
                    .Where(r => r.ProjectId == projectId && r.Status == "ACCEPTED")
                    .ToListAsync(cancellationToken);
                foreach (var req in acceptedRequests)
                {
                    req.Status = "RELEASED";
                    req.UpdatedAt = utcNow;
                }

                var pendingRequests = await context.SupervisorRequests
                    .Where(r => r.ProjectId == projectId && r.Status == "PENDING")
                    .ToListAsync(cancellationToken);
                foreach (var req in pendingRequests)
                {
                    req.Status = "CANCELLED";
                    req.RespondedAt = utcNow;
                    req.UpdatedAt = utcNow;
                }

                var activeAssignments = await context.SupervisorAssignments
                    .Where(a => a.ProjectId == projectId && a.EndedAt == null)
                    .ToListAsync(cancellationToken);
                var endReason = string.IsNullOrWhiteSpace(reason) ? "Project rejected" : reason.Trim();
                foreach (var assignment in activeAssignments)
                {
                    assignment.EndedAt = utcNow;
                    assignment.EndedBy = actorUserId;
                    assignment.EndReason = endReason;
                    assignment.UpdatedAt = utcNow;
                }
            }

            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);

            return (await GetByIdAsync(projectId, cancellationToken))!;
        }
        catch (DbUpdateConcurrencyException)
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw new ConflictException("The project has been modified by another user. Please refresh and try again.", WorkflowErrorCodes.StaleConcurrencyToken);
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<ProjectStatusHistoryDto>> GetStatusHistoryAsync(
        long projectId,
        CancellationToken cancellationToken)
    {
        var history = await context.ProjectStatusHistories
            .AsNoTracking()
            .Include(static h => h.ChangedByNavigation)
            .Where(h => h.ProjectId == projectId)
            .OrderBy(static h => h.ChangedAt)
            .ThenBy(static h => h.Id)
            .ToListAsync(cancellationToken);

        return history.Select(static h => new ProjectStatusHistoryDto(
            h.Id,
            h.ProjectId,
            h.OldStatus,
            h.NewStatus,
            h.ChangedBy,
            h.ChangedByNavigation.FullName,
            h.Reason,
            h.ChangedAt)).ToArray();
    }

    public Task<bool> IsSemesterRegistrationOpenAsync(
        long semesterId,
        DateTime currentUtc,
        CancellationToken cancellationToken) =>
        context.ProjectPeriods.AnyAsync(pp => 
            pp.AcademicSemesterId == semesterId 
            && pp.PeriodType == "REGISTRATION" 
            && pp.Status == "ACTIVE" 
            && pp.StartAt <= currentUtc 
            && pp.EndAt > currentUtc,
            cancellationToken);

    public async Task<bool> IsSemesterResubmissionAllowedAsync(
        long projectId,
        long semesterId,
        DateTime currentUtc,
        CancellationToken cancellationToken)
    {
        if (await IsSemesterRegistrationOpenAsync(semesterId, currentUtc, cancellationToken))
            return true;

        // E2E-13: N1 freezes roster after REGISTRATION closes, but REVISION_REQUIRED projects
        // that already registered can still resubmit during an active PROJECT_REVIEW window.
        var hasPriorRegistration = await context.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .AnyAsync(s => s.ProjectId == projectId, cancellationToken);
        if (!hasPriorRegistration)
            return false;

        return await context.ProjectPeriods.AsNoTracking().AnyAsync(pp =>
            pp.AcademicSemesterId == semesterId
            && pp.PeriodType == "PROJECT_REVIEW"
            && pp.Status == "ACTIVE"
            && pp.StartAt <= currentUtc
            && pp.EndAt > currentUtc,
            cancellationToken);
    }

    public Task<long?> GetSemesterIdByTeamIdAsync(
        long teamId,
        CancellationToken cancellationToken) =>
        context.Teams
            .AsNoTracking()
            .Where(t => t.Id == teamId)
            .Select(static t => (long?)t.AcademicSemesterId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<bool> ValidateMajorsExistAsync(
        IEnumerable<long> majorIds,
        CancellationToken cancellationToken)
    {
        var count = await context.Majors
            .AsNoTracking()
            .Where(m => majorIds.Contains(m.Id) && m.IsActive)
            .CountAsync(cancellationToken);

        return count == majorIds.Distinct().Count();
    }

    public Task<bool> ProjectBelongsToTeamAsync(
        long projectId,
        long teamId,
        CancellationToken cancellationToken) =>
        context.Projects
            .AsNoTracking()
            .AnyAsync(p => p.Id == projectId && p.TeamId == teamId, cancellationToken);

    private static IReadOnlyList<long>? ParseSnapshotDepartmentIds(ProjectRegistrationSnapshot? snapshot)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.SnapshotJson))
            return null;

        var evidence = Services.Projects.ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson);
        return evidence?.DepartmentIds is { Count: > 0 } deptIds ? deptIds : null;
    }

    public async Task<IReadOnlyList<long>> GetProjectMajorDepartmentIdsAsync(
        long projectId,
        CancellationToken cancellationToken)
    {
        var status = await context.Projects.Where(p => p.Id == projectId).Select(p => p.Status).SingleOrDefaultAsync(cancellationToken);
        if (status is not ("DRAFT" or "REVISION_REQUIRED"))
        {
            var snapshot = await LatestRegistrationAsync(projectId, cancellationToken);
            var snapshotDeptIds = ParseSnapshotDepartmentIds(snapshot);
            if (snapshotDeptIds is not null)
                return snapshotDeptIds;
        }
        var departmentIds = await context.ProjectMajors
            .AsNoTracking()
            .Where(pm => pm.ProjectId == projectId)
            .Select(static pm => pm.Major.DepartmentId)
            .ToListAsync(cancellationToken);

        return departmentIds;
    }

    public async Task<bool> CanUserViewProjectAsync(
        long projectId,
        long userId,
        bool isAdmin,
        long? staffScopeDepartmentId,
        CancellationToken cancellationToken)
    {
        if (isAdmin) return true;
        if (staffScopeDepartmentId.HasValue)
        {
            var projectDeptIds = await GetProjectMajorDepartmentIdsAsync(projectId, cancellationToken);
            return projectDeptIds.Contains(staffScopeDepartmentId.Value);
        }

        var belongsToTeam = await context.Projects.AnyAsync(p => 
            p.Id == projectId 
            && p.Team.TeamMembers.Any(tm => tm.UserId == userId && tm.LeftAt == null),
            cancellationToken);

        if (belongsToTeam) return true;

        var isSupervisor = await context.SupervisorAssignments.AnyAsync(sa =>
            sa.ProjectId == projectId
            && sa.SupervisorProfile.UserId == userId
            && (sa.EndedAt == null || context.Projects.Any(p => p.Id == projectId && p.Status == "ARCHIVED")),
            cancellationToken);

        if (isSupervisor) return true;

        var isEvaluatorOrCommittee = await context.Set<AIPMS.Infrastructure.Persistence.Models.EvaluationAssignment>().AsNoTracking()
                .AnyAsync(a => a.ProjectId == projectId && a.EvaluatorId == userId && a.Status != "REVOKED", cancellationToken)
            || await context.Set<AIPMS.Infrastructure.Persistence.Models.DefenseCommittee>().AsNoTracking()
                .AnyAsync(c => c.ProjectId == projectId && c.Members.Any(m => m.UserId == userId), cancellationToken);
        if (isEvaluatorOrCommittee) return true;

        var utcNow = Now;
        var hasPendingInvitation = await context.SupervisorRequests.AnyAsync(sr =>
            sr.ProjectId == projectId
            && sr.SupervisorProfile.UserId == userId
            && sr.Status == "PENDING"
            && (sr.ExpiresAt == null || sr.ExpiresAt > utcNow),
            cancellationToken);

        return hasPendingInvitation;
    }

    private static string Normalize(string name) => name.Trim().ToUpperInvariant().Replace(" ", "_");

    private async Task<List<Tag>> GetOrCreateTagsInternalAsync(
        string domain,
        IEnumerable<string> technologies,
        IEnumerable<string> keywords,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var tags = new List<Tag>();

        if (!string.IsNullOrWhiteSpace(domain))
        {
            tags.Add(await GetOrCreateTagAsync(domain, "DOMAIN", utcNow, cancellationToken));
        }

        foreach (var tech in technologies.Where(static t => !string.IsNullOrWhiteSpace(t)))
        {
            tags.Add(await GetOrCreateTagAsync(tech, "TECHNOLOGY", utcNow, cancellationToken));
        }

        foreach (var kw in keywords.Where(static k => !string.IsNullOrWhiteSpace(k)))
        {
            tags.Add(await GetOrCreateTagAsync(kw, "KEYWORD", utcNow, cancellationToken));
        }

        return tags.GroupBy(t => new { t.NormalizedName, t.TagType })
                   .Select(g => g.First())
                   .ToList();
    }

    private async Task<Tag> GetOrCreateTagAsync(
        string name,
        string type,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var normalized = Normalize(name);
        var existing = await context.Tags
            .FirstOrDefaultAsync(t => t.NormalizedName == normalized && t.TagType == type, cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        var tracked = context.Tags.Local
            .FirstOrDefault(t => t.NormalizedName == normalized && t.TagType == type);

        if (tracked is not null)
        {
            return tracked;
        }

        var newTag = new Tag
        {
            Name = name.Trim(),
            NormalizedName = normalized,
            TagType = type,
            CreatedAt = utcNow
        };

        context.Tags.Add(newTag);
        return newTag;
    }

    public async Task<ProjectProgressSummaryDto> GetProjectProgressSummaryAsync(
        long projectId,
        CancellationToken cancellationToken)
    {
        var milestonesData = await context.Milestones
            .AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .Select(static m => new { m.Id, m.Status })
            .ToListAsync(cancellationToken);

        var totalMilestones = milestonesData.Count;
        var completedMilestones = milestonesData.Count(static m => m.Status == "COMPLETED");

        var tasksData = await context.Tasks
            .AsNoTracking()
            .Where(t => t.Milestone.ProjectId == projectId && t.DeletedAt == null)
            .Select(static t => new { t.Id, t.Status, t.DueAt })
            .ToListAsync(cancellationToken);

        var activeTasksData = tasksData.Where(static t => t.Status != "CANCELLED").ToList();
        var totalTasks = activeTasksData.Count;
        var doneTasks = activeTasksData.Count(static t => t.Status == "DONE");
        var blockedTasks = activeTasksData.Count(static t => t.Status == "BLOCKED");

        var utcNow = DateTime.UtcNow;
        var overdueTasks = activeTasksData.Count(t => t.DueAt < utcNow && t.Status != "DONE");

        var progressPercentage = totalTasks == 0
            ? 0.0
            : Math.Round((doneTasks * 100.0) / totalTasks, 2);

        return new ProjectProgressSummaryDto(
            projectId,
            totalTasks,
            doneTasks,
            blockedTasks,
            overdueTasks,
            totalMilestones,
            completedMilestones,
            progressPercentage);
    }

    public async Task<ProjectTimelineDataDto> GetTimelineDataAsync(
        long projectId,
        CancellationToken cancellationToken)
    {
        var milestones = await context.Milestones
            .AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .OrderBy(static m => m.SortOrder)
            .ThenBy(static m => m.Id)
            .Include(static m => m.Tasks)
                .ThenInclude(static t => t.TaskAssignees)
                    .ThenInclude(static ta => ta.User)
            .Include(static m => m.Tasks)
                .ThenInclude(static t => t.TaskDependencyTasks.Where(d => d.DependsOnTask.DeletedAt == null))
            .ToListAsync(cancellationToken);

        var timelineMilestones = new List<TimelineMilestoneDto>();
        foreach (var milestone in milestones)
        {
            var effectiveTasks = milestone.Tasks.Where(static t => t.DeletedAt == null && t.Status != "CANCELLED").ToList();
            var totalTasks = effectiveTasks.Count;
            var doneTasks = effectiveTasks.Count(static t => t.Status == "DONE");
            var progressPercentage = totalTasks == 0
                ? 0.0
                : Math.Round((doneTasks * 100.0) / totalTasks, 2);

            var timelineTasks = milestone.Tasks
                .OrderBy(static t => t.DueAt == null ? 1 : 0)
                .ThenBy(static t => t.DueAt)
                .ThenBy(static t => t.Id)
                .Select(static t => new TimelineTaskDto(
                    t.Id,
                    t.ParentTaskId,
                    t.Title,
                    t.Description,
                    t.Status,
                    t.Priority,
                    t.StartAt,
                    t.DueAt,
                    t.CompletedAt,
                    t.TaskAssignees.Select(static ta => new TimelineTaskAssigneeDto(
                        ta.UserId,
                        ta.User.FullName)).ToArray(),
                    t.TaskDependencyTasks.Select(static td => new TimelineTaskDependencyDto(
                        td.DependsOnTaskId,
                        td.DependencyType)).ToArray()
                )).ToList();

            timelineMilestones.Add(new TimelineMilestoneDto(
                milestone.Id,
                milestone.Title,
                milestone.Description,
                milestone.StartDate,
                milestone.DueDate,
                milestone.Status,
                milestone.SortOrder,
                progressPercentage,
                timelineTasks));
        }

        return new ProjectTimelineDataDto(projectId, timelineMilestones);
    }

    public async Task<IReadOnlyList<(long ProjectId, string Status)>> GetTeamProjectStatusesAsync(
        long teamId,
        CancellationToken cancellationToken)
    {
        var list = await context.Projects.AsNoTracking()
            .Where(p => p.TeamId == teamId)
            .Select(p => new { p.Id, p.Status })
            .ToListAsync(cancellationToken);

        return list.Select(p => (p.Id, p.Status)).ToList();
    }

    public async Task<IReadOnlyList<long>?> GetAuthoritativeDepartmentIdsForTeamAsync(
        long teamId,
        CancellationToken cancellationToken)
    {
        var projectIds = await context.Projects
            .AsNoTracking()
            .Where(p => p.TeamId == teamId)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        if (projectIds.Count == 0)
            return null;

        // 1. Evidence-based: If an authoritative registration snapshot exists for the team,
        // use that snapshot's department IDs regardless of project status (SUBMITTED, REJECTED, ARCHIVED, etc.)
        var latestSnapshot = await context.Set<ProjectRegistrationSnapshot>()
            .AsNoTracking()
            .Where(s => projectIds.Contains(s.ProjectId))
            .OrderByDescending(s => s.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var snapshotDeptIds = ParseSnapshotDepartmentIds(latestSnapshot);
        if (snapshotDeptIds is not null)
            return snapshotDeptIds;

        // 2. If project exists but has never produced authoritative submission evidence
        // and remains editable (DRAFT, REVISION_REQUIRED): use existing editable project scope rule.
        var latestProjectId = projectIds.Max();
        var deptIds = await GetProjectMajorDepartmentIdsAsync(latestProjectId, cancellationToken);
        if (deptIds.Count > 0)
            return deptIds;

        // 3. Only when there is no project/snapshot authoritative scope:
        // return null to allow caller to fall back to formation scope.
        return null;
    }

    public async Task<ProjectSupervisorConfirmation> GetSupervisorConfirmationAsync(
        long projectId,
        CancellationToken cancellationToken)
    {
        var project = await context.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.TeamId })
            .SingleOrDefaultAsync(cancellationToken);
        if (project is null)
            return new ProjectSupervisorConfirmation(false, false, []);

        var primaryAssignment = await context.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary)
            .Select(a => new
            {
                a.Id,
                UserMajorId = a.SupervisorProfile.User.MajorId,
                DepartmentId = a.SupervisorProfile.User.DepartmentId,
                Expertise = a.SupervisorProfile.SupervisorExpertises.Select(e => e.ExpertiseName).ToList()
            })
            .FirstOrDefaultAsync(cancellationToken);
        var hasPrimary = primaryAssignment is not null;

        var scope = await GetTeamScopeAsync(project.TeamId, cancellationToken);
        var projectMajors = await context.ProjectMajors.AsNoTracking()
            .Where(pm => pm.ProjectId == projectId)
            .Select(pm => new { pm.MajorId, pm.Major.DepartmentId })
            .OrderBy(pm => pm.MajorId)
            .ToListAsync(cancellationToken);

        var isInterdisciplinary = scope?.ProjectMode == "INTERDISCIPLINARY"
            || (scope is null && projectMajors.Count > 1);
        if (!isInterdisciplinary)
            return new ProjectSupervisorConfirmation(hasPrimary, false, []);

        var confirmedMentorMajors = (await context.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId != null)
            .Select(a => a.MajorId!.Value)
            .ToListAsync(cancellationToken)).ToHashSet();

        var requiredMajorIds = (scope is not null
            ? scope.Requirements.Select(r => r.MajorId).Concat(projectMajors.Select(pm => pm.MajorId))
            : projectMajors.Select(pm => pm.MajorId))
            .Distinct()
            .ToList();

        if (primaryAssignment is not null && requiredMajorIds.Count > 0)
        {
            var requiredMajorRefs = await context.Majors.AsNoTracking()
                .Where(m => requiredMajorIds.Contains(m.Id))
                .Select(m => new AIPMS.Domain.Supervisors.RequiredMajorRef(m.Id, m.DepartmentId, m.Code, m.Name))
                .ToListAsync(cancellationToken);
            foreach (var coveredMajorId in AIPMS.Domain.Supervisors.PrimarySupervisorCoverage.ResolveCoveredMajorIds(
                primaryAssignment.UserMajorId,
                primaryAssignment.DepartmentId,
                primaryAssignment.Expertise,
                requiredMajorRefs))
            {
                confirmedMentorMajors.Add(coveredMajorId);
            }
        }

        var missingMentorMajors = requiredMajorIds
            .Where(m => !confirmedMentorMajors.Contains(m))
            .ToArray();

        return new ProjectSupervisorConfirmation(hasPrimary, true, missingMentorMajors);
    }

    public async Task<AIPMS.Application.Features.Topics.DTOs.TopicSimilarityResultDto> CheckProposalSimilarityAsync(
        long teamId,
        string title,
        IReadOnlyList<string> keywords,
        string domain,
        long? excludeProjectId,
        CancellationToken cancellationToken)
    {
        var teamInfo = await context.Teams.AsNoTracking()
            .Where(t => t.Id == teamId)
            .Select(t => new { t.AcademicSemester.OrganizationId })
            .SingleOrDefaultAsync(cancellationToken);
        if (teamInfo is null)
            return new AIPMS.Application.Features.Topics.DTOs.TopicSimilarityResultDto(null, []);

        var scope = await GetTeamScopeAsync(teamId, cancellationToken);
        var leadDeptId = scope?.LeadDepartmentId
            ?? await context.TeamMembers.AsNoTracking()
                .Where(tm => tm.TeamId == teamId && tm.IsLeader && tm.LeftAt == null)
                .Select(tm => tm.User.DepartmentId)
                .FirstOrDefaultAsync(cancellationToken);

        var deptIds = new HashSet<long>();
        if (leadDeptId.HasValue) deptIds.Add(leadDeptId.Value);
        if (scope?.Requirements is { Count: > 0 } reqs)
        {
            var reqMajorIds = reqs.Select(r => r.MajorId).Distinct().ToArray();
            var reqDeptIds = await context.Majors.AsNoTracking()
                .Where(m => reqMajorIds.Contains(m.Id))
                .Select(m => m.DepartmentId)
                .Distinct()
                .ToArrayAsync(cancellationToken);
            foreach (var d in reqDeptIds) deptIds.Add(d);
        }

        return await new TopicRepository(context).CheckSimilarityAsync(
            teamInfo.OrganizationId,
            leadDeptId,
            title,
            keywords,
            domain,
            3,
            null,
            excludeProjectId,
            cancellationToken,
            deptIds);
    }

    public Task<bool> HasOpenAppealsAsync(long projectId, CancellationToken cancellationToken) =>
        context.Set<ResultAppealRequest>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == projectId && (a.Status == "PENDING" || a.Status == "UNDER_REVIEW"), cancellationToken);

    public async Task<bool> IsWorkingAgreementReadyForActivationAsync(long projectId, CancellationToken cancellationToken)
    {
        var readiness = await Services.Projects.WorkingAgreementGuard.Read(context, projectId, cancellationToken);
        return !readiness.Required || readiness.Status == "READY";
    }
}

