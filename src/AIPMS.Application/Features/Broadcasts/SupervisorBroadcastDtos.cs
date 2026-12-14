using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.Broadcasts;

public sealed record CreateSupervisorBroadcastRequest(
    IReadOnlyList<long> ProjectIds,
    string Title,
    string Instructions,
    bool RequireAttachment = false,
    DateTime? DueAt = null);

public sealed record VerifyBroadcastTargetRequest(
    string Decision, // VERIFIED | NEEDS_REVISION
    string? Note,
    string ConcurrencyToken);

public sealed record AcknowledgeBroadcastRequest(
    bool CreateTask = false,
    bool PinWeeklyFocus = false,
    long? MilestoneId = null);

public sealed record RespondBroadcastRequest(
    string ResponseNote,
    long? EvidenceFileId,
    string ConcurrencyToken);

public sealed record SupervisorBroadcastTargetDto(
    long Id,
    long BroadcastId,
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string TeamName,
    string Status,
    long? AcknowledgedBy,
    DateTime? AcknowledgedAt,
    string? ResponseNote,
    long? EvidenceFileId,
    string? EvidenceFileName,
    long? LinkedTaskId,
    long? RespondedBy,
    string? RespondedByName,
    DateTime? RespondedAt,
    string? ReviewerNote,
    long? VerifiedBy,
    DateTime? VerifiedAt,
    DateTime? LastRemindedAt,
    string ConcurrencyToken);

public sealed record SupervisorBroadcastDto(
    long Id,
    long LecturerUserId,
    string LecturerName,
    string SenderRole,
    string Title,
    string Instructions,
    bool RequireAttachment,
    DateTime? DueAt,
    DateTime CreatedAt,
    int TotalTargets,
    int UnreadCount,
    int AcknowledgedCount,
    int SubmittedCount,
    int VerifiedCount,
    int NeedsRevisionCount,
    int OverdueCount,
    IReadOnlyList<SupervisorBroadcastTargetDto> Targets);

public sealed record ProjectBroadcastItemDto(
    long TargetId,
    long BroadcastId,
    long ProjectId,
    long LecturerUserId,
    string LecturerName,
    string SenderRole,
    string Title,
    string Instructions,
    bool RequireAttachment,
    DateTime? DueAt,
    DateTime CreatedAt,
    string Status,
    string? ResponseNote,
    long? EvidenceFileId,
    string? EvidenceFileName,
    long? LinkedTaskId,
    string? ReviewerNote,
    DateTime? AcknowledgedAt,
    DateTime? RespondedAt,
    DateTime? VerifiedAt,
    string ConcurrencyToken);
