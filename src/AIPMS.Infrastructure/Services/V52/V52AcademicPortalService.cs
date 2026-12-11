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
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.Data.SqlClient;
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
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.Id, u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        if (!actor.DepartmentId.HasValue || !actor.OrganizationId.HasValue)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var semesterOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == request.AcademicSemesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("AcademicSemester", request.AcademicSemesterId);

        if (semesterOrgId != actor.OrganizationId.Value)
            throw new ForbiddenException("Academic semester does not belong to your organization.", WorkflowErrorCodes.ScopeAccessDenied);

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
        var existing = await db.ExternalPortalConfigs.FirstOrDefaultAsync(x =>
            x.OrganizationId == actor.OrganizationId.Value &&
            x.AcademicSemesterId == request.AcademicSemesterId &&
            x.DepartmentId == targetDeptId &&
            x.MajorId == request.MajorId &&
            x.PortalType == portalType, ct);

        if (existing is null)
        {
            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken))
                throw new ConflictException("Portal config does not exist for supplied concurrency token.", WorkflowErrorCodes.StaleConcurrencyToken);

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
            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken)
                && (!Guid.TryParse(request.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken))
                throw new ConflictException("External portal configuration changed concurrently. Reload and retry.", WorkflowErrorCodes.StaleConcurrencyToken);

            existing.Url = url;
            existing.Label = request.Label?.Trim();
            existing.UpdatedBy = ActorId;
            existing.UpdatedAt = Now;
            existing.ConcurrencyToken = Guid.NewGuid();
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new ConflictException("External portal configuration was updated concurrently. Retry.", WorkflowErrorCodes.StaleConcurrencyToken);
        }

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

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct);

        if (actor?.DepartmentId is null || !actor.OrganizationId.HasValue)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var period = await db.ProjectPeriods.AsNoTracking()
            .Include(p => p.AcademicSemester)
            .SingleOrDefaultAsync(p => p.Id == periodId, ct)
            ?? throw new NotFoundException("ProjectPeriod", periodId);

        if (period.AcademicSemester.OrganizationId != actor.OrganizationId.Value)
            throw new ForbiddenException("Project period does not belong to your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        IQueryable<Persistence.Generated.Models.Project> query = db.Projects
            .Where(p => p.Team.AcademicSemesterId == period.AcademicSemesterId && p.Status == "FINAL_SUBMISSION");

        if (string.Equals(period.PeriodType, "FINAL_SUBMISSION", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(p => db.Set<FinalSubmission>().Any(fs => fs.ProjectId == p.Id && fs.ProjectPeriodId == periodId));
        }
        else if (string.Equals(period.PeriodType, "REGISTRATION", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(p =>
                (p.Topic != null && p.Topic.ProjectPeriodId == periodId)
                || db.Set<ProjectRegistrationSnapshot>().Any(s => s.ProjectId == p.Id && s.ProjectPeriodId == periodId));
        }

        var candidates = await query.ToListAsync(ct);

        var completedIds = new List<long>();
        var skipped = 0;
        var now = Now;

        foreach (var p in candidates)
        {
            var leadDeptId = await projects.GetLeadDepartmentIdAsync(p.Id, ct);
            if (leadDeptId != actor.DepartmentId.Value)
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

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct);
        if (actor?.DepartmentId is null || !actor.OrganizationId.HasValue)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var team = await db.Teams
            .Include(t => t.AcademicSemester)
            .Include(t => t.TeamMembers).ThenInclude(tm => tm.User)
            .Include(t => t.Project)
            .SingleOrDefaultAsync(t => t.Id == teamId, ct)
            ?? throw new NotFoundException("Team", teamId);

        if (team.AcademicSemester.OrganizationId != actor.OrganizationId.Value)
            throw new ForbiddenException("Cannot assign orphan student to a team outside your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        if (string.Equals(team.Status, "DISBANDED", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("Cannot assign orphan student to a disbanded team.");

        if (team.Project is not null && team.Project.Status != "DRAFT")
            throw new ConflictException("Cannot assign orphan student to a team that already submitted a project proposal.", WorkflowErrorCodes.TeamHasActiveProject);

        var student = await db.Users.AsNoTracking()
            .Where(u => u.Id == request.StudentUserId && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.Id,
                u.DepartmentId,
                u.MajorId,
                u.AcademicProfileStatus,
                IsStudent = u.UserRoleUsers.Any(r => r.Role.Code == "STUDENT")
            })
            .SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Student", request.StudentUserId);

        if (!student.IsStudent)
            throw new DomainException("Target user must have the STUDENT role.", WorkflowErrorCodes.ScopeAccessDenied);

        if (student.AcademicProfileStatus != "VERIFIED")
            throw new ConflictException("Student academic profile must be VERIFIED before team assignment.");

        if (student.DepartmentId != actor.DepartmentId.Value)
            throw new ForbiddenException("Department staff can only assign orphan students belonging to their own department.", WorkflowErrorCodes.ScopeAccessDenied);

        if (!student.MajorId.HasValue)
            throw new DomainException("Student must have an assigned major.", WorkflowErrorCodes.MajorNotInTeamScope);

        var alreadyInActiveTeam = await db.TeamMembers.AsNoTracking()
            .AnyAsync(tm => tm.UserId == student.Id && tm.LeftAt == null && tm.Team.AcademicSemesterId == team.AcademicSemesterId && tm.Team.Status != "DISBANDED", ct);
        if (alreadyInActiveTeam)
            throw new ConflictException("Student is already in an active team for this semester.", WorkflowErrorCodes.StudentAlreadyInTeam);

        // Enforce team academic scope, max_members, and major quota (Spec 3.1.C / V5-POL-03)
        var activeMembers = team.TeamMembers.Where(tm => tm.LeftAt == null).ToList();
        var teamConfig = await db.Set<TeamAcademicConfiguration>().AsNoTracking()
            .Include(c => c.Requirements)
            .SingleOrDefaultAsync(c => c.TeamId == team.Id, ct);

        var maxMembers = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.AcademicSemesterId == team.AcademicSemesterId && p.PeriodType == "REGISTRATION" && p.MaxTeamSize != null)
            .OrderByDescending(p => p.Id)
            .Select(p => p.MaxTeamSize)
            .FirstOrDefaultAsync(ct) ?? 5;

        if (teamConfig is not null)
        {
            var reqMajorIds = teamConfig.Requirements.Select(r => r.MajorId).ToArray();
            var reqDeptIds = await db.Majors.AsNoTracking()
                .Where(m => reqMajorIds.Contains(m.Id))
                .Select(m => m.DepartmentId)
                .Distinct()
                .ToArrayAsync(ct);

            if (teamConfig.LeadDepartmentId != actor.DepartmentId.Value && !reqDeptIds.Contains(actor.DepartmentId.Value))
                throw new ForbiddenException("Your department is not within this team's academic scope.", WorkflowErrorCodes.ScopeAccessDenied);

            var matchingReq = teamConfig.Requirements.SingleOrDefault(r => r.MajorId == student.MajorId.Value);
            if (matchingReq is null)
                throw new DomainException("Ngành của sinh viên không nằm trong cơ cấu chuyên ngành của nhóm.", WorkflowErrorCodes.MajorNotInTeamScope);

            var sameMajorCount = activeMembers.Count(m => m.User?.MajorId == student.MajorId.Value);
            if (sameMajorCount + 1 > matchingReq.MaxMembers)
                throw new ConflictException($"Chỉ tiêu thành viên cho ngành này trong nhóm đã đầy ({sameMajorCount}/{matchingReq.MaxMembers}).", WorkflowErrorCodes.MajorQuotaFull);
        }
        else
        {
            var leader = activeMembers.FirstOrDefault(m => m.IsLeader) ?? activeMembers.FirstOrDefault();
            if (leader?.User is not null)
            {
                if (leader.User.DepartmentId.HasValue && leader.User.DepartmentId.Value != actor.DepartmentId.Value)
                    throw new ForbiddenException("Department staff can only assign students to teams within their own department scope.", WorkflowErrorCodes.ScopeAccessDenied);
                if (leader.User.MajorId.HasValue && leader.User.MajorId.Value != student.MajorId.Value)
                    throw new DomainException("Ngành của sinh viên không khớp chuyên ngành của nhóm đơn ngành.", WorkflowErrorCodes.MajorNotInTeamScope);
            }
        }

        if (activeMembers.Count + 1 > maxMembers)
            throw new ConflictException($"Nhóm đã đạt số lượng thành viên tối đa ({activeMembers.Count}/{maxMembers}).", WorkflowErrorCodes.MajorQuotaFull);

        var now = Now;
        db.TeamMembers.Add(new Persistence.Generated.Models.TeamMember
        {
            TeamId = team.Id,
            AcademicSemesterId = team.AcademicSemesterId,
            UserId = student.Id,
            IsLeader = false,
            JoinedAt = now,
            CreatedAt = now,
            MembershipGeneration = Guid.NewGuid()
        });
        await db.SaveChangesAsync(ct);

        var count = await db.TeamMembers.AsNoTracking().CountAsync(tm => tm.TeamId == team.Id && tm.LeftAt == null, ct);
        await audit.RecordAsync(new AuditEntry(ActorId, "ORPHAN_STUDENT_ASSIGNED_TO_TEAM", "TEAM", team.Id,
            new Dictionary<string, object?> { ["studentUserId"] = student.Id, ["reason"] = request.Reason.Trim() }), ct);

        return new AssignOrphanStudentResultDto(team.Id, student.Id, count, now);
    }

    private async Task<ExternalPortalsDto> ResolvePortalsForProjectAsync(long projectId, CancellationToken ct)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);
        var leadDeptId = await projects.GetLeadDepartmentIdAsync(projectId, ct);
        return await ExternalPortalUrlResolver.ResolveForProjectAsync(db, config, projectId, leadDeptId, ct);
    }

    private async Task EnsureCanReadProjectAsync(long projectId, CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId)
            .Select(u => new { u.Id, u.DepartmentId })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var staffScopeDeptId = current.Roles.Contains(AppRoles.DepartmentStaff) ? actor.DepartmentId : null;
        var canView = await projects.CanUserViewProjectAsync(projectId, ActorId, isAdmin, staffScopeDeptId, ct);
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

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is SqlException { Number: 2601 or 2627 })
                return true;
        return false;
    }
}
