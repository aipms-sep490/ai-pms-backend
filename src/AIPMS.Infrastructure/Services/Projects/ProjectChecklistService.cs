using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.ProjectChecklists.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ProjectChecklistService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IAuditTrail auditTrail,
    TimeProvider clock) : IProjectChecklistService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private long ActorId => currentUser.IsAuthenticated && currentUser.UserId.HasValue
        ? currentUser.UserId.Value
        : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private async Task<(bool IsAdmin, bool IsStaff, bool IsLecturer, bool IsStudent, long? DepartmentId)> GetActorAsync(CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == ActorId && x.Status == "ACTIVE")
            .Select(x => new
            {
                x.DepartmentId,
                IsAdmin = x.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                IsStaff = x.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"),
                IsLecturer = x.UserRoleUsers.Any(r => r.Role.Code == "LECTURER"),
                IsStudent = x.UserRoleUsers.Any(r => r.Role.Code == "STUDENT")
            })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();
        return (u.IsAdmin, u.IsStaff, u.IsLecturer, u.IsStudent, u.DepartmentId);
    }

    private static IReadOnlyList<MasterChecklistItemDefinition> ParseItems(string json)
    {
        try { return JsonSerializer.Deserialize<List<MasterChecklistItemDefinition>>(json, JsonOpts) ?? []; }
        catch { return []; }
    }

    private static MasterChecklistTemplateDto ToTemplateDto(ReviewGateChecklistTemplate t) => new(
        t.Id, t.AcademicSemesterId, t.TrackCode, t.Code, t.Name, t.Version, t.Status, t.LeadDepartmentId,
        ParseItems(t.ItemsJson), t.ConcurrencyToken.ToString("N"), t.CreatedAt, t.PublishedAt);

    public static ChecklistNormalizedScoreDto ComputeNormalizedScore(IEnumerable<ProjectGateChecklistItem> items)
    {
        var list = items.ToList();
        var applicable = list.Where(i => i.IsApplicable).ToList();
        var scored = applicable.Where(i => i.ReviewerScore.HasValue).ToList();
        var totalWeight = applicable.Sum(i => i.Weight);
        var earned = scored.Sum(i => i.ReviewerScore!.Value * i.Weight);
        decimal? normalized = null;
        var band = "Unscored";
        if (totalWeight > 0m && scored.Count > 0)
        {
            normalized = Math.Round((earned / totalWeight) * 10m, 2, MidpointRounding.AwayFromZero);
            if (normalized > 10.00m) normalized = 10.00m;
            band = normalized.Value switch
            {
                >= 8.50m => "Excellent",
                >= 7.00m => "Good",
                >= 5.00m => "Acceptable",
                _ => "Fail"
            };
        }
        return new ChecklistNormalizedScoreDto(totalWeight, earned, normalized, band, applicable.Count, scored.Count, list.Count - applicable.Count);
    }

    private static string ComputeConsensus(string advisorRec, string reviewerRec)
    {
        if (advisorRec == "PENDING" || reviewerRec == "PENDING")
            return "PENDING_RECOMMENDATIONS";
        return string.Equals(advisorRec, reviewerRec, StringComparison.Ordinal) ? "AGREE" : "DISAGREE";
    }

    private async Task<ProjectGateChecklistDto> ToChecklistDtoAsync(
        ProjectGateChecklist c,
        string gateCode,
        IEnumerable<ProjectGateChecklistItem> visibleItems,
        bool maskEvaluations,
        CancellationToken ct)
    {
        var itemsList = visibleItems.OrderBy(i => i.Id).ToList();
        var score = maskEvaluations ? null : ComputeNormalizedScore(itemsList);

        Dictionary<long, List<ProjectGateChecklistItemReview>> reviewsByItem = new();
        List<ProjectGateChecklistReviewerDecision> decisions = [];
        Dictionary<long, string> reviewerNames = new();

        if (!maskEvaluations && itemsList.Count > 0)
        {
            var itemIds = itemsList.Select(i => i.Id).Where(id => id > 0).ToArray();
            if (itemIds.Length > 0)
            {
                var reviewRows = await db.ProjectGateChecklistItemReviews.AsNoTracking()
                    .Where(r => itemIds.Contains(r.ChecklistItemId))
                    .OrderBy(r => r.EvaluatedAt)
                    .ThenBy(r => r.ReviewerUserId)
                    .ToListAsync(ct);
                reviewsByItem = reviewRows
                    .GroupBy(r => r.ChecklistItemId)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }

            if (c.Id > 0)
            {
                decisions = await db.ProjectGateChecklistReviewerDecisions.AsNoTracking()
                    .Where(d => d.ChecklistId == c.Id)
                    .OrderBy(d => d.UpdatedAt)
                    .ThenBy(d => d.ReviewerUserId)
                    .ToListAsync(ct);
            }

            var reviewerIds = reviewsByItem.Values.SelectMany(list => list.Select(r => r.ReviewerUserId))
                .Concat(decisions.Select(d => d.ReviewerUserId))
                .Distinct()
                .ToArray();
            if (reviewerIds.Length > 0)
            {
                reviewerNames = await db.Users.AsNoTracking()
                    .Where(u => reviewerIds.Contains(u.Id))
                    .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
            }
        }

        IReadOnlyList<ChecklistReviewerDecisionDto>? decisionDtos = maskEvaluations
            ? null
            : decisions.Select(d => new ChecklistReviewerDecisionDto(
                d.ReviewerUserId,
                reviewerNames.GetValueOrDefault(d.ReviewerUserId),
                d.Recommendation,
                DateTime.SpecifyKind(d.UpdatedAt, DateTimeKind.Utc))).ToArray();

        return new ProjectGateChecklistDto(
            c.Id, c.ProjectId, c.GateInstanceId, gateCode, c.TemplateId, c.Version, c.Status,
            maskEvaluations ? "PENDING" : c.AdvisorRecommendation,
            maskEvaluations ? "PENDING" : c.ReviewerRecommendation,
            maskEvaluations ? "PENDING_RECOMMENDATIONS" : c.Review3ConsensusStatus,
            c.PublishedBy, c.PublishedAt, c.ConcurrencyToken.ToString("N"),
            score,
            itemsList.Select(i =>
            {
                IReadOnlyList<ChecklistItemReviewerEvaluationDto>? evals = null;
                if (!maskEvaluations)
                {
                    var itemReviews = reviewsByItem.GetValueOrDefault(i.Id) ?? [];
                    evals = itemReviews.Select(r => new ChecklistItemReviewerEvaluationDto(
                        r.ReviewerUserId,
                        reviewerNames.GetValueOrDefault(r.ReviewerUserId),
                        r.Score,
                        r.Notes,
                        DateTime.SpecifyKind(r.EvaluatedAt, DateTimeKind.Utc),
                        DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc))).ToArray();
                }

                return new ProjectChecklistItemDto(
                    i.Id, i.ItemCode, i.Section, i.TrackScope, i.MajorId, i.ConditionTag, i.CoreQuestion,
                    i.Priority, i.Weight, i.IsApplicable, i.NaReason,
                    i.TailoredCheckpoints, i.TailoredEvidence, i.ReviewerFocusPrompt, i.SourceRef,
                    maskEvaluations ? null : i.AdvisoryStatus,
                    maskEvaluations ? null : i.AdvisoryNotes,
                    maskEvaluations ? null : i.AdvisoryBy,
                    maskEvaluations ? null : i.ReviewerScore,
                    maskEvaluations ? null : i.ReviewerNotes,
                    maskEvaluations ? null : i.ReviewerBy,
                    evals);
            }).ToArray(),
            decisionDtos);
    }

    public async Task<IReadOnlyList<MasterChecklistTemplateDto>> ListTemplatesAsync(long? semesterId, string? trackCode, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsAdmin && !actor.IsStaff)
            throw new ForbiddenException("Only department staff or admin can list master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);
        if (!actor.IsAdmin && !actor.DepartmentId.HasValue)
            throw new ForbiddenException("Department scope is required to list master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);

        var q = db.ReviewGateChecklistTemplates.AsNoTracking().AsQueryable();
        if (semesterId.HasValue) q = q.Where(t => t.AcademicSemesterId == semesterId.Value);
        if (!string.IsNullOrWhiteSpace(trackCode)) q = q.Where(t => t.TrackCode == trackCode.Trim().ToUpperInvariant());
        if (!actor.IsAdmin) q = q.Where(t => t.LeadDepartmentId == actor.DepartmentId!.Value);
        return (await q.OrderByDescending(t => t.CreatedAt).ToListAsync(ct)).Select(ToTemplateDto).ToArray();
    }

    private static IReadOnlyList<MasterChecklistItemDefinition> ValidateAndNormalizeTemplateItems(
        IReadOnlyList<MasterChecklistItemDefinition>? items)
    {
        if (items is null || items.Count == 0)
            throw new DomainException("Master checklist template must contain at least one item.", "CHECKLIST_ITEMS_REQUIRED");

        var normalized = new List<MasterChecklistItemDefinition>(items.Count);
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ItemCode))
                throw new DomainException("Every checklist item must have a non-empty ItemCode.", "INVALID_CHECKLIST_ITEM");

            var code = item.ItemCode.Trim();
            if (!seenCodes.Add(code))
                throw new DomainException("Checklist item codes must be unique within a template.", "DUPLICATE_ITEM_CODE");

            if (item.Weight <= 0m || item.Priority is not ("Mandatory" or "Recommended" or "Conditional"))
                throw new DomainException("Every checklist item must have Weight > 0 and valid Priority (Mandatory/Recommended/Conditional).", "INVALID_CHECKLIST_ITEM");

            var trackScope = (item.TrackScope ?? string.Empty).Trim().ToUpperInvariant();
            if (trackScope is not ("COMMON" or "IT" or "MKT" or "INTEGRATION"))
                throw new DomainException(
                    $"Checklist item '{code}' has invalid TrackScope '{item.TrackScope}'. Allowed values: COMMON, IT, MKT, INTEGRATION.",
                    "INVALID_TRACK_SCOPE");

            var conditionTag = string.IsNullOrWhiteSpace(item.ConditionTag)
                ? "NONE"
                : item.ConditionTag.Trim().ToUpperInvariant();

            normalized.Add(new MasterChecklistItemDefinition(
                code,
                (item.Section ?? string.Empty).Trim(),
                trackScope,
                item.MajorId,
                conditionTag,
                (item.CoreQuestion ?? string.Empty).Trim(),
                item.Priority,
                item.Weight));
        }

        return normalized;
    }

    public async Task<MasterChecklistTemplateDto> CreateTemplateAsync(CreateMasterChecklistTemplateRequest request, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot author master checklist templates."
                    : "Only lead department staff can author master checklist templates.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != request.LeadDepartmentId)
            throw new ForbiddenException("Only lead department staff can author master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);

        var track = AcademicTrackCodes.Normalize(request.TrackCode)
            ?? throw new DomainException("TrackCode must be IT_ONLY, MKT_ONLY, or IT_MKT.", "INVALID_TRACK_CODE");
        if (string.IsNullOrWhiteSpace(request.Code))
            throw new DomainException("Master checklist template code is required.", "CHECKLIST_CODE_REQUIRED");
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new DomainException("Master checklist template name is required.", "CHECKLIST_NAME_REQUIRED");

        var normalizedItems = ValidateAndNormalizeTemplateItems(request.Items);

        var now = Now;
        var entity = new ReviewGateChecklistTemplate
        {
            AcademicSemesterId = request.AcademicSemesterId,
            TrackCode = track,
            Code = request.Code.Trim().ToUpperInvariant(),
            Name = request.Name.Trim(),
            Version = 1,
            Status = "DRAFT",
            LeadDepartmentId = request.LeadDepartmentId,
            ItemsJson = JsonSerializer.Serialize(normalizedItems, JsonOpts),
            ConcurrencyToken = Guid.NewGuid(),
            CreatedBy = ActorId,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ReviewGateChecklistTemplates.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToTemplateDto(entity);
    }

    public async Task<MasterChecklistTemplateDto> UpdateTemplateAsync(long templateId, UpdateMasterChecklistTemplateRequest request, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot edit master checklist templates."
                    : "Only lead department staff can edit master checklist templates.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);

        var tpl = await db.ReviewGateChecklistTemplates.SingleOrDefaultAsync(t => t.Id == templateId, ct)
            ?? throw new NotFoundException("ReviewGateChecklistTemplate", templateId);
        if (actor.DepartmentId != tpl.LeadDepartmentId)
            throw new ForbiddenException("Only lead department staff can edit master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);
        if (!string.Equals(tpl.Status, "DRAFT", StringComparison.Ordinal))
            throw new ConflictException("Only DRAFT master checklist templates can be edited.", WorkflowErrorCodes.ImmutableVersion);
        if (!Guid.TryParse(request.ConcurrencyToken, out var token) || token != tpl.ConcurrencyToken)
            throw new ConflictException("Master checklist template was modified concurrently.", WorkflowErrorCodes.StaleConcurrencyToken);
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new DomainException("Master checklist template name is required.", "CHECKLIST_NAME_REQUIRED");

        var normalizedItems = ValidateAndNormalizeTemplateItems(request.Items);

        var now = Now;
        tpl.Name = request.Name.Trim();
        tpl.ItemsJson = JsonSerializer.Serialize(normalizedItems, JsonOpts);
        tpl.ConcurrencyToken = Guid.NewGuid();
        tpl.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await auditTrail.RecordAsync(new AuditEntry(
            ActorId,
            "MASTER_CHECKLIST_TEMPLATE_UPDATED",
            "REVIEW_GATE_CHECKLIST_TEMPLATE",
            tpl.Id,
            new Dictionary<string, object?>
            {
                ["code"] = tpl.Code,
                ["name"] = tpl.Name,
                ["trackCode"] = tpl.TrackCode,
                ["itemCount"] = normalizedItems.Count
            }), ct);

        return ToTemplateDto(tpl);
    }

    public async Task DeleteTemplateAsync(long templateId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot delete master checklist templates."
                    : "Only lead department staff can delete master checklist templates.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);

        var tpl = await db.ReviewGateChecklistTemplates.SingleOrDefaultAsync(t => t.Id == templateId, ct)
            ?? throw new NotFoundException("ReviewGateChecklistTemplate", templateId);
        if (actor.DepartmentId != tpl.LeadDepartmentId)
            throw new ForbiddenException("Only lead department staff can delete master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);
        if (!string.Equals(tpl.Status, "DRAFT", StringComparison.Ordinal))
            throw new ConflictException("Only DRAFT master checklist templates can be deleted.", WorkflowErrorCodes.ImmutableVersion);

        var inUse = await db.Set<ProjectGateChecklist>().AsNoTracking()
            .AnyAsync(c => c.TemplateId == templateId, ct);
        if (inUse)
            throw new ConflictException(
                "Master checklist template is referenced by one or more project gate checklists and cannot be deleted.",
                WorkflowErrorCodes.TemplateInUse);

        var auditMeta = new Dictionary<string, object?>
        {
            ["code"] = tpl.Code,
            ["name"] = tpl.Name,
            ["trackCode"] = tpl.TrackCode,
            ["academicSemesterId"] = tpl.AcademicSemesterId
        };

        db.ReviewGateChecklistTemplates.Remove(tpl);
        await db.SaveChangesAsync(ct);

        await auditTrail.RecordAsync(new AuditEntry(
            ActorId,
            "MASTER_CHECKLIST_TEMPLATE_DELETED",
            "REVIEW_GATE_CHECKLIST_TEMPLATE",
            templateId,
            auditMeta), ct);
    }

    public async Task<MasterChecklistTemplateDto> PublishTemplateAsync(long templateId, CancellationToken ct = default)
    {
        var actor = await GetActorAsync(ct);
        var tpl = await db.ReviewGateChecklistTemplates.SingleOrDefaultAsync(t => t.Id == templateId, ct)
            ?? throw new NotFoundException("ReviewGateChecklistTemplate", templateId);
        if (!actor.IsStaff)
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot publish master checklist templates."
                    : "Only lead department staff can publish master checklist templates.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        if (actor.DepartmentId != tpl.LeadDepartmentId)
            throw new ForbiddenException("Only lead department staff can publish master checklist templates.", WorkflowErrorCodes.ScopeAccessDenied);
        if (tpl.Status == "PUBLISHED") return ToTemplateDto(tpl);
        if (tpl.Status == "RETIRED")
            throw new ConflictException("Retired checklist template is immutable.", WorkflowErrorCodes.ImmutableVersion);

        var now = Now;
        tpl.Status = "PUBLISHED";
        tpl.PublishedAt = now;
        tpl.UpdatedAt = now;
        tpl.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        return ToTemplateDto(tpl);
    }
}
