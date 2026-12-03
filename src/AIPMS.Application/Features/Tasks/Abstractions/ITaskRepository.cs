using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Tasks.DTOs;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.Application.Features.Tasks.Abstractions;

public interface ITaskRepository
{
    Task<TaskDto?> GetByIdAsync(long id, CancellationToken cancellationToken);

    Task<PagedResult<TaskDto>> GetTasksAsync(
        long projectId,
        long? milestoneId,
        string? status,
        string? priority,
        long? assigneeUserId,
        string? search,
        DateTime? dueFrom,
        DateTime? dueTo,
        bool? isOverdue,
        bool? isBlocked,
        int page,
        int pageSize,
        long? majorId = null,
        CancellationToken cancellationToken = default,
        string? disciplineRole = null);

    Task<TaskDto> CreateAsync(
        long milestoneId,
        long? parentTaskId,
        string title,
        string? description,
        string? priority,
        DateTime? startAt,
        DateTime? dueAt,
        IReadOnlyList<long> assigneeUserIds,
        long createdByUserId,
        CancellationToken cancellationToken);

    Task<TaskDto> UpdateAsync(
        long id,
        long milestoneId,
        long? parentTaskId,
        string title,
        string? description,
        string? priority,
        DateTime? startAt,
        DateTime? dueAt,
        CancellationToken cancellationToken);

    Task DeleteAsync(long id, CancellationToken cancellationToken);

    Task<bool> HasHistoricalDataAsync(long id, CancellationToken cancellationToken);

    Task SetAssigneesAsync(
        long taskId,
        IEnumerable<long> userIds,
        long assignedByUserId,
        CancellationToken cancellationToken);

    Task AddDependencyAsync(
        long taskId,
        long dependsOnTaskId,
        string dependencyType,
        CancellationToken cancellationToken);

    Task RemoveDependencyAsync(
        long taskId,
        long dependsOnTaskId,
        CancellationToken cancellationToken);

    Task UpdateStatusAsync(
        long taskId,
        string newStatus,
        string? reason,
        long actorUserId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<TaskStatusHistoryDto>> GetStatusHistoryAsync(
        long taskId,
        CancellationToken cancellationToken);

    Task<bool> IsUserActiveTeamMemberAsync(
        long projectId,
        long userId,
        CancellationToken cancellationToken);

    Task<bool> TaskBelongsToProjectAsync(
        long taskId,
        long projectId,
        CancellationToken cancellationToken);

    Task<bool> MilestoneBelongsToProjectAsync(
        long milestoneId,
        long projectId,
        CancellationToken cancellationToken);

    Task<bool> IsProjectLeaderOrSupervisorAsync(
        long projectId,
        long userId,
        CancellationToken cancellationToken);

    Task<bool> IsTaskAssigneeAsync(
        long taskId,
        long userId,
        CancellationToken cancellationToken);

    Task<long?> GetParentTaskIdAsync(long taskId, CancellationToken cancellationToken);

    Task<IEnumerable<long>> GetDependsOnTaskIdsAsync(long taskId, CancellationToken cancellationToken);

    Task<IReadOnlyList<TaskDependencyBlocker>> GetBlockingDependenciesAsync(
        long taskId,
        CancellationToken cancellationToken);

    Task<(IReadOnlyList<TaskDto> Overdue, IReadOnlyList<TaskDto> Blocked)> GetOverdueAndBlockedAsync(
        long projectId,
        CancellationToken cancellationToken);

    Task<bool> MajorBelongsToProjectAsync(
        long majorId,
        long projectId,
        CancellationToken cancellationToken = default);

    Task<TaskDto> ApplyOneStepCreateExtrasAsync(
        long taskId,
        string? initialStatus,
        long? sprintId,
        int? storyPoints,
        IReadOnlyList<string>? labels,
        long? gateRequirementId,
        IReadOnlyList<string>? initialCriteria,
        long actorUserId,
        CancellationToken cancellationToken,
        string? taskCategory = null,
        string? disciplineSubStatus = null,
        string? handoffFlag = null,
        long? primaryMajorId = null) =>
        GetByIdAsync(taskId, cancellationToken)!;

    Task<long?> GetUserMajorIdAsync(long projectId, long userId, CancellationToken cancellationToken) =>
        System.Threading.Tasks.Task.FromResult<long?>(null);

    Task SoftDeleteAsync(long id, long actorUserId, DateTime utcNow, CancellationToken cancellationToken) =>
        DeleteAsync(id, cancellationToken);

    Task<TaskDto> RestoreAsync(long id, long actorUserId, DateTime utcNow, CancellationToken cancellationToken) =>
        throw new AIPMS.Application.Common.Exceptions.NotFoundException("Task", id);

    Task<IReadOnlyList<long>> GetTaskMajorIdsAsync(long taskId, CancellationToken cancellationToken) =>
        System.Threading.Tasks.Task.FromResult<IReadOnlyList<long>>([]);

    Task<PagedResult<TaskDto>> GetTasksScopedAsync(
        long projectId,
        long? milestoneId,
        string? status,
        string? priority,
        long? assigneeUserId,
        string? search,
        DateTime? dueFrom,
        DateTime? dueTo,
        bool? isOverdue,
        bool? isBlocked,
        int page,
        int pageSize,
        long? majorId,
        IReadOnlyCollection<long>? allowedMajorIds,
        CancellationToken cancellationToken = default,
        string? disciplineRole = null) =>
        GetTasksAsync(projectId, milestoneId, status, priority, assigneeUserId, search, dueFrom, dueTo, isOverdue, isBlocked, page, pageSize, majorId, cancellationToken, disciplineRole);

    Task<PagedResult<TaskDto>> GetTasksWithSprintAsync(
        long projectId,
        long? milestoneId,
        long? sprintId,
        string? status,
        string? priority,
        long? assigneeUserId,
        string? search,
        DateTime? dueFrom,
        DateTime? dueTo,
        bool? isOverdue,
        bool? isBlocked,
        int page,
        int pageSize,
        long? majorId,
        IReadOnlyCollection<long>? allowedMajorIds,
        CancellationToken cancellationToken = default,
        string? disciplineRole = null) =>
        allowedMajorIds is not null
            ? GetTasksScopedAsync(projectId, milestoneId, status, priority, assigneeUserId, search, dueFrom, dueTo, isOverdue, isBlocked, page, pageSize, majorId, allowedMajorIds, cancellationToken, disciplineRole)
            : GetTasksAsync(projectId, milestoneId, status, priority, assigneeUserId, search, dueFrom, dueTo, isOverdue, isBlocked, page, pageSize, majorId, cancellationToken, disciplineRole);

    Task<(IReadOnlyList<TaskDto> Overdue, IReadOnlyList<TaskDto> Blocked)> GetOverdueAndBlockedScopedAsync(
        long projectId,
        IReadOnlyCollection<long>? allowedMajorIds,
        CancellationToken cancellationToken) =>
        GetOverdueAndBlockedAsync(projectId, cancellationToken);
}
