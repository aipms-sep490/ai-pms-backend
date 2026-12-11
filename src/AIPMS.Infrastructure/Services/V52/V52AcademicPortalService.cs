using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AIPMS.Infrastructure.Services.V52;

public sealed class V52AcademicPortalService(
    AipmsDbContext db,
    ICurrentUser current,
    IProjectRepository projects,
    IExternalResultSyncAdapter externalResults,
    IAuditTrail audit,
    IConfiguration config,
    TimeProvider clock) : IV52AcademicPortalService
{
    private long ActorId => current.IsAuthenticated && current.UserId is long id ? id : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private string DefaultUrl(string key, string fallback) =>
        config[$"ExternalPortals:{key}"] is { Length: > 0 } configured ? configured : fallback;

    public async Task<ExternalResultDto> GetExternalResultAsync(long projectId, CancellationToken ct = default)
    {
        await EnsureCanReadProjectAsync(projectId, ct);
        var portals = await ResolvePortalsForProjectAsync(projectId, ct);
        return await externalResults.GetProjectExternalResultAsync(projectId, portals.FapUrl, ct);
    }

    public async Task<ExternalPortalsDto> GetProjectExternalPortalsAsync(long projectId, CancellationToken ct = default)
    {
        await EnsureCanReadProjectAsync(projectId, ct);
        return await ResolvePortalsForProjectAsync(projectId, ct);
    }

    public async Task<ExternalPortalConfigDto> UpsertExternalPortalAsync(UpsertExternalPortalRequest request, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can configure external portals.", WorkflowErrorCodes.ScopeAccessDenied);

        var portalType = request.PortalType?.Trim().ToUpperInvariant() ?? "";
        if (portalType is not ("FLM" or "EDUNEXT" or "FAP"))
            throw new ValidationException(new Dictionary<string, string[]> { ["portalType"] = ["PortalType must be FLM, EDUNEXT, or FAP."] });

        var url = request.Url?.Trim() ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ValidationException(new Dictionary<string, string[]> { ["url"] = ["Portal URL must be a valid https:// URL."] });

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId)
            .Select(u => new { u.Id, u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        if (!actor.DepartmentId.HasValue || !actor.OrganizationId.HasValue)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        if (request.DepartmentId.HasValue && request.DepartmentId.Value != actor.DepartmentId.Value)
            throw new ForbiddenException("Cannot configure external portals outside your department.", WorkflowErrorCodes.ScopeAccessDenied);

        if (request.MajorId.HasValue)
        {
            var majorDept = await db.Majors.AsNoTracking()
                .Where(m => m.Id == request.MajorId.Value)
                .Select(m => (long?)m.DepartmentId)
                .SingleOrDefaultAsync(ct);
            if (majorDept != actor.DepartmentId.Value)
                throw new ForbiddenException("Major does not belong to your department.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        var targetDeptId = request.DepartmentId ?? actor.DepartmentId;
        var existing = await db.ExternalPortalConfigs.SingleOrDefaultAsync(x =>
            x.OrganizationId == actor.OrganizationId.Value &&
            x.AcademicSemesterId == request.AcademicSemesterId &&
            x.DepartmentId == targetDeptId &&
            x.MajorId == request.MajorId &&
            x.PortalType == portalType, ct);

        if (existing is null)
        {
            existing = new ExternalPortalConfig
            {
                OrganizationId = actor.OrganizationId.Value,
                AcademicSemesterId = request.AcademicSemesterId,
                DepartmentId = targetDeptId,
                MajorId = request.MajorId,
                PortalType = portalType,
                Url = url,
                Label = request.Label?.Trim(),
                UpdatedBy = ActorId,
                UpdatedAt = Now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.ExternalPortalConfigs.Add(existing);
        }
        else
        {
            existing.Url = url;
            existing.Label = request.Label?.Trim();
            existing.UpdatedBy = ActorId;
            existing.UpdatedAt = Now;
            existing.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry(ActorId, "EXTERNAL_PORTAL_UPSERTED", "EXTERNAL_PORTAL_CONFIG", existing.Id,
            new Dictionary<string, object?> { ["portalType"] = portalType, ["url"] = url, ["semesterId"] = request.AcademicSemesterId }), ct);

        return new ExternalPortalConfigDto(existing.Id, existing.OrganizationId, existing.AcademicSemesterId,
            existing.DepartmentId, existing.MajorId, existing.PortalType, existing.Url, existing.Label,
            existing.UpdatedBy, existing.UpdatedAt, existing.ConcurrencyToken.ToString("N"));
    }

    public async Task<CompleteDefenseResultDto> CompleteDefenseAsync(long projectId, CompleteDefenseRequest? request, CancellationToken ct = default)
    {
        await EnsureLeadDepartmentStaffAsync(projectId, ct);
        var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);

        var prev = project.Status;
        if (prev == "COMPLETED")
            return new CompleteDefenseResultDto(projectId, prev, "COMPLETED", project.CompletedAt ?? Now, request?.Reason?.Trim());

        var canComplete = prev == "FINAL_SUBMISSION"
            || (prev == "ACTIVE" && string.Equals(project.DefenseEligibility, "NOT_ELIGIBLE", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(request?.Reason));

        if (!canComplete)
            throw new ConflictException(
                "Only projects in FINAL_SUBMISSION (or ACTIVE projects marked NOT_ELIGIBLE with an explicit reason) can transition to COMPLETED.",
                WorkflowErrorCodes.ArchiveNotAllowed);

        var now = Now;
        project.Status = "COMPLETED";
        project.CompletedAt = now;
        project.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "PROJECT_DEFENSE_COMPLETED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["previousStatus"] = prev, ["reason"] = request?.Reason?.Trim() }), ct);

        return new CompleteDefenseResultDto(projectId, prev, "COMPLETED", now, request?.Reason?.Trim());
    }

    public async Task<BatchCompleteDefenseResultDto> BatchCompleteDefenseAsync(long periodId, CompleteDefenseRequest? request, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only lead department staff can complete defense in batch.", WorkflowErrorCodes.ScopeAccessDenied);

        var actorDeptId = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var period = await db.ProjectPeriods.AsNoTracking().SingleOrDefaultAsync(p => p.Id == periodId, ct)
            ?? throw new NotFoundException("ProjectPeriod", periodId);

        var candidates = await db.Projects
            .Where(p => p.Team.AcademicSemesterId == period.AcademicSemesterId && p.Status == "FINAL_SUBMISSION")
            .ToListAsync(ct);

        var completedIds = new List<long>();
        var skipped = 0;
        var now = Now;

        foreach (var p in candidates)
        {
            var leadDeptId = await projects.GetLeadDepartmentIdAsync(p.Id, ct);
            if (leadDeptId != actorDeptId)
            {
                skipped++;
                continue;
            }
            p.Status = "COMPLETED";
            p.CompletedAt = now;
            p.UpdatedAt = now;
            completedIds.Add(p.Id);
        }

        if (completedIds.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new AuditEntry(ActorId, "PROJECT_DEFENSE_BATCH_COMPLETED", "PROJECT_PERIOD", periodId,
                new Dictionary<string, object?> { ["completedCount"] = completedIds.Count, ["reason"] = request?.Reason?.Trim() }), ct);
        }

        return new BatchCompleteDefenseResultDto(periodId, completedIds.Count, skipped, completedIds);
    }

    public async Task<DefenseEligibilityDto> UpdateDefenseEligibilityAsync(long projectId, UpdateDefenseEligibilityRequest request, CancellationToken ct = default)
    {
        await EnsureLeadDepartmentStaffAsync(projectId, ct);
        var normalized = request.Eligibility?.Trim().ToUpperInvariant() ?? "";
        if (normalized is not ("ELIGIBLE" or "NOT_ELIGIBLE" or "SECOND_DEFENSE" or "PENDING"))
            throw new ValidationException(new Dictionary<string, string[]> { ["eligibility"] = ["Eligibility must be ELIGIBLE, NOT_ELIGIBLE, SECOND_DEFENSE, or PENDING."] });

        var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);

        project.DefenseEligibility = normalized;
        project.DefenseEligibilityNote = request.Note?.Trim();
        project.DefenseEligibilityUpdatedAt = Now;
        project.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "PROJECT_DEFENSE_ELIGIBILITY_UPDATED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["eligibility"] = normalized, ["note"] = project.DefenseEligibilityNote }), ct);

        return new DefenseEligibilityDto(project.Id, project.DefenseEligibility, project.DefenseEligibilityNote, project.DefenseEligibilityUpdatedAt);
    }

    public async Task<IReadOnlyList<ReferenceRubricDto>> GetReferenceRubricsAsync(long projectId, CancellationToken ct = default)
    {
        await EnsureCanReadProjectAsync(projectId, ct);

        var projectInfo = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                SemesterId = p.Team.AcademicSemesterId,
                DepartmentIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).Distinct().ToArray(),
                MajorIds = p.ProjectMajors.Select(pm => pm.MajorId).Distinct().ToArray()
            })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);

        var publishedIds = await db.Set<RubricVersion>().AsNoTracking()
            .Where(rv => rv.Status == "PUBLISHED")
            .Select(rv => rv.RubricId)
            .ToArrayAsync(ct);

        var rubrics = await db.Rubrics.AsNoTracking()
            .Include(r => r.RubricCriteria).ThenInclude(rc => rc.Criterion)
            .Where(r => publishedIds.Contains(r.Id)
                && r.AcademicSemesterId == projectInfo.SemesterId
                && r.DepartmentId.HasValue && projectInfo.DepartmentIds.Contains(r.DepartmentId.Value)
                && (r.MajorId == null || projectInfo.MajorIds.Contains(r.MajorId.Value)))
            .OrderBy(r => r.DepartmentId).ThenBy(r => r.Id)
            .ToListAsync(ct);

        return rubrics.Select(r => new ReferenceRubricDto(
            r.Id, r.Name, r.Description, r.DepartmentId ?? 0, r.MajorId, "PUBLISHED",
            r.RubricCriteria.OrderBy(c => c.SortOrder).Select(c => new ReferenceRubricCriterionDto(
                c.Id, c.Criterion?.Name ?? $"Tiêu chí #{c.Id}", c.Criterion?.Description,
                c.WeightPercent, c.MaxScore ?? 10m, c.SortOrder)).ToArray()
        )).ToArray();
    }

    public async Task<AssignOrphanStudentResultDto> AssignOrphanStudentAsync(long teamId, AssignOrphanStudentRequest request, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can assign orphan students to teams.", WorkflowErrorCodes.ScopeAccessDenied);
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 5)
            throw new ValidationException(new Dictionary<string, string[]> { ["reason"] = ["A reason of at least 5 characters is required."] });

        var actorDeptId = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var team = await db.Teams.Include(t => t.TeamMembers).Include(t => t.Project)
            .SingleOrDefaultAsync(t => t.Id == teamId, ct)
            ?? throw new NotFoundException("Team", teamId);

        if (team.Project is not null && team.Project.Status != "DRAFT")
            throw new ConflictException("Cannot assign orphan student to a team that already submitted a project proposal.", WorkflowErrorCodes.TeamHasActiveProject);

        var student = await db.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == request.StudentUserId && u.Status == "ACTIVE", ct)
            ?? throw new NotFoundException("Student", request.StudentUserId);

        if (student.AcademicProfileStatus != "VERIFIED")
            throw new ConflictException("Student academic profile must be VERIFIED before team assignment.");

        if (student.DepartmentId != actorDeptId)
            throw new ForbiddenException("Department staff can only assign orphan students belonging to their own department.", WorkflowErrorCodes.ScopeAccessDenied);

        var alreadyInActiveTeam = await db.TeamMembers.AsNoTracking()
            .AnyAsync(tm => tm.UserId == student.Id && tm.LeftAt == null && tm.Team.AcademicSemesterId == team.AcademicSemesterId && tm.Team.Status != "DISBANDED", ct);
        if (alreadyInActiveTeam)
            throw new ConflictException("Student is already in an active team for this semester.", WorkflowErrorCodes.StudentAlreadyInTeam);

        var now = Now;
        db.TeamMembers.Add(new Persistence.Generated.Models.TeamMember
        {
            TeamId = team.Id,
            UserId = student.Id,
            IsLeader = false,
            JoinedAt = now,
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);

        var count = await db.TeamMembers.AsNoTracking().CountAsync(tm => tm.TeamId == team.Id && tm.LeftAt == null, ct);
        await audit.RecordAsync(new AuditEntry(ActorId, "ORPHAN_STUDENT_ASSIGNED_TO_TEAM", "TEAM", team.Id,
            new Dictionary<string, object?> { ["studentUserId"] = student.Id, ["reason"] = request.Reason.Trim() }), ct);

        return new AssignOrphanStudentResultDto(team.Id, student.Id, count, now);
    }

    private async Task<ExternalPortalsDto> ResolvePortalsForProjectAsync(long projectId, CancellationToken ct)
    {
        var proj = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                SemesterId = p.Team.AcademicSemesterId,
                OrganizationId = p.Team.AcademicSemester.OrganizationId,
                MajorIds = p.ProjectMajors.Select(pm => pm.MajorId).ToArray(),
                DepartmentIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).ToArray()
            })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);

        var leadDeptId = await projects.GetLeadDepartmentIdAsync(projectId, ct);
        var configs = await db.ExternalPortalConfigs.AsNoTracking()
            .Where(c => c.OrganizationId == proj.OrganizationId && c.AcademicSemesterId == proj.SemesterId)
            .ToListAsync(ct);

        (string Url, string? Label) Pick(string portalType, string defaultKey, string fallback)
        {
            var ofType = configs.Where(c => c.PortalType == portalType).ToArray();
            var match = ofType.FirstOrDefault(c => c.MajorId.HasValue && proj.MajorIds.Contains(c.MajorId.Value))
                ?? ofType.FirstOrDefault(c => c.MajorId == null && c.DepartmentId == leadDeptId)
                ?? ofType.FirstOrDefault(c => c.MajorId == null && c.DepartmentId.HasValue && proj.DepartmentIds.Contains(c.DepartmentId.Value))
                ?? ofType.FirstOrDefault(c => c.MajorId == null && c.DepartmentId == null);
            return match is not null ? (match.Url, match.Label) : (DefaultUrl(defaultKey, fallback), null);
        }

        var flm = Pick("FLM", "FlmUrl", "https://flm.fpt.edu.vn");
        var edunext = Pick("EDUNEXT", "EduNextUrl", "https://fu-edunext.fpt.edu.vn");
        var fap = Pick("FAP", "FapUrl", "https://fap.fpt.edu.vn");

        return new ExternalPortalsDto(flm.Url, edunext.Url, fap.Url, flm.Label, edunext.Label, fap.Label);
    }

    private async Task EnsureCanReadProjectAsync(long projectId, CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId)
            .Select(u => new { u.Id, u.DepartmentId })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var canView = await projects.CanUserViewProjectAsync(projectId, ActorId, isAdmin, actor.DepartmentId, ct);
        if (!canView)
            throw new ForbiddenException("You do not have access to this project.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private async Task EnsureLeadDepartmentStaffAsync(long projectId, CancellationToken ct)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only lead department staff can perform this operation.", WorkflowErrorCodes.ScopeAccessDenied);

        var actorDeptId = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct);
        var leadDeptId = await projects.GetLeadDepartmentIdAsync(projectId, ct);
        if (!actorDeptId.HasValue || actorDeptId != leadDeptId)
            throw new ForbiddenException("Only lead department staff can perform this operation.", WorkflowErrorCodes.ScopeAccessDenied);
    }
}
