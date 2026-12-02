using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using AIPMS.Application.Features.AiAssistant.DTOs;
using AIPMS.Application.Features.AiAssistant.Models;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class AiRunStore(AipmsDbContext db, AiActorScope access, ICurrentUser current, IAuditTrail audit,
    IAiTextGenerationProvider provider, TimeProvider clock, AiEvidenceCapture capture) : IAiRunStore
{
    public async Task<long> BeginAsync(long projectId, string kind, long? reportId, CancellationToken ct)
    {
        if (kind is not ("PROJECT_ASK" or "REPORT_SUMMARY" or "PROGRESS_ANALYSIS" or "DELIVERABLE_REVIEW")) throw new ArgumentException("Unknown AI run kind.");
        var scope = await access.Read(projectId, ct);
        if (reportId.HasValue && (!scope.Whole || !await db.ProgressReports.AnyAsync(r => r.Id == reportId && r.ProjectId == projectId, ct)))
            throw new NotFoundException("Report", reportId);
        var run = new AiRun { ProjectId = projectId, ActorId = scope.Actor, ReportId = reportId, Kind = kind,
            ScopeHash = scope.Hash, StartedAt = clock.GetUtcNow().UtcDateTime,
            ModelVersion = kind == "PROGRESS_ANALYSIS" ? "RULE_BASED" : provider.ModelVersion,
            ConfigVersion = kind == "PROGRESS_ANALYSIS" ? "SCOPED_ANALYSIS_V1" : provider.ConfigurationVersion };
        db.Add(run); await db.SaveChangesAsync(ct); return run.Id;
    }
    public Task CompleteAsync(long id, ProjectAssistantResponseDto? answer, ReportSummaryDto? report, string? error, CancellationToken ct)
        => Complete(id, answer, report, null, error, ct);

    public Task CompleteProgressAsync(long id, ProjectProgressAnalysisDto result, CancellationToken ct)
        => Complete(id, null, null, result, null, ct);

    private async Task Complete(long id, ProjectAssistantResponseDto? answer, ReportSummaryDto? report,
        ProjectProgressAnalysisDto? progress, string? error, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var run = await db.Set<AiRun>().SingleAsync(r => r.Id == id && r.ActorId == current.UserId, ct);
        // A failed completion transaction may have left a newer status in the change tracker.
        await db.Entry(run).ReloadAsync(ct);
        if (run.Status != "RUNNING") throw new ConflictException("AI run already finished.");
        if (error is null)
        {
            var scope = await access.Read(run.ProjectId, ct);
            if (scope.Hash != run.ScopeHash || scope.Hash != capture.ScopeHash || !await EvidenceVisible(scope, capture.Evidence, ct))
                throw new ForbiddenException("AI evidence scope changed during generation.");
        }
        run.Status = error is not null ? "FAILED" : progress is not null
            ? progress.DataStatus != "SUFFICIENT" ? "INSUFFICIENT_EVIDENCE" : progress.GenerationStatus == "FALLBACK" ? "FALLBACK" : "COMPLETED"
            : answer?.GenerationStatus ?? report?.GenerationStatus ?? "FAILED";
        run.ErrorCode = error ?? (run.Status == "FALLBACK" ? "AI_PROVIDER_FALLBACK" : run.Status == "INSUFFICIENT_EVIDENCE" ? "AI_INSUFFICIENT_EVIDENCE" : null);
        run.ResultJson = error is not null ? null : progress is not null ? JsonSerializer.Serialize(progress)
            : answer is not null ? JsonSerializer.Serialize(answer) : JsonSerializer.Serialize(report);
        if (progress is not null)
        {
            run.ModelVersion = progress.ModelVersion;
            run.ConfigVersion = progress.RuleVersion;
        }
        run.EvidenceJson = error is not null ? "[]" : JsonSerializer.Serialize(capture.Evidence);
        run.CompletedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(run.ActorId, "AI_RUN_COMPLETED", "AI_RUN", run.Id,
            new Dictionary<string, object?> { ["projectId"] = run.ProjectId, ["kind"] = run.Kind, ["status"] = run.Status }), ct);
        await tx.CommitAsync(ct);
    }
    public async Task<PagedResult<AiRunDto>> ListAsync(long projectId, int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > 100 || (long)(page - 1) * pageSize > int.MaxValue) throw new ArgumentException("Invalid history pagination.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var scope = await access.Read(projectId, ct);
        var q = db.Set<AiRun>().AsNoTracking().Where(r => r.ProjectId == projectId && r.ActorId == scope.Actor && r.ScopeHash == scope.Hash);
        var total = await q.LongCountAsync(ct);
        var rows = await q.OrderByDescending(r => r.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        var sources = rows.SelectMany(r => Results(r).Evidence).ToArray();
        var visible = await VisibleEvidence(scope, sources, ct);
        var results = rows.Select(r => Dto(r, visible)).ToArray();
        await tx.CommitAsync(ct); return new(results, page, pageSize, total);
    }
    public async Task<AiRunDto> GetAsync(long projectId, long id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var scope = await access.Read(projectId, ct);
        var row = await db.Set<AiRun>().AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId && r.Id == id && r.ActorId == scope.Actor && r.ScopeHash == scope.Hash, ct)
            ?? throw new NotFoundException("AI run", id);
        var result = Dto(row, await VisibleEvidence(scope, Results(row).Evidence, ct)); await tx.CommitAsync(ct); return result;
    }
    private static (ProjectAssistantResponseDto? Answer, ReportSummaryDto? Report, IReadOnlyList<EvidenceReferenceDto> Evidence) Results(AiRun row)
    {
        var answer = row.ResultJson is not null && row.Kind == "PROJECT_ASK" ? JsonSerializer.Deserialize<ProjectAssistantResponseDto>(row.ResultJson) : null;
        var report = row.ResultJson is not null && row.Kind == "REPORT_SUMMARY" ? JsonSerializer.Deserialize<ReportSummaryDto>(row.ResultJson) : null;
        return (answer, report, JsonSerializer.Deserialize<EvidenceReferenceDto[]>(row.EvidenceJson) ?? []);
    }
    private static AiRunDto Dto(AiRun row, HashSet<string> allowed)
    {
        var (answer, report, evidence) = Results(row);
        var visible = evidence.All(e => allowed.Contains(e.SourceId));
        var progress = visible && row.Kind == "PROGRESS_ANALYSIS" && row.ResultJson is not null
            ? JsonSerializer.Deserialize<ProjectProgressAnalysisDto>(row.ResultJson) : null;
        var review = visible && row.Kind == "DELIVERABLE_REVIEW" && row.ResultJson is not null
            ? JsonSerializer.Deserialize<AIPMS.Application.Features.AcademicKnowledge.DeliverableReviewResponseDto>(row.ResultJson) : null;
        return new(row.Id, row.ProjectId, row.Kind, row.Status, row.ModelVersion, row.ConfigVersion,
            DateTime.SpecifyKind(row.StartedAt, DateTimeKind.Utc), row.CompletedAt.HasValue ? DateTime.SpecifyKind(row.CompletedAt.Value, DateTimeKind.Utc) : null,
            visible ? row.ErrorCode : "AI_HISTORY_SCOPE_CHANGED", visible ? evidence : [], visible ? answer : null, visible ? report : null, progress, review);
    }
    private async Task<bool> EvidenceVisible(AiScope scope, IReadOnlyList<EvidenceReferenceDto> evidence, CancellationToken ct)
    {
        var allowed = await VisibleEvidence(scope, evidence, ct);
        return evidence.All(e => allowed.Contains(e.SourceId));
    }
    private async Task<HashSet<string>> VisibleEvidence(AiScope scope, IReadOnlyList<EvidenceReferenceDto> evidence, CancellationToken ct)
    {
        long[] Ids(string type, string prefix) => evidence.Where(e => e.SourceType == type && e.SourceId.StartsWith(prefix, StringComparison.Ordinal))
            .Select(e => long.TryParse(e.SourceId[prefix.Length..], out var id) ? id : 0).Where(id => id > 0).Distinct().ToArray();
        var tasks = Ids("TASK", "TASK-");
        var allowed = (await access.Tasks(scope).Where(t => tasks.Contains(t.Id)).Select(t => t.Id).ToArrayAsync(ct)).Select(id => $"TASK-{id}").ToHashSet();
        var versions = Ids("DELIVERABLE_VERSION", "DV-");
        allowed.UnionWith((await DeliverableReviewAccess.VisibleVersions(db, scope).Where(v => versions.Contains(v.Id)).Select(v => v.Id).ToArrayAsync(ct)).Select(id => $"DV-{id}"));
        var deliverables = Ids("DELIVERABLE", "D-").Concat(Ids("DELIVERABLE", "DEL-")).Distinct().ToArray();
        if (deliverables.Length > 0)
        {
            var visibleDelivIds = await db.Deliverables.Where(d => d.ProjectId == scope.ProjectId && deliverables.Contains(d.Id) &&
                (scope.Whole || d.EvidenceScope == null || d.EvidenceScope == "COMMON" || d.EvidenceScope == "INTEGRATION"
                    || (d.TargetMajorId.HasValue && scope.Majors.Contains(d.TargetMajorId.Value))))
                .Select(d => d.Id).ToArrayAsync(ct);
            allowed.UnionWith(visibleDelivIds.Select(id => $"D-{id}"));
            allowed.UnionWith(visibleDelivIds.Select(id => $"DEL-{id}"));
        }
        var coldIds = Ids("COLD_REPORT", "COLD-").Concat(Ids("COLD", "COLD-")).Distinct().ToArray();
        if (coldIds.Length > 0)
        {
            var visibleCold = await (from c in db.Set<ColdChecklistItem>().AsNoTracking()
                                     join pkg in db.Set<ColdPackage>().AsNoTracking() on c.PackageId equals pkg.Id
                                     where pkg.ProjectId == scope.ProjectId && coldIds.Contains(c.Id) &&
                                         (scope.Whole || c.Scope == "COMMON" || (c.MajorId.HasValue && scope.Majors.Contains(c.MajorId.Value)))
                                     select c.Id).ToArrayAsync(ct);
            allowed.UnionWith(visibleCold.Select(id => $"COLD-{id}"));
        }
        var gateIds = Ids("REVIEW_GATE", "GATE-").Concat(Ids("PROJECT_GATE", "GATE-")).Distinct().ToArray();
        if (gateIds.Length > 0)
        {
            var visibleGates = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.ProjectId == scope.ProjectId && gateIds.Contains(g.Id))
                .Select(g => g.Id).ToArrayAsync(ct);
            allowed.UnionWith(visibleGates.Select(id => $"GATE-{id}"));
        }
        var evIds = Ids("GATE_EVIDENCE", "EV-").Concat(Ids("EVIDENCE", "EV-")).Distinct().ToArray();
        if (evIds.Length > 0)
        {
            var visibleEv = await db.Set<GateEvidence>().AsNoTracking()
                .Where(e => e.ProjectId == scope.ProjectId && evIds.Contains(e.Id) &&
                    (scope.Whole || e.Requirement.Scope == "COMMON" || e.Requirement.Scope == "INTEGRATION"
                        || (e.Requirement.MajorId.HasValue && scope.Majors.Contains(e.Requirement.MajorId.Value))))
                .Select(e => e.Id).ToArrayAsync(ct);
            allowed.UnionWith(visibleEv.Select(id => $"EV-{id}"));
        }
        var bpIds = Ids("ACADEMIC_BLUEPRINT", "BP-").Concat(Ids("BLUEPRINT", "BP-")).Distinct().ToArray();
        if (bpIds.Length > 0)
        {
            var visibleBp = await db.AcademicBlueprints.AsNoTracking()
                .Where(b => bpIds.Contains(b.Id) && b.Status == "PUBLISHED")
                .Select(b => b.Id).ToArrayAsync(ct);
            allowed.UnionWith(visibleBp.Select(id => $"BP-{id}"));
        }
        if (scope.Whole)
        {
            var sprints = Ids("SPRINT", "SPRINT-");
            allowed.UnionWith((await db.Set<Sprint>().Where(s => s.ProjectId == scope.ProjectId && sprints.Contains(s.Id)).Select(s => s.Id).ToArrayAsync(ct)).Select(id => $"SPRINT-{id}"));
            var milestones = Ids("MILESTONE", "MS-"); var reports = Ids("PROGRESS_REPORT", "PR-"); var meetings = Ids("MEETING", "MTG-");
            allowed.UnionWith((await db.Milestones.Where(m => m.ProjectId == scope.ProjectId && milestones.Contains(m.Id)).Select(m => m.Id).ToArrayAsync(ct)).Select(id => $"MS-{id}"));
            allowed.UnionWith((await db.ProgressReports.Where(r => r.ProjectId == scope.ProjectId && reports.Contains(r.Id)).Select(r => r.Id).ToArrayAsync(ct)).Select(id => $"PR-{id}"));
            allowed.UnionWith((await db.Meetings.Where(m => m.ProjectId == scope.ProjectId && meetings.Contains(m.Id) && m.MeetingParticipants.Any(p => p.UserId == scope.Actor)).Select(m => m.Id).ToArrayAsync(ct)).Select(id => $"MTG-{id}"));
        }
        return allowed;
    }
}
