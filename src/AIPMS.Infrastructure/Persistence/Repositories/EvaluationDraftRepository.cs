using System.Data;
using AIPMS.Application.Features.Evaluations.DTOs;
using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Evaluations.Services;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class EvaluationDraftRepository(AipmsDbContext db, TimeProvider? clock = null) : IEvaluationDraftRepository
{
    public async Task<EvaluationAssignmentRecord> AssignScopedAsync(long projectId, long evaluatorId, long periodId, long departmentId,
        string type, long actorId, DateTime now, ScopedAssignmentContext scope, CancellationToken ct)
    {
        await AcademicAssignmentGuard.EnsureEvaluatorAsync(db, projectId, evaluatorId, type, ct);
        var row = new EvaluationAssignment { ProjectId = projectId, EvaluatorId = evaluatorId, ProjectPeriodId = periodId,
            DepartmentId = departmentId, EvaluationType = type, RubricId = scope.RubricId, AssignedBy = actorId,
            AssignedAt = now, ConcurrencyToken = Guid.NewGuid(), Scope = scope.Scope, MajorId = scope.MajorId,
            StudentId = scope.StudentId, ComponentId = scope.ComponentId, PolicyVersionId = scope.PolicyVersionId, ScopeSnapshotJson = scope.SnapshotJson,
            Stage = scope.Stage, ColdPackageId = scope.ColdPackageId };
        db.Add(row); await db.SaveChangesAsync(ct);
        db.Add(new PeriodPolicyUsage { PolicyVersionId = scope.PolicyVersionId, EntityType = "EVALUATION_ASSIGNMENT", EntityId = row.Id, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        var dueAt = await db.ProjectPeriods.AsNoTracking().Where(p => p.Id == periodId).Select(p => (DateTime?)p.EndAt).SingleOrDefaultAsync(ct);
        return Map(row, dueAt);
    }
    public Task<bool> HasLockedSubmissionAsync(long projectId, CancellationToken ct) =>
        db.Set<FinalSubmission>().AnyAsync(s => s.ProjectId == projectId && s.Items.Any(), ct);

    public async Task<T> InTransactionAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (Conflict(ex))
            {
                throw new ConflictException("The evaluation, assignment or academic configuration changed. Reload and retry.");
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var result = await action();
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (Conflict(ex))
        {
            throw new ConflictException("The evaluation, assignment or academic configuration changed. Reload and retry.");
        }
    }

    private static bool Conflict(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            if (cause is DbUpdateConcurrencyException || cause is SqlException { Number: 1205 or 1222 or 2601 or 2627 or 547 }) return true;
        return false;
    }

    public Task LockProjectAsync(long id, CancellationToken ct) => AcademicAssignmentGuard.LockProjectAsync(db, id, ct);

    public async Task<EvaluationActor?> GetActorAsync(long id, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == id && u.Status == "ACTIVE")
            .Select(u => new EvaluationActor(u.Id, u.DepartmentId,
                u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive
                    && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"),
                u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive
                    && u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER"))).SingleOrDefaultAsync(ct);

    public async Task<EvaluationProject?> GetProjectAsync(long id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new { p.Id, p.Status, Semester = p.Team.AcademicSemesterId,
                Organization = p.Team.AcademicSemester.OrganizationId }).SingleOrDefaultAsync(ct);
        if (project is null) return null;
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, id, ct, requireFrozenScope: true);
        var active = scope.Provenance == "FROZEN_REGISTRATION_SNAPSHOT" && scope.LeadDepartmentId.HasValue
            && scope.DepartmentIds.Count > 0 && scope.MajorIds.Count > 0
            && await db.Departments.CountAsync(d => scope.DepartmentIds.Contains(d.Id) && d.IsActive
                && d.Organization.IsActive && d.OrganizationId == project.Organization, ct) == scope.DepartmentIds.Count
            && await db.Majors.CountAsync(m => scope.MajorIds.Contains(m.Id) && m.IsActive, ct) == scope.MajorIds.Count;
        return new(project.Id, project.Semester, project.Organization, project.Status, active,
            scope.DepartmentIds, scope.LeadDepartmentId, scope.Provenance);
    }

    public async Task<EvaluationPeriod?> GetPeriodAsync(long id, DateTime now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now);
        var period = await db.ProjectPeriods.AsNoTracking().Where(p => p.Id == id).Select(p => new
        {
            p.Id, p.AcademicSemesterId, p.RubricId,
            Open = p.PeriodType == "EVALUATION" && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt
                && p.AcademicSemester.Status == "ACTIVE" && p.AcademicSemester.StartDate <= today
                && today <= p.AcademicSemester.EndDate && p.AcademicSemester.Organization.IsActive
        }).SingleOrDefaultAsync(ct);
        if (period is null) return null;
        var count = await db.ProjectPeriods.CountAsync(p => p.AcademicSemesterId == period.AcademicSemesterId
            && p.PeriodType == "EVALUATION" && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt, ct);
        return new(period.Id, period.AcademicSemesterId, period.RubricId, period.Open && count == 1);
    }

    public Task<bool> IsCurrentSupervisorAsync(long projectId, long userId, CancellationToken ct) =>
        db.SupervisorAssignments.AnyAsync(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary
            && a.SupervisorProfile.UserId == userId, ct);

    public Task<bool> HasBeenPrimarySupervisorAsync(long projectId, long userId, CancellationToken ct) =>
        AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, projectId, userId, ct);

    public async Task<PagedResult<EligibleEvaluatorDto>> GetEligibleEvaluatorsAsync(long projectId, long departmentId,
        int page, int pageSize, CancellationToken ct)
    {
        var candidates = db.Users.AsNoTracking().Where(u => u.Status == "ACTIVE" && u.DepartmentId == departmentId
            && u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive
            && u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER")
            && !db.SupervisorAssignments.Any(a => a.ProjectId == projectId && a.SupervisorProfile.UserId == u.Id)
            && !db.Set<EvaluationAssignment>().Any(a => a.ProjectId == projectId && a.EvaluatorId == u.Id
                && a.EvaluationType == "LECTURER" && a.Status == "ACTIVE"))
            .Select(u => new { u.Id, u.FullName, DepartmentName = u.Department!.Name });
        var total = await candidates.LongCountAsync(ct);
        var rows = await candidates.OrderBy(u => u.FullName).ThenBy(u => u.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return new(rows.Select(u => new EligibleEvaluatorDto(u.Id, u.FullName, departmentId, u.DepartmentName,
            ["LECTURER"])).ToArray(), page, pageSize, total);
    }

    private static EvaluationAssignmentRecord Map(EvaluationAssignment a, DateTime? dueAt = null) => new(a.Id, a.ProjectId, a.EvaluatorId,
        a.RubricId, a.ProjectPeriodId, a.DepartmentId, a.EvaluationType, a.Status, a.AssignedBy,
        a.AssignedAt, a.RevokedAt, a.ConcurrencyToken.ToString("N"), a.Scope, a.MajorId, a.StudentId,
        a.ComponentId, a.PolicyVersionId, a.Stage, a.ColdPackageId, DueAt: dueAt,
        ValidFrom: a.ValidFrom, ValidUntil: a.ValidUntil);

    public async Task<EvaluationAssignmentRecord?> GetAssignmentAsync(long id, CancellationToken ct)
    {
        var row = await (from a in db.Set<EvaluationAssignment>().AsNoTracking()
                         join p in db.ProjectPeriods.AsNoTracking() on a.ProjectPeriodId equals p.Id
                         where a.Id == id
                         select new { Assignment = a, DueAt = (DateTime?)p.EndAt }).SingleOrDefaultAsync(ct);
        if (row is null) return null;

        var component = row.Assignment.ComponentId.HasValue
            ? await db.Set<EvaluationSchemeComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == row.Assignment.ComponentId.Value, ct)
            : null;

        var scheme = component is not null
            ? await db.Set<EvaluationScheme>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == component.SchemeId, ct)
            : (row.Assignment.ProjectId != 0
                ? await db.Set<EvaluationScheme>().AsNoTracking().Where(s => s.ProjectId == row.Assignment.ProjectId && s.ProjectPeriodId == row.Assignment.ProjectPeriodId && s.Status == "PUBLISHED").FirstOrDefaultAsync(ct)
                : null);

        var policy = scheme?.GovernanceJson is not null
            ? JsonSerializer.Deserialize<SchemePolicyInput>(scheme.GovernanceJson)
            : null;

        var stage = row.Assignment.Stage ?? component?.Stage;
        var componentStudentWeightPercent = component?.StudentWeightPercent;
        var schemeIsDemo = policy?.IsDemo ?? (scheme is not null ? true : (bool?)null);
        var schemeApprovalStatus = policy?.ApprovalStatus ?? (scheme is not null ? "DEMO" : null);

        var hasFinalized = await (from s in db.Set<EvaluationDraftState>().AsNoTracking()
                                  join e in db.Evaluations.AsNoTracking() on s.EvaluationId equals e.Id
                                  where s.AssignmentId == id && (e.Status != "DRAFT"
                                      || db.Set<EvaluationFinalization>().Any(f => f.EvaluationId == e.Id))
                                  select s.AssignmentId).AnyAsync(ct);

        return Map(row.Assignment, row.DueAt) with
        {
            Stage = stage,
            ComponentStudentWeightPercent = componentStudentWeightPercent,
            SchemeApprovalStatus = schemeApprovalStatus,
            SchemeIsDemo = schemeIsDemo,
            HasFinalizedEvaluation = hasFinalized
        };
    }

    public async Task<EvaluationAssignmentRecord> AssignAsync(long projectId, long evaluatorId, long periodId,
        long rubricId, long departmentId, string type, long actorId, DateTime now, CancellationToken ct)
    {
        await AcademicAssignmentGuard.EnsureEvaluatorAsync(db, projectId, evaluatorId, type, ct);
        if (await db.Set<EvaluationAssignment>().AnyAsync(a => a.ProjectId == projectId && a.EvaluatorId == evaluatorId
            && a.EvaluationType == type && a.Status == "ACTIVE", ct))
            throw new ConflictException("This evaluator already has an active assignment of this type for the project.");
        var row = new EvaluationAssignment { ProjectId = projectId, EvaluatorId = evaluatorId,
            ProjectPeriodId = periodId, RubricId = rubricId, DepartmentId = departmentId,
            EvaluationType = type, AssignedBy = actorId, AssignedAt = now, ConcurrencyToken = Guid.NewGuid() };
        db.Set<EvaluationAssignment>().Add(row);
        await db.SaveChangesAsync(ct);
        var dueAt = await db.ProjectPeriods.AsNoTracking().Where(p => p.Id == periodId).Select(p => (DateTime?)p.EndAt).SingleOrDefaultAsync(ct);
        return Map(row, dueAt);
    }

    public async Task<EvaluationAssignmentRecord> RevokeAsync(long id, string reason, DateTime now, CancellationToken ct)
    {
        var row = await db.Set<EvaluationAssignment>().SingleAsync(a => a.Id == id, ct);
        row.Status = "REVOKED";
        row.RevokedAt = now;
        row.RevocationReason = reason;
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        var dueAt = await db.ProjectPeriods.AsNoTracking().Where(p => p.Id == row.ProjectPeriodId).Select(p => (DateTime?)p.EndAt).SingleOrDefaultAsync(ct);
        return Map(row, dueAt);
    }

    private async Task<IReadOnlyList<long>> ManagedDepartmentsAsync(EvaluationActor actor, long projectId, CancellationToken ct)
    {
        var project = await GetProjectAsync(projectId, ct);
        if (project is null || !AcademicAuthority.HasScope(actor, project)) return [];
        return AcademicAuthority.IsLead(actor, project) ? project.DepartmentIds : [actor.DepartmentId!.Value];
    }

    private IQueryable<EvaluationAssignment> EligibleAssignments(EvaluationActor actor, bool manager, IReadOnlyList<long>? managedDepartments = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        return db.Set<EvaluationAssignment>().AsNoTracking().Where(a =>
            (manager && (actor.IsAdmin || (actor.IsStaff && managedDepartments != null && managedDepartments.Contains(a.DepartmentId))))
            || (actor.IsLecturer && a.EvaluatorId == actor.Id && a.DepartmentId == actor.DepartmentId && a.Status == "ACTIVE"
                && (a.ValidFrom == null || a.ValidFrom <= now)
                && (a.ValidUntil == null || now <= a.ValidUntil)
                && db.Projects.Any(p => p.Id == a.ProjectId && p.Team.AcademicSemester.Organization.IsActive
                    && p.ProjectMajors.Any(m => m.Major.DepartmentId == a.DepartmentId && m.Major.IsActive
                        && m.Major.Department.IsActive && m.Major.Department.OrganizationId == p.Team.AcademicSemester.OrganizationId)
                    && p.ProjectMajors.All(m => m.Major.IsActive && m.Major.Department.IsActive && m.Major.Department.Organization.IsActive
                        && m.Major.Department.OrganizationId == p.Team.AcademicSemester.OrganizationId))
                && (a.EvaluationType != "SUPERVISOR" || db.SupervisorAssignments.Any(s => s.ProjectId == a.ProjectId
                    && s.EndedAt == null && s.IsPrimary && s.SupervisorProfile.UserId == actor.Id))));
    }

    public async Task<PagedResult<EvaluationAssignmentRecord>> ListAssignmentsAsync(long? projectId, EvaluationActor actor,
        string? status, int page, int pageSize, CancellationToken ct)
    {
        var departments = projectId.HasValue ? await ManagedDepartmentsAsync(actor, projectId.Value, ct) : [];
        var query = EligibleAssignments(actor, projectId.HasValue, departments);
        if (projectId.HasValue) query = query.Where(a => a.ProjectId == projectId);
        if (status is not null) query = query.Where(a => a.Status == status);
        var total = await query.LongCountAsync(ct);
        var rows = await query.OrderByDescending(a => a.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var projectIds = rows.Select(a => a.ProjectId).Distinct().ToArray();
        var periodIds = rows.Select(a => a.ProjectPeriodId).Distinct().ToArray();
        var componentIds = rows.Select(a => a.ComponentId).Distinct().ToArray();
        var rubricIds = rows.Select(a => a.RubricId).Distinct().ToArray();
        var majorIds = rows.Select(a => a.MajorId).Distinct().ToArray();
        var studentIds = rows.Select(a => a.StudentId).Distinct().ToArray();
        var projects = await db.Projects.Where(p => projectIds.Contains(p.Id)).Select(p => new { p.Id, p.Title }).ToDictionaryAsync(p => p.Id, p => p.Title, ct);
        var components = await db.Set<EvaluationSchemeComponent>().Where(c => componentIds.Contains(c.Id)).Select(c => new { c.Id, c.Name, c.Stage, c.StudentWeightPercent }).ToDictionaryAsync(c => c.Id, ct);
        var rubrics = await db.Rubrics.Where(r => rubricIds.Contains(r.Id)).Select(r => new { r.Id, r.Name }).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var majors = await db.Majors.Where(m => majorIds.Contains(m.Id)).Select(m => new { m.Id, m.Name }).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        var students = await db.Users.Where(u => studentIds.Contains(u.Id)).Select(u => new { u.Id, u.FullName }).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var assignmentIds = rows.Select(a => a.Id).ToArray();
        var finalizedAssignmentIds = assignmentIds.Length == 0
            ? new HashSet<long>()
            : (await (from s in db.Set<EvaluationDraftState>().AsNoTracking()
                      join e in db.Evaluations.AsNoTracking() on s.EvaluationId equals e.Id
                      where assignmentIds.Contains(s.AssignmentId) && (e.Status != "DRAFT"
                          || db.Set<EvaluationFinalization>().Any(f => f.EvaluationId == e.Id))
                      select s.AssignmentId).Distinct().ToArrayAsync(ct)).ToHashSet();
        var dueAt = await db.ProjectPeriods.AsNoTracking().Where(p => periodIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => (DateTime?)p.EndAt, ct);
        return new(rows.Select(a => {
            var comp = a.ComponentId.HasValue && components.TryGetValue(a.ComponentId.Value, out var c) ? c : null;
            return Map(a, dueAt.GetValueOrDefault(a.ProjectPeriodId)) with {
                ProjectTitle = projects.GetValueOrDefault(a.ProjectId),
                ComponentName = comp?.Name,
                RubricName = rubrics.GetValueOrDefault(a.RubricId),
                MajorName = majors.GetValueOrDefault(a.MajorId ?? 0),
                StudentName = students.GetValueOrDefault(a.StudentId ?? 0),
                Stage = a.Stage ?? comp?.Stage,
                ComponentStudentWeightPercent = comp?.StudentWeightPercent,
                HasFinalizedEvaluation = finalizedAssignmentIds.Contains(a.Id)
            };
        }).ToArray(), page, pageSize, total);
    }

    public async Task<EvaluationDraftRecord?> GetDraftAsync(long id, CancellationToken ct)
    {
        var state = await db.Set<EvaluationDraftState>().AsNoTracking().SingleOrDefaultAsync(s => s.EvaluationId == id, ct);
        // Legacy grades have no verified assignment/calculation policy; never infer editing authority.
        if (state is null) return null;
        var row = await db.Evaluations.AsNoTracking().Include(e => e.Rubric).Include(e => e.EvaluationDetails)
            .SingleOrDefaultAsync(e => e.Id == id, ct);
        if (row is null) return null;
        var finalization = await db.Set<EvaluationFinalization>().AsNoTracking().SingleOrDefaultAsync(f => f.EvaluationId == id, ct);
        if (finalization is not null)
        {
            // Read the protected scoring snapshot, not mutable criterion labels or live score rows.
            return JsonSerializer.Deserialize<EvaluationDraftRecord>(finalization.SnapshotJson)
                ?? throw new ConflictException("The finalized evaluation snapshot is unavailable.");
        }
        var assignment = await db.Set<EvaluationAssignment>().AsNoTracking().SingleAsync(a => a.Id == state.AssignmentId, ct);
        var rubricVersion = await db.Set<RubricVersion>().AsNoTracking().SingleOrDefaultAsync(v => v.RubricId == row.RubricId, ct)
            ?? throw new ConflictException("The evaluation rubric has no protected version metadata.");
        if (row.ProjectId != assignment.ProjectId || row.EvaluatorId != assignment.EvaluatorId || row.RubricId != assignment.RubricId
            || row.EvaluationType != assignment.EvaluationType || state.CalculationRule != "WEIGHTED_10_AWAY_FROM_ZERO_2DP_V1")
            throw new ConflictException("Evaluation metadata does not match its protected assignment.");
        var criteria = await db.RubricCriteria.AsNoTracking()
            .Include(c => c.Criterion)
            .Include(c => c.Levels)
            .Where(c => c.RubricId == row.RubricId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToListAsync(ct);
        var rubricCriteria = criteria.Select(c => new RubricCriterionRecord(c.Id, c.CriterionId,
            c.Criterion.Name, c.Criterion.Description, c.WeightPercent, c.MaxScore, c.SortOrder, c.IsRequired)
            {
                ParentId = c.ParentId,
                CriterionCode = c.Criterion.Code,
                LearningOutcome = c.LearningOutcome,
                EvidenceGuidance = c.EvidenceGuidance,
                Levels = (c.Levels ?? [])
                    .OrderBy(l => l.LevelOrder)
                    .Select(l => new RubricCriterionLevelDto(l.LevelOrder, l.Label, l.Descriptor, l.ScoreFrom, l.ScoreTo))
                    .ToArray()
            }).ToArray();
        RubricRules.EnsurePublishable(rubricCriteria);
        var leaves = RubricHierarchy.Leaves(rubricCriteria);
        if (row.EvaluationDetails.Any(d => leaves.All(c => c.Id != d.RubricCriterionId)))
            throw new ConflictException("Evaluation contains a score outside its protected rubric.");
        var details = row.EvaluationDetails.ToDictionary(d => d.RubricCriterionId);

        var component = assignment.ComponentId.HasValue
            ? await db.Set<EvaluationSchemeComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == assignment.ComponentId.Value, ct)
            : null;

        var scheme = component is not null
            ? await db.Set<EvaluationScheme>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == component.SchemeId, ct)
            : (assignment.ProjectId != 0
                ? await db.Set<EvaluationScheme>().AsNoTracking().Where(s => s.ProjectId == assignment.ProjectId && s.ProjectPeriodId == assignment.ProjectPeriodId && s.Status == "PUBLISHED").FirstOrDefaultAsync(ct)
                : null);

        var policy = scheme?.GovernanceJson is not null
            ? JsonSerializer.Deserialize<SchemePolicyInput>(scheme.GovernanceJson)
            : null;

        var stage = assignment.Stage ?? component?.Stage;
        var componentStudentWeightPercent = component?.StudentWeightPercent;
        var schemeIsDemo = policy?.IsDemo ?? (scheme is not null ? true : (bool?)null);
        var schemeApprovalStatus = policy?.ApprovalStatus ?? (scheme is not null ? "DEMO" : null);

        var parentNames = rubricCriteria.ToDictionary(r => r.Id, r => r.Name);

        return new(row.Id, state.AssignmentId, row.ProjectId, row.EvaluatorId, row.RubricId, row.Rubric.Name,
            rubricVersion.RootRubricId, rubricVersion.VersionNumber, row.EvaluationType,
            row.Status, row.Comments, row.TotalScore, state.ConcurrencyToken.ToString("N"), row.CreatedAt, row.UpdatedAt,
            leaves.Select(c => new EvaluationScoreRecord(c.Id, c.Name, c.Description, c.EffectiveWeightPercent, c.MaxScore!.Value,
                c.SortOrder, c.IsRequired, details.GetValueOrDefault(c.Id)?.Score, details.GetValueOrDefault(c.Id)?.Comments)
            {
                CriterionCode = c.CriterionCode,
                Levels = c.Levels,
                LearningOutcome = c.LearningOutcome,
                EvidenceGuidance = c.EvidenceGuidance,
                EffectiveWeightPercent = c.EffectiveWeightPercent,
                ParentId = c.ParentId,
                ParentName = c.ParentId.HasValue ? parentNames.GetValueOrDefault(c.ParentId.Value) : null
            }).ToArray())
        {
            Stage = stage,
            ComponentStudentWeightPercent = componentStudentWeightPercent,
            SchemeApprovalStatus = schemeApprovalStatus,
            SchemeIsDemo = schemeIsDemo
        };
    }

    public async Task<EvaluationDraftRecord?> FindDraftAsync(long assignmentId, CancellationToken ct)
    {
        var id = await db.Set<EvaluationDraftState>().Where(s => s.AssignmentId == assignmentId).Select(s => (long?)s.EvaluationId).SingleOrDefaultAsync(ct);
        return id.HasValue ? await GetDraftAsync(id.Value, ct) : null;
    }

    public async Task<EvaluationDraftRecord> CreateDraftAsync(EvaluationAssignmentRecord assignment, DateTime now, CancellationToken ct)
    {
        var row = new M.Evaluation { ProjectId = assignment.ProjectId, EvaluatorId = assignment.EvaluatorId,
            RubricId = assignment.RubricId, EvaluationType = assignment.EvaluationType, Status = "DRAFT", CreatedAt = now, UpdatedAt = now };
        db.Evaluations.Add(row);
        await db.SaveChangesAsync(ct);
        db.Set<EvaluationDraftState>().Add(new() { EvaluationId = row.Id, AssignmentId = assignment.Id, ConcurrencyToken = Guid.NewGuid() });
        await db.SaveChangesAsync(ct);
        return (await GetDraftAsync(row.Id, ct))!;
    }

    public async Task<EvaluationDraftRecord> SaveAsync(long id, IReadOnlyList<EvaluationScoreInput> scores,
        string? comments, decimal? total, DateTime now, CancellationToken ct)
    {
        var row = await db.Evaluations.Include(e => e.EvaluationDetails).SingleAsync(e => e.Id == id, ct);
        var state = await db.Set<EvaluationDraftState>().SingleAsync(s => s.EvaluationId == id, ct);
        // Preserve detail IDs for retained scores; omission explicitly clears a draft score.
        var inputs = scores.ToDictionary(s => s.RubricCriterionId);
        foreach (var detail in row.EvaluationDetails.ToArray())
        {
            if (!inputs.ContainsKey(detail.RubricCriterionId)) db.EvaluationDetails.Remove(detail);
        }
        foreach (var input in scores)
        {
            var detail = row.EvaluationDetails.SingleOrDefault(d => d.RubricCriterionId == input.RubricCriterionId);
            if (detail is null)
            {
                detail = new M.EvaluationDetail { RubricCriterionId = input.RubricCriterionId, CreatedAt = now };
                row.EvaluationDetails.Add(detail);
            }
            detail.Score = input.Score!.Value;
            detail.Comments = input.Comments?.Trim();
            detail.UpdatedAt = now;
        }
        row.Comments = comments;
        row.TotalScore = total;
        row.UpdatedAt = now;
        state.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        return (await GetDraftAsync(id, ct))!;
    }

    public async Task<EvaluationDraftRecord> FinalizeAsync(EvaluationDraftRecord draft, EvaluationEvidenceRecord evidence,
        long actorId, DateTime now, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Finalization requires a project transaction.");
        var row = await db.Evaluations.SingleAsync(e => e.Id == draft.Id, ct);
        var state = await db.Set<EvaluationDraftState>().SingleAsync(e => e.EvaluationId == draft.Id, ct);
        if (row.Status != "DRAFT" || state.ConcurrencyToken != Guid.Parse(draft.ConcurrencyToken)
            || await db.Set<EvaluationFinalization>().AnyAsync(f => f.EvaluationId == draft.Id, ct))
            throw new ConflictException("The evaluation changed or is already finalized.");
        row.Status = "FINALIZED";
        row.TotalScore = draft.TotalScore;
        row.EvaluatedAt = now;
        row.UpdatedAt = now;
        state.ConcurrencyToken = Guid.NewGuid();
        var snapshot = draft with { Status = "FINALIZED", UpdatedAt = now, ConcurrencyToken = state.ConcurrencyToken.ToString("N"),
            Finalization = new(actorId, now, evidence) };
        db.Set<EvaluationFinalization>().Add(new() { EvaluationId = draft.Id, FinalSubmissionId = evidence.FinalSubmissionId,
            FinalizedBy = actorId, FinalizedAt = now, SnapshotJson = JsonSerializer.Serialize(snapshot) });
        var assignment = await db.Set<EvaluationAssignment>().SingleAsync(a => a.Id == state.AssignmentId, ct);
        if (assignment.PolicyVersionId is long policyId)
            db.Add(new PeriodPolicyUsage { PolicyVersionId = policyId, EntityType = "EVALUATION", EntityId = draft.Id, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        return snapshot;
    }

    public async Task<PagedResult<EvaluationDraftRecord>> ListDraftsAsync(long projectId, EvaluationActor actor, int page, int pageSize, CancellationToken ct)
    {
        var assignments = EligibleAssignments(actor, true, await ManagedDepartmentsAsync(actor, projectId, ct)).Where(a => a.ProjectId == projectId);
        var query = db.Set<EvaluationDraftState>().Where(s => assignments.Any(a => a.Id == s.AssignmentId));
        var total = await query.LongCountAsync(ct);
        var ids = await query.OrderByDescending(s => s.EvaluationId).Skip((page - 1) * pageSize).Take(pageSize).Select(s => s.EvaluationId).ToListAsync(ct);
        var results = new List<EvaluationDraftRecord>();
        foreach (var id in ids) results.Add((await GetDraftAsync(id, ct))!);
        return new(results, page, pageSize, total);
    }
}
