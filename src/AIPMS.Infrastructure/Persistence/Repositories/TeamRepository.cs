using System.Data;
using System.Linq.Expressions;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Teams.Abstractions;
using AIPMS.Application.Features.Teams.Models;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Team = AIPMS.Infrastructure.Persistence.Generated.Models.Team;
using TeamInvitation = AIPMS.Infrastructure.Persistence.Generated.Models.TeamInvitation;
using TeamMember = AIPMS.Infrastructure.Persistence.Generated.Models.TeamMember;
using User = AIPMS.Infrastructure.Persistence.Generated.Models.User;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class TeamRepository(AipmsDbContext context) : ITeamRepository
{
    public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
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
            if (IsWriteConflict(exception))
                throw new ConflictException("Team membership changed concurrently or a team code/invitation already exists. Refresh and retry.");
            throw;
        }
    }

    private static bool IsWriteConflict(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is SqlException { Number: 1205 or 2601 or 2627 }) return true;
        return false;
    }

    // Every roster mutation acquires the same team update/range lock before checking capacity.
    // Serializable membership reads + unique filtered indexes arbitrate cross-team races.
    public async Task<TeamSnapshot?> GetAsync(long teamId, CancellationToken ct)
    {
        var query = context.Database.CurrentTransaction is null
            ? context.Teams.Where(t => t.Id == teamId)
            : context.Teams.FromSqlInterpolated(
                $"SELECT * FROM dbo.teams WITH (UPDLOCK, HOLDLOCK) WHERE id = {teamId}");
        var team = await query.SingleOrDefaultAsync(ct);
        if (team is null) return null;
        var memberships = await context.TeamMembers.Where(m => m.TeamId == teamId && m.LeftAt == null)
            .Select(m => new { m.UserId, m.IsLeader }).ToListAsync(ct);
        var ids = memberships.Select(m => m.UserId).ToArray();
        var students = await context.Users.Where(u => ids.Contains(u.Id)).Select(StudentProjection).ToListAsync(ct);
        var members = students.Select(s => s with { IsLeader = memberships.Single(m => m.UserId == s.UserId).IsLeader }).ToArray();
        var statuses = await context.Projects.Where(p => p.TeamId == teamId).Select(p => p.Status).ToListAsync(ct);
        var configuration = await context.Set<TeamAcademicConfiguration>().AsNoTracking()
            .Include(c => c.Requirements).SingleOrDefaultAsync(c => c.TeamId == teamId, ct);
        return new TeamSnapshot(team.Id, team.AcademicSemesterId, team.Code, team.Name,
            team.Description, team.Status, members, statuses, configuration?.ToScope());
    }

    public async Task ValidateAcademicScopeAsync(TeamAcademicScope scope, long organizationId, CancellationToken ct)
    {
        var ids = scope.Requirements.Select(r => r.MajorId).ToArray();
        var majors = await context.Majors.Where(m => ids.Contains(m.Id) && m.IsActive
            && m.Department.IsActive && m.Department.Organization.IsActive && m.Department.OrganizationId == organizationId)
            .Select(m => new { m.Id, m.DepartmentId }).ToListAsync(ct);
        if (majors.Count != ids.Length || !majors.Any(m => m.DepartmentId == scope.LeadDepartmentId)
            || (scope.ProjectMode == "SINGLE_MAJOR" && majors.SingleOrDefault()?.DepartmentId != scope.LeadDepartmentId))
            throw new ConflictException("All required majors and the lead department must be active and in the team's organization; the lead department must participate.", WorkflowErrorCodes.InvalidAcademicScope);
    }

    public async Task SetAcademicScopeAsync(long teamId, TeamAcademicScope scope, Guid? expectedToken, CancellationToken ct)
    {
        var entity = await context.Set<TeamAcademicConfiguration>().Include(c => c.Requirements)
            .SingleOrDefaultAsync(c => c.TeamId == teamId, ct);
        if (entity?.ConcurrencyToken != expectedToken)
            throw new ConflictException("Academic scope changed. Refresh and retry with its current concurrency token.", WorkflowErrorCodes.StaleConcurrencyToken);
        if (entity is null)
        {
            entity = new TeamAcademicConfiguration { TeamId = teamId };
            context.Add(entity);
        }
        entity.ProjectMode = scope.ProjectMode; entity.PrimaryMajorId = scope.PrimaryMajorId;
        entity.LeadDepartmentId = scope.LeadDepartmentId; entity.ConcurrencyToken = Guid.NewGuid();
        entity.TrackCode = scope.TrackCode;
        entity.HasIntegrationDeliverable = scope.HasIntegrationDeliverable;
        entity.MktAttributionLimitsNote = string.IsNullOrWhiteSpace(scope.MktAttributionLimitsNote) ? null : scope.MktAttributionLimitsNote.Trim();
        // Removing a requirement cascades its structured responsibilities. Restoring
        // the old scope must not revive an eligibility check for the deleted content.
        if (entity.ResponsibilityVersion.HasValue) entity.ResponsibilityVersion = Guid.NewGuid();
        var ids = scope.Requirements.Select(r => r.MajorId).ToArray();
        context.RemoveRange(entity.Requirements.Where(r => !ids.Contains(r.MajorId)));
        foreach (var requirement in scope.Requirements)
        {
            var row = entity.Requirements.SingleOrDefault(r => r.MajorId == requirement.MajorId);
            if (row is null)
            {
                row = new TeamMajorRequirement { TeamId = teamId, MajorId = requirement.MajorId };
                entity.Requirements.Add(row);
            }
            row.MinMembers = requirement.MinMembers; row.MaxMembers = requirement.MaxMembers;
            row.Responsibility = requirement.Responsibility.Trim();
        }
        var drafts = await context.Projects.Where(p => p.TeamId == teamId && (p.Status == "DRAFT" || p.Status == "REVISION_REQUIRED")).ToListAsync(ct);
        foreach (var draft in drafts)
            context.Entry(draft).Property(p => p.UpdatedAt).IsModified = true;
        await SaveAsync(ct);
    }

    private static readonly Expression<Func<User, TeamParticipant>> StudentProjection = u =>
        new TeamParticipant(u.Id, u.FullName, u.MajorId,
            u.Major != null ? u.Major.Department.OrganizationId : null,
            u.Status == "ACTIVE" && u.AcademicProfileStatus == "VERIFIED" && u.UserRoleUsers.Any(r => r.Role.Code == "STUDENT")
                && u.Major != null && u.Major.IsActive && u.Major.Department.IsActive
                && u.Major.Department.Organization.IsActive
                && u.DepartmentId == u.Major.DepartmentId, false);

    public Task<TeamParticipant?> GetStudentAsync(long userId, CancellationToken ct) =>
        context.Users.Where(u => u.Id == userId && u.Status == "ACTIVE"
            && u.UserRoleUsers.Any(r => r.Role.Code == "STUDENT")
            && u.AcademicProfileStatus == "VERIFIED")
            .Select(StudentProjection).SingleOrDefaultAsync(ct);

    public Task<long?> GetCurrentTeamIdAsync(long semesterId, long userId, CancellationToken ct) =>
        context.TeamMembers.Where(m => m.AcademicSemesterId == semesterId && m.UserId == userId && m.LeftAt == null)
            .Select(m => (long?)m.TeamId).SingleOrDefaultAsync(ct);

    public async Task<TeamRegistrationWindow?> GetOpenWindowAsync(long semesterId, DateTime now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now);
        var periods = await context.ProjectPeriods
            .Where(p => p.AcademicSemesterId == semesterId && p.PeriodType == "REGISTRATION"
                && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt
                && (!context.Set<PeriodPolicyVersion>().Any(v => v.ProjectPeriodId == p.Id && v.Status != "DRAFT")
                    || context.Set<PeriodPolicyVersion>().Any(v => v.ProjectPeriodId == p.Id && v.Version == p.PolicyVersion
                        && v.Status != "DRAFT" && v.EffectiveFrom <= now && now < v.EffectiveTo))
                && p.AcademicSemester.Status == "ACTIVE"
                && p.AcademicSemester.StartDate <= today && today <= p.AcademicSemester.EndDate
                && p.AcademicSemester.Organization.IsActive)
            .OrderBy(p => p.Id).Select(p => new TeamRegistrationWindow(
                p.Id, p.AcademicSemesterId, p.AcademicSemester.OrganizationId, p.EndAt,
                p.AllowedProjectModes, p.AllowedProposalSources, p.PolicyVersion))
            .Take(2).ToListAsync(ct);
        return periods.Count == 1 ? periods[0] : null;
    }

    public async Task<bool> HasExpiredRegistrationWindowAsync(long semesterId, DateTime now, CancellationToken ct)
    {
        var hasOpen = await context.ProjectPeriods.AsNoTracking()
            .AnyAsync(p => p.AcademicSemesterId == semesterId && p.PeriodType == "REGISTRATION"
                && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt, ct);
        if (hasOpen) return false;
        return await context.ProjectPeriods.AsNoTracking()
            .AnyAsync(p => p.AcademicSemesterId == semesterId && p.PeriodType == "REGISTRATION"
                && (p.Status == "ACTIVE" || p.Status == "CLOSED") && p.EndAt <= now, ct);
    }

    public async Task<StudentQualificationEligibility> GetQualificationEligibilityAsync(
        long userId, long semesterId, DateTime now, CancellationToken ct)
    {
        var policy = await (
            from period in context.ProjectPeriods.AsNoTracking()
            where period.AcademicSemesterId == semesterId
                && period.PeriodType == "REGISTRATION"
                && period.Status != "ARCHIVED"
            join qualificationPolicy in context.Set<ProjectPeriodQualificationPolicy>().AsNoTracking()
                on period.Id equals qualificationPolicy.ProjectPeriodId into qualificationPolicies
            from qualificationPolicy in qualificationPolicies.DefaultIfEmpty()
            orderby (period.StartAt <= now && now < period.EndAt ? 0 : 1), period.StartAt descending, period.Id descending
            select qualificationPolicy)
            .FirstOrDefaultAsync(ct);

        if (policy is null || !policy.RequireStudentQualification)
            return new(false, true, "NOT_REQUIRED", null);

        var currentOrganizationId = await context.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.Major != null)
            .Select(u => (long?)u.Major!.Department.OrganizationId)
            .SingleOrDefaultAsync(ct);

        var qualification = await context.Set<StudentQualification>().AsNoTracking()
            .Where(q => q.UserId == userId
                && q.QualificationType == policy.QualificationType
                && currentOrganizationId.HasValue
                && q.OrganizationId == currentOrganizationId.Value)
            .Select(q => new
            {
                q.TrainingStatus,
                q.VerificationStatus,
                q.CertificateNumber,
                q.CertificateFileId,
                q.ExpiresAt
            })
            .SingleOrDefaultAsync(ct);

        if (qualification is null)
            return new(true, false, "MISSING", "QUALIFICATION_REQUIRED");

        if (qualification.TrainingStatus != "TRAINING_COMPLETED")
            return new(true, false, qualification.TrainingStatus, "TRAINING_INCOMPLETE");

        if (qualification.VerificationStatus == "PENDING_VERIFICATION")
            return new(true, false, qualification.VerificationStatus, "QUALIFICATION_PENDING_VERIFICATION");

        if (qualification.VerificationStatus == "REJECTED")
            return new(true, false, qualification.VerificationStatus, "QUALIFICATION_REJECTED");

        if (qualification.VerificationStatus == "EXPIRED")
            return new(true, false, qualification.VerificationStatus, "CERTIFICATE_EXPIRED");

        if (qualification.VerificationStatus != "VERIFIED")
            return new(true, false, qualification.VerificationStatus, "QUALIFICATION_REQUIRED");

        if (policy.RequireCertificate
            && string.IsNullOrWhiteSpace(qualification.CertificateNumber)
            && !qualification.CertificateFileId.HasValue)
            return new(true, false, qualification.VerificationStatus, "CERTIFICATE_MISSING");

        if (policy.CheckExpiration
            && qualification.ExpiresAt.HasValue
            && qualification.ExpiresAt.Value <= now)
            return new(true, false, "EXPIRED", "CERTIFICATE_EXPIRED", qualification.ExpiresAt);

        return new(true, true, qualification.VerificationStatus, null, qualification.ExpiresAt);
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Team writes require an explicit transaction.");
        await context.SaveChangesAsync(ct);
    }

    public async Task<long> CreateAsync(long semesterId, string code, string name, string? description,
        long actorId, DateTime now, CancellationToken ct)
    {
        var team = new Team
        {
            AcademicSemesterId = semesterId, Code = code, Name = name, Description = description,
            Status = "FORMING", CreatedBy = actorId, CreatedAt = now, UpdatedAt = now
        };
        context.Teams.Add(team);
        await SaveAsync(ct);
        return team.Id;
    }

    public async Task UpdateAsync(long teamId, string name, string? description, string status, DateTime now, CancellationToken ct)
    {
        var team = await context.Teams.SingleAsync(t => t.Id == teamId, ct);
        team.Name = name;
        team.Description = description;
        team.Status = status;
        team.UpdatedAt = now;
        await SaveAsync(ct);
    }

    public async Task AddMemberAsync(long teamId, long semesterId, long userId, bool isLeader, DateTime now, CancellationToken ct)
    {
        // (team_id, user_id) is unique even after leaving; reactivate, never insert a duplicate.
        var member = await context.TeamMembers.SingleOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId, ct);
        if (member is null)
        {
            member = new TeamMember { TeamId = teamId, AcademicSemesterId = semesterId, UserId = userId, CreatedAt = now };
            context.TeamMembers.Add(member);
        }
        else if (member.LeftAt is null)
            throw new ConflictException("The student is already an active member.");
        member.IsLeader = isLeader;
        member.JoinedAt = now;
        member.MembershipGeneration = Guid.NewGuid();
        member.LeftAt = null;
        member.UpdatedAt = now;
        await SaveAsync(ct);
    }

    public async Task RemoveMemberAsync(long teamId, long userId, DateTime now, CancellationToken ct)
    {
        var member = await context.TeamMembers.SingleAsync(m => m.TeamId == teamId && m.UserId == userId && m.LeftAt == null, ct);
        member.LeftAt = now;
        member.IsLeader = false;
        member.UpdatedAt = now;
        await SaveAsync(ct);
    }

    public async Task TransferLeaderAsync(long teamId, long oldLeaderId, long newLeaderId, DateTime now, CancellationToken ct)
    {
        if (oldLeaderId > 0)
        {
            var oldLeader = await context.TeamMembers.SingleAsync(
                m => m.TeamId == teamId && m.UserId == oldLeaderId && m.LeftAt == null && m.IsLeader, ct);
            oldLeader.IsLeader = false;
            oldLeader.UpdatedAt = now;
            // Two saves inside ONE transaction respect the unique active-leader index.
            await SaveAsync(ct);
        }
        var newLeader = await context.TeamMembers.SingleAsync(m => m.TeamId == teamId && m.UserId == newLeaderId && m.LeftAt == null, ct);
        newLeader.IsLeader = true;
        newLeader.UpdatedAt = now;
        await SaveAsync(ct);
    }

    private static readonly Expression<Func<TeamInvitation, TeamInvitationData>> InvitationProjection = i =>
        new TeamInvitationData(i.Id, i.TeamId, i.InvitedUserId, i.InvitedBy,
            i.Status, i.Message, i.ExpiresAt, i.RespondedAt, i.CreatedAt,
            i.Team.Name, i.InvitedByNavigation.FullName, i.InvitedUser.FullName);

    public Task<TeamInvitationData?> GetInvitationAsync(long invitationId, CancellationToken ct) =>
        context.TeamInvitations.Where(i => i.Id == invitationId).Select(InvitationProjection).SingleOrDefaultAsync(ct);

    public Task<TeamInvitationData?> GetPendingInvitationAsync(long teamId, long userId, CancellationToken ct) =>
        context.TeamInvitations.Where(i => i.TeamId == teamId && i.InvitedUserId == userId && i.Status == "PENDING")
            .Select(InvitationProjection).SingleOrDefaultAsync(ct);

    public async Task<TeamInvitationData> InviteAsync(long teamId, long invitedUserId, long actorId,
        string? message, DateTime expiresAt, DateTime now, CancellationToken ct)
    {
        var invitation = new TeamInvitation
        {
            TeamId = teamId, InvitedUserId = invitedUserId, InvitedBy = actorId, Message = message,
            Status = "PENDING", ExpiresAt = expiresAt, CreatedAt = now, UpdatedAt = now
        };
        context.TeamInvitations.Add(invitation);
        await SaveAsync(ct);
        return (await GetInvitationAsync(invitation.Id, ct))!;
    }

    public async Task RespondAsync(long invitationId, string status, DateTime now, CancellationToken ct)
    {
        var invitation = await context.TeamInvitations.SingleAsync(i => i.Id == invitationId, ct);
        invitation.Status = status;
        invitation.RespondedAt = now;
        invitation.UpdatedAt = now;
        await SaveAsync(ct);
    }

    public async Task<PagedResult<TeamInvitationData>> GetInvitationsAsync(long userId, long? teamId,
        int page, int pageSize, CancellationToken ct)
    {
        var query = teamId.HasValue
            ? context.TeamInvitations.Where(i => i.TeamId == teamId)
            : context.TeamInvitations.Where(i => i.InvitedUserId == userId);
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Select(InvitationProjection).ToListAsync(ct);
        return new PagedResult<TeamInvitationData>(items, page, pageSize, count);
    }

    public async Task<bool> CanUserViewTeamAsync(long teamId, long userId, DateTime now, CancellationToken ct)
    {
        var user = await context.Users.AsNoTracking().Where(u => u.Id == userId && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.DepartmentId,
                Admin = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.Admin),
                Lecturer = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.Lecturer),
                Student = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.Student),
                Staff = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.DepartmentStaff)
            }).SingleOrDefaultAsync(ct);
        if (user is null) return false;
        if (user.Admin) return true;

        if (user.Student && await context.TeamMembers.AnyAsync(m => m.TeamId == teamId && m.UserId == userId && m.LeftAt == null, ct))
            return true;

        if (user.Lecturer)
        {
            var isInvitedOrAssigned = await context.Projects.AnyAsync(p => p.TeamId == teamId && (
                p.SupervisorAssignments.Any(a => a.SupervisorProfile.UserId == userId && a.EndedAt == null)
                || p.SupervisorRequests.Any(r => r.SupervisorProfile.UserId == userId
                    && (r.Status == "ACCEPTED" || (r.Status == "PENDING" && (r.ExpiresAt == null || r.ExpiresAt > now))))
            ), ct);
            if (isInvitedOrAssigned) return true;
        }

        if (user.Staff && user.DepartmentId.HasValue)
        {
            var config = await context.Set<TeamAcademicConfiguration>().AsNoTracking()
                .Include(c => c.Requirements)
                .SingleOrDefaultAsync(c => c.TeamId == teamId, ct);
            if (config != null)
            {
                if (config.LeadDepartmentId == user.DepartmentId.Value) return true;
                var reqMajorIds = config.Requirements.Select(r => r.MajorId).ToArray();
                if (await context.Majors.AnyAsync(m => reqMajorIds.Contains(m.Id) && m.DepartmentId == user.DepartmentId.Value, ct))
                    return true;
            }
            else
            {
                if (await context.TeamMembers.AnyAsync(m => m.TeamId == teamId && m.User.DepartmentId == user.DepartmentId.Value && m.LeftAt == null, ct))
                    return true;
            }
        }

        return false;
    }

    public async Task CancelAllPendingInvitationsAsync(long teamId, DateTime now, CancellationToken ct)
    {
        var pending = await context.TeamInvitations
            .Where(i => i.TeamId == teamId && i.Status == "PENDING")
            .ToListAsync(ct);
        if (pending.Count == 0) return;
        foreach (var inv in pending)
        {
            inv.Status = "CANCELLED";
            inv.RespondedAt = now;
            inv.UpdatedAt = now;
        }
        await SaveAsync(ct);
    }

    public async Task<long?> GetTeamLeadDepartmentIdAsync(long teamId, CancellationToken ct)
    {
        var configured = await context.Set<TeamAcademicConfiguration>().AsNoTracking()
            .Where(c => c.TeamId == teamId)
            .Select(c => (long?)c.LeadDepartmentId)
            .SingleOrDefaultAsync(ct);
        if (configured.HasValue) return configured;

        var projectId = await context.Projects.AsNoTracking()
            .Where(p => p.TeamId == teamId)
            .OrderByDescending(p => p.Id)
            .Select(p => (long?)p.Id)
            .FirstOrDefaultAsync(ct);
        if (projectId.HasValue)
        {
            var scope = await AIPMS.Infrastructure.Services.Projects.ProjectAcademicScopeReader.ReadAsync(context, projectId.Value, ct);
            if (scope.LeadDepartmentId.HasValue) return scope.LeadDepartmentId;
        }

        return await context.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == teamId && m.LeftAt == null)
            .OrderByDescending(m => m.IsLeader).ThenBy(m => m.Id)
            .Select(m => m.User.Major != null ? (long?)m.User.Major.DepartmentId : m.User.DepartmentId)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<(bool IsStaff, bool IsAdmin, long? DepartmentId)> GetStaffActorScopeAsync(long userId, CancellationToken ct)
    {
        var info = await context.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.DepartmentId,
                HasActiveDept = u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive,
                IsStaff = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.DepartmentStaff),
                IsAdmin = u.UserRoleUsers.Any(r => r.Role.Code == AIPMS.Application.Common.Security.AppRoles.Admin)
            })
            .SingleOrDefaultAsync(ct);
        if (info is null) return (false, false, null);
        return (info.IsStaff && info.HasActiveDept, info.IsAdmin, info.DepartmentId);
    }

    public async Task NotifyTeamMembersAsync(long teamId, long actorUserId, string notificationType, string title, string content, DateTime now, CancellationToken ct)
    {
        var memberIds = await context.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == teamId && m.LeftAt == null)
            .Select(m => m.UserId)
            .ToArrayAsync(ct);
        if (memberIds.Length == 0) return;
        await AIPMS.Infrastructure.Services.Projects.V4WorkflowNotificationHelper.EmitAsync(
            context, actorUserId, notificationType, title, content, "TEAM", teamId, memberIds, now, enqueueEmail: false, ct);
    }
}
