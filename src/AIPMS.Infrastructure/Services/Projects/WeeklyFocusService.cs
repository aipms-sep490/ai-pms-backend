using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.WeeklyFocus;
using AIPMS.Application.Features.WeeklyFocus.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Time;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class WeeklyFocusService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    IAuditTrail audit,
    TimeProvider clock) : IWeeklyFocusService
{
    public const int StudentWeeklyLimit = 5;
    public const int TotalWeeklyLimit = 7;

    internal static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    private long ActorId => currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    public async Task<WeeklyFocusWeekDto> GetAsync(
        long projectId,
        DateOnly? weekStartDate,
        long? progressReportPeriodId,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);
        if (!await projectAccess.CanAccessAsync(actorId, projectId, ct))
            throw new ForbiddenException("Bạn không có quyền xem danh sách trọng tâm tuần của đồ án này.");

        var resolvedWeek = await ResolveWeekAsync(projectId, weekStartDate, progressReportPeriodId, ct);
        var entries = await db.WeeklyFocusTasks.AsNoTracking()
            .Where(w => w.ProjectId == projectId
                && (progressReportPeriodId.HasValue
                    ? (w.ProgressReportPeriodId == progressReportPeriodId.Value || w.WeekStartDate == resolvedWeek.WeekStart)
                    : w.WeekStartDate == resolvedWeek.WeekStart))
            .OrderBy(w => w.PinnedByRole == "STUDENT" ? 1 : 0)
            .ThenBy(w => w.CreatedAt)
            .ThenBy(w => w.Id)
            .ToListAsync(ct);

        var items = await HydrateItemsAsync(db, projectId, entries, ct);
        var completedCount = items.Count(x => IsDoneStatus(x.Status));
        var studentCount = items.Count(x => x.PinnedByRole == "STUDENT");
        var supervisorCount = items.Count - studentCount;

        return new WeeklyFocusWeekDto(
            projectId,
            resolvedWeek.WeekStart,
            resolvedWeek.PeriodId,
            items.Count,
            completedCount,
            studentCount,
            supervisorCount,
            StudentWeeklyLimit,
            TotalWeeklyLimit,
            items);
    }

    public async Task<WeeklyFocusTaskDto> PinAsync(
        long projectId,
        PinWeeklyFocusRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (request.TaskId <= 0)
            throw new ValidationException(new Dictionary<string, string[]> { ["taskId"] = ["TaskId phải lớn hơn 0."] });

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is not null && note.Length > 500)
            throw new ValidationException(new Dictionary<string, string[]> { ["note"] = ["Ghi chú tối đa 500 ký tự."] });

        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        await executionGuard.MustBeActiveAsync(projectId, ct);

        var actorRole = await ResolvePinRoleAsync(projectId, actorId, ct);
        if (actorRole is null)
            throw new ForbiddenException("Chỉ thành viên đồ án hoặc GVHD/Cố vấn chuyên ngành đang phụ trách mới có quyền ghim việc trọng tâm tuần.");

        return await PinCoreAsync(projectId, request.TaskId, actorId, actorRole, request.WeekStartDate, request.ProgressReportPeriodId, note, ct);
    }

    public async Task<WeeklyFocusTaskDto?> TryPinInternalAsync(
        long projectId,
        long taskId,
        long actorId,
        string actorRole,
        DateOnly? weekStartDate,
        string? note,
        CancellationToken ct = default)
    {
        var weekStart = weekStartDate.HasValue
            ? VietnamWeekHelper.NormalizeToMonday(weekStartDate.Value)
            : VietnamWeekHelper.GetMonday(NowUtc);

        var existing = await db.WeeklyFocusTasks.AsNoTracking()
            .FirstOrDefaultAsync(w => w.ProjectId == projectId && w.WeekStartDate == weekStart && w.TaskId == taskId, ct);
        if (existing is not null)
        {
            var hydrated = await HydrateItemsAsync(db, projectId, [existing], ct);
            return hydrated.FirstOrDefault();
        }

        // Enforce limits silently when invoked via cross-feature bridge? No: if limit exceeded, skip without failing parent task creation
        var currentRows = await db.WeeklyFocusTasks.AsNoTracking()
            .Where(w => w.ProjectId == projectId && w.WeekStartDate == weekStart)
            .Select(w => new { w.TaskId, w.PinnedByRole })
            .ToListAsync(ct);

        var activeTaskIds = await db.Tasks.AsNoTracking()
            .Where(t => currentRows.Select(r => r.TaskId).Contains(t.Id) && t.DeletedAt == null && t.Status != "CANCELLED")
            .Select(t => t.Id)
            .ToListAsync(ct);
        var activeRows = currentRows.Where(r => activeTaskIds.Contains(r.TaskId)).ToList();

        if (activeRows.Count >= TotalWeeklyLimit) return null;
        if (actorRole == "STUDENT" && activeRows.Count(r => r.PinnedByRole == "STUDENT") >= StudentWeeklyLimit) return null;

        return await PinCoreAsync(projectId, taskId, actorId, actorRole, weekStart, null, note, ct);
    }

    private async Task<WeeklyFocusTaskDto> PinCoreAsync(
        long projectId,
        long taskId,
        long actorId,
        string actorRole,
        DateOnly? weekStartDate,
        long? progressReportPeriodId,
        string? note,
        CancellationToken ct)
    {
        var task = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId && t.Milestone.ProjectId == projectId && t.DeletedAt == null)
            .Select(t => new { t.Id, t.Title, t.Status, t.Priority, t.DueAt })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Task", taskId);

        if (string.Equals(task.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["taskId"] = ["Không thể gắn sao Trọng tâm tuần cho công việc đã hủy (CANCELLED)."]
            });

        var resolvedWeek = await ResolveWeekAsync(projectId, weekStartDate, progressReportPeriodId, ct);

        var existing = await db.WeeklyFocusTasks
            .FirstOrDefaultAsync(w => w.ProjectId == projectId && w.WeekStartDate == resolvedWeek.WeekStart && w.TaskId == taskId, ct);

        if (existing is not null)
        {
            if (note is not null && existing.Note != note)
            {
                existing.Note = note;
                await db.SaveChangesAsync(ct);
            }
            var hydratedExisting = await HydrateItemsAsync(db, projectId, [existing], ct);
            return hydratedExisting[0];
        }

        // Count active (non-deleted) pinned tasks in this week
        var existingInWeek = await (
            from w in db.WeeklyFocusTasks.AsNoTracking()
            join t in db.Tasks.AsNoTracking() on w.TaskId equals t.Id
            where w.ProjectId == projectId && w.WeekStartDate == resolvedWeek.WeekStart && t.DeletedAt == null
            select w.PinnedByRole
        ).ToListAsync(ct);

        if (existingInWeek.Count >= TotalWeeklyLimit)
        {
            throw new DomainException(
                $"Mỗi tuần chỉ được gắn tối đa {TotalWeeklyLimit} công việc trọng tâm (gồm tối đa {StudentWeeklyLimit} việc của nhóm và 2 việc GVHD ghim).",
                WorkflowErrorCodes.WeeklyFocusLimitExceeded);
        }

        if (actorRole == "STUDENT" && existingInWeek.Count(r => r == "STUDENT") >= StudentWeeklyLimit)
        {
            throw new DomainException(
                $"Nhóm sinh viên chỉ được gắn tối đa {StudentWeeklyLimit} công việc trọng tâm mỗi tuần. Hãy bỏ sao 1 việc trước khi thêm mới.",
                WorkflowErrorCodes.WeeklyFocusLimitExceeded);
        }

        var now = NowUtc;
        var entity = new WeeklyFocusTask
        {
            ProjectId = projectId,
            ProgressReportPeriodId = resolvedWeek.PeriodId,
            WeekStartDate = resolvedWeek.WeekStart,
            TaskId = taskId,
            PinnedBy = actorId,
            PinnedByRole = actorRole,
            Note = note,
            CreatedAt = now
        };

        db.WeeklyFocusTasks.Add(entity);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "WEEKLY_FOCUS_PINNED",
            "WEEKLY_FOCUS_TASK",
            entity.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["taskId"] = taskId,
                ["weekStartDate"] = resolvedWeek.WeekStart.ToString("yyyy-MM-dd"),
                ["pinnedByRole"] = actorRole
            }), ct);

        if (actorRole is "PRIMARY" or "DISCIPLINE_MENTOR")
        {
            var leaderIds = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .SelectMany(p => p.Team.TeamMembers.Where(m => m.LeftAt == null && m.IsLeader).Select(m => m.UserId))
                .ToArrayAsync(ct);
            if (leaderIds.Length == 0)
            {
                leaderIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
            }

            var roleLabel = actorRole == "PRIMARY" ? "GVHD Chính" : "Cố vấn chuyên ngành";
            await V4WorkflowNotificationHelper.EmitAsync(
                db,
                actorId,
                "WEEKLY_FOCUS_PINNED_BY_SUPERVISOR",
                $"{roleLabel} vừa ghim 1 việc vào Trọng tâm tuần này",
                $"Công việc \"{task.Title}\" đã được {roleLabel} ghim làm trọng tâm tuần bắt đầu {resolvedWeek.WeekStart:dd/MM/yyyy}." +
                    (note is not null ? $" Ghi chú: {note}" : ""),
                "PROJECT",
                projectId,
                leaderIds,
                now,
                enqueueEmail: false,
                ct);
        }

        var hydratedNew = await HydrateItemsAsync(db, projectId, [entity], ct);
        return hydratedNew[0];
    }

    public async Task UnpinAsync(
        long projectId,
        long taskId,
        DateOnly? weekStartDate,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        await executionGuard.MustBeActiveAsync(projectId, ct);

        var actorRole = await ResolvePinRoleAsync(projectId, actorId, ct);
        if (actorRole is null)
            throw new ForbiddenException("Bạn không có quyền chỉnh sửa danh sách trọng tâm tuần của đồ án này.");

        var weekStart = weekStartDate.HasValue
            ? VietnamWeekHelper.NormalizeToMonday(weekStartDate.Value)
            : VietnamWeekHelper.GetMonday(NowUtc);

        var entity = await db.WeeklyFocusTasks
            .FirstOrDefaultAsync(w => w.ProjectId == projectId && w.WeekStartDate == weekStart && w.TaskId == taskId, ct)
            ?? throw new NotFoundException("WeeklyFocusTask", taskId);

        if (actorRole == "STUDENT" && entity.PinnedByRole != "STUDENT")
        {
            throw new ForbiddenException(
                "Sinh viên không được tự gỡ công việc trọng tâm do Giảng viên hướng dẫn hoặc Cố vấn chuyên ngành ghim.",
                WorkflowErrorCodes.Forbidden);
        }

        db.WeeklyFocusTasks.Remove(entity);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "WEEKLY_FOCUS_UNPINNED",
            "WEEKLY_FOCUS_TASK",
            entity.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["taskId"] = taskId,
                ["weekStartDate"] = weekStart.ToString("yyyy-MM-dd")
            }), ct);
    }

    private async Task<string?> ResolvePinRoleAsync(long projectId, long actorId, CancellationToken ct)
    {
        var assignment = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == actorId)
            .OrderByDescending(a => a.IsPrimary)
            .Select(a => new { a.IsPrimary, a.AssignmentType })
            .FirstOrDefaultAsync(ct);
        if (assignment is not null)
        {
            return assignment.IsPrimary || assignment.AssignmentType == "PRIMARY"
                ? "PRIMARY"
                : "DISCIPLINE_MENTOR";
        }

        var isStudentMember = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);
        return isStudentMember ? "STUDENT" : null;
    }

    private async Task<(DateOnly WeekStart, long? PeriodId)> ResolveWeekAsync(
        long projectId,
        DateOnly? requestedWeekStart,
        long? requestedPeriodId,
        CancellationToken ct)
    {
        if (requestedPeriodId.HasValue)
        {
            var period = await db.ProgressReportPeriods.AsNoTracking()
                .Where(p => p.Id == requestedPeriodId.Value)
                .Select(p => new { p.Id, p.PeriodStart })
                .FirstOrDefaultAsync(ct);
            if (period is not null)
            {
                var weekStartFromPeriod = requestedWeekStart.HasValue
                    ? VietnamWeekHelper.NormalizeToMonday(requestedWeekStart.Value)
                    : VietnamWeekHelper.NormalizeToMonday(DateOnly.FromDateTime(period.PeriodStart));
                return (weekStartFromPeriod, period.Id);
            }
        }

        var weekStart = requestedWeekStart.HasValue
            ? VietnamWeekHelper.NormalizeToMonday(requestedWeekStart.Value)
            : VietnamWeekHelper.GetMonday(NowUtc);
        var weekStartDt = weekStart.ToDateTime(TimeOnly.MinValue);
        var weekEndDt = weekStart.AddDays(6).ToDateTime(TimeOnly.MaxValue);

        var projectPeriodId = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.Topic != null ? (long?)p.Topic.ProjectPeriodId : null)
            .FirstOrDefaultAsync(ct);

        long? matchedPeriodId = null;
        if (projectPeriodId.HasValue)
        {
            matchedPeriodId = await db.ProgressReportPeriods.AsNoTracking()
                .Where(p => p.ProjectPeriodId == projectPeriodId.Value
                    && p.ReportType == "WEEKLY"
                    && p.PeriodStart <= weekEndDt
                    && p.PeriodEnd >= weekStartDt)
                .OrderByDescending(p => p.PeriodStart)
                .Select(p => (long?)p.Id)
                .FirstOrDefaultAsync(ct);
        }

        return (weekStart, matchedPeriodId);
    }

    internal static async Task<IReadOnlyList<WeeklyFocusTaskDto>> HydrateItemsAsync(
        AipmsDbContext db,
        long projectId,
        IReadOnlyList<WeeklyFocusTask> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0) return [];

        var taskIds = entries.Select(e => e.TaskId).Distinct().ToArray();
        var tasks = await db.Tasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id) && t.Milestone.ProjectId == projectId && t.DeletedAt == null)
            .Select(t => new { t.Id, t.Title, t.Status, t.Priority, t.DueAt })
            .ToDictionaryAsync(t => t.Id, ct);

        if (tasks.Count == 0) return [];

        var validTaskIds = tasks.Keys.ToArray();
        var evidenceCounts = await db.Set<ProjectEvidence>().AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.TaskId.HasValue && validTaskIds.Contains(e.TaskId.Value))
            .GroupBy(e => e.TaskId!.Value)
            .Select(g => new { TaskId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TaskId, x => x.Count, ct);

        var userIds = entries.Select(e => e.PinnedBy).Distinct().ToArray();
        var userNames = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var results = new List<WeeklyFocusTaskDto>(entries.Count);
        foreach (var e in entries)
        {
            if (!tasks.TryGetValue(e.TaskId, out var t)) continue;
            results.Add(new WeeklyFocusTaskDto(
                e.Id,
                e.ProjectId,
                e.ProgressReportPeriodId,
                e.WeekStartDate,
                t.Id,
                $"TASK-{t.Id}",
                t.Title,
                t.Status,
                t.Priority,
                t.DueAt,
                evidenceCounts.GetValueOrDefault(t.Id, 0),
                e.PinnedBy,
                userNames.GetValueOrDefault(e.PinnedBy, "Thành viên"),
                e.PinnedByRole,
                e.Note,
                e.CreatedAt));
        }

        return results;
    }

    internal static async Task<WeeklyFocusComparisonDto> BuildComparisonAsync(
        AipmsDbContext db,
        long projectId,
        long? progressReportPeriodId,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct)
    {
        var weekStart = VietnamWeekHelper.NormalizeToMonday(periodStart);
        var entries = await db.WeeklyFocusTasks.AsNoTracking()
            .Where(w => w.ProjectId == projectId && (
                (progressReportPeriodId.HasValue && w.ProgressReportPeriodId == progressReportPeriodId.Value)
                || (w.WeekStartDate >= weekStart && w.WeekStartDate <= periodEnd)))
            .OrderBy(w => w.PinnedByRole == "STUDENT" ? 1 : 0)
            .ThenBy(w => w.CreatedAt)
            .ThenBy(w => w.Id)
            .ToListAsync(ct);

        // Deduplicate by TaskId if multiple entries matched period + date range
        var distinctEntries = entries
            .GroupBy(e => e.TaskId)
            .Select(g => g.First())
            .ToList();

        var hydrated = await HydrateItemsAsync(db, projectId, distinctEntries, ct);
        var items = hydrated.Select(x => new WeeklyFocusComparisonItemDto(
            x.TaskId,
            x.TaskCode,
            x.Title,
            x.Status,
            IsDoneStatus(x.Status),
            x.EvidenceCount,
            x.PinnedByRole,
            x.PinnedByName,
            x.Note)).ToArray();

        var completedCount = items.Count(i => i.IsCompleted);
        return new WeeklyFocusComparisonDto(
            hydrated.FirstOrDefault()?.WeekStartDate ?? weekStart,
            items.Length,
            completedCount,
            items.Length - completedCount,
            items);
    }

    internal static WeeklyFocusComparisonDto? TryDeserializeSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<WeeklyFocusComparisonDto>(json, SnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool IsDoneStatus(string status) =>
        string.Equals(status, "DONE", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase);
}
