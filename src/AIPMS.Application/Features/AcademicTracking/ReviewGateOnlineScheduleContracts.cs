using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.AcademicTracking;

public sealed record OnlineScheduleExclusion(DateOnly Date, string? SessionPeriod = null);

public sealed record ReviewGateOnlineReviewerDto(long UserId, string FullName, string SessionRole);

public sealed record ReviewGateOnlinePreviewRequest(
    int GateSequence,
    DateOnly StartDate,
    DateOnly EndDate,
    int SingleMajorDurationMinutes = 30,
    int InterdisciplinaryDurationMinutes = 45,
    int BufferMinutes = 10,
    int MaxSessionsPerReviewerPerDay = 6,
    int MaxConcurrentSessions = 10,
    bool IncludeEveningSlots = false,
    bool IncludeNonWorkingDays = false,
    bool OnlySubmittedPackages = false,
    bool RespectGateWindow = true,
    bool InvitePrimarySupervisor = false,
    IReadOnlyList<long>? ProjectIds = null,
    IReadOnlyList<OnlineScheduleExclusion>? Exclusions = null);

public sealed record ReviewGateOnlineAllocationDto(
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string? TeamName,
    long GateInstanceId,
    string GateCode,
    int GateSequence,
    bool IsInterdisciplinary,
    DateOnly Date,
    int SlotNumber,
    string SessionPeriod,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    int DurationMinutes,
    IReadOnlyList<ReviewGateOnlineReviewerDto> Reviewers);

public sealed record ReviewerDailyLoadDto(DateOnly Date, int SessionCount, int MorningCount, int AfternoonCount, int EveningCount);

public sealed record ReviewerWorkloadSummaryDto(
    long ReviewerId,
    string FullName,
    int TotalSessions,
    IReadOnlyList<ReviewerDailyLoadDto> ByDate);

public sealed record ReviewGateOnlinePreviewDto(
    int GateSequence,
    string GateCode,
    int ScheduledCount,
    int UnscheduledCount,
    int AlreadyScheduledCount,
    IReadOnlyList<ReviewGateOnlineAllocationDto> Allocations,
    IReadOnlyList<ReviewerWorkloadSummaryDto> ReviewerWorkloads,
    IReadOnlyList<DefenseScheduleConflict> Conflicts,
    string ConcurrencyToken);

public sealed record ReviewGateOnlineApplyAllocation(
    long ProjectId,
    long GateInstanceId,
    DateOnly Date,
    int SlotNumber,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt);

public sealed record ReviewGateOnlineApplyRequest(
    int GateSequence,
    IReadOnlyList<ReviewGateOnlineApplyAllocation> Allocations,
    string ConcurrencyToken,
    bool InvitePrimarySupervisor = false,
    bool RespectGateWindow = true,
    int MaxSessionsPerReviewerPerDay = 6,
    int MaxConcurrentSessions = 10,
    bool IncludeEveningSlots = false,
    bool IncludeNonWorkingDays = false);

public sealed record ReviewGateOnlineScheduleDto(
    long ScriptId,
    long GateInstanceId,
    string GateCode,
    int GateSequence,
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string? TeamName,
    long? MeetingId,
    string? MeetingStatus,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    IReadOnlyList<ReviewGateOnlineReviewerDto> Reviewers,
    DateTimeOffset PublishedAt,
    long? PublishedBy,
    string ConcurrencyToken,
    bool CanReschedule,
    bool CanCancel);

public sealed record ReviewGateOnlineChangeRequest(
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string Reason,
    string ConcurrencyToken,
    bool RespectGateWindow = true,
    bool IncludeEveningSlots = false,
    bool IncludeNonWorkingDays = false);

public sealed record ReviewGateOnlineCancelRequest(
    string Reason,
    string ConcurrencyToken);
