using AIPMS.Application.Common.Models;

namespace AIPMS.Application.Features.ReviewGates;

public sealed record ReviewGateRequirementInput(string Code, string Title, string? Description, string Type,
    string Scope, long? MajorId, long? TargetStudentId = null, string Verification = "HUMAN", bool Required = true,
    string? TargetCardinality = null, long? TemplateDocumentId = null);
public sealed record ReviewGateDefinitionInput(string Code, int Sequence, string Title, string Objective,
    bool Required, bool BlockNextGate, bool BlocksDefense, DateTime? Start, DateTime? End,
    string ReviewerPolicy, string ReviewScope, IReadOnlyList<ReviewGateRequirementInput> Requirements,
    decimal? Weight = null);
public sealed record SaveReviewGateTemplateRequest(long? ProjectPeriodId, string Code, string Name, string Mode,
    string Major, string Version, string? ConcurrencyToken, IReadOnlyList<ReviewGateDefinitionInput> Gates);
public sealed record PublishReviewGateTemplateRequest(string? ConcurrencyToken);
public sealed record GateWorkbookIssue(string Cell, string Message);
public sealed record GateWorkbookPreview(SaveReviewGateTemplateRequest? Draft,
    IReadOnlyList<GateWorkbookIssue> Issues, IReadOnlyList<string> Changes);
public sealed record ReviewGateTemplateDto(string Id, long? ProjectPeriodId, string Code, string Name, string Mode,
    string Major, string Status, string Version, string ConcurrencyToken, int GatesCount,
    IReadOnlyList<ReviewGateDefinitionDto> Gates);
public sealed record ReviewGateDefinitionDto(string Id, string Code, int Sequence, string Title, string Objective,
    bool Required, bool BlockNextGate, bool BlocksDefense, DateTime? WindowStart, DateTime? WindowEnd,
    DateTime? Start, DateTime? End, string ReviewerPolicy, string ReviewScope, IReadOnlyList<ReviewGateRequirementDto> Requirements,
    decimal? Weight = null);
public sealed record ReviewGateRequirementDto(string Id, string Code, string Title, string? Description, string Type,
    string Scope, long? MajorId, long? TargetStudentId, string Verification, bool Required,
    string TargetCardinality = "PROJECT", long? TemplateDocumentId = null,
    string? TemplateDocumentTitle = null, string? TemplateDocumentFileName = null);

public sealed record StudentReviewTimelineDto(string ProjectId, string ProjectCode, string ProjectName, string ProjectMode,
    string Major, string EffectivePolicyVersion, string CurrentGateCode, IReadOnlyList<StudentGateInstanceDto> Gates,
    ReviewGateCapabilitiesDto Capabilities, decimal? AcademicProgress = null, string AcademicProgressSource = "NOT_CONFIGURED",
    bool? IsDefenseReady = null, string? DefenseReadinessStatus = null, IReadOnlyList<DisciplineBranchProgressDto>? DisciplineProgress = null,
    IReadOnlyList<SupervisorFeedbackDto>? SupervisorFeedbacks = null, decimal? TaskProgress = null, string? ProjectStatus = null);
public sealed record GateScheduledSessionReviewerDto(long UserId, string FullName, string SessionRole);
public sealed record GateScheduledSessionSummaryDto(
    long ScriptId,
    string Mode,
    long? MeetingId,
    string? MeetingStatus,
    string? RoomCode,
    DateTimeOffset ScheduledStartAt,
    DateTimeOffset ScheduledEndAt,
    IReadOnlyList<GateScheduledSessionReviewerDto> Reviewers);
public sealed record GateReviewerSummaryFeedbackDto(long ReviewerId, string ReviewerName, string Scope,
    string? Decision, string Notes, int? RoundNumber = null, DateTime? DecidedAt = null);
public sealed record StudentGateInstanceDto(string GateInstanceId, string Code, string Title, string Objective, string Status,
    string ReviewEligibility, bool IsRequired, DateTime? WindowStart, DateTime? WindowEnd,
    IReadOnlyList<ReviewGateBlockingReasonDto> BlockingReasons, IReadOnlyList<StudentGateRequirementDto> Requirements,
    string ConcurrencyToken = "", decimal? Weight = null, string DecisionSource = "REVIEW",
    long? LatestPackageId = null, int? LatestRoundNumber = null,
    DateTime? SubmissionDueAt = null, DateTime? ReviewWindowEndAt = null, DateTime? RevisionDueAt = null,
    IReadOnlyList<GateReviewerSummaryFeedbackDto>? ReviewerFeedbacks = null,
    GateScheduledSessionSummaryDto? ScheduledSession = null);
