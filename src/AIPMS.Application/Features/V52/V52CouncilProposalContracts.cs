namespace AIPMS.Application.Features.V52;

public sealed record LecturerAvailabilityBlockDto(
    long Id,
    long LecturerUserId,
    long AcademicSemesterId,
    DateTime StartAt,
    DateTime EndAt,
    string? Reason);

public sealed record CreateLecturerAvailabilityBlockRequest(
    long AcademicSemesterId,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string? Reason = null);

public sealed record CouncilProposalMemberDto(
    long Id,
    long LecturerUserId,
    string FullName,
    long DepartmentId,
    long? MajorId,
    string RoleCode);

public sealed record CouncilProposalProjectDto(
    long Id,
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    int SlotOrder,
    DateTime? SlotStartAt,
    DateTime? SlotEndAt);

public sealed record CouncilProposalDto(
    long Id,
    long AcademicSemesterId,
    long LeadDepartmentId,
    string CouncilCode,
    string Name,
    string DefenseRound,
    DateTime? ScheduledStartAt,
    DateTime? ScheduledEndAt,
    long? RoomId,
    string? RoomCode,
    string Status,
    string ConcurrencyToken,
    IReadOnlyList<CouncilProposalMemberDto> Members,
    IReadOnlyList<CouncilProposalProjectDto> Projects);

public sealed record CreateCouncilProposalRequest(
    long AcademicSemesterId,
    string CouncilCode,
    string Name,
    string DefenseRound = "MAIN",
    DateTimeOffset? ScheduledStartAt = null,
    DateTimeOffset? ScheduledEndAt = null,
    long? RoomId = null,
    string? RoomCode = null);

public sealed record UpdateCouncilProposalRequest(
    string? Name = null,
    DateTimeOffset? ScheduledStartAt = null,
    DateTimeOffset? ScheduledEndAt = null,
    long? RoomId = null,
    string? RoomCode = null,
    string? ConcurrencyToken = null);

public sealed record NominateCouncilMemberRequest(
    long LecturerUserId,
    string RoleCode = "MEMBER",
    long? MajorId = null,
    string? ConcurrencyToken = null);

public sealed record AssignCouncilProjectRequest(
    long ProjectId,
    int SlotOrder = 1,
    string? ConcurrencyToken = null);

public sealed record AutoSolveCouncilsRequest(
    long AcademicSemesterId,
    string DefenseRound = "MAIN",
    int MinutesPerProject = 45,
    int RoomSwitchBufferMinutes = 15);

public sealed record CouncilConflictItemDto(
    string ConstraintCode,
    long ProposalId,
    string CouncilCode,
    string Message,
    string? Suggestion = null);

public sealed record AutoSolveCouncilsResultDto(
    long AcademicSemesterId,
    string OverallStatus, // CONFLICT_FREE | HAS_CONFLICTS
    int ProposalsEvaluated,
    int ProjectsScheduled,
    IReadOnlyList<CouncilConflictItemDto> Conflicts);
