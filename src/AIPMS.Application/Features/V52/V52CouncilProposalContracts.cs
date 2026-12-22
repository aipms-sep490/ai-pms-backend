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
    string RoleCode,
    string? MajorCode = null,
    string? LecturerCode = null);

public sealed record CouncilProposalProjectDto(
    long Id,
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    int SlotOrder,
    DateTime? SlotStartAt,
    DateTime? SlotEndAt,
    string? TeamCode = null,
    string? ProjectMode = null,
    string? EligibilityBucket = null);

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
    IReadOnlyList<CouncilProposalProjectDto> Projects,
    long? PlanId = null,
    bool IsLocked = false,
    string? LockReason = null);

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
    string? Suggestion = null,
    string? TargetType = null, // COUNCIL | PROJECT | LECTURER | ROOM | STUDENT | PLAN
    long? TargetId = null,
    string Severity = "BLOCKING"); // BLOCKING | WARNING

public sealed record AutoSolveCouncilsResultDto(
    long AcademicSemesterId,
    string OverallStatus, // CONFLICT_FREE | HAS_CONFLICTS
    int ProposalsEvaluated,
    int ProjectsScheduled,
    IReadOnlyList<CouncilConflictItemDto> Conflicts);

// ─── Extended V5-T12 Plan, Candidates, Shared H1-H9 Validator, Solver, Atomic Edits & Versioned Export ───

public sealed record WorkingWindowDto(
    string Date,       // yyyy-MM-dd (Vietnam UTC+7)
    string StartTime,  // HH:mm
    string EndTime,    // HH:mm
    string? BreakStart = null,
    string? BreakEnd = null);

public sealed record CouncilPlanCoverageDto(
    int MandatoryTotal,
    int MandatoryScheduled,
    int MandatoryUnscheduled,
    int EarlyDraftTotal,
    int EarlyDraftScheduled,
    int PendingTotal,
    int ExcludedTotal,
    int AvailableRoomCount,
    int AvailableLecturerCount);

public sealed record CouncilPlanNominationDto(
    long Id,
    long PlanId,
    long LecturerUserId,
    string FullName,
    long DepartmentId,
    string DepartmentCode,
    long? MajorId,
    string? MajorCode,
    IReadOnlyList<string> AllowedRoles,
    int? MaxCouncils,
    string Status,
    string? WithdrawalReason,
    int AssignedCouncilCount);

public sealed record CouncilPlanRoomDto(
    long RoomId,
    string RoomCode,
    string Building,
    int Capacity,
    string Status);

public sealed record SecondDefenseRegistrationDto(
    long Id,
    long AcademicSemesterId,
    long ProjectId,
    string ProjectCode,
    string RegistrationStatus,
    string? FirstDefenseActualDate,
    int? FirstCouncilMemberCount,
    string? SchoolReferenceCode,
    string? SchoolDeadlineDate,
    string? Reason);

public sealed record CouncilExportVersionDto(
    long Id,
    long PlanId,
    int ExportVersion,
    string DefenseRound,
    string FileName,
    string ContentSha256,
    int CouncilCount,
    int ProjectCount,
    int SourceDataVersion,
    bool HasPostExportWarning,
    string? PostExportWarningNote,
    long ExportedBy,
    string ExportedByName,
    DateTime ExportedAt);

public sealed record CouncilPlanDetailDto(
    long Id,
    long AcademicSemesterId,
    long LeadDepartmentId,
    string LeadDepartmentCode,
    string DefenseRound,
    int VersionNumber,
    string Status,
    int MinutesPerProject,
    int RoomSwitchBufferMinutes,
    bool AllowEarlyDraft,
    IReadOnlyList<WorkingWindowDto> WorkingWindows,
    int SourceDataVersion,
    DateTime? LastValidatedAt,
    string ConcurrencyToken,
    bool CanEdit,
    bool CanNominate,
    bool CanExport,
    IReadOnlyList<string> ExportBlockReasons,
    CouncilPlanCoverageDto Coverage,
    IReadOnlyList<CouncilPlanNominationDto> Nominations,
    IReadOnlyList<CouncilPlanRoomDto> Rooms,
    IReadOnlyList<CouncilProposalDto> Proposals,
    IReadOnlyList<CouncilExportVersionDto> ExportVersions);

public sealed record UpsertCouncilPlanRequest(
    long AcademicSemesterId,
    string DefenseRound = "MAIN",
    int MinutesPerProject = 45,
    int RoomSwitchBufferMinutes = 15,
    bool AllowEarlyDraft = false,
    IReadOnlyList<WorkingWindowDto>? WorkingWindows = null,
    string? ConcurrencyToken = null);

public sealed record NominatePlanLecturerRequest(
    long LecturerUserId,
    IReadOnlyList<string>? AllowedRoles = null,
    long? MajorId = null,
    int? MaxCouncils = null);

public sealed record WithdrawPlanLecturerRequest(
    string? Reason = null);

public sealed record SetPlanRoomsRequest(
    IReadOnlyList<long> RoomIds,
    string? ConcurrencyToken = null);