public sealed record DisciplineBranchProgressDto(string Scope, string Name, decimal? Progress, decimal? Weight = null, string? Status = null);
public sealed record SupervisorFeedbackDto(string GateCode, string Feedback, DateTime SubmittedAt, string? SupervisorName = null);
public sealed record AddReviewGateFeedbackRequest(string Feedback);
public sealed record ReviewGateBlockingReasonDto(string Code, string? RequirementCode, string Message);
public sealed record ReviewGateCapabilitiesDto(bool CanSubmitPackage, bool CanSubmitRevision, IReadOnlyList<string> BlockingReasons, bool? IsTeamLeader = null);
public sealed record GateEvidenceVerificationSummaryDto(long AssignmentId, long ReviewerId, string ReviewerName,
    string Decision, string? Feedback, DateTime VerifiedAt);
public sealed record StudentGateRequirementDto(string Id, string Code, string Title, string Type, string Scope, bool IsMandatory,
    string VerificationStatus, ReviewGateArtifactDto? LatestArtifact, string? ReviewerFeedback,
    long? MajorId = null, long? TargetStudentId = null,
    IReadOnlyList<GateEvidenceVerificationSummaryDto>? Verifications = null,
    int RequiredReviewerCount = 1,
    long? TemplateDocumentId = null,
    string? TemplateDocumentTitle = null,
    string? TemplateDocumentFileName = null);
public sealed record ReviewGateArtifactDto(int Version, string Filename, DateTime SubmittedAt, string SubmittedBy, string? Notes,
    string ContentType = "application/octet-stream", long SizeBytes = 0, string Sha256 = "", string DownloadUrl = "", string? LinkUrl = null,
    long? EvidenceId = null, string ScanStatus = "READY", string? ScanDetails = null,
    string? SubmittedByName = null);
public sealed record ReviewGateArchiveEntry(long RequirementId, string RequirementCode, string RequirementTitle,
    int Version, string ArtifactName, bool IsLink, string? LinkUrl);
public sealed record ReviewGateArchiveManifest(string ProjectCode, string GateCode, IReadOnlyList<ReviewGateArchiveEntry> Entries);
public sealed record SubmitReviewGateEvidenceRequest(string RequirementId, string ArtifactName, string? Notes, int ExpectedVersion,
    string? ConcurrencyToken, string? LinkUrl = null);
public sealed record SubmitReviewGateFileRequest(string RequirementId, string? Notes, int ExpectedVersion, string? ConcurrencyToken);
public sealed record SubmitReviewGateForReviewRequest(string? Notes, string? ConcurrencyToken, string? IdempotencyKey = null);

public sealed record AssignedReviewItemDto(string Id, string ProjectId, string ProjectCode, string ProjectName, string GateCode,
    string GateTitle, string Scope, DateTime? DueAt, string Status, string? LatestDecision,
    IReadOnlyList<StudentGateRequirementDto> Requirements, string? ReviewerNotes, string ConcurrencyToken,
    int Page = 1, int PageSize = 100, long TotalCount = 0, long? LatestPackageId = null, long? GateInstanceId = null,
    string? GateStatus = null, GateScheduledSessionSummaryDto? ScheduledSession = null);
public sealed record VerifyReviewGateEvidenceRequest(string RequirementId, string Decision, string? Feedback, string ConcurrencyToken,
    long? PackageId = null, long? EvidenceId = null, int? EvidenceVersion = null);
public sealed record SubmitReviewGateDecisionRequest(string Decision, string Notes, string ConcurrencyToken, long? PackageId = null);
public sealed record UpdateReviewGateDecisionRequest(string NewStatus, string? ConcurrencyToken);
public sealed record OverrideReviewGateRequest(string Decision, string Reason, string ConcurrencyToken);
public sealed record ReopenReviewGateRequest(string Reason, string ConcurrencyToken);
public sealed record GateAssignmentSummaryDto(long Id, long ReviewerId, string ReviewerName, string Scope,
    long? MajorId, string? MajorName, long? StudentId, string Status, string SessionRole,
    string? LatestDecision, string? ReviewerNotes, DateTime? ValidFrom, DateTime? ValidUntil, string ConcurrencyToken);
