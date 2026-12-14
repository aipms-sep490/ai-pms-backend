using System;
using System.Collections.Generic;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.WeeklyFocus;

namespace AIPMS.Application.Features.ProgressReports.DTOs;

public sealed record ProgressReportDto(
    long Id,
    long ProjectId,
    long SubmittedBy,
    string SubmittedByName,
    string ReportType,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Summary,
    string? CompletedWork,
    string? PlannedWork,
    string? IssuesAndRisks,
    string Status,
    DateTime? SubmittedAt,
    bool? IsLate,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? ConcurrencyToken = null,
    long? ProgressReportPeriodId = null,
    string? InProgressWork = null,
    string? Blockers = null,
    string? Risks = null,
    string? NextActions = null,
    DateTime? DueAt = null,
    int AttachmentCount = 0);

public sealed record ProgressReportDetailDto(
    long Id,
    long ProjectId,
    long SubmittedBy,
    string SubmittedByName,
    string ReportType,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Summary,
    string? CompletedWork,
    string? PlannedWork,
    string? IssuesAndRisks,
    string Status,
    DateTime? SubmittedAt,
    bool? IsLate,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<ProgressReportFeedbackDto> Feedbacks,
    string? ConcurrencyToken = null,
    long? ProgressReportPeriodId = null,
    string? InProgressWork = null,
    string? Blockers = null,
    string? Risks = null,
    string? NextActions = null,
    DateTime? DueAt = null,
    int AttachmentCount = 0,
    WeeklyFocusComparisonDto? WeeklyFocusComparison = null);

public sealed record ProgressReportFeedbackDto(
    long Id,
    long ProjectId,
    long SupervisorAssignmentId,
    long SupervisorUserId,
    string SupervisorName,
    long? ProgressReportId,
    string FeedbackText,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record CreateProgressReportRequest(
    string ReportType,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Summary,
    string? CompletedWork,
    string? PlannedWork,
    string? IssuesAndRisks,
    long? ProgressReportPeriodId = null,
    string? InProgressWork = null,
    string? Blockers = null,
    string? Risks = null,
    string? NextActions = null);

public sealed record UpdateProgressReportRequest(
    string Summary,
    string? CompletedWork,
    string? PlannedWork,
    string? IssuesAndRisks,
    string? ConcurrencyToken = null,
    long? ProgressReportPeriodId = null,
    string? InProgressWork = null,
    string? Blockers = null,
    string? Risks = null,
    string? NextActions = null);

public sealed record AddProgressReportFeedbackRequest(
    string FeedbackText);

public sealed record ProgressReportPrefillDto(
    long? ProgressReportPeriodId,
    string ReportType,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    ProgressReportSuggestedContentDto Suggested,
    IReadOnlyList<ProgressReportPrefillEvidenceDto> Evidence,
    bool InsufficientData,
    WeeklyFocusComparisonDto? WeeklyFocusComparison = null);

public sealed record ProgressReportSuggestedContentDto(
    string? CompletedWork,
    string? InProgressWork,
    string? Blockers,
    string? Risks,
    string? NextActions,
    string? Summary = null);

public sealed record ProgressReportPrefillEvidenceDto(
    string Type,
    long Id,
    string Title,
    string Status);

public sealed record ProgressReportEvidenceCandidateDto(
    long FileId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string SourceType,
    long SourceId,
    string SourceTitle,
    string? SourceStatus,
    string UploadedByName,
    DateTime CreatedAt,
    bool InReportWindow);

public sealed record ProgressReportMeetingMinutesDto(
    long MeetingId,
    string Title,
    string Status,
    DateTime StartAt,
    DateTime? EndAt,
    bool InReportWindow,
    bool IsLocked,
    string SourceLabel,
    string SuggestedFileName,
    string SummaryPreview,
    string FullMinutesText,
    long EstimatedSizeBytes,
    DateTime UpdatedAt,
    bool IncludedInBundle = false);

public sealed record ProgressReportEvidenceCandidatesResponse(
    long ReportId,
    long ProjectId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<ProgressReportEvidenceCandidateDto> Candidates,
    IReadOnlyList<ProjectFileDto> AttachedFiles,
    IReadOnlyList<ProgressReportMeetingMinutesDto>? MeetingMinutes = null);

public sealed record BundleProgressReportEvidenceRequest(
    IReadOnlyList<long> FileIds,
    string? BundleFileName = null,
    bool IncludeReportSummary = true,
    bool ReplacePreviousBundles = true,
    IReadOnlyList<long>? MeetingIds = null);

public sealed record BundleProgressReportEvidenceResultDto(
    ProjectFileDto BundleFile,
    int IncludedFileCount,
    int ReplacedPreviousCount,
    IReadOnlyList<string> Warnings);