public sealed record UpsertSecondDefenseRegistrationRequest(
    long AcademicSemesterId,
    long ProjectId,
    string RegistrationStatus = "CONFIRMED",
    string? FirstDefenseActualDate = null,
    int? FirstCouncilMemberCount = null,
    string? SchoolReferenceCode = null,
    string? SchoolDeadlineDate = null,
    string? Reason = null);

public sealed record CouncilCandidateProjectDto(
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string TeamCode,
    string ProjectStatus,
    string DefenseEligibility,
    string Bucket, // MANDATORY | EARLY_DRAFT | PENDING | EXCLUDED
    string Reason,
    string ProjectMode, // IT_ONLY | MKT_ONLY | IT_MKT | OTHER
    IReadOnlyList<long> MajorIds,
    IReadOnlyList<string> MajorCodes,
    int StudentCount,
    IReadOnlyList<long> HistoricalSupervisorUserIds,
    long? AssignedProposalId,
    string? AssignedCouncilCode,
    SecondDefenseRegistrationDto? SecondDefense);

public sealed record CouncilCandidatePageDto(
    int Page,
    int PageSize,
    int TotalCount,
    CouncilPlanCoverageDto Coverage,
    IReadOnlyList<CouncilCandidateProjectDto> Items);

public sealed record CouncilPlanValidationResultDto(
    long PlanId,
    string OverallStatus, // CONFLICT_FREE | HAS_CONFLICTS
    bool CanExport,
    int SourceDataVersion,
    DateTime ValidatedAt,
    CouncilPlanCoverageDto Coverage,
    IReadOnlyList<CouncilConflictItemDto> Conflicts);

public sealed record ProposedCouncilMemberInput(
    long LecturerUserId,
    string FullName,
    long DepartmentId,
    long? MajorId,
    string? MajorCode,
    string RoleCode);

public sealed record ProposedCouncilProjectInput(
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    int SlotOrder,
    DateTime SlotStartAt,
    DateTime SlotEndAt);

public sealed record ProposedCouncilDto(
    long? ExistingProposalId,
    string CouncilCode,
    string Name,
    long? RoomId,
    string? RoomCode,
    DateTime ScheduledStartAt,
    DateTime ScheduledEndAt,
    bool IsLocked,
    IReadOnlyList<ProposedCouncilMemberInput> Members,
    IReadOnlyList<ProposedCouncilProjectInput> Projects);

public sealed record ProjectAlternativeOptionDto(
    string CouncilCode,
    long? RoomId,
    string? RoomCode,
    DateTime SlotStartAt,
    DateTime SlotEndAt,
    IReadOnlyList<ProposedCouncilMemberInput> Members,
    string Explanation,
    double Score);

public sealed record UnscheduledProjectReasonDto(
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string Reason);

public sealed record AutoScheduleDiffItemDto(
    string ChangeType, // CREATED | UPDATED | UNCHANGED | LOCKED_PRESERVED
    string CouncilCode,
    string Summary);

public sealed record CouncilAutoSchedulePreviewRequest(
    int? MaxSearchMilliseconds = 1800,
    bool IncludeEarlyDraft = false);

public sealed record CouncilAutoSchedulePreviewDto(
    string PreviewId,
    long PlanId,
    string SourceFingerprint,
    DateTime ExpiresAt,
    bool TimedOut,
    long ElapsedMs,
    int TotalCandidates,
    int ScheduledCount,
    IReadOnlyList<ProposedCouncilDto> ProposedCouncils,
    IReadOnlyList<AutoScheduleDiffItemDto> Diff,
    IReadOnlyList<UnscheduledProjectReasonDto> UnscheduledProjects,
    IReadOnlyDictionary<long, IReadOnlyList<ProjectAlternativeOptionDto>> AlternativesByProject,
    IReadOnlyList<CouncilConflictItemDto> Conflicts);

public sealed record ApplyCouncilAutoScheduleRequest(
    string SourceFingerprint,
    string PlanConcurrencyToken,
    IReadOnlyList<ProposedCouncilDto> ProposedCouncils,
    bool AllowPartialApply = false,
    string? IdempotencyKey = null);

public sealed record MoveProjectBetweenCouncilsRequest(
    long SourceProposalId,
    long TargetProposalId,
    long ProjectId,
    int? TargetSlotOrder = null,
    string? SourceConcurrencyToken = null,
    string? TargetConcurrencyToken = null,
    string? PlanConcurrencyToken = null);

public sealed record ReplaceOrSwapCouncilMemberRequest(
    long? ReplaceLecturerUserId = null,
    long? NewLecturerUserId = null,
    string? NewRoleCode = null,
    long? SwapWithLecturerUserId = null,
    string? ConcurrencyToken = null);

public sealed record ReorderCouncilProjectsRequest(
    IReadOnlyList<long> OrderedProjectIds,
    string? ConcurrencyToken = null);

public sealed record ToggleCouncilLockRequest(
    bool IsLocked,
    string? Reason = null,
    string? ConcurrencyToken = null);

public sealed record CreateCouncilExportRequest(
    string? IdempotencyKey = null);

public sealed record CreatePlanRevisionRequest(
    string? Reason = null);

public sealed record CouncilExportFileResult(
    string FileName,
    byte[] Content,
    CouncilExportVersionDto Metadata);
