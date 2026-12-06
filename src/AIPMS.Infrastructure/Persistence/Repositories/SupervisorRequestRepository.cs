using System.Data;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Supervisors.Abstractions;
using AIPMS.Application.Features.Supervisors.Models;
using AIPMS.Domain.Projects;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Mappers;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupervisorRequest = AIPMS.Infrastructure.Persistence.Generated.Models.SupervisorRequest;
using SupervisorAssignment = AIPMS.Infrastructure.Persistence.Generated.Models.SupervisorAssignment;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class SupervisorRequestRepository(
    AipmsDbContext context,
    AIPMS.Application.Abstractions.Projects.IProjectActivationService? activationService = null) : ISupervisorRequestRepository
{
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
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            context.ChangeTracker.Clear();
            if (IsConflict(ex))
                throw new ConflictException("The request, project or supervisor changed concurrently. Reload and retry.");
            throw;
        }
    }

    public async Task LockRequestAsync(long requestId, CancellationToken ct)
    {
        RequireTransaction();
        await context.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.supervisor_requests WITH (UPDLOCK, HOLDLOCK) WHERE id = {requestId}")
            .ToListAsync(ct);
    }

    public async Task LockSupervisorAndProjectAsync(long profileId, long projectId, CancellationToken ct)
    {
        RequireTransaction();
        // Serialize capacity checks for the same supervisor across different projects,
        // then protect the project's single active assignment even for different supervisors.
        var profiles = await context.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.supervisor_profiles WITH (UPDLOCK, HOLDLOCK) WHERE id = {profileId}")
            .ToListAsync(ct);
        if (profiles.Count == 0) throw new NotFoundException("SupervisorProfile", profileId);
        await AcademicAssignmentGuard.LockProjectAsync(context, projectId, ct);
    }

    public Task<bool> IsTeamLeaderAsync(long projectId, long userId, CancellationToken ct) =>
        context.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId
            && p.Team.TeamMembers.Any(m => m.UserId == userId && m.IsLeader && m.LeftAt == null), ct);

    public Task<SupervisorRequestModel?> GetAsync(long requestId, CancellationToken ct) =>
        context.SupervisorRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(SupervisorRequestMapper.Projection).SingleOrDefaultAsync(ct);

    public async Task<PagedResult<SupervisorRequestModel>> SearchAsync(SupervisorRequestSearch search, CancellationToken ct)
    {
        if (search.ProjectId is null && search.SupervisorUserId is null)
            throw new InvalidOperationException("Supervisor request queries must have a project or inbox scope.");
        var query = context.SupervisorRequests.AsNoTracking();
        if (search.ProjectId.HasValue) query = query.Where(r => r.ProjectId == search.ProjectId);
        if (search.SupervisorUserId.HasValue) query = query.Where(r => r.SupervisorProfile.UserId == search.SupervisorUserId);
        if (search.Status is not null) query = query.Where(r => r.Status == search.Status);
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Skip((search.Page - 1) * search.PageSize).Take(search.PageSize)
            .Select(SupervisorRequestMapper.Projection).ToListAsync(ct);
        return new(items, search.Page, search.PageSize, count);
    }

    public Task<bool> HasPendingAsync(long projectId, long profileId, CancellationToken ct, string assignmentType = "PRIMARY", long? majorId = null) =>
        context.SupervisorRequests.AnyAsync(r => r.ProjectId == projectId
            && r.SupervisorProfileId == profileId && r.Status == "PENDING"
            && r.AssignmentType == assignmentType && r.MajorId == majorId, ct);

    public async Task<bool> HasConflictingRoleAsync(long projectId, long profileId, string assignmentType, CancellationToken ct)
    {
        if (await HasActiveConflictingRoleAssignmentAsync(projectId, profileId, assignmentType, ct))
            return true;
        return await context.SupervisorRequests.AnyAsync(r => r.ProjectId == projectId
            && r.SupervisorProfileId == profileId
            && r.Status == "PENDING"
            && r.AssignmentType != assignmentType, ct);
    }

    public Task<bool> HasActiveConflictingRoleAssignmentAsync(long projectId, long profileId, string assignmentType, CancellationToken ct) =>
        context.SupervisorAssignments.AnyAsync(a => a.ProjectId == projectId
            && a.SupervisorProfileId == profileId
            && a.EndedAt == null
            && a.AssignmentType != assignmentType, ct);

    public Task<int> CountPendingForSlotAsync(long projectId, string assignmentType, long? majorId, CancellationToken ct) =>
        context.SupervisorRequests.CountAsync(r => r.ProjectId == projectId
            && r.Status == "PENDING"
            && r.AssignmentType == assignmentType && r.MajorId == majorId, ct);

    public async Task<SupervisorWorkload> GetWorkloadAsync(long profileId, long semesterId, CancellationToken ct, long? excludeProjectId = null)
    {
        var workload = await context.SupervisorProfiles.AsNoTracking().Where(p => p.Id == profileId)
            .Select(p => new
            {
                p.MaxActiveProjects,
                SemesterActive = p.SupervisorAssignments.Where(a => a.EndedAt == null
                        && a.Project.Status != "COMPLETED" && a.Project.Status != "ARCHIVED"
                        && a.ProjectId != excludeProjectId
                        && a.Project.Team.AcademicSemesterId == semesterId)
                    .Select(a => a.ProjectId).Distinct().Count()
            })
            .SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("SupervisorProfile", profileId);
        return new SupervisorWorkload(workload.MaxActiveProjects, workload.SemesterActive, workload.SemesterActive);
    }

    public async Task<SupervisorRequestModel> CreateAsync(long projectId, long profileId, long actorId,
        string? message, DateTime now, CancellationToken ct)
        => await CreateAsync(projectId, profileId, actorId, message, now, ct, "PRIMARY", null);

    public async Task<SupervisorRequestModel> CreateAsync(long projectId, long profileId, long actorId,
        string? message, DateTime now, CancellationToken ct, string assignmentType, long? majorId, int expiryDays = 7)
    {
        RequireTransaction();
        var effectiveDays = expiryDays is >= 1 and <= 30 ? expiryDays : 7;
        var request = new SupervisorRequest { ProjectId = projectId, SupervisorProfileId = profileId,
            RequestedBy = actorId, Status = "PENDING", RequestMessage = message,
            AssignmentType = assignmentType,
            MajorId = majorId,
            ExpiresAt = now.AddDays(effectiveDays),
            RequestedAt = now, CreatedAt = now, UpdatedAt = now };
        context.SupervisorRequests.Add(request);
        await context.SaveChangesAsync(ct);
        return (await GetAsync(request.Id, ct))!;
    }

    public async Task<SupervisorRequestModel> RespondAsync(long requestId, string status, string? message, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var request = await context.SupervisorRequests.SingleAsync(r => r.Id == requestId, ct);
        if (request.Status != "PENDING") throw new ConflictException("The request has already been processed.");
        request.Status = status;
        request.ResponseMessage = message;
        request.RespondedAt = now;
        request.UpdatedAt = now;
        await context.SaveChangesAsync(ct);
        return (await GetAsync(request.Id, ct))!;
    }

    public async Task<long> AssignAndActivateAsync(SupervisorRequestModel request, long actorId, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        await AcademicAssignmentGuard.EnsureSupervisorOrMentorAsync(context, request.ProjectId, request.SupervisorProfileId, ct);
        var project = await context.Projects.SingleAsync(p => p.Id == request.ProjectId, ct);
        void Transition(string next)
        {
            var currentStatus = Enum.Parse<ProjectStatus>(project.Status.Replace("_", ""), true);
            var nextStatus = Enum.Parse<ProjectStatus>(next.Replace("_", ""), true);
            if (!ProjectStateMachine.CanTransition(currentStatus, nextStatus))
                throw new ConflictException("The project cannot be activated from its current state.");
            context.ProjectStatusHistories.Add(new() { ProjectId = project.Id, OldStatus = project.Status,
                NewStatus = next, ChangedBy = actorId, ChangedAt = now, Reason = $"Supervisor request {request.Id} accepted." });
            project.Status = next;
        }
        var activated = false;
        if (project.Status is "APPROVED" or "SUPERVISOR_PENDING")
        {
            var wa = await WorkingAgreementGuard.Read(context, project.Id, ct);
            var waReady = !wa.Required || wa.Status == "READY";
            var hasPrimary = request.AssignmentType == "PRIMARY"
                || await context.SupervisorAssignments.AnyAsync(a => a.ProjectId == project.Id && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY", ct);

            // Check if any required interdisciplinary discipline mentors remain missing after this assignment
            var missingMentor = false;
            var snapshot = await context.Set<AIPMS.Infrastructure.Persistence.Models.ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => s.ProjectId == project.Id)
                .OrderByDescending(s => s.Id)
                .FirstOrDefaultAsync(ct);
            var evidence = snapshot is null ? null : ProjectAcademicScopeReader.ParseEvidence(snapshot.SnapshotJson);
            if (evidence is not null && evidence.Scope.ProjectMode == "INTERDISCIPLINARY")
            {
                var mentorMajorIds = (await context.SupervisorAssignments.AsNoTracking()
                    .Where(a => a.ProjectId == project.Id && a.EndedAt == null && a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId.HasValue)
                    .Select(a => a.MajorId!.Value)
                    .ToListAsync(ct)).ToHashSet();
                if (request.AssignmentType == "DISCIPLINE_MENTOR" && request.MajorId.HasValue)
                    mentorMajorIds.Add(request.MajorId.Value);

                long? primaryProfileId = request.AssignmentType == "PRIMARY"
                    ? request.SupervisorProfileId
                    : await context.SupervisorAssignments.AsNoTracking()
                        .Where(a => a.ProjectId == project.Id && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY")
                        .Select(a => (long?)a.SupervisorProfileId)
                        .FirstOrDefaultAsync(ct);

                if (primaryProfileId.HasValue)
                {
                    var primaryInfo = await context.SupervisorProfiles.AsNoTracking()
                        .Where(p => p.Id == primaryProfileId.Value)
                        .Select(p => new
                        {
                            UserMajorId = p.User.MajorId,
                            DepartmentId = p.User.DepartmentId,
                            Expertise = p.SupervisorExpertises.Select(e => e.ExpertiseName).ToList()
                        })
                        .SingleOrDefaultAsync(ct);
                    if (primaryInfo is not null)
                    {
                        var reqIds = evidence.Scope.Requirements.Select(r => r.MajorId).Distinct().ToArray();
                        var reqRefs = await context.Majors.AsNoTracking()
                            .Where(m => reqIds.Contains(m.Id))
                            .Select(m => new AIPMS.Domain.Supervisors.RequiredMajorRef(m.Id, m.DepartmentId, m.Code, m.Name))
                            .ToListAsync(ct);
                        foreach (var coveredMajorId in AIPMS.Domain.Supervisors.PrimarySupervisorCoverage.ResolveCoveredMajorIds(
                            primaryInfo.UserMajorId,
                            primaryInfo.DepartmentId,
                            primaryInfo.Expertise,
                            reqRefs))
                        {
                            mentorMajorIds.Add(coveredMajorId);
                        }
                    }
                }

                missingMentor = evidence.Scope.Requirements.Any(r => !mentorMajorIds.Contains(r.MajorId));
            }

            if (project.Status == "APPROVED")
                Transition("SUPERVISOR_PENDING");

            // TK-W1-18: Never throw/rollback GVHD acceptance when WorkingAgreement is incomplete;
            // hold in SUPERVISOR_PENDING until the final member accepts WA or Staff force-activates.
            if (hasPrimary && !missingMentor && waReady)
            {
                Transition("ACTIVE");
                activated = true;
            }
        }
        project.UpdatedAt = now;
        var assignment = new SupervisorAssignment { ProjectId = request.ProjectId,
            SupervisorProfileId = request.SupervisorProfileId, SupervisorRequestId = request.Id,
            IsPrimary = request.AssignmentType == "PRIMARY", AssignmentType = request.AssignmentType,
            MajorId = request.MajorId, AssignedBy = actorId, AssignedAt = now, CreatedAt = now, UpdatedAt = now };
        context.SupervisorAssignments.Add(assignment);
        await context.SaveChangesAsync(ct);
        await AIPMS.Infrastructure.Services.Projects.PolicyVersions.InheritSupervisorAsync(context, assignment.ProjectId, assignment.Id, now, ct);
        if (activated)
            await (activationService ?? new AIPMS.Infrastructure.Services.Projects.ProjectActivationService(context)).ApplyMilestoneTemplateAsync(request.ProjectId, actorId, now, ct);
        return assignment.Id;
    }

    public async Task<IReadOnlyList<SupervisorRequestModel>> GetOtherPendingAsync(long projectId, long requestId, CancellationToken ct) =>
        await context.SupervisorRequests.AsNoTracking().Where(r => r.ProjectId == projectId && r.Id != requestId && r.Status == "PENDING")
            .OrderBy(r => r.Id).Select(SupervisorRequestMapper.Projection).ToListAsync(ct);

    public async Task ExpireOverdueAsync(DateTime now, CancellationToken ct, long? projectId = null, long? requestId = null)
    {
        var query = context.SupervisorRequests.Where(r => r.Status == "PENDING" && r.ExpiresAt != null && r.ExpiresAt <= now);
        if (projectId.HasValue) query = query.Where(r => r.ProjectId == projectId.Value);
        if (requestId.HasValue) query = query.Where(r => r.Id == requestId.Value);
        var overdue = await query.ToListAsync(ct);
        if (overdue.Count == 0) return;
        foreach (var item in overdue)
        {
            item.Status = "EXPIRED";
            item.RespondedAt = now;
            item.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
    }

    private static bool IsConflict(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
            if (current is DbUpdateConcurrencyException || current is SqlException { Number: 1205 or 1222 or 2601 or 2627 }) return true;
        return false;
    }

    private void RequireTransaction()
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Supervisor request mutations require a transaction including permission checks and audit.");
    }
}
