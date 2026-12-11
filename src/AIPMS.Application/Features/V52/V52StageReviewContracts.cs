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
    string? MeetingUrl = null);