public sealed record GateReviewerCandidateDto(long UserId, string FullName, string Email,
    long? DepartmentId, string? DepartmentName, bool IsOnFixedProjectPanel);
public sealed record OverrideReviewGateDto(long ProjectId, string GateCode, string Status, string DecisionSource,
    string OverriddenBy, DateTime OverriddenAt, string Reason, string ConcurrencyToken);
public sealed record ReviewGateUserCapabilitiesDto(long ProjectId,
    IReadOnlyList<AIPMS.Application.Features.ExecutionCapabilities.DTOs.ExecutionActionDto> Actions);
public sealed record UpdateReviewGateScopeRequest(string NewStatus, string? ConcurrencyToken);
public sealed record CreateReviewGateAssignmentRequest(string ProjectId, string GateCode, long ReviewerId,
    string Scope, long? MajorId, long? StudentId, string? ConcurrencyToken, string SessionRole = "MEMBER",
    long? ReplacingReviewerId = null, string? ReplacementReason = null, bool ApplyToAllGates = false);
public sealed record RevokeReviewGateAssignmentRequest(string ConcurrencyToken, string Reason, bool RevokeAcrossUnfinishedGates = false);
public sealed record GatePanelReviewerInput(long ReviewerId, string Scope, long? MajorId = null, long? StudentId = null, string SessionRole = "MEMBER");
public sealed record AssignGatePanelRequest(IReadOnlyList<GatePanelReviewerInput> Reviewers, IReadOnlyList<string>? GateCodes = null, bool ApplyToAllOpenGates = true);
public sealed record AssignGatePanelResultDto(long ProjectId, IReadOnlyList<string> AppliedGateCodes, IReadOnlyList<string> SkippedClosedGateCodes, IReadOnlyList<AssignedReviewItemDto> Assignments);

public sealed record ProjectReviewMatrixRowDto(string ProjectId, string ProjectName, string Mode, string Major, string Dept,
    decimal TaskProgress, IReadOnlyDictionary<string, string> GateStatuses,
    IReadOnlyDictionary<string, IReadOnlyList<string>> BlockingReasons,
    IReadOnlyDictionary<string, string>? HybridScopes, IReadOnlyDictionary<string, string>? HybridScopeLabels = null,
    bool HasTasks = true, IReadOnlyDictionary<string, string>? GateDecisionSources = null,
    string? ProjectCode = null, IReadOnlyDictionary<string, string>? HybridScopeTokens = null);
public sealed record DefenseReadinessDto(string ProjectId, string ProjectName, bool IsReady, int BlockedCount,
    IReadOnlyList<DefenseConditionDto> Conditions, string? ProjectCode = null);
public sealed record DefenseConditionDto(string Id, string Title, bool? Satisfied, string Detail, bool IsMandatory);

public sealed record RecordRoundScopeDecisionRequest(
    string Scope,
    int RoundNumber,
    string Decision,
    string? Notes = null,
    string? ConcurrencyToken = null,
    bool IsLeadOverride = false);

public sealed record RoundScopeDecisionDto(
    long Id,
    long GateInstanceId,
    int RoundNumber,
    string Scope,
    long? DepartmentId,
    long? MajorId,
    string Decision,
    string? Notes,
    long? DecidedBy,
    DateTime? DecidedAt,
    string ConcurrencyToken);

public sealed record GateRoundConsensusDto(
    long ProjectId,
    string GateCode,
    int RoundNumber,
    string GateStatus,
    bool AllRequiredScopesPassed,
    string? ConsolidatedRevisionFeedback,
    IReadOnlyList<RoundScopeDecisionDto> Decisions);

public sealed record SlaEventSummaryDto(
    string EntityType,
    long EntityId,
    int RoundNumber,
    long DepartmentId,
    string SlaTier,
    DateTime SentAt);

public sealed record SlaSweepResultDto(
    int Reminders48hSent,
    int Escalations72hSent,
    IReadOnlyList<SlaEventSummaryDto> Events);

