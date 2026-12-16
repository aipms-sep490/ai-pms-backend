using System;
using System.Collections.Generic;
using AIPMS.Application.Features.Disciplines.DTOs;

namespace AIPMS.Application.Features.DocumentAnnotations;

public sealed record AnnotationRectDto(double X, double Y, double W, double H);

public sealed record DocumentAnnotationReplyDto(
    long Id,
    long AnnotationId,
    long AuthorUserId,
    string AuthorName,
    string Body,
    DateTime CreatedAt);

public sealed record DocumentAnnotationDto(
    long Id,
    long ProjectId,
    string TargetType,
    long TargetId,
    string? GateCode,
    int FileVersion,
    string FileSha256,
    long? TargetMajorId,
    long AuthorUserId,
    string AuthorName,
    string AuthorRole,
    int PageNumber,
    string AnchorType,
    IReadOnlyList<AnnotationRectDto> Rects,
    string? QuoteText,
    string Severity,
    long? RubricCriterionId,
    string CommentBody,
    string Visibility,
    string Status,
    string? ResolutionNote,
    long? ResolvedBy,
    string? ResolvedByName,
    DateTime? ResolvedAt,
    long? VerifiedBy,
    string? VerifiedByName,
    DateTime? VerifiedAt,
    long? LinkedTaskId,
    DateTime? PublishedAt,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string ConcurrencyToken,
    IReadOnlyList<DocumentAnnotationReplyDto> Replies);

public sealed record DocumentAnnotationListDto(
    int DraftCount,
    int OpenCount,
    int ResolvedCount,
    int VerifiedCount,
    int ReopenedCount,
    IReadOnlyList<DocumentAnnotationDto> Items,
    long? BoundMilestoneId = null,
    string? BoundMilestoneTitle = null);

public sealed record CreateDocumentAnnotationRequest(
    string TargetType,
    long TargetId,
    int FileVersion,
    int PageNumber,
    string AnchorType,
    IReadOnlyList<AnnotationRectDto> Rects,
    string CommentBody,
    string? QuoteText = null,
    string Severity = "MUST_FIX",
    string? GateCode = null,
    long? RubricCriterionId = null);

public sealed record PublishAnnotationBatchRequest(
    string TargetType,
    long TargetId,
    int FileVersion,
    bool AutoCreateActionItems = false);

public sealed record PublishAnnotationBatchResultDto(
    int PublishedCount,
    int CreatedActionItemsCount,
    IReadOnlyList<DocumentAnnotationDto> Items);

public sealed record UpdateDocumentAnnotationRequest(
    string ConcurrencyToken,
    string? CommentBody = null,
    string? Severity = null,
    string? QuoteText = null,
    IReadOnlyList<AnnotationRectDto>? Rects = null,
    string? Status = null,
    string? ResolutionNote = null);

public sealed record AddAnnotationReplyRequest(string Body);

public sealed record ConvertAnnotationToTaskRequest(
    long MilestoneId,
    string? Title = null,
    IReadOnlyList<long>? AssigneeUserIds = null,
    string? Priority = null,
    DateTime? DueAt = null,
    bool PinWeeklyFocus = true,
    IReadOnlyList<TaskDisciplineInput>? Disciplines = null,
    IReadOnlyList<string>? Labels = null,
    string? TaskCategory = null,
    DateTime? StartAt = null);

public sealed record ConvertAnnotationToTaskResultDto(
    long AnnotationId,
    long TaskId,
    string TaskCode,
    bool PinnedToWeeklyFocus,
    DocumentAnnotationDto Annotation);

public sealed record RevisionChecklistDto(
    string TargetType,
    long TargetId,
    int PreviousVersion,
    int TotalItems,
    int ResolvedOrVerifiedCount,
    int VerifiedCount,
    IReadOnlyList<DocumentAnnotationDto> Items);

public sealed record DocumentAnnotationTargetSummaryDto(
    string TargetType,
    long TargetId,
    int FileVersion,
    string? DisplayName,
    int TotalCount,
    int DraftCount,
    int OpenCount,
    int MustFixOpenCount,
    int ResolvedCount,
    int VerifiedCount,
    long? FirstOpenAnnotationId,
    long? FirstAnnotationId);

public sealed record DocumentAnnotationSummaryDto(
    IReadOnlyList<DocumentAnnotationTargetSummaryDto> Targets,
    IReadOnlyList<DocumentAnnotationDto> Items);
