using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicBlueprints;
using AIPMS.Application.Features.AcademicBlueprints.Abstractions;
using AIPMS.Application.Features.Semesters;
using AIPMS.Application.Features.Semesters.Abstractions;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class AcademicBlueprintService
{
    private sealed record ResolvedMilestoneSpec(
        string OriginId,
        string Title,
        string? Description,
        DateTime StartUtc,
        DateTime DueUtc,
        int SortOrder,
        IReadOnlyList<BlueprintTaskRule> CoreTasks);

    private async Task<(M.Project Project, ProjectAcademicScope Scope, AcademicBlueprint Blueprint, AcademicBlueprintConfig Config, M.ProjectPeriod? ExecutionPeriod, DateTime AnchorUtc)>
        ResolveProjectBlueprintContextAsync(long projectId, long? explicitBlueprintId, CancellationToken ct)
    {
        var project = await db.Projects.Include(p => p.Team).SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);

        var trackCode = AcademicTrackCodes.Normalize(project.TrackCode);
        if (trackCode is null)
        {
            var teamConfig = await db.Set<TeamAcademicConfiguration>().AsNoTracking()
                .SingleOrDefaultAsync(c => c.TeamId == project.TeamId, ct);
            trackCode = AcademicTrackCodes.Normalize(teamConfig?.TrackCode);
            if (trackCode is null)
            {
                if (teamConfig?.ProjectMode == "INTERDISCIPLINARY" || scope.MajorIds.Count > 1)
                {
                    trackCode = AcademicTrackCodes.ItMkt;
                }
                else
                {
                    // E2E-12: Deterministically infer MKT_ONLY vs IT_ONLY from major/department metadata instead of defaulting to IT_ONLY.
                    var majorMeta = await db.ProjectMajors.AsNoTracking()
                        .Where(pm => pm.ProjectId == projectId)
                        .Select(pm => new { pm.Major.Code, pm.Major.Name, DeptCode = pm.Major.Department.Code, DeptName = pm.Major.Department.Name })
                        .FirstOrDefaultAsync(ct);
                    var isMkt = majorMeta is not null
                        && (DisciplineScopeResolver.MatchesDiscipline("MKT", majorMeta.Code, majorMeta.Name)
                            || (!DisciplineScopeResolver.MatchesDiscipline("IT", majorMeta.Code, majorMeta.Name)
                                && DisciplineScopeResolver.MatchesDiscipline("MKT", majorMeta.DeptCode, majorMeta.DeptName)));
                    trackCode = isMkt
                        ? AcademicTrackCodes.MktOnly
                        : AcademicTrackCodes.ItOnly;
                }
            }
        }

        AcademicBlueprint? bp;
        if (explicitBlueprintId.HasValue)
        {
            bp = await db.AcademicBlueprints.AsNoTracking()
                .SingleOrDefaultAsync(b => b.Id == explicitBlueprintId.Value && b.Status == "PUBLISHED", ct)
                ?? throw new ConflictException("Specified AcademicBlueprint must exist and be PUBLISHED.", WorkflowErrorCodes.BlueprintNotPublished);
        }
        else
        {
            var candidates = await db.AcademicBlueprints.AsNoTracking()
                .Where(b => b.AcademicSemesterId == project.Team.AcademicSemesterId && b.TrackCode == trackCode && b.Status == "PUBLISHED")
                .OrderByDescending(b => b.Version)
                .ToListAsync(ct);
            bp = (scope.LeadDepartmentId.HasValue
                    ? candidates.FirstOrDefault(b => b.LeadDepartmentId == scope.LeadDepartmentId.Value)
                    : null)
                ?? candidates.FirstOrDefault();
            if (bp is null)
                throw new ConflictException($"No PUBLISHED AcademicBlueprint found for track {trackCode} in semester {project.Team.AcademicSemesterId}.", WorkflowErrorCodes.BlueprintNotPublished);
        }

        var execPeriod = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.AcademicSemesterId == project.Team.AcademicSemesterId && p.PeriodType == PeriodTypes.Execution && p.Status != SemesterStatuses.Archived)
            .OrderBy(p => p.StartAt).ThenBy(p => p.Id)
            .FirstOrDefaultAsync(ct);

        var anchorUtc = execPeriod?.StartAt ?? project.ApprovedAt ?? clock.GetUtcNow().UtcDateTime;
        return (project, scope, bp, ParseConfig(bp.ConfigJson), execPeriod, DateTime.SpecifyKind(anchorUtc, DateTimeKind.Utc));
    }

    private async Task<(IReadOnlyList<ResolvedMilestoneSpec> Milestones, long? AppliedTemplateVersionId)>
        ResolveEffectiveMilestoneSpecsAsync(
            AcademicBlueprint bp,
            AcademicBlueprintConfig config,
            M.ProjectPeriod? execPeriod,
            DateTime anchorUtc,
            CancellationToken ct)
    {
        M.MilestoneTemplateVersion? templateVersion = null;

        // Priority 1: MilestoneTemplate explicitly linked on the AcademicBlueprint.
        if (bp.MilestoneTemplateId.HasValue)
        {
            templateVersion = await db.MilestoneTemplateVersions.AsNoTracking()
                .Include(v => v.Items)
                .Where(v => v.MilestoneTemplateId == bp.MilestoneTemplateId.Value && v.Status == "PUBLISHED")
                .OrderByDescending(v => v.VersionNumber)
                .ThenByDescending(v => v.Id)
                .FirstOrDefaultAsync(ct);
            if (templateVersion is { Items.Count: 0 }) templateVersion = null;
        }

        // Priority 2: Pinned MilestoneTemplateVersion assigned to the semester's EXECUTION period.
        if (templateVersion is null && execPeriod?.MilestoneTemplateVersionId is not null)
        {
            templateVersion = await db.MilestoneTemplateVersions.AsNoTracking()
                .Include(v => v.Items)
                .SingleOrDefaultAsync(v => v.Id == execPeriod.MilestoneTemplateVersionId.Value && v.Status == "PUBLISHED", ct);
            if (templateVersion is { Items.Count: 0 }) templateVersion = null;
        }

        // Priority 3: Execution period linked by template id without an explicit pinned version.
        if (templateVersion is null && execPeriod?.MilestoneTemplateId is not null)
        {
            templateVersion = await db.MilestoneTemplateVersions.AsNoTracking()
                .Include(v => v.Items)
                .Where(v => v.MilestoneTemplateId == execPeriod.MilestoneTemplateId.Value && v.Status == "PUBLISHED")
                .OrderByDescending(v => v.VersionNumber)
                .ThenByDescending(v => v.Id)
                .FirstOrDefaultAsync(ct);
            if (templateVersion is { Items.Count: 0 }) templateVersion = null;
        }

        var execPeriodId = execPeriod?.Id;
        if (templateVersion is not null)
        {
            var orderedItems = templateVersion.Items
                .OrderBy(i => i.SortOrder)
                .ThenBy(i => i.Id)
                .ToList();

            var ranges = orderedItems.Select(item =>
            {
                var start = DateTime.SpecifyKind(
                    item.StartOffsetDays.HasValue ? anchorUtc.AddDays(item.StartOffsetDays.Value) : anchorUtc,
                    DateTimeKind.Utc);
                var due = DateTime.SpecifyKind(
                    item.DueOffsetDays.HasValue ? anchorUtc.AddDays(item.DueOffsetDays.Value) : start,
                    DateTimeKind.Utc);
                return (StartUtc: start, DueUtc: due);
            }).ToList();

            var taskBuckets = orderedItems.Select(_ => new List<BlueprintTaskRule>()).ToList();
            foreach (var mr in (config.MilestoneRules ?? []).OrderBy(m => m.SortOrder))
            {
                var fallbackDue = ShiftWorkingDays(anchorUtc, mr.DueOffsetWorkingDays, execPeriodId);
                foreach (var tr in mr.CoreTasks ?? [])
                {
                    var taskDue = tr.DueOffsetWorkingDays.HasValue
                        ? ShiftWorkingDays(anchorUtc, tr.DueOffsetWorkingDays.Value, execPeriodId)
                        : fallbackDue;

                    var targetIdx = ranges.FindIndex(r => r.StartUtc.Date <= taskDue.Date && taskDue.Date <= r.DueUtc.Date);
                    if (targetIdx < 0)
                        targetIdx = ranges.FindIndex(r => r.DueUtc.Date >= taskDue.Date);
                    if (targetIdx < 0)
                        targetIdx = orderedItems.Count - 1;

                    taskBuckets[targetIdx].Add(tr);
                }
            }

            var templateSpecs = new List<ResolvedMilestoneSpec>(orderedItems.Count);
            for (var i = 0; i < orderedItems.Count; i++)
            {
                var item = orderedItems[i];
                templateSpecs.Add(new ResolvedMilestoneSpec(
                    OriginId: $"MT-{templateVersion.Id}-ITEM-{item.Id}",
                    Title: item.Title,
                    Description: item.Description,
                    StartUtc: ranges[i].StartUtc,
                    DueUtc: ranges[i].DueUtc,
                    SortOrder: item.SortOrder,
                    CoreTasks: taskBuckets[i]));
            }

            return (templateSpecs, templateVersion.Id);
        }

        // Default: use inline MilestoneRules defined directly inside the AcademicBlueprint JSON.
        var inlineSpecs = (config.MilestoneRules ?? [])
            .OrderBy(m => m.SortOrder)
            .Select(mr => new ResolvedMilestoneSpec(
                OriginId: mr.OriginId,
                Title: mr.Title,
                Description: mr.Description,
                StartUtc: ShiftWorkingDays(anchorUtc, mr.StartOffsetWorkingDays, execPeriodId),
                DueUtc: ShiftWorkingDays(anchorUtc, mr.DueOffsetWorkingDays, execPeriodId),
                SortOrder: mr.SortOrder,
                CoreTasks: mr.CoreTasks ?? []))
            .ToList();

        return (inlineSpecs, null);
    }

    private DateTime ShiftWorkingDays(DateTime fromUtc, int days, long? executionPeriodId)
    {
        if (days <= 0) return fromUtc;
        var dto = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc));
        return executionPeriodId.HasValue
            ? workingDays.AddWorkingDays(dto, days, executionPeriodId.Value).UtcDateTime
            : fromUtc.AddDays(days);
    }

    internal static bool MatchesGateChecklistTemplateCode(string? templateCode, string gateCode)
    {
        if (string.IsNullOrWhiteSpace(templateCode) || string.IsNullOrWhiteSpace(gateCode))
            return false;
        var normalizedTemplate = templateCode.Trim().ToUpperInvariant();
        var normalizedGate = gateCode.Trim().ToUpperInvariant();
        if (string.Equals(normalizedTemplate, normalizedGate, StringComparison.Ordinal))
            return true;
        return Regex.IsMatch(
            normalizedTemplate,
            $@"(?<![A-Z0-9]){Regex.Escape(normalizedGate)}(?![A-Z0-9])",
            RegexOptions.CultureInvariant);
    }

    private static string TruncateReqCode(string code) => code.Length <= 50 ? code : code[..50];

    private static void PopulateGateRequirements(
        ProjectGateInstance gate,
        BlueprintGateRule gr,
        AcademicBlueprintConfig config,
        ReviewGateDefinition? matchedDef,
        IReadOnlyList<(long UserId, long? MajorId)> activeMembers,
        IReadOnlyList<long> scopeMajorIds)
    {
        var seenCodes = new HashSet<string>(gate.Requirements.Select(r => r.Code), StringComparer.OrdinalIgnoreCase);
        long? singleScopeMajorId = scopeMajorIds.Count == 1 ? scopeMajorIds[0] : null;

        if (matchedDef is not null && matchedDef.Requirements.Count > 0)
        {
            foreach (var r in matchedDef.Requirements.OrderBy(x => x.Id))
            {
                if (string.Equals(r.TargetCardinality, "EACH_STUDENT", StringComparison.OrdinalIgnoreCase) && activeMembers.Count > 0)
                {
                    foreach (var member in activeMembers)
                    {
                        var code = TruncateReqCode($"{r.Code}-S{member.UserId}");
                        if (!seenCodes.Add(code)) continue;
                        gate.Requirements.Add(new ProjectGateRequirement
                        {
                            Code = code,
                            Title = r.Title,
                            Type = r.Type,
                            Scope = r.Scope,
                            MajorId = r.MajorId ?? member.MajorId ?? singleScopeMajorId,
                            TargetStudentId = member.UserId,
                            Required = r.Required,
                            VerificationStatus = "PENDING",
                            TargetCardinality = r.TargetCardinality,
                            DeliveryStage = r.DeliveryStage,
                            FeedsCold = r.FeedsCold,
                            FeedsDefense = r.FeedsDefense,
                            InputKind = r.InputKind,
                            TemplateDocumentId = r.TemplateDocumentId,
                            CarryForwardFromCode = r.CarryForwardFromCode,
                            PolicyTag = r.PolicyTag,
                            RubricCriterionRef = r.RubricCriterionRef
                        });
                    }
                }
                else
                {
                    var code = TruncateReqCode(r.Code);
                    if (!seenCodes.Add(code)) continue;
                    var resolvedMajorId = r.MajorId;
                    if (!resolvedMajorId.HasValue && r.TargetStudentId.HasValue)
                        resolvedMajorId = activeMembers.FirstOrDefault(m => m.UserId == r.TargetStudentId.Value).MajorId ?? singleScopeMajorId;
                    gate.Requirements.Add(new ProjectGateRequirement
                    {
                        Code = code,
                        Title = r.Title,
                        Type = r.Type,
                        Scope = r.Scope,
                        MajorId = resolvedMajorId,
                        TargetStudentId = r.TargetStudentId,
                        Required = r.Required,
                        VerificationStatus = "PENDING",
                        TargetCardinality = r.TargetCardinality,
                        DeliveryStage = r.DeliveryStage,
                        FeedsCold = r.FeedsCold,
                        FeedsDefense = r.FeedsDefense,
                        InputKind = r.InputKind,
                        TemplateDocumentId = r.TemplateDocumentId,
                        CarryForwardFromCode = r.CarryForwardFromCode,
                        PolicyTag = r.PolicyTag,
                        RubricCriterionRef = r.RubricCriterionRef
                    });
                }
            }
            return;
        }

        var deliverables = gr.RequiredDeliverables ?? [];
        for (var dIdx = 0; dIdx < deliverables.Count; dIdx++)
        {
            var title = deliverables[dIdx]?.Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            var code = TruncateReqCode($"{gr.Code}-DEL-{dIdx + 1}");
            if (!seenCodes.Add(code)) continue;
            gate.Requirements.Add(new ProjectGateRequirement
            {
                Code = code,
                Title = title.Length <= 255 ? title : title[..255],
                Type = "DOCUMENT",
                Scope = "COMMON",
                Required = true,
                VerificationStatus = "PENDING",
                TargetCardinality = "PROJECT"
            });
        }

        foreach (var intDel in config.IntegrationDeliverables ?? [])
        {
            if (string.IsNullOrWhiteSpace(intDel.Code) || intDel.Stages is null) continue;
            if (!intDel.Stages.Any(s => string.Equals(s, gr.Code, StringComparison.OrdinalIgnoreCase))) continue;
            var code = TruncateReqCode(intDel.Code.Trim().ToUpperInvariant());
            if (!seenCodes.Add(code)) continue;
            var title = string.IsNullOrWhiteSpace(intDel.Title) ? code : intDel.Title.Trim();
            gate.Requirements.Add(new ProjectGateRequirement
            {
                Code = code,
                Title = title.Length <= 255 ? title : title[..255],
                Type = "DOCUMENT",
                Scope = "COMMON",
                Required = true,
                VerificationStatus = "PENDING",
                TargetCardinality = "PROJECT",
                PolicyTag = "POL-05"
            });
        }
    }

    public async Task<ProjectAppliedBlueprintDto> GetProjectBlueprintSnapshotAsync(long projectId, CancellationToken ct = default)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        var actor = await GetActorScopeAsync(ct);
        if (!actor.IsAdmin)
        {
            var canAccess = false;
            if (actor.IsStaff && actor.DepartmentId.HasValue)
            {
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
                canAccess = scope.DepartmentIds.Contains(actor.DepartmentId.Value);
            }
            if (!canAccess && projectAccess is not null)
            {
                canAccess = await projectAccess.CanAccessAsync(ActorId, projectId, ct);
            }
            if (!canAccess)
            {
                canAccess = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId
                    && (p.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null)
                        || p.SupervisorAssignments.Any(sa => sa.EndedAt == null && sa.SupervisorProfile.UserId == ActorId)), ct);
            }
            if (!canAccess)
                throw new ForbiddenException("You do not have access to view the applied academic blueprint for this project.");
        }

        var row = await (
            from snap in db.ProjectBlueprintSnapshots.AsNoTracking()
            join bp in db.AcademicBlueprints.AsNoTracking() on snap.BlueprintId equals bp.Id
            where snap.ProjectId == projectId
            select new
            {
                snap.Id,
                snap.BlueprintId,
                bp.Code,
                bp.Name,
                snap.BlueprintVersion,
                bp.TrackCode,
                bp.LeadDepartmentId,
                bp.ParticipatingDepartmentId,
                snap.AppliedAt,
                snap.SnapshotJson
            }).SingleOrDefaultAsync(ct);

        if (row is null)
            return new ProjectAppliedBlueprintDto(projectId, false, null, null, null, null, null, null, null, null, null, null);

        return new ProjectAppliedBlueprintDto(
            projectId,
            true,
            row.Id,
            row.BlueprintId,
            row.Code,
            row.Name,
            row.BlueprintVersion,
            row.TrackCode,
            row.LeadDepartmentId,
            row.ParticipatingDepartmentId,
            row.AppliedAt,
            ParseConfig(row.SnapshotJson));
    }

    public async Task<BlueprintDryRunDiffDto> DryRunProjectPlanAsync(long projectId, long? blueprintId = null, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        var (_, scope, bp, config, execPeriod, anchorUtc) = await ResolveProjectBlueprintContextAsync(projectId, blueprintId, ct);
        var execPeriodId = execPeriod?.Id;

        if (actor.IsAdmin)
        {
            // Admin may inspect read-only dry-run preview.
        }
        else if (actor.IsStaff)
        {
            if (!actor.DepartmentId.HasValue || !scope.DepartmentIds.Contains(actor.DepartmentId.Value))
                throw new ForbiddenException("Department staff can only preview blueprint plans for projects within their department scope.");
        }
        else
        {
            var isSupervisor = await db.SupervisorAssignments.AsNoTracking()
                .AnyAsync(sa => sa.ProjectId == projectId && sa.SupervisorProfile.UserId == ActorId && sa.EndedAt == null, ct);
            if (!isSupervisor) throw new ForbiddenException("Only department staff, admins, or assigned supervisors can preview blueprint plans.");
        }

        var alreadyApplied = await db.ProjectBlueprintSnapshots.AsNoTracking().AnyAsync(s => s.ProjectId == projectId, ct);

        var existingGates = await db.ProjectGateInstances.AsNoTracking().Where(g => g.ProjectId == projectId).ToDictionaryAsync(g => g.Code, ct);
        var existingSprints = await db.Set<Sprint>().AsNoTracking().Where(s => s.ProjectId == projectId).ToListAsync(ct);
        var existingMilestones = await db.Milestones.AsNoTracking().Where(m => m.ProjectId == projectId).ToListAsync(ct);
        var existingTasks = await db.Tasks.AsNoTracking().Where(t => t.Milestone.ProjectId == projectId).ToListAsync(ct);

        var preserved = new List<string>();
        var gateDiffs = new List<PlannedGateDiffItem>();
        foreach (var gr in (config.GateRules ?? []).OrderBy(g => g.Sequence))
        {
            var sub = ShiftWorkingDays(anchorUtc, gr.SubmissionOffsetWorkingDays, execPeriodId);
            var revEnd = ShiftWorkingDays(sub, gr.ReviewDurationWorkingDays, execPeriodId);
            var fixDue = ShiftWorkingDays(revEnd, gr.RevisionDurationWorkingDays, execPeriodId);
            var action = existingGates.ContainsKey(gr.Code) ? "UPDATE_DEADLINES" : "CREATE";
            gateDiffs.Add(new PlannedGateDiffItem(gr.Code, gr.Title, action, sub, revEnd, fixDue));
        }

        var sprintDiffs = new List<PlannedScheduleDiffItem>();
        foreach (var sr in config.SprintRules ?? [])
        {
            var start = ShiftWorkingDays(anchorUtc, sr.StartOffsetWorkingDays, execPeriodId);
            var end = ShiftWorkingDays(start, sr.DurationWorkingDays, execPeriodId);
            var match = existingSprints.FirstOrDefault(s => s.TemplateOriginId == sr.OriginId);
            if (match is { IsUserCustomized: true })
            {
                preserved.Add($"SPRINT:{sr.OriginId}:{match.Name}");
                sprintDiffs.Add(new PlannedScheduleDiffItem("SPRINT", sr.OriginId, match.Name, "PRESERVE_CUSTOMIZED", match.StartAt, match.EndAt));
            }
            else
            {
                sprintDiffs.Add(new PlannedScheduleDiffItem("SPRINT", sr.OriginId, sr.Name, match is null ? "CREATE" : "UPDATE", start, end));
            }
        }

        var (effectiveMilestones, _) = await ResolveEffectiveMilestoneSpecsAsync(bp, config, execPeriod, anchorUtc, ct);
        var msDiffs = new List<PlannedScheduleDiffItem>();
        var taskDiffs = new List<PlannedScheduleDiffItem>();
        foreach (var mr in effectiveMilestones)
        {
            var start = mr.StartUtc;
            var due = mr.DueUtc;
            var match = existingMilestones.FirstOrDefault(m => m.TemplateOriginId == mr.OriginId);
            if (match is { IsUserCustomized: true })
            {
                preserved.Add($"MILESTONE:{mr.OriginId}:{match.Title}");
                msDiffs.Add(new PlannedScheduleDiffItem("MILESTONE", mr.OriginId, match.Title, "PRESERVE_CUSTOMIZED",
                    match.StartDate?.ToDateTime(TimeOnly.MinValue), match.DueDate?.ToDateTime(TimeOnly.MinValue)));
            }
            else
            {
                msDiffs.Add(new PlannedScheduleDiffItem("MILESTONE", mr.OriginId, mr.Title, match is null ? "CREATE" : "UPDATE", start, due));
            }

            foreach (var tr in mr.CoreTasks)
            {
                var taskDue = tr.DueOffsetWorkingDays.HasValue ? ShiftWorkingDays(anchorUtc, tr.DueOffsetWorkingDays.Value, execPeriodId) : due;
                var existingTask = existingTasks.FirstOrDefault(t => t.TemplateOriginId == tr.OriginId);
                if (existingTask is { IsUserCustomized: true })
                {
                    preserved.Add($"TASK:{tr.OriginId}:{existingTask.Title}");
                    taskDiffs.Add(new PlannedScheduleDiffItem("TASK", tr.OriginId, existingTask.Title, "PRESERVE_CUSTOMIZED", existingTask.StartAt, existingTask.DueAt, existingTask.IsCoreGateTask));
                }
                else
                {
                    taskDiffs.Add(new PlannedScheduleDiffItem("TASK", tr.OriginId, tr.Title, existingTask is null ? "CREATE" : "UPDATE", start, taskDue, tr.IsCoreGateTask));
                }
            }
        }

        return new BlueprintDryRunDiffDto(projectId, bp.Id, bp.Version, bp.TrackCode, execPeriodId, anchorUtc, alreadyApplied,
            gateDiffs, sprintDiffs, msDiffs, taskDiffs, preserved);
    }

    public async Task<ProjectBlueprintSnapshotDto?> ApplyBlueprintToProjectAsync(long projectId, long actorUserId, DateTime activatedAtUtc, long? blueprintId = null, CancellationToken ct = default)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
            : null;
        try
        {
            // Lock project row to serialize parallel activations / apply retries
            var locked = await db.Projects
                .FromSqlInterpolated($"SELECT * FROM dbo.projects WITH (UPDLOCK, HOLDLOCK) WHERE id = {projectId}")
                .AsNoTracking().SingleOrDefaultAsync(ct)
                ?? throw new NotFoundException("Project", projectId);

            var existingSnap = await db.ProjectBlueprintSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(s => s.ProjectId == projectId, ct);
            if (existingSnap is not null)
            {
                if (projectLabels is not null)
                    await projectLabels.EnsureDefaultLabelsSeededAsync(projectId, actorUserId, ct);
                if (locked.Status == "ACTIVE")
                {
                    var existingSemesterId = await db.Teams.AsNoTracking()
                        .Where(t => t.Id == locked.TeamId)
                        .Select(t => t.AcademicSemesterId)
                        .SingleAsync(ct);
                    await EnsureFinalSubmissionDraftSeededAsync(projectId, existingSemesterId, actorUserId, activatedAtUtc, ct);
                }
                if (tx is not null) await tx.CommitAsync(ct);
                return new ProjectBlueprintSnapshotDto(existingSnap.Id, existingSnap.ProjectId, existingSnap.BlueprintId,
                    existingSnap.BlueprintVersion, existingSnap.AppliedBy, existingSnap.AppliedAt, 0, 0, 0, 0, true);
            }

            if (locked.Status != "ACTIVE")
                throw new ConflictException("Only ACTIVE projects can apply an AcademicBlueprint plan.", WorkflowErrorCodes.ProjectNotActive);

            // Try to resolve blueprint; if invoked automatically on activation and none configured, skip gracefully
            M.Project project;
            ProjectAcademicScope scope;
            AcademicBlueprint bp;
            AcademicBlueprintConfig config;
            M.ProjectPeriod? execPeriod;
            DateTime anchorUtc;
            try
            {
                (project, scope, bp, config, execPeriod, anchorUtc) = await ResolveProjectBlueprintContextAsync(projectId, blueprintId, ct);
            }
            catch (ConflictException ex) when (blueprintId is null && ex.Code == WorkflowErrorCodes.BlueprintNotPublished)
            {
                if (projectLabels is not null)
                    await projectLabels.EnsureDefaultLabelsSeededAsync(projectId, actorUserId, ct);
                var fallbackSemesterId = await db.Teams.AsNoTracking()
                    .Where(t => t.Id == locked.TeamId)
                    .Select(t => t.AcademicSemesterId)
                    .SingleAsync(ct);
                await EnsureFinalSubmissionDraftSeededAsync(projectId, fallbackSemesterId, actorUserId, activatedAtUtc, ct);
                if (tx is not null) await tx.CommitAsync(ct);
                return null;
            }

            if (currentUser.IsAuthenticated && currentUser.UserId == actorUserId
                && currentUser.Roles.Contains("DEPARTMENT_STAFF") && !currentUser.Roles.Contains("ADMIN"))
            {
                var actorScope = await GetActorScopeAsync(ct);
                if (!actorScope.DepartmentId.HasValue || !scope.DepartmentIds.Contains(actorScope.DepartmentId.Value))
                    throw new ForbiddenException("Department staff can only apply blueprints to projects within their department scope.");
            }

            var execPeriodId = execPeriod?.Id;
            int gatesCreated = 0, sprintsCreated = 0, milestonesCreated = 0, tasksCreated = 0;

            // Load linked ReviewGateTemplate (with gates & requirements) if specified on blueprint
            ReviewGateTemplate? linkedTemplate = null;
            if (bp.GateTemplateId.HasValue)
            {
                linkedTemplate = await db.ReviewGateTemplates.AsNoTracking()
                    .Include(t => t.Gates).ThenInclude(g => g.Requirements)
                    .SingleOrDefaultAsync(t => t.Id == bp.GateTemplateId.Value, ct);
            }

            // Ensure a backing ReviewGateTemplate exists if gate rules are provided and blueprint didn't link one
            long? gateTemplateId = linkedTemplate?.Id ?? bp.GateTemplateId;
            if ((config.GateRules?.Count ?? 0) > 0 && !gateTemplateId.HasValue)
            {
                var autoTplCode = $"BP-{bp.Code}-V{bp.Version}";
                var existingTpl = await db.ReviewGateTemplates.SingleOrDefaultAsync(t => t.Code == autoTplCode && t.Version == bp.Version, ct);
                if (existingTpl is null)
                {
                    existingTpl = new ReviewGateTemplate
                    {
                        Code = autoTplCode,
                        Name = $"{bp.Name} Gate Template",
                        Mode = bp.TrackCode == AcademicTrackCodes.ItMkt ? "INTERDISCIPLINARY" : "SINGLE_MAJOR",
                        Major = bp.TrackCode,
                        Status = "PUBLISHED",
                        Version = bp.Version,
                        CreatedBy = actorUserId,
                        CreatedAt = activatedAtUtc,
                        UpdatedAt = activatedAtUtc
                    };
                    db.ReviewGateTemplates.Add(existingTpl);
                    await db.SaveChangesAsync(ct);
                }
                gateTemplateId = existingTpl.Id;
            }

            var activeMembersRaw = await db.TeamMembers.AsNoTracking()
                .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
                .OrderBy(m => m.UserId)
                .Select(m => new { m.UserId, m.User.MajorId })
                .ToArrayAsync(ct);
            var activeMembers = activeMembersRaw.Select(m => (m.UserId, m.MajorId)).ToArray();

            var existingGates = await db.ProjectGateInstances
                .Include(g => g.Requirements)
                .Where(g => g.ProjectId == projectId)
                .ToDictionaryAsync(g => g.Code, StringComparer.OrdinalIgnoreCase, ct);
            var orderedGates = (config.GateRules ?? []).OrderBy(g => g.Sequence).ToArray();
            var trackedGates = new List<ProjectGateInstance>(existingGates.Values);
            var previousBlocksNext = true;
            for (var i = 0; i < orderedGates.Length; i++)
            {
                var gr = orderedGates[i];
                var sub = ShiftWorkingDays(anchorUtc, gr.SubmissionOffsetWorkingDays, execPeriodId);
                var revEnd = ShiftWorkingDays(sub, gr.ReviewDurationWorkingDays, execPeriodId);
                var fixDue = ShiftWorkingDays(revEnd, gr.RevisionDurationWorkingDays, execPeriodId);
                var offsetJson = JsonSerializer.Serialize(new { gr.SubmissionOffsetWorkingDays, gr.ReviewDurationWorkingDays, gr.RevisionDurationWorkingDays }, JsonOpts);
                var matchedDef = linkedTemplate?.Gates.FirstOrDefault(g =>
                    string.Equals(g.Code, gr.Code, StringComparison.OrdinalIgnoreCase) || g.Sequence == gr.Sequence);
                var blockNextGate = matchedDef?.BlockNextGate ?? (i < orderedGates.Length - 1);

                if (existingGates.TryGetValue(gr.Code, out var existingGate))
                {
                    existingGate.SubmissionDueAt = sub;
                    existingGate.ReviewWindowEndAt = revEnd;
                    existingGate.RevisionDueAt = fixDue;
                    existingGate.WindowStart ??= anchorUtc;
                    existingGate.WindowEnd = fixDue;
                    existingGate.OffsetRuleJson = offsetJson;
                    if (existingGate.Requirements.Count == 0)
                        PopulateGateRequirements(existingGate, gr, config, matchedDef, activeMembers, scope.MajorIds);
                    previousBlocksNext = existingGate.BlockNextGate;
                }
                else if (gateTemplateId.HasValue)
                {
                    var openImmediately = i == 0 || !previousBlocksNext;
                    var newGate = new ProjectGateInstance
                    {
                        ProjectId = projectId,
                        TemplateId = gateTemplateId.Value,
                        TemplateVersion = linkedTemplate?.Version ?? bp.Version,
                        Code = gr.Code,
                        Sequence = gr.Sequence,
                        Title = gr.Title,
                        Objective = gr.Objective,
                        Status = openImmediately ? "PLANNED" : "LOCKED",
                        ReviewEligibility = openImmediately ? "READY" : "BLOCKED",
                        Required = matchedDef?.Required ?? true,
                        BlockNextGate = blockNextGate,
                        BlocksDefense = gr.BlocksDefense,
                        Weight = gr.Weight,
                        WindowStart = anchorUtc,
                        WindowEnd = fixDue,
                        SubmissionDueAt = sub,
                        ReviewWindowEndAt = revEnd,
                        RevisionDueAt = fixDue,
                        OffsetRuleJson = offsetJson,
                        CreatedAt = activatedAtUtc
                    };
                    PopulateGateRequirements(newGate, gr, config, matchedDef, activeMembers, scope.MajorIds);
                    db.ProjectGateInstances.Add(newGate);
                    trackedGates.Add(newGate);
                    gatesCreated++;
                    previousBlocksNext = blockNextGate;
                }
                else
                {
                    previousBlocksNext = blockNextGate;
                }
            }

            var existingSprints = await db.Set<Sprint>().Where(s => s.ProjectId == projectId).ToListAsync(ct);
            foreach (var sr in config.SprintRules ?? [])
            {
                var start = ShiftWorkingDays(anchorUtc, sr.StartOffsetWorkingDays, execPeriodId);
                var end = ShiftWorkingDays(start, sr.DurationWorkingDays, execPeriodId);
                var match = existingSprints.FirstOrDefault(s => s.TemplateOriginId == sr.OriginId);
                if (match is { IsUserCustomized: true }) continue;
                if (match is null)
                {
                    var sprint = new Sprint
                    {
                        ProjectId = projectId,
                        Name = sr.Name,
                        Status = "PLANNED",
                        StartAt = start,
                        EndAt = end,
                        TemplateOriginId = sr.OriginId,
                        IsUserCustomized = false,
                        CreatedBy = actorUserId,
                        CreatedAt = activatedAtUtc,
                        UpdatedAt = activatedAtUtc
                    };
                    db.Set<Sprint>().Add(sprint);
                    existingSprints.Add(sprint);
                    sprintsCreated++;
                }
                else
                {
                    match.Name = sr.Name;
                    match.StartAt = start;
                    match.EndAt = end;
                    match.UpdatedAt = activatedAtUtc;
                }
            }

            // Persist gates/requirements and sprints before creating core tasks so FK ids are assigned
            await db.SaveChangesAsync(ct);

            var gateFirstRequirementId = trackedGates
                .GroupBy(g => g.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    grp => grp.Key,
                    grp => grp.First().Requirements
                        .OrderByDescending(r => r.Required)
                        .ThenBy(r => r.Id)
                        .Select(r => (long?)r.Id)
                        .FirstOrDefault(),
                    StringComparer.OrdinalIgnoreCase);

            var (effectiveMilestones, appliedTemplateVersionId) = await ResolveEffectiveMilestoneSpecsAsync(bp, config, execPeriod, anchorUtc, ct);
            if (appliedTemplateVersionId.HasValue
                && !await db.ProjectMilestoneTemplateApplications.AnyAsync(a => a.ProjectId == projectId, ct))
            {
                db.ProjectMilestoneTemplateApplications.Add(new M.ProjectMilestoneTemplateApplication
                {
                    ProjectId = projectId,
                    MilestoneTemplateVersionId = appliedTemplateVersionId.Value,
                    AppliedBy = actorUserId,
                    AppliedAt = activatedAtUtc
                });
            }

            var existingMilestones = await db.Milestones.Where(m => m.ProjectId == projectId).ToListAsync(ct);
            var existingTasks = await db.Tasks.Where(t => t.Milestone.ProjectId == projectId).ToListAsync(ct);
            var newlyCreatedCoreTasks = new List<M.Task>();
            foreach (var mr in effectiveMilestones)
            {
                var start = mr.StartUtc;
                var due = mr.DueUtc;
                var ms = existingMilestones.FirstOrDefault(m => m.TemplateOriginId == mr.OriginId);
                if (ms is null)
                {
                    ms = new M.Milestone
                    {
                        ProjectId = projectId,
                        Title = mr.Title,
                        Description = mr.Description,
                        StartDate = DateOnly.FromDateTime(start),
                        DueDate = DateOnly.FromDateTime(due),
                        Status = "PLANNED",
                        SortOrder = mr.SortOrder,
                        TemplateOriginId = mr.OriginId,
                        IsUserCustomized = false,
                        CreatedBy = actorUserId,
                        CreatedAt = activatedAtUtc,
                        UpdatedAt = activatedAtUtc,
                        ConcurrencyToken = Guid.NewGuid()
                    };
                    db.Milestones.Add(ms);
                    await db.SaveChangesAsync(ct);
                    existingMilestones.Add(ms);
                    milestonesCreated++;
                }
                else if (!ms.IsUserCustomized)
                {
                    ms.Title = mr.Title;
                    ms.Description = mr.Description;
                    ms.StartDate = DateOnly.FromDateTime(start);
                    ms.DueDate = DateOnly.FromDateTime(due);
                    ms.UpdatedAt = activatedAtUtc;
                }

                foreach (var tr in mr.CoreTasks)
                {
                    var taskDue = tr.DueOffsetWorkingDays.HasValue ? ShiftWorkingDays(anchorUtc, tr.DueOffsetWorkingDays.Value, execPeriodId) : due;
                    long? linkedGateReqId = !string.IsNullOrWhiteSpace(tr.GateCode)
                        && gateFirstRequirementId.TryGetValue(tr.GateCode.Trim(), out var reqId)
                        ? reqId
                        : null;
                    long? linkedSprintId = existingSprints
                        .Where(s => s.StartAt <= taskDue && taskDue <= s.EndAt)
                        .OrderBy(s => s.StartAt)
                        .Select(s => (long?)s.Id)
                        .FirstOrDefault();

                    var task = existingTasks.FirstOrDefault(t => t.TemplateOriginId == tr.OriginId);
                    if (task is { IsUserCustomized: true }) continue;
                    if (task is null)
                    {
                        var createdTask = new M.Task
                        {
                            MilestoneId = ms.Id,
                            SprintId = linkedSprintId,
                            GateRequirementId = linkedGateReqId,
                            Title = tr.Title,
                            Description = tr.Description,
                            Status = "TODO",
                            Priority = tr.Priority,
                            StartAt = start,
                            DueAt = taskDue,
                            TemplateOriginId = tr.OriginId,
                            IsUserCustomized = false,
                            IsCoreGateTask = tr.IsCoreGateTask,
                            CreatedBy = actorUserId,
                            CreatedAt = activatedAtUtc,
                            UpdatedAt = activatedAtUtc,
                            ConcurrencyToken = Guid.NewGuid()
                        };
                        db.Tasks.Add(createdTask);
                        newlyCreatedCoreTasks.Add(createdTask);
                        tasksCreated++;
                    }
                    else
                    {
                        task.Title = tr.Title;
                        task.DueAt = taskDue;
                        task.IsCoreGateTask = tr.IsCoreGateTask;
                        task.GateRequirementId ??= linkedGateReqId;
                        task.SprintId ??= linkedSprintId;
                        task.UpdatedAt = activatedAtUtc;
                    }
                }
            }

            if (newlyCreatedCoreTasks.Count > 0 && scope.MajorIds.Count > 0)
            {
                await db.SaveChangesAsync(ct);
                foreach (var createdTask in newlyCreatedCoreTasks)
                {
                    for (var mIdx = 0; mIdx < scope.MajorIds.Count; mIdx++)
                    {
                        db.TaskDisciplines.Add(new M.TaskDiscipline
                        {
                            TaskId = createdTask.Id,
                            MajorId = scope.MajorIds[mIdx],
                            Role = mIdx == 0 ? "PRIMARY" : "SUPPORTING",
                            CreatedBy = actorUserId,
                            CreatedAt = activatedAtUtc
                        });
                    }
                }
            }

            var snap = new ProjectBlueprintSnapshot
            {
                ProjectId = projectId,
                BlueprintId = bp.Id,
                BlueprintVersion = bp.Version,
                SnapshotJson = bp.ConfigJson,
                AppliedBy = actorUserId,
                AppliedAt = activatedAtUtc
            };
            db.ProjectBlueprintSnapshots.Add(snap);
            await db.SaveChangesAsync(ct);

            // BUG-16: Auto-instantiate DRAFT ProjectGateChecklists for each tracked gate from PUBLISHED master checklist templates (idempotent).
            if (trackedGates.Count > 0)
            {
                var trackedGateIds = trackedGates.Select(g => g.Id).ToArray();
                var existingChecklistGateIds = (await db.ProjectGateChecklists.AsNoTracking()
                    .Where(c => trackedGateIds.Contains(c.GateInstanceId))
                    .Select(c => c.GateInstanceId)
                    .Distinct()
                    .ToListAsync(ct)).ToHashSet();

                var publishedChecklistTemplates = await db.ReviewGateChecklistTemplates.AsNoTracking()
                    .Where(t => t.AcademicSemesterId == bp.AcademicSemesterId
                        && t.TrackCode == bp.TrackCode
                        && t.Status == "PUBLISHED")
                    .OrderByDescending(t => t.Version)
                    .ThenByDescending(t => t.Id)
                    .ToListAsync(ct);

                if (publishedChecklistTemplates.Count > 0)
                {
                    var seededAnyChecklist = false;
                    foreach (var gateInstance in trackedGates)
                    {
                        if (existingChecklistGateIds.Contains(gateInstance.Id)) continue;
                        var code = gateInstance.Code.Trim().ToUpperInvariant();
                        var matchedTpl = publishedChecklistTemplates.FirstOrDefault(t =>
                                string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase))
                            ?? publishedChecklistTemplates.FirstOrDefault(t =>
                                MatchesGateChecklistTemplateCode(t.Code, code));
                        if (matchedTpl is null) continue;

                        List<AIPMS.Application.Features.ProjectChecklists.MasterChecklistItemDefinition> itemDefs;
                        try
                        {
                            itemDefs = JsonSerializer.Deserialize<List<AIPMS.Application.Features.ProjectChecklists.MasterChecklistItemDefinition>>(
                                matchedTpl.ItemsJson, JsonOpts) ?? [];
                        }
                        catch (JsonException)
                        {
                            itemDefs = [];
                        }
                        if (itemDefs.Count == 0) continue;

                        var checklist = new ProjectGateChecklist
                        {
                            ProjectId = projectId,
                            GateInstanceId = gateInstance.Id,
                            TemplateId = matchedTpl.Id,
                            Version = 1,
                            Status = "DRAFT",
                            AdvisorRecommendation = "PENDING",
                            ReviewerRecommendation = "PENDING",
                            Review3ConsensusStatus = "PENDING_RECOMMENDATIONS",
                            ConcurrencyToken = Guid.NewGuid(),
                            CreatedAt = activatedAtUtc,
                            UpdatedAt = activatedAtUtc
                        };
                        foreach (var def in itemDefs)
                        {
                            checklist.Items.Add(new ProjectGateChecklistItem
                            {
                                ItemCode = def.ItemCode.Trim(),
                                Section = def.Section.Trim(),
                                TrackScope = def.TrackScope.Trim().ToUpperInvariant(),
                                MajorId = def.MajorId,
                                ConditionTag = string.IsNullOrWhiteSpace(def.ConditionTag) ? "NONE" : def.ConditionTag.Trim().ToUpperInvariant(),
                                CoreQuestion = def.CoreQuestion.Trim(),
                                Priority = def.Priority,
                                Weight = def.Weight,
                                IsApplicable = true
                            });
                        }
                        db.ProjectGateChecklists.Add(checklist);
                        seededAnyChecklist = true;
                    }
                    if (seededAnyChecklist)
                        await db.SaveChangesAsync(ct);
                }
            }

            // BUG-13: Eager-seed default project labels on ACTIVE activation so GET /labels never returns empty/id=0 on activated projects.
            if (projectLabels is not null)
                await projectLabels.EnsureDefaultLabelsSeededAsync(projectId, actorUserId, ct);

            // CL-16 / BUG-21: Eager-seed empty FinalSubmissionDraft ONLY when a FINAL_SUBMISSION period exists in this semester.
            await EnsureFinalSubmissionDraftSeededAsync(projectId, project.Team.AcademicSemesterId, actorUserId, activatedAtUtc, ct);

            await auditTrail.RecordAsync(new AuditEntry(actorUserId, "ACADEMIC_BLUEPRINT_APPLIED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["blueprintId"] = bp.Id, ["version"] = bp.Version, ["gatesCreated"] = gatesCreated, ["sprintsCreated"] = sprintsCreated, ["milestonesCreated"] = milestonesCreated, ["tasksCreated"] = tasksCreated }), ct);

            var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
            var supervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
            var appliedRecipients = studentIds.Concat(supervisorAndMentorIds).Distinct().ToArray();
            if (appliedRecipients.Length > 0)
            {
                var firstGate = trackedGates.OrderBy(g => g.Sequence).FirstOrDefault();
                var firstGateDetail = firstGate?.SubmissionDueAt.HasValue == true
                    ? $"{firstGate.Code} – hạn nộp {NotificationDetailFormatter.FormatVnDateTime(firstGate.SubmissionDueAt.Value)} (Việt Nam, UTC+7)"
                    : null;
                var intCodes = (config.IntegrationDeliverables ?? [])
                    .Where(d => !string.IsNullOrWhiteSpace(d.Code))
                    .Select(d => d.Code.Trim().ToUpperInvariant())
                    .Distinct()
                    .ToArray();
                var projectLabel = string.IsNullOrWhiteSpace(project.Code) ? project.Title : project.Code;
                var projectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
                var bpBody = NotificationDetailFormatter.BuildBody(
                    $"Đồ án {projectFull} vừa được tự động khởi tạo lộ trình thực hiện từ khung kế hoạch học vụ.",
                    [
                        ("Đồ án", projectFull),
                        ("Khung kế hoạch áp dụng", $"{bp.Name} (Phiên bản v{bp.Version} – {TrackDisplayName(bp.TrackCode)})"),
                        ("Cấu trúc lộ trình", $"{gatesCreated} cổng kiểm duyệt, {sprintsCreated} đợt Sprint, {milestonesCreated} mốc tiến độ, {tasksCreated} công việc lõi"),
                        ("Cổng kiểm duyệt đầu tiên", firstGateDetail),
                        ("Sản phẩm tích hợp bắt buộc", intCodes.Length > 0 ? string.Join(", ", intCodes) : null)
                    ],
                    "Lưu ý: Công việc lõi gắn cổng không thể xóa; nếu cần điều chỉnh hạn cổng, nhóm gửi Đề nghị dời hạn để Khoa chủ trì xem xét.");
                await V4WorkflowNotificationHelper.EmitAsync(
                    db,
                    actorUserId,
                    "ACADEMIC_BLUEPRINT_APPLIED",
                    NotificationDetailFormatter.Truncate($"Đã khởi tạo lộ trình thực hiện cho đồ án {projectLabel}"),
                    bpBody,
                    "PROJECT",
                    projectId,
                    appliedRecipients,
                    activatedAtUtc,
                    enqueueEmail: true,
                    ct,
                    excludeActor: false);
            }

            if (tx is not null) await tx.CommitAsync(ct);
            return new ProjectBlueprintSnapshotDto(snap.Id, snap.ProjectId, snap.BlueprintId, snap.BlueprintVersion,
                snap.AppliedBy, snap.AppliedAt, gatesCreated, sprintsCreated, milestonesCreated, tasksCreated, false);
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task EnsureFinalSubmissionDraftSeededAsync(long projectId, long semesterId, long actorUserId, DateTime activatedAtUtc, CancellationToken ct)
    {
        if (await db.Set<FinalSubmissionDraft>().AsNoTracking().AnyAsync(d => d.ProjectId == projectId, ct))
            return;
        if (await db.Set<FinalSubmission>().AsNoTracking().AnyAsync(s => s.ProjectId == projectId, ct))
            return;

        var finalPeriod = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.AcademicSemesterId == semesterId
                && p.PeriodType == PeriodTypes.FinalSubmission
                && p.Status != SemesterStatuses.Archived)
            .OrderByDescending(p => p.Status == SemesterStatuses.Active)
            .ThenBy(p => p.StartAt)
            .ThenBy(p => p.Id)
            .FirstOrDefaultAsync(ct);

        if (finalPeriod is null)
            return;

        db.Set<FinalSubmissionDraft>().Add(new FinalSubmissionDraft
        {
            ProjectId = projectId,
            ProjectPeriodId = finalPeriod.Id,
            Notes = null,
            CreatedBy = actorUserId,
            UpdatedBy = actorUserId,
            CreatedAt = activatedAtUtc,
            UpdatedAt = activatedAtUtc,
            ConcurrencyToken = Guid.NewGuid(),
            LockWorkflowStatus = "OPEN"
        });
        await db.SaveChangesAsync(ct);
    }
}
