using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ProjectHub;
using AIPMS.Application.Features.ProjectHub.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ProjectHubService(
    AipmsDbContext db,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock,
    IProjectAccessService projectAccess,
    AIPMS.Application.Features.Projects.Abstractions.IProjectHealthPulseCalculator? healthPulseCalculator = null,
    ILogger<ProjectHubService>? logger = null) : IProjectHubService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue ? current.UserId.Value : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private sealed record ProjectAccessContext(
        M.Project Project,
        bool HasBaseAccess,
        bool IsAdmin,
        bool IsScopedStaff,
        bool IsLeadStaff,
        bool IsPrimarySupervisor,
        bool IsMentor,
        bool IsTeamMember,
        bool IsTeamLeader,
        bool IsGateReviewer,
        IReadOnlyList<(string? Code, string? Name)> ScopedMajors);

    private static bool MatchesChannelDiscipline(string scope, IReadOnlyList<(string? Code, string? Name)> majors) =>
        DisciplineScopeResolver.MatchesAnyDiscipline(scope, majors);

    private async Task<ProjectAccessContext> LoadAccessAsync(long projectId, CancellationToken ct)
    {
        var actorId = Actor;
        var project = await db.Projects
            .Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .Include(p => p.ProjectMajors).ThenInclude(pm => pm.Major)
            .SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);

        var user = await db.Users.AsNoTracking()
            .Include(u => u.Major)
            .SingleOrDefaultAsync(u => u.Id == actorId && u.Status == "ACTIVE", ct)
            ?? throw new ForbiddenException();

        var now = Now;
        var hasBaseAccess = await projectAccess.CanAccessAsync(actorId, projectId, ct);
        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        var isScopedStaff = current.Roles.Contains(AppRoles.DepartmentStaff)
            && user.DepartmentId.HasValue && scope.DepartmentIds.Contains(user.DepartmentId.Value);
        var isLeadStaff = isScopedStaff && user.DepartmentId == scope.LeadDepartmentId;

        var supAssigns = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.SupervisorProfile.UserId == actorId && a.EndedAt == null)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId }).ToArrayAsync(ct);
        var isPrimary = supAssigns.Any(a => a.IsPrimary && a.AssignmentType == "PRIMARY");
        var isMentor = supAssigns.Length > 0 && !isPrimary;

        // CL-04 / BUG-11: Resolve ALL scoped majors cleanly from assignment/department truth;
        // for legacy MENTOR assignments where all active rows have MajorId == null, log a warning and fall back to User.Major.
        var scopedMajors = new List<(string? Code, string? Name)>();
        if (isMentor)
        {
            var mentorMajorIds = supAssigns
                .Where(a => a.MajorId.HasValue)
                .Select(a => a.MajorId!.Value)
                .Distinct()
                .ToArray();
            if (mentorMajorIds.Length > 0)
            {
                var majors = await db.Majors.AsNoTracking()
                    .Where(m => mentorMajorIds.Contains(m.Id))
                    .Select(m => new { m.Code, m.Name })
                    .ToListAsync(ct);
                scopedMajors.AddRange(majors.Select(m => ((string?)m.Code, (string?)m.Name)));
            }
            else
            {
                logger?.LogWarning(
                    "Legacy MENTOR assignment for user {UserId} on project {ProjectId} has no MajorId; falling back to User.Major.",
                    actorId,
                    projectId);
                if (user.Major is not null)
                    scopedMajors.Add((user.Major.Code, user.Major.Name));
            }
        }
        else if (isScopedStaff && !isLeadStaff && user.DepartmentId.HasValue)
        {
            var deptMajors = await db.Majors.AsNoTracking()
                .Where(m => scope.MajorIds.Contains(m.Id) && m.DepartmentId == user.DepartmentId.Value)
                .Select(m => new { m.Code, m.Name })
                .ToListAsync(ct);
            scopedMajors.AddRange(deptMajors.Select(m => ((string?)m.Code, (string?)m.Name)));
        }
        else if (user.Major is not null)
        {
            scopedMajors.Add((user.Major.Code, user.Major.Name));
        }

        var isGateReviewer = await db.GateReviewerAssignments.AsNoTracking()
            .AnyAsync(a => a.GateInstance.ProjectId == projectId && a.ReviewerId == actorId
                && a.Status != "REVOKED"
                && (a.ValidFrom == null || a.ValidFrom <= now)
                && (a.ValidUntil == null || now <= a.ValidUntil), ct);

        var member = project.Team.TeamMembers.FirstOrDefault(m => m.UserId == actorId && m.LeftAt == null);
        return new(project, hasBaseAccess, isAdmin, isScopedStaff, isLeadStaff, isPrimary, isMentor, member is not null, member?.IsLeader == true,
            isGateReviewer, scopedMajors);
    }

    private static void RequireProjectMemberOrStaff(ProjectAccessContext ctx)
    {
        if (!ctx.HasBaseAccess || (!ctx.IsScopedStaff && !ctx.IsPrimarySupervisor && !ctx.IsMentor && !ctx.IsTeamMember))
            throw new ForbiddenException("You do not have access to this project workspace.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private static void RequireGateReviewOrProjectAccess(ProjectAccessContext ctx, bool isActiveGateReviewer)
    {
        if (isActiveGateReviewer) return;
        RequireProjectMemberOrStaff(ctx);
    }

    private static void RequireActiveProject(ProjectAccessContext ctx)
    {
        if (!string.Equals(ctx.Project.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException(
                $"Project must be ACTIVE to perform this action (current status: {ctx.Project.Status}).",
                WorkflowErrorCodes.ProjectNotActive);
    }

    private static void RequireHealthPulseScope(ProjectAccessContext ctx)
    {
        if (!ctx.IsScopedStaff && !ctx.IsPrimarySupervisor && !ctx.IsMentor)
            throw new ForbiddenException("Only scoped Department Staff, Supervisors, or Mentors can view project health pulse.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private static void RequireAuditTimelineScope(ProjectAccessContext ctx)
    {
        if (!ctx.IsAdmin && !ctx.IsScopedStaff && !ctx.IsPrimarySupervisor && !ctx.IsMentor)
            throw new ForbiddenException("Only authorized Department Staff, Supervisors, Mentors, or Administrators can view audit timeline.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private static string NormalizeChannelScope(string scope)
    {
        var normalized = scope?.Trim().ToUpperInvariant() ?? "";
        if (normalized is not ("GENERAL" or "IT" or "MKT"))
            throw new DomainException("Channel scope must be GENERAL, IT, or MKT.", WorkflowErrorCodes.ValidationFailed);
        return normalized;
    }

    private static void RequireChannelAccess(ProjectAccessContext ctx, string channelScope)
    {
        RequireProjectMemberOrStaff(ctx);
        if (channelScope == "GENERAL") return;
        if (ctx.IsPrimarySupervisor || ctx.IsTeamLeader || ctx.IsLeadStaff) return;
        if (MatchesChannelDiscipline(channelScope, ctx.ScopedMajors)) return;
        throw new ForbiddenException($"You do not have access to the '{channelScope}' discipline channel.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    public async Task<SpecVersionDto> CreateSpecVersionAsync(long projectId, long deliverableId, CreateSpecVersionRequest input, CancellationToken ct)
    {
        var ctx = await LoadAccessAsync(projectId, ct);
        RequireProjectMemberOrStaff(ctx);
        RequireActiveProject(ctx);
        var deliverable = await db.Deliverables.SingleOrDefaultAsync(d => d.Id == deliverableId && d.ProjectId == projectId, ct)
            ?? throw new NotFoundException("Deliverable", deliverableId);

        var maxVer = await db.DeliverableVersions.Where(v => v.DeliverableId == deliverableId)
            .MaxAsync(v => (int?)v.VersionNumber, ct) ?? 0;
        var nextVer = maxVer + 1;
        var changelog = input.Changelog?.Trim();
        if (nextVer >= 2 && (string.IsNullOrWhiteSpace(changelog) || changelog.Length < 10))
            throw new DomainException("Revision versions (v2+) require a changelog of at least 10 characters.", WorkflowErrorCodes.ValidationFailed);

        var now = Now;
        var version = new M.DeliverableVersion
        {
            DeliverableId = deliverable.Id,
            VersionNumber = nextVer,
            SubmittedBy = Actor,
            SubmissionNote = input.SubmissionNote?.Trim(),
            Changelog = changelog,
            Status = "SUBMITTED",
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.DeliverableVersions.Add(version);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(Actor, "SPEC_VERSION_CREATED", "DELIVERABLE_VERSION", version.Id, new Dictionary<string, object?>
        {
            ["projectId"] = projectId,
            ["deliverableId"] = deliverableId,
            ["versionNumber"] = version.VersionNumber
        }), ct);

        return new(version.Id, version.DeliverableId, version.VersionNumber, version.Status,
            version.SubmissionNote, version.Changelog, version.SubmittedBy, version.SubmittedAt);
    }

    public async Task<SpecVersionCompareDto> CompareSpecVersionsAsync(long projectId, long deliverableId, int fromVersion, int toVersion, CancellationToken ct)
    {
        var ctx = await LoadAccessAsync(projectId, ct);
        RequireProjectMemberOrStaff(ctx);
        var versions = await db.DeliverableVersions.AsNoTracking()
            .Include(v => v.Files)
            .Where(v => v.DeliverableId == deliverableId && v.Deliverable.ProjectId == projectId
                && (v.VersionNumber == fromVersion || v.VersionNumber == toVersion))
            .ToArrayAsync(ct);

        var from = versions.FirstOrDefault(v => v.VersionNumber == fromVersion)
            ?? throw new NotFoundException("DeliverableVersion", fromVersion);
        var to = versions.FirstOrDefault(v => v.VersionNumber == toVersion)
            ?? throw new NotFoundException("DeliverableVersion", toVersion);

        var fromSet = from.Files.Select(f => $"{f.OriginalFileName}:{f.ChecksumSha256}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toSet = to.Files.Select(f => $"{f.OriginalFileName}:{f.ChecksumSha256}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = to.Files.Where(f => !fromSet.Contains($"{f.OriginalFileName}:{f.ChecksumSha256}")).Select(f => f.OriginalFileName).ToArray();
        var removed = from.Files.Where(f => !toSet.Contains($"{f.OriginalFileName}:{f.ChecksumSha256}")).Select(f => f.OriginalFileName).ToArray();
        var unchanged = to.Files.Where(f => fromSet.Contains($"{f.OriginalFileName}:{f.ChecksumSha256}")).Select(f => f.OriginalFileName).ToArray();

        static SpecVersionDto Map(M.DeliverableVersion v) =>
            new(v.Id, v.DeliverableId, v.VersionNumber, v.Status, v.SubmissionNote, v.Changelog, v.SubmittedBy, v.SubmittedAt);
        return new(deliverableId, Map(from), Map(to), added, removed, unchanged);
    }

    public async Task<IReadOnlyList<PinnedResourceDto>> ListPinnedResourcesAsync(long projectId, CancellationToken ct)
    {
        var ctx = await LoadAccessAsync(projectId, ct);
        RequireProjectMemberOrStaff(ctx);
        return await db.Set<ProjectPinnedResource>().AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new PinnedResourceDto(r.Id, r.ProjectId, r.ResourceType, r.Title, r.Url, r.CreatedBy, r.CreatedAt))
            .ToArrayAsync(ct);
    }

    public async Task<PinnedResourceDto> AddPinnedResourceAsync(long projectId, CreatePinnedResourceRequest input, CancellationToken ct)
    {
        var ctx = await LoadAccessAsync(projectId, ct);
        RequireProjectMemberOrStaff(ctx);
        RequireActiveProject(ctx);
        var type = input.ResourceType?.Trim().ToUpperInvariant() ?? "OTHER";
        if (type is not ("FIGMA" or "DRIVE" or "DOC" or "REPO_LINK" or "OTHER"))
            throw new DomainException("Resource type must be FIGMA, DRIVE, DOC, REPO_LINK, or OTHER.", WorkflowErrorCodes.ValidationFailed);
        if (string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.Url))
            throw new DomainException("Pinned resource title and URL are required.", WorkflowErrorCodes.ValidationFailed);

        var item = new ProjectPinnedResource
        {
            ProjectId = projectId,
            ResourceType = type,
            Title = input.Title.Trim(),
            Url = input.Url.Trim(),
            CreatedBy = Actor,
            CreatedAt = Now
        };
        db.Set<ProjectPinnedResource>().Add(item);
        await db.SaveChangesAsync(ct);
        return new(item.Id, item.ProjectId, item.ResourceType, item.Title, item.Url, item.CreatedBy, item.CreatedAt);
    }

    public async Task DeletePinnedResourceAsync(long projectId, long resourceId, CancellationToken ct)
    {
        var ctx = await LoadAccessAsync(projectId, ct);
        RequireProjectMemberOrStaff(ctx);
        RequireActiveProject(ctx);
        var item = await db.Set<ProjectPinnedResource>().SingleOrDefaultAsync(r => r.Id == resourceId && r.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectPinnedResource", resourceId);
        db.Set<ProjectPinnedResource>().Remove(item);
        await db.SaveChangesAsync(ct);
    }
}
