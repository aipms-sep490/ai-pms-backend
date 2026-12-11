namespace AIPMS.Application.Features.PeerEvaluations;

public sealed class PeerEvaluationSettings { public bool Enabled { get; set; } }
public sealed record CreatePeerRoundRequest(string Title, DateTimeOffset OpensAt, DateTimeOffset ClosesAt);
public sealed record PeerTokenRequest(string ConcurrencyToken);
public sealed record OverrideClosePeerRoundRequest(string ConcurrencyToken, string Reason);

public sealed record PeerRatingInput(
    long TargetUserId,
    int Rating,
    string? Comment,
    int? AllocationPoints = null,
    bool IsChampionVote = false,
    byte? ScheduleScore = null,
    byte? QualityScore = null,
    byte? CollabScore = null);

public sealed record SavePeerEvaluationRequest(string? ConcurrencyToken, IReadOnlyList<PeerRatingInput> Items);
public sealed record PeerRosterMember(long UserId, long MajorId, string FullName, bool IsWaived = false);
public sealed record PeerRoundDto(
    long Id,
    long ProjectId,
    string Title,
    string Status,
    DateTime OpensAt,
    DateTime ClosesAt,
    DateTime? ClosedAt,
    string ConcurrencyToken,
    int MemberCount,
    bool CanManage,
    bool CanSubmit,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<PeerRosterMember> Roster,
    string TriggerStage = "MILESTONE_4",
    string VotingMode = "BOX_CONSTANT_SUM_100",
    string? OverrideCloseReason = null);

public sealed record PeerEvaluationDto(
    long Id,
    long RoundId,
    long AuthorId,
    string Status,
    string ConcurrencyToken,
    DateTime UpdatedAt,
    DateTime? SubmittedAt,
    IReadOnlyList<PeerRatingInput> Items,
    bool AffectsOfficialResult = false);

public sealed record MyPeerEvaluationDto(long? RoundId, string Status, PeerEvaluationDto? Submission);

public sealed record BoxVotingSystemMetricsDto(
    int TasksDone,
    int TasksTotal,
    int EvidenceCount,
    int WeeklyReportsSubmitted,
    decimal MeetingAttendancePercent);

public sealed record BoxVotingMemberStatsDto(
    decimal AvgAllocationPoints,
    int ChampionVotesReceived,
    decimal AvgScheduleScore,
    decimal AvgQualityScore,
    decimal AvgCollabScore,
    IReadOnlyList<string> AnomalyFlags);

public sealed record BoxVotingMemberSummaryDto(
    long UserId,
    string FullName,
    string MajorCode,
    bool IsWaived,
    BoxVotingSystemMetricsDto SystemMetrics,
    BoxVotingMemberStatsDto BoxVoting);

public sealed record BoxVotingSummaryDto(
    long RoundId,
    long ProjectId,
    string TriggerStage,
    string VotingMode,
    string Status,
    int SubmittedCount,
    int ActiveMemberCount,
    IReadOnlyList<string> PendingVoterNames,
    IReadOnlyList<long> ChampionUserIds,
    IReadOnlyList<BoxVotingMemberSummaryDto> Members);
