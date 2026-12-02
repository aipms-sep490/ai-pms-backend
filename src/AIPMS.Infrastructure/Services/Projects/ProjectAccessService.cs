using System.Linq;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Security;
using AIPMS.Infrastructure.Persistence.Generated;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class ProjectAccessService(AipmsDbContext context, TimeProvider? clock = null) : IProjectAccessService
{
    public async Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken cancellationToken = default)
    {
        _ = clock;
        var actor = await context.Users.AsNoTracking().Where(u => u.Id == userId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId,
                HasScope = u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive,
                Roles = u.UserRoleUsers.Select(r => r.Role.Code).ToArray() }).SingleOrDefaultAsync(cancellationToken);
        if (actor is null || !await context.Projects.AnyAsync(p => p.Id == projectId, cancellationToken)) return false;
        if (actor.Roles.Contains(AppRoles.Admin)) return true;
        if (!actor.HasScope) return false;
        if (actor.Roles.Contains(AppRoles.DepartmentStaff) && actor.DepartmentId is long departmentId)
        {
            var scope = await ProjectAcademicScopeReader.ReadAsync(context, projectId, cancellationToken);
            if (scope.DepartmentIds.Contains(departmentId)) return true;
        }
        var isStudent = actor.Roles.Contains(AppRoles.Student);
        var isLecturer = actor.Roles.Contains(AppRoles.Lecturer);
        // A pending supervisor request never grants workspace, file, or deliverable access.
        return await context.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId
            && ((isStudent
                    && p.Team.TeamMembers.Any(m => m.UserId == userId && m.LeftAt == null))
                || (isLecturer
                    && (p.SupervisorAssignments.Any(a => (a.EndedAt == null || p.Status == "ARCHIVED") && a.SupervisorProfile.UserId == userId)
                        || ((p.Status == "FINAL_SUBMISSION" || p.Status == "COMPLETED" || p.Status == "ARCHIVED")
                            && (context.Set<AIPMS.Infrastructure.Persistence.Models.EvaluationAssignment>().Any(a => a.ProjectId == projectId && a.EvaluatorId == userId && a.Status != "REVOKED")
                                || context.Set<AIPMS.Infrastructure.Persistence.Models.DefenseCommittee>().Any(c => c.ProjectId == projectId && c.Members.Any(m => m.UserId == userId))))))),
            cancellationToken);
    }
}

