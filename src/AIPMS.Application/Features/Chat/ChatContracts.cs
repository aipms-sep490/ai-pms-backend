using System.ComponentModel.DataAnnotations;
using AIPMS.Application.Features.Disciplines.DTOs;

namespace AIPMS.Application.Features.Chat;

public sealed class ChatSettings
{
    public bool Enabled { get; set; }
    public bool RealtimeEnabled { get; set; }
    [Range(1,4000)] public int MaxMessageLength { get; set; } = 4000;
    [Range(1,60)] public int EditWindowMinutes { get; set; } = 15;
    [Range(1,60)] public int RecallWindowMinutes { get; set; } = 15;
    [Range(1,30)] public int OutboxPollSeconds { get; set; } = 5;
    [Range(1,300)] public int SendsPerMinute { get; set; } = 30;
    [Range(1,10)] public int MaxConnectionsPerUser { get; set; } = 5;
    [Range(1,1)] public int InstanceCount { get; set; } = 1;
    [Range(1,120)] public int AiSummaryTimeoutSeconds { get; set; } = 90;
}
public sealed record ChatPage<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore);
public sealed record ChatPerson(string UserId, string FullName, string? LastReadSequence = null);
public sealed record ChatConversationDto(string Id, string Kind, string Title, string Status, string? TeamId, string? ProjectId,
    string Sequence, string Version, DateTime UpdatedAt, long UnreadCount, ChatMessageDto? LastMessage, bool CanSend, DateTime? MutedUntil = null);
public sealed record ChatReply(string Id, string? Body, bool Unavailable);
public sealed record ChatMessageLinkDto(
    long Id,
    string LinkType,
    long TargetId,
    long? SecondaryTaskId,
    string? TargetLabel,
    string? LiveStatus,
    string? TargetCode);

public sealed record PromoteMessageToTaskRequest(
    string Title,
    long MilestoneId,
    string? Description = null,
    long? SprintId = null,
    IReadOnlyList<long>? AssigneeUserIds = null,
    string? Priority = null,
    DateTime? DueAt = null,
    bool PinWeeklyFocus = false,
    DateOnly? WeekStartDate = null,
    IReadOnlyList<TaskDisciplineInput>? Disciplines = null,
    IReadOnlyList<string>? Labels = null);

public sealed record PromoteMessageToDecisionRequest(
    string Title,
    string? Content = null);

public sealed record PromoteMessageToEvidenceRequest(
    string AttachmentId,
    long TaskId);

public sealed record ChatMessageDto(string Id, string ConversationId, string Sequence, string SenderId, string SenderName,
    Guid ClientMessageId, string? Body, DateTime CreatedAt, DateTime? EditedAt, DateTime? RecalledAt,
    Guid ConcurrencyToken, ChatReply? Reply, bool CanEdit, bool CanRecall,
    IReadOnlyList<ChatAttachmentDto>? Attachments = null, IReadOnlyList<ChatReactionDto>? Reactions = null,
    IReadOnlyList<ChatMessageLinkDto>? Links = null);
public sealed record ChatSendRequest(Guid ClientMessageId, string? Body, string? ReplyToMessageId = null, IReadOnlyList<string>? AttachmentIds = null);
public sealed record ChatEditRequest(string Body, Guid ConcurrencyToken);
public sealed record ChatRecallRequest(Guid ConcurrencyToken);
public sealed record ChatDirectRequest(string RecipientUserId);
public sealed record ChatReadRequest(string MessageId);
public sealed record ChatEvent(Guid EventId, string ConversationId, string Version, int SchemaVersion = 1, bool ShouldNotify = false);
public sealed record ChatDispatch(long Id, Guid Lease, ChatEvent Event, string EventType, long? MessageId = null);
public sealed record ChatAttachmentDto(string Id, string FileName, string ContentType, long SizeBytes, string Sha256);
public sealed record ChatReactionDto(string Emoji, int Count, bool ReactedByMe);
public sealed record ChatReactionRequest(string Emoji);
public sealed record ChatMuteRequest(DateTimeOffset? MutedUntil);
public sealed record ChatAiSummaryRequest(int MessageCount = 40);
public sealed record ChatAiActionItem(string Title, string? OwnerName = null, DateTime? DueAt = null, string? SourceMessageId = null);
public sealed record ChatAiSuggestedMeeting(string Title, string? Description = null, string? SuggestedTimeNote = null, string? SourceMessageId = null);
public sealed record ChatAiSummaryDto(string ConversationId, string Summary, IReadOnlyList<string> Decisions,
    IReadOnlyList<string> OpenQuestions, IReadOnlyList<ChatAiActionItem> ActionItems, DateTime GeneratedAt,
    string GenerationStatus, IReadOnlyList<string>? Blockers = null, IReadOnlyList<string>? SmartReplies = null,
    ChatAiSuggestedMeeting? SuggestedMeeting = null);
public sealed record ChatAiAssistRequest(string Mode, string? Query = null, string? DraftText = null, string? Tone = null, int MessageCount = 30);
public sealed record ChatAiReferenceDto(string MessageId, string SenderName, string Excerpt);
public sealed record ChatAiAssistDto(string ConversationId, string Mode, string Answer, IReadOnlyList<string> Suggestions,
    IReadOnlyList<ChatAiReferenceDto> References, DateTime GeneratedAt, string GenerationStatus);
