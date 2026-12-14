using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.WeeklyFocus;

public sealed record WeeklyFocusTaskDto(
    long Id,
    long ProjectId,
    long? ProgressReportPeriodId,
    DateOnly WeekStartDate,
    long TaskId,
    string? TaskCode,
    string Title,
    string Status,
    string? Priority,
    DateTime? DueAt,
    int EvidenceCount,
    long PinnedBy,
    string PinnedByName,
    string PinnedByRole,
    string? Note,
    DateTime CreatedAt);

public sealed record WeeklyFocusWeekDto(
    long ProjectId,
    DateOnly WeekStartDate,
    long? ProgressReportPeriodId,
    int TotalCount,
    int CompletedCount,
    int StudentPinnedCount,
    int SupervisorPinnedCount,
    int StudentLimit,
    int TotalLimit,
    IReadOnlyList<WeeklyFocusTaskDto> Items);

public sealed record PinWeeklyFocusRequest(
    long TaskId,
    DateOnly? WeekStartDate = null,
    long? ProgressReportPeriodId = null,
    string? Note = null);

public sealed record WeeklyFocusComparisonItemDto(
    long TaskId,
    string? TaskCode,
    string Title,
    string StatusAtSnapshot,
    bool IsCompleted,
    int EvidenceCount,
    string PinnedByRole,
    string PinnedByName,
    string? PinNote);

public sealed record WeeklyFocusComparisonDto(
    DateOnly WeekStartDate,
    int TotalCommitted,
    int CompletedCount,
    int CarryOverCount,
    IReadOnlyList<WeeklyFocusComparisonItemDto> Items);
