using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ProgressReports.DTOs;
using AIPMS.Application.Features.Semesters;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

public interface IBulkReportingCycleService
{
    Task<GenerateReportingCyclesResultDto> GenerateForPeriodAsync(
        long projectPeriodId,
        GenerateReportingCyclesRequest request,
        CancellationToken ct = default);

    Task<ReportingCycleTemplateViewDto> GetTemplateForPeriodAsync(
        long projectPeriodId,
        CancellationToken ct = default);

    Task<ReportingCycleTemplateViewDto> GetTemplateForProjectAsync(
        long projectId,
        CancellationToken ct = default);

    Task<SaveReportingCycleTemplateResultDto> SaveTemplateForPeriodAsync(
        long projectPeriodId,
        SaveReportingCycleTemplateRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Automatically materializes reporting cycles for a newly activated project when its lead
    /// department has saved an active shared reporting schedule template with AutoApplyOnActivation=true.
    /// Idempotent and safe to invoke inside an existing activation transaction.
    /// </summary>
    Task<int> ApplyTemplateToProjectAsync(
        long projectId,
        long actorUserId,
        DateTime nowUtc,
        CancellationToken ct = default);
}

internal sealed class BulkReportingCycleService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IAuditTrail audit,
    TimeProvider clock) : IBulkReportingCycleService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly Regex TimeHmRegex = new(@"^([01]\d|2[0-3]):([0-5]\d)$", RegexOptions.CultureInvariant);

    public async Task<ReportingCycleTemplateViewDto> GetTemplateForPeriodAsync(
        long projectPeriodId,
        CancellationToken ct = default)
    {
        var (_, actor) = await RequireDepartmentStaffAsync(ct);
        var period = await RequireExecutionPeriodAsync(projectPeriodId, actor.OrganizationId, ct);
        return await BuildTemplateViewAsync(period, actor.DepartmentId, ct);
    }

    public async Task<ReportingCycleTemplateViewDto> GetTemplateForProjectAsync(
        long projectId,
        CancellationToken ct = default)
    {
        var (_, actor) = await RequireDepartmentStaffAsync(ct);
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.Team.AcademicSemesterId })
            .SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Project", projectId);

        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        if (scope.LeadDepartmentId != actor.DepartmentId)
            throw new ForbiddenException("Only lead department staff can view or manage the shared reporting template for this project.", WorkflowErrorCodes.ScopeAccessDenied);

        var period = await db.ProjectPeriods.AsNoTracking()
            .Include(p => p.AcademicSemester)
            .Where(p => p.AcademicSemesterId == project.AcademicSemesterId
                && p.PeriodType == "EXECUTION"
                && p.Status != "ARCHIVED")
            .OrderBy(p => p.Status == "ACTIVE" ? 0 : p.Status == "UPCOMING" ? 1 : 2)
            .ThenBy(p => p.StartAt)
            .ThenBy(p => p.Id)
            .FirstOrDefaultAsync(ct);

        if (period is null)
        {
            return new ReportingCycleTemplateViewDto(
                HasExecutionPeriod: false,
                ProjectPeriodId: null,
                ProjectPeriodName: null,
                PeriodStartAt: null,
                PeriodEndAt: null,
                DepartmentId: actor.DepartmentId,
                Configured: false,
                Template: null,
                ActiveProjectCount: 0,
                ProjectsWithCyclesCount: 0);
        }

        if (period.AcademicSemester.OrganizationId != actor.OrganizationId)
            throw new ForbiddenException("Project period is outside your organization scope.", WorkflowErrorCodes.ScopeAccessDenied);

        return await BuildTemplateViewAsync(period, actor.DepartmentId, ct);
    }

    public async Task<SaveReportingCycleTemplateResultDto> SaveTemplateForPeriodAsync(
        long projectPeriodId,
        SaveReportingCycleTemplateRequest request,
        CancellationToken ct = default)
    {
        var (actorId, actor) = await RequireDepartmentStaffAsync(ct);
        var period = await RequireExecutionPeriodAsync(projectPeriodId, actor.OrganizationId, ct);
        var normalized = NormalizeRule(
            request.Cadence,
            request.LatePolicy,
            request.DeadlineOffsetDays,
            request.ReportDayOfWeek,
            request.DeadlineTimeVn,
            request.AdjustForHolidayOrWeekend);

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var template = await UpsertTemplateCoreAsync(
            projectPeriodId,
            actor.DepartmentId,
            normalized,
            request.AutoApplyOnActivation,
            request.IsActive,
            actorId,
            now,
            ct);

        GenerateReportingCyclesResultDto? applied = null;
        if (request.ApplyToActiveProjects && request.IsActive)
        {
            applied = await ApplyToDepartmentActiveProjectsCoreAsync(
                period,
                actor.DepartmentId,
                actorId,
                normalized,
                dryRun: false,
                now,
                templateDto: ToTemplateDto(template),
                ct);
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry(
            actorId,
            "REPORTING_CYCLE_TEMPLATE_SAVED",
            "PROJECT_PERIOD",
            projectPeriodId,
            new Dictionary<string, object?>
            {
                ["departmentId"] = actor.DepartmentId,
                ["cadence"] = normalized.Cadence,
                ["reportDayOfWeek"] = normalized.ReportDayOfWeek,
                ["deadlineTimeVn"] = normalized.DeadlineTimeVn,
                ["latePolicy"] = normalized.LatePolicy,
                ["deadlineOffsetDays"] = normalized.DeadlineOffsetDays,
                ["adjustForHolidayOrWeekend"] = normalized.AdjustForHolidayOrWeekend,
                ["autoApplyOnActivation"] = request.AutoApplyOnActivation,
                ["isActive"] = request.IsActive,
                ["appliedToActiveProjects"] = applied is not null,
                ["projectsProcessed"] = applied?.ProjectsProcessed ?? 0,
                ["cyclesCreated"] = applied?.CyclesCreated ?? 0,
                ["cyclesSkipped"] = applied?.CyclesSkipped ?? 0
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return new SaveReportingCycleTemplateResultDto(ToTemplateDto(template), applied);
    }

    public async Task<GenerateReportingCyclesResultDto> GenerateForPeriodAsync(
        long projectPeriodId,
        GenerateReportingCyclesRequest request,
        CancellationToken ct = default)
    {
        var (actorId, actor) = await RequireDepartmentStaffAsync(ct);
        var period = await RequireExecutionPeriodAsync(projectPeriodId, actor.OrganizationId, ct);

        // Preserve legacy default: when caller omits both ReportDayOfWeek and AdjustForHolidayOrWeekend,
        // continue shifting deadlines away from weekends/holidays. When caller explicitly picks a weekday
        // (e.g. Saturday), keep deadlines on that weekday unless AdjustForHolidayOrWeekend is explicitly true.
        var adjustFlag = request.AdjustForHolidayOrWeekend ?? (request.ReportDayOfWeek is null);
        var normalized = NormalizeRule(
            request.Cadence,
            request.LatePolicy,
            request.DeadlineOffsetDays,
            request.ReportDayOfWeek,
            request.DeadlineTimeVn,
            adjustFlag);

        var now = clock.GetUtcNow().UtcDateTime;

        if (request.DryRun)
        {
            return await ApplyToDepartmentActiveProjectsCoreAsync(
                period,
                actor.DepartmentId,
                actorId,
                normalized,
                dryRun: true,
                now,
                templateDto: null,
                ct);
        }

        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        ReportingCycleTemplateDto? savedTemplate = null;
        if (request.SaveAsTemplate)
        {
            var template = await UpsertTemplateCoreAsync(
                projectPeriodId,
                actor.DepartmentId,
                normalized,
                request.AutoApplyOnActivation,
                isActive: true,
                actorId,
                now,
                ct);
            savedTemplate = ToTemplateDto(template);
        }

        var result = await ApplyToDepartmentActiveProjectsCoreAsync(
            period,
            actor.DepartmentId,
            actorId,
            normalized,
            dryRun: false,
            now,
            savedTemplate,
            ct);

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry(
            actorId,
            "REPORTING_CYCLES_BULK_GENERATED",
            "PROJECT_PERIOD",
            projectPeriodId,
            new Dictionary<string, object?>
            {
                ["departmentId"] = actor.DepartmentId,
                ["cadence"] = normalized.Cadence,
                ["reportDayOfWeek"] = normalized.ReportDayOfWeek,
                ["deadlineTimeVn"] = normalized.DeadlineTimeVn,
                ["latePolicy"] = normalized.LatePolicy,
                ["adjustForHolidayOrWeekend"] = normalized.AdjustForHolidayOrWeekend,
                ["savedAsTemplate"] = request.SaveAsTemplate,
                ["projectsProcessed"] = result.ProjectsProcessed,
                ["cyclesCreated"] = result.CyclesCreated,
                ["cyclesSkipped"] = result.CyclesSkipped
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return result;
    }

    public async Task<int> ApplyTemplateToProjectAsync(
        long projectId,
        long actorUserId,
        DateTime nowUtc,
        CancellationToken ct = default)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.Status, p.Team.AcademicSemesterId })
            .SingleOrDefaultAsync(ct);
        if (project is null || !string.Equals(project.Status, "ACTIVE", StringComparison.Ordinal))
            return 0;

        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        if (!scope.LeadDepartmentId.HasValue)
            return 0;

        var period = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.AcademicSemesterId == project.AcademicSemesterId
                && p.PeriodType == "EXECUTION"
                && (p.Status == "ACTIVE" || p.Status == "UPCOMING")
                && p.EndAt > p.StartAt)
            .OrderBy(p => p.Status == "ACTIVE" ? 0 : 1)
            .ThenBy(p => p.StartAt)
            .ThenBy(p => p.Id)
            .FirstOrDefaultAsync(ct);
        if (period is null)
            return 0;

        var template = await db.ReportingCycleTemplates.AsNoTracking()
            .SingleOrDefaultAsync(
                t => t.ProjectPeriodId == period.Id
                    && t.DepartmentId == scope.LeadDepartmentId.Value
                    && t.IsActive
                    && t.AutoApplyOnActivation,
                ct);
        if (template is null)
            return 0;

        var normalized = NormalizeRule(
            template.Cadence,
            template.LatePolicy,
            template.DeadlineOffsetDays,
            template.ReportDayOfWeek,
            template.DeadlineTimeVn,
            template.AdjustForHolidayOrWeekend);

        var (mask, holidays) = await LoadPeriodCalendarAsync(period.Id, ct);
        var slots = BuildSlots(period.StartAt, period.EndAt, normalized, mask, holidays);
        if (slots.Count == 0)
            return 0;

        var existing = await db.ProgressReportPeriods
            .Where(c => c.ProjectId == projectId && c.ReportType == normalized.ReportType)
            .Select(c => new { c.PeriodStart, c.PeriodEnd })
            .ToListAsync(ct);

        var created = 0;
        var creatorId = actorUserId > 0 ? actorUserId : template.UpdatedBy;
        foreach (var slot in slots)
        {
            var overlaps = existing.Any(e => e.PeriodStart < slot.PeriodEnd && e.PeriodEnd > slot.PeriodStart);
            if (overlaps) continue;

            db.ProgressReportPeriods.Add(new ProgressReportPeriod
            {
                ProjectId = projectId,
                ProjectPeriodId = period.Id,
                ReportType = normalized.ReportType,
                PeriodStart = slot.PeriodStart,
                PeriodEnd = slot.PeriodEnd,
                Deadline = slot.Deadline,
                LatePolicy = normalized.LatePolicy,
                CreatedBy = creatorId,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc,
                ConcurrencyToken = Guid.NewGuid()
            });
            existing.Add(new { slot.PeriodStart, slot.PeriodEnd });
            created++;
        }

        if (created > 0)
            await db.SaveChangesAsync(ct);

        return created;
    }

    internal static IReadOnlyList<GeneratedReportingCycleSlotDto> BuildSlots(
        DateTime periodStartUtc,
        DateTime periodEndUtc,
        NormalizedRule rule,
        int workingDaysMask,
        IReadOnlyList<PeriodHoliday> holidays)
    {
        var slots = new List<GeneratedReportingCycleSlotDto>();
        var startUtc = DateTime.SpecifyKind(periodStartUtc, DateTimeKind.Utc);
        var endUtc = DateTime.SpecifyKind(periodEndUtc, DateTimeKind.Utc);
        if (endUtc <= startUtc) return slots;

        if (rule.Cadence == "MONTHLY")
        {
            var cursorVn = new DateTimeOffset(startUtc, TimeSpan.Zero).ToOffset(VietnamOffset);
            var endVn = new DateTimeOffset(endUtc, TimeSpan.Zero).ToOffset(VietnamOffset);
            var monthCursor = new DateOnly(cursorVn.Year, cursorVn.Month, 1);

            while (cursorVn < endVn && slots.Count < 36)
            {
                var daysInMonth = DateTime.DaysInMonth(monthCursor.Year, monthCursor.Month);
                var targetEndVn = new DateTimeOffset(monthCursor.Year, monthCursor.Month, daysInMonth, rule.DeadlineHour, rule.DeadlineMinute, 0, VietnamOffset);
                if (targetEndVn <= cursorVn)
                {
                    monthCursor = monthCursor.AddMonths(1);
                    continue;
                }
                var actualEndVn = targetEndVn > endVn ? endVn : targetEndVn;
                if (actualEndVn <= cursorVn) break;

                var (deadlineUtc, adjusted) = ResolveDeadline(actualEndVn, rule.DeadlineOffsetDays, rule.AdjustForHolidayOrWeekend, workingDaysMask, holidays);
                slots.Add(new GeneratedReportingCycleSlotDto(cursorVn.UtcDateTime, actualEndVn.UtcDateTime, deadlineUtc, adjusted));

                cursorVn = AdvanceCursorAfterSlot(actualEndVn);
                monthCursor = monthCursor.AddMonths(1);
                if (slots.Count > 0 && (endVn - cursorVn).TotalHours < 24) break;
            }

            return slots;
        }

        var stepDays = rule.Cadence == "BIWEEKLY" ? 14 : 7;

        if (rule.ReportDayOfWeek is int targetDowInt)
        {
            var cursorVn = new DateTimeOffset(startUtc, TimeSpan.Zero).ToOffset(VietnamOffset);
            var endVn = new DateTimeOffset(endUtc, TimeSpan.Zero).ToOffset(VietnamOffset);
            var targetDow = (DayOfWeek)targetDowInt;

            var startDate = DateOnly.FromDateTime(cursorVn.DateTime);
            var delta = ((int)targetDow - (int)startDate.DayOfWeek + 7) % 7;
            var firstDate = startDate.AddDays(delta);
            var targetEndVn = new DateTimeOffset(firstDate.Year, firstDate.Month, firstDate.Day, rule.DeadlineHour, rule.DeadlineMinute, 0, VietnamOffset);

            if (targetEndVn <= cursorVn || (delta == 0 && (targetEndVn - cursorVn).TotalHours < 24))
                targetEndVn = targetEndVn.AddDays(stepDays);
            else if (rule.Cadence == "BIWEEKLY" && (targetEndVn - cursorVn).TotalDays < 7)
                targetEndVn = targetEndVn.AddDays(7);

            while (cursorVn < endVn && slots.Count < 100)
            {
                var actualEndVn = targetEndVn > endVn ? endVn : targetEndVn;
                if (actualEndVn <= cursorVn) break;

                var (deadlineUtc, adjusted) = ResolveDeadline(actualEndVn, rule.DeadlineOffsetDays, rule.AdjustForHolidayOrWeekend, workingDaysMask, holidays);
                slots.Add(new GeneratedReportingCycleSlotDto(cursorVn.UtcDateTime, actualEndVn.UtcDateTime, deadlineUtc, adjusted));

                cursorVn = AdvanceCursorAfterSlot(actualEndVn);
                targetEndVn = targetEndVn.AddDays(stepDays);
                if (slots.Count > 0 && (endVn - cursorVn).TotalHours < 24) break;
            }

            return slots;
        }

        // Legacy cadence anchor directly from period.StartAt
        var cursor = startUtc;
        while (cursor < endUtc && slots.Count < 100)
        {
            var slotEnd = cursor.AddDays(stepDays);
            if (slotEnd > endUtc) slotEnd = endUtc;
            var rawDeadline = slotEnd.AddDays(rule.DeadlineOffsetDays);
            var vnDeadline = new DateTimeOffset(rawDeadline, TimeSpan.Zero).ToOffset(VietnamOffset);
            var guard = 0;
            if (rule.AdjustForHolidayOrWeekend)
            {
                while (!WorkingDayMath.IsWorkingDay(DateOnly.FromDateTime(vnDeadline.Date), workingDaysMask, holidays) && guard++ < 30)
                    vnDeadline = vnDeadline.AddDays(1);
            }
            slots.Add(new GeneratedReportingCycleSlotDto(cursor, slotEnd, vnDeadline.UtcDateTime, guard > 0));
            cursor = slotEnd;
        }

        return slots;
    }

    private static DateTimeOffset AdvanceCursorAfterSlot(DateTimeOffset slotEndVn) =>
        slotEndVn.Hour == 23 && slotEndVn.Minute == 59 && slotEndVn.Second == 0
            ? slotEndVn.AddMinutes(1)
            : slotEndVn;

    private static (DateTime DeadlineUtc, bool Adjusted) ResolveDeadline(
        DateTimeOffset slotEndVn,
        int deadlineOffsetDays,
        bool adjustForHolidayOrWeekend,
        int workingDaysMask,
        IReadOnlyList<PeriodHoliday> holidays)
    {
        var vnDeadline = slotEndVn.AddDays(deadlineOffsetDays);
        var guard = 0;
        if (adjustForHolidayOrWeekend)
        {
            while (!WorkingDayMath.IsWorkingDay(DateOnly.FromDateTime(vnDeadline.Date), workingDaysMask, holidays) && guard++ < 30)
                vnDeadline = vnDeadline.AddDays(1);
        }
        return (vnDeadline.UtcDateTime, guard > 0);
    }

    private async Task<GenerateReportingCyclesResultDto> ApplyToDepartmentActiveProjectsCoreAsync(
        M.ProjectPeriod period,
        long departmentId,
        long actorId,
        NormalizedRule rule,
        bool dryRun,
        DateTime now,
        ReportingCycleTemplateDto? templateDto,
        CancellationToken ct)
    {
        var (mask, holidays) = await LoadPeriodCalendarAsync(period.Id, ct);
        var slots = BuildSlots(period.StartAt, period.EndAt, rule, mask, holidays);
        var scopedProjectIds = await FindScopedActiveProjectIdsAsync(period.AcademicSemesterId, departmentId, ct);

        var created = 0;
        var skipped = 0;

        if (dryRun)
        {
            var existingByProject = scopedProjectIds.Count == 0
                ? new Dictionary<long, List<(DateTime Start, DateTime End)>>()
                : (await db.ProgressReportPeriods.AsNoTracking()
                    .Where(c => scopedProjectIds.Contains(c.ProjectId) && c.ReportType == rule.ReportType)
                    .Select(c => new { c.ProjectId, c.PeriodStart, c.PeriodEnd })
                    .ToListAsync(ct))
                    .GroupBy(c => c.ProjectId)
                    .ToDictionary(g => g.Key, g => g.Select(x => (x.PeriodStart, x.PeriodEnd)).ToList());

            foreach (var pid in scopedProjectIds)
            {
                var intervals = existingByProject.TryGetValue(pid, out var list)
                    ? new List<(DateTime Start, DateTime End)>(list)
                    : [];
                foreach (var slot in slots)
                {
                    var overlaps = intervals.Any(e => e.Start < slot.PeriodEnd && e.End > slot.PeriodStart);
                    if (overlaps)
                    {
                        skipped++;
                    }
                    else
                    {
                        intervals.Add((slot.PeriodStart, slot.PeriodEnd));
                        created++;
                    }
                }
            }

            return new GenerateReportingCyclesResultDto(
                period.Id, rule.Cadence, rule.LatePolicy, true,
                scopedProjectIds.Count, created, skipped, slots, templateDto);
        }

        foreach (var pid in scopedProjectIds)
        {
            var existing = await db.ProgressReportPeriods
                .Where(c => c.ProjectId == pid && c.ReportType == rule.ReportType)
                .Select(c => new { c.PeriodStart, c.PeriodEnd })
                .ToListAsync(ct);

            foreach (var slot in slots)
            {
                var overlaps = existing.Any(e => e.PeriodStart < slot.PeriodEnd && e.PeriodEnd > slot.PeriodStart);
                if (overlaps)
                {
                    skipped++;
                    continue;
                }

                db.ProgressReportPeriods.Add(new ProgressReportPeriod
                {
                    ProjectId = pid,
                    ProjectPeriodId = period.Id,
                    ReportType = rule.ReportType,
                    PeriodStart = slot.PeriodStart,
                    PeriodEnd = slot.PeriodEnd,
                    Deadline = slot.Deadline,
                    LatePolicy = rule.LatePolicy,
                    CreatedBy = actorId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ConcurrencyToken = Guid.NewGuid()
                });
                existing.Add(new { slot.PeriodStart, slot.PeriodEnd });
                created++;
            }
        }

        return new GenerateReportingCyclesResultDto(
            period.Id, rule.Cadence, rule.LatePolicy, false,
            scopedProjectIds.Count, created, skipped, slots, templateDto);
    }

    private async Task<ReportingCycleTemplate> UpsertTemplateCoreAsync(
        long projectPeriodId,
        long departmentId,
        NormalizedRule rule,
        bool autoApplyOnActivation,
        bool isActive,
        long actorId,
        DateTime now,
        CancellationToken ct)
    {
        var entity = await db.ReportingCycleTemplates
            .SingleOrDefaultAsync(t => t.ProjectPeriodId == projectPeriodId && t.DepartmentId == departmentId, ct);

        if (entity is null)
        {
            entity = new ReportingCycleTemplate
            {
                ProjectPeriodId = projectPeriodId,
                DepartmentId = departmentId,
                Cadence = rule.Cadence,
                ReportDayOfWeek = rule.ReportDayOfWeek.HasValue ? (byte)rule.ReportDayOfWeek.Value : null,
                DeadlineTimeVn = rule.DeadlineTimeVn,
                LatePolicy = rule.LatePolicy,
                DeadlineOffsetDays = rule.DeadlineOffsetDays,
                AdjustForHolidayOrWeekend = rule.AdjustForHolidayOrWeekend,
                AutoApplyOnActivation = autoApplyOnActivation,
                IsActive = isActive,
                CreatedBy = actorId,
                UpdatedBy = actorId,
                CreatedAt = now,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.ReportingCycleTemplates.Add(entity);
            await db.SaveChangesAsync(ct);
            return entity;
        }

        entity.Cadence = rule.Cadence;
        entity.ReportDayOfWeek = rule.ReportDayOfWeek.HasValue ? (byte)rule.ReportDayOfWeek.Value : null;
        entity.DeadlineTimeVn = rule.DeadlineTimeVn;
        entity.LatePolicy = rule.LatePolicy;
        entity.DeadlineOffsetDays = rule.DeadlineOffsetDays;
        entity.AdjustForHolidayOrWeekend = rule.AdjustForHolidayOrWeekend;
        entity.AutoApplyOnActivation = autoApplyOnActivation;
        entity.IsActive = isActive;
        entity.UpdatedBy = actorId;
        entity.UpdatedAt = now;
        entity.ConcurrencyToken = Guid.NewGuid();
        return entity;
    }

    private async Task<ReportingCycleTemplateViewDto> BuildTemplateViewAsync(
        M.ProjectPeriod period,
        long departmentId,
        CancellationToken ct)
    {
        var template = await db.ReportingCycleTemplates.AsNoTracking()
            .SingleOrDefaultAsync(t => t.ProjectPeriodId == period.Id && t.DepartmentId == departmentId, ct);

        var scopedProjectIds = await FindScopedActiveProjectIdsAsync(period.AcademicSemesterId, departmentId, ct);
        var withCycles = scopedProjectIds.Count == 0
            ? 0
            : await db.ProgressReportPeriods.AsNoTracking()
                .Where(c => scopedProjectIds.Contains(c.ProjectId))
                .Select(c => c.ProjectId)
                .Distinct()
                .CountAsync(ct);

        return new ReportingCycleTemplateViewDto(
            HasExecutionPeriod: true,
            ProjectPeriodId: period.Id,
            ProjectPeriodName: period.Name,
            PeriodStartAt: DateTime.SpecifyKind(period.StartAt, DateTimeKind.Utc),
            PeriodEndAt: DateTime.SpecifyKind(period.EndAt, DateTimeKind.Utc),
            DepartmentId: departmentId,
            Configured: template is not null && template.IsActive,
            Template: template is null ? null : ToTemplateDto(template),
            ActiveProjectCount: scopedProjectIds.Count,
            ProjectsWithCyclesCount: withCycles);
    }

    private async Task<(long ActorId, (long DepartmentId, long OrganizationId) Scope)> RequireDepartmentStaffAsync(CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not long actorId)
            throw new UnauthorizedException();

        var isStaff = currentUser.Roles.Contains(AppRoles.DepartmentStaff, StringComparer.Ordinal);
        var isAdmin = currentUser.Roles.Contains(AppRoles.Admin, StringComparer.Ordinal);
        if (!isStaff)
        {
            throw new ForbiddenException(
                isAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot manage department reporting cycle templates."
                    : "Only Department Staff can manage department reporting cycle templates.",
                isAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.Forbidden);
        }

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId && u.Status == "ACTIVE" && u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive)
            .Select(u => new { DepartmentId = u.DepartmentId!.Value, OrganizationId = u.Department!.OrganizationId })
            .SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("An active department staff scope is required.");

        return (actorId, (actor.DepartmentId, actor.OrganizationId));
    }

    private async Task<M.ProjectPeriod> RequireExecutionPeriodAsync(long projectPeriodId, long organizationId, CancellationToken ct)
    {
        var period = await db.ProjectPeriods.AsNoTracking()
            .Include(p => p.AcademicSemester)
            .SingleOrDefaultAsync(p => p.Id == projectPeriodId, ct)
            ?? throw new NotFoundException("ProjectPeriod", projectPeriodId);

        if (period.AcademicSemester.OrganizationId != organizationId)
            throw new ForbiddenException("Project period is outside your organization scope.", WorkflowErrorCodes.ScopeAccessDenied);

        if (!string.Equals(period.PeriodType, "EXECUTION", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("Bulk reporting cycle generation is only supported for EXECUTION periods.", WorkflowErrorCodes.ValidationFailed);

        if (period.EndAt <= period.StartAt)
            throw new DomainException("Execution period must have EndAt > StartAt.", WorkflowErrorCodes.ValidationFailed);

        return period;
    }

    private async Task<(int WorkingDaysMask, IReadOnlyList<PeriodHoliday> Holidays)> LoadPeriodCalendarAsync(long projectPeriodId, CancellationToken ct)
    {
        var calendar = await db.Set<ProjectPeriodCalendar>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.ProjectPeriodId == projectPeriodId, ct);
        var mask = calendar?.WorkingDaysOfWeek ?? 62;
        var holidays = calendar is null
            ? (IReadOnlyList<PeriodHoliday>)Array.Empty<PeriodHoliday>()
            : (JsonSerializer.Deserialize<PeriodHoliday[]>(calendar.HolidaysJson) ?? []);
        return (mask, holidays);
    }

    private async Task<List<long>> FindScopedActiveProjectIdsAsync(long academicSemesterId, long departmentId, CancellationToken ct)
    {
        var activeProjects = await db.Projects.AsNoTracking()
            .Where(p => p.Status == "ACTIVE" && p.Team.AcademicSemesterId == academicSemesterId)
            .Select(p => p.Id)
            .ToListAsync(ct);

        var scopedProjectIds = new List<long>(activeProjects.Count);
        foreach (var pid in activeProjects)
        {
            var scope = await ProjectAcademicScopeReader.ReadAsync(db, pid, ct, requireFrozenScope: false);
            if (scope.LeadDepartmentId == departmentId)
                scopedProjectIds.Add(pid);
        }

        return scopedProjectIds;
    }

    internal static NormalizedRule NormalizeRule(
        string? rawCadence,
        string? rawLatePolicy,
        int deadlineOffsetDays,
        int? reportDayOfWeek,
        string? rawDeadlineTimeVn,
        bool adjustForHolidayOrWeekend)
    {
        var cadence = (rawCadence ?? "WEEKLY").Trim().ToUpperInvariant();
        if (cadence is not ("WEEKLY" or "BIWEEKLY" or "MONTHLY"))
            throw new DomainException("Cadence must be WEEKLY, BIWEEKLY or MONTHLY.", WorkflowErrorCodes.ValidationFailed);

        var latePolicy = (rawLatePolicy ?? "FLAG").Trim().ToUpperInvariant();
        if (latePolicy is not ("FLAG" or "BLOCK"))
            throw new DomainException("LatePolicy must be FLAG or BLOCK.", WorkflowErrorCodes.ValidationFailed);

        if (deadlineOffsetDays is < 0 or > 14)
            throw new DomainException("DeadlineOffsetDays must be between 0 and 14.", WorkflowErrorCodes.ValidationFailed);

        int? normalizedDow = cadence == "MONTHLY" ? null : reportDayOfWeek;
        if (normalizedDow is < 0 or > 6)
            throw new DomainException("ReportDayOfWeek must be between 0 (Sunday) and 6 (Saturday).", WorkflowErrorCodes.ValidationFailed);

        var timeText = string.IsNullOrWhiteSpace(rawDeadlineTimeVn) ? "23:59" : rawDeadlineTimeVn.Trim();
        var match = TimeHmRegex.Match(timeText);
        if (!match.Success)
            throw new DomainException("DeadlineTimeVn must follow HH:mm (24-hour Vietnam time).", WorkflowErrorCodes.ValidationFailed);

        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var reportType = cadence == "MONTHLY" ? "MONTHLY" : "WEEKLY";

        return new NormalizedRule(cadence, reportType, latePolicy, deadlineOffsetDays, normalizedDow, timeText, hour, minute, adjustForHolidayOrWeekend);
    }

    private static ReportingCycleTemplateDto ToTemplateDto(ReportingCycleTemplate x) => new(
        x.Id,
        x.ProjectPeriodId,
        x.DepartmentId,
        x.Cadence,
        x.ReportDayOfWeek,
        x.DeadlineTimeVn,
        x.LatePolicy,
        x.DeadlineOffsetDays,
        x.AdjustForHolidayOrWeekend,
        x.AutoApplyOnActivation,
        x.IsActive,
        DateTime.SpecifyKind(x.CreatedAt, DateTimeKind.Utc),
        DateTime.SpecifyKind(x.UpdatedAt, DateTimeKind.Utc),
        x.ConcurrencyToken.ToString());

    internal sealed record NormalizedRule(
        string Cadence,
        string ReportType,
        string LatePolicy,
        int DeadlineOffsetDays,
        int? ReportDayOfWeek,
        string DeadlineTimeVn,
        int DeadlineHour,
        int DeadlineMinute,
        bool AdjustForHolidayOrWeekend);
}
