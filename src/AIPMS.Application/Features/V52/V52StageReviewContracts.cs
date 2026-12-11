namespace AIPMS.Application.Features.V52;

public sealed record StageReviewSessionDto(
    long Id,
    long GateInstanceId,
    long ProjectId,
    string GateCode,
    int Sequence,
    string Mode,
    DateTime ScheduledStartAt,
    DateTime ScheduledEndAt,
    long? RoomId,
    string? RoomCode,
    string? MeetingUrl,
    string Status,
    DateTime? PublishedAt,
    string ConcurrencyToken);

public sealed record SaveStageReviewSessionRequest(
    long GateInstanceId,
    string Mode,
    DateTimeOffset ScheduledStartAt,
    DateTimeOffset ScheduledEndAt,
    long? RoomId = null,
    string? RoomCode = null,
    string? MeetingUrl = null,
    string? ConcurrencyToken = null);

public sealed record PublishStageReviewSessionRequest(
    string? ConcurrencyToken = null);

public sealed record AutoSlotStageReviewsRequest(
    int StageSequence = 1,
    string Mode = "ONLINE",
    DateTimeOffset? WindowStartAt = null,
    int SlotMinutes = 30,
    string? DefaultMeetingUrl = null,
    long? DefaultRoomId = null,
    string? DefaultRoomCode = null);

public sealed record AutoSlotStageReviewsResultDto(
    long ProjectPeriodId,
    int StageSequence,
    int ScheduledCount,
    int SkippedCount,
    IReadOnlyList<StageReviewSessionDto> Sessions,
    IReadOnlyList<string> Warnings);
