using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.ProjectChecklists;

public sealed record MasterChecklistItemDefinition(
    string ItemCode,
    string Section,
    string TrackScope,
    long? MajorId,
    string ConditionTag,
    string CoreQuestion,
    string Priority,
    decimal Weight);

public sealed record MasterChecklistTemplateDto(
    long Id,
    long AcademicSemesterId,
    string TrackCode,
    string Code,
    string Name,
    int Version,
    string Status,
    long LeadDepartmentId,
    IReadOnlyList<MasterChecklistItemDefinition> Items,
    string ConcurrencyToken,
    DateTime CreatedAt,
    DateTime? PublishedAt);

public sealed record CreateMasterChecklistTemplateRequest(
    long AcademicSemesterId,
    string TrackCode,
    string Code,
    string Name,
    long LeadDepartmentId,
    IReadOnlyList<MasterChecklistItemDefinition> Items);

public sealed record UpdateMasterChecklistTemplateRequest(
    string Name,
    string ConcurrencyToken,
    IReadOnlyList<MasterChecklistItemDefinition> Items);

public sealed record ChecklistItemReviewerEvaluationDto(
    long ReviewerUserId,
    string? ReviewerName,
    decimal Score,
    string? Notes,
    DateTime EvaluatedAt,
    DateTime UpdatedAt);

public sealed record ChecklistReviewerDecisionDto(
    long ReviewerUserId,
    string? ReviewerName,
    string Recommendation,
    DateTime UpdatedAt);

public sealed record ProjectChecklistItemDto(
    long Id,
    string ItemCode,
    string Section,
    string TrackScope,
    long? MajorId,
    string ConditionTag,
    string CoreQuestion,
    string Priority,
    decimal Weight,
    bool IsApplicable,
    string? NaReason,
    string? TailoredCheckpoints,
    string? TailoredEvidence,
    string? ReviewerFocusPrompt,
    string? SourceRef,
    string? AdvisoryStatus,
    string? AdvisoryNotes,
    long? AdvisoryBy,
    decimal? ReviewerScore,
    string? ReviewerNotes,
    long? ReviewerBy,
    IReadOnlyList<ChecklistItemReviewerEvaluationDto>? ReviewerEvaluations = null);

public sealed record ChecklistNormalizedScoreDto(
    decimal TotalApplicableWeight,
    decimal EarnedWeightedScore,
    decimal? NormalizedScoreOutOf10,
    string RatingBand,
    int ApplicableCount,
    int ScoredCount,
    int NaCount);

public sealed record ProjectGateChecklistDto(
    long Id,
    long ProjectId,
    long GateInstanceId,
    string GateCode,
    long? TemplateId,
    int Version,
    string Status,
    string AdvisorRecommendation,
    string ReviewerRecommendation,
    string Review3ConsensusStatus,
    long? PublishedBy,
    DateTime? PublishedAt,
    string ConcurrencyToken,
    ChecklistNormalizedScoreDto? ScoreSummary,
    IReadOnlyList<ProjectChecklistItemDto> Items,
    IReadOnlyList<ChecklistReviewerDecisionDto>? ReviewerDecisions = null);

public sealed record TailorChecklistItemPatch(
    string ItemCode,
    bool IsApplicable,
    string? NaReason,
    string? TailoredCheckpoints,
    string? TailoredEvidence,
    string? ReviewerFocusPrompt,
    string? SourceRef,
    decimal? Weight = null);

public sealed record TailorProjectChecklistRequest(
    string ConcurrencyToken,
    IReadOnlyList<TailorChecklistItemPatch> Items);

public sealed record ChecklistDiffEntryDto(
    string ItemCode,
    string Section,
    string Priority,
    bool IsApplicable,
    string? NaReason,
    bool HasTailoredCheckpoints,
    bool HasTailoredEvidence,
    bool HasReviewerFocusPrompt,
    string CoreQuestion,
    string? TailoredCheckpoints,
    string? TailoredEvidence);

