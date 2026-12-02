using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.Tasks.DTOs;

public sealed record TaskDto(
    long Id,
    long MilestoneId,
    long? ParentTaskId,
    string Title,
    string? Description,
    string Status,
    string? Priority,
    DateTime? StartAt,
    DateTime? DueAt,
    DateTime? CompletedAt,
    long CreatedBy,
    string CreatedByFullName,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<TaskAssigneeDto> Assignees,
    IReadOnlyList<TaskDependencyDto> Dependencies,
    string? ConcurrencyToken = null,
    long? SprintId = null,
    int? StoryPoints = null,
    string? TaskCode = null,
    IReadOnlyList<string>? Labels = null,
    DateTime? BlockedSinceAt = null,
    string? BlockerReason = null,
    long? GateRequirementId = null,
    bool IsCoreGateTask = false,
    string? TaskCategory = null,
    string? DisciplineSubStatus = null,
    string? HandoffFlag = null,
    DateTime? HandoffFlaggedAt = null);

public sealed record TaskAssigneeDto(
    long Id,
    long TaskId,
    long UserId,
    string UserFullName,
    long AssignedBy,
    DateTime AssignedAt);

public sealed record TaskDependencyDto(
    long Id,
    long TaskId,
    long DependsOnTaskId,
    string DependencyType,
    DateTime CreatedAt);

public sealed record TaskDependencyBlocker(long TaskId, string Title, string Status);

public sealed record TaskStatusHistoryDto(
    long Id,
    long TaskId,
    string? OldStatus,
    string NewStatus,
    long ChangedBy,
    string ChangedByFullName,
    string? Reason,
    DateTime ChangedAt);