public sealed record ChecklistDiffPreviewDto(
    long ChecklistId,
    int Version,
    string Status,
    int TotalItems,
    int ApplicableItems,
    int NaItems,
    int TailoredItems,
    IReadOnlyList<ChecklistDiffEntryDto> Entries);

public sealed record AdvisoryItemScoreInput(string ItemCode, string Status, string? Notes);

public sealed record SubmitAdvisoryEvaluationRequest(
    IReadOnlyList<AdvisoryItemScoreInput> Items,
    string? AdvisorRecommendation = null);

public sealed record ReviewerItemScoreInput(string ItemCode, decimal Score, string? Notes);

public sealed record SubmitReviewerEvaluationRequest(
    IReadOnlyList<ReviewerItemScoreInput> Items,
    string? ReviewerRecommendation = null);

// Pre-defense 2-step Final Lock & Mid-semester Roster Withdrawal (Spec §6.4.3 & §6.4.4)
public sealed record PreDefenseDraftItemDto(
    long DeliverableVersionId,
    long DeliverableId,
    string Title,
    int VersionNumber,
    string VersionStatus,
    bool WasRequired,
    IReadOnlyList<AIPMS.Application.Features.Deliverables.DTOs.ProjectFileDto> Files);

public sealed record MentorFinalReviewDto(
    long ReviewId,
    long ReviewerUserId,
    string ReviewerName,
    long? MajorId,
    string? MajorCode,
    string Decision,
    string? FeedbackNotes,
    DateTime? ReviewedAt,
    string ConcurrencyToken);

public sealed record EdunextReceiptDto(
    string? SubmissionUrl,
    string? ReceiptCode,
    DateTime? SubmittedAt);

public sealed record MentorFinalReviewRequest(
    string Decision, // APPROVE_MENTOR_CHECK | RETURN_TO_OPEN
    string? Notes = null,
    string? ConcurrencyToken = null);

public sealed record SaveEdunextReceiptRequest(
    string? SubmissionUrl,
    string? ReceiptCode);

public sealed record PreDefenseLockStatusDto(
    long ProjectId,
    string ProjectStatus,
    string LockWorkflowStatus,
    long? LockRequestedBy,
    DateTime? LockRequestedAt,
    long? LockedBySupervisorId,
    long? ForceLockedBy,
    string? ForceLockReason,
    string? ColdManifestSha256,
    long? FinalSubmissionId,
    long? ColdPackageId,
    string? DraftConcurrencyToken = null,
    IReadOnlyList<string>? Blockers = null,
    bool HasG3Checklist = false,
    string? LastReturnReason = null,
    DateTime? LastReturnedAt = null,
    string? DraftNotes = null,
    IReadOnlyList<PreDefenseDraftItemDto>? DraftItems = null,
    int ActiveMemberCount = 0,
    int SubmissionCycle = 0,
    string? BoxVotingStatus = null,
    IReadOnlyList<MentorFinalReviewDto>? MentorReviews = null,
    EdunextReceiptDto? EdunextReceipt = null,
    AIPMS.Application.Features.V52.ExternalPortalsDto? ExternalPortals = null);

public sealed record RequestFinalLockRequest(string? ConcurrencyToken = null);

public sealed record SupervisorFinalLockDecisionRequest(
    string Decision, // LOCK | RETURN_TO_OPEN
    string? Notes = null,
    string? ConcurrencyToken = null);

public sealed record ForceLockFinalRequest(
    string Reason,
    string? ConcurrencyToken = null);

public sealed record ReopenFinalLockRequest(
    string Reason,
    string? ConcurrencyToken = null);

public sealed record WithdrawRosterMemberRequest(
    long StudentUserId,
    string Reason,
    long? ReplacementLeaderUserId = null);

public sealed record WithdrawRosterMemberResultDto(
    long ProjectId,
    long StudentUserId,
    int WaivedGateRequirements,
    int WaivedColdChecklistItems,
    DateTime WithdrawnAt,
    long? NewLeaderUserId = null);

public sealed record ExpandStudentRequirementsResultDto(
    long ProjectId,
    string GateCode,
    int CreatedRequirementCount,
    int ActiveStudentCount);
