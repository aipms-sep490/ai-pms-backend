namespace AIPMS.Infrastructure.Persistence.Models;

public sealed class DocumentAnnotation
{
    public long Id { get; set; }
    public long ProjectId { get; set; }
    public string TargetType { get; set; } = ""; // GATE_EVIDENCE | DELIVERABLE_VERSION | PROJECT_FILE
    public long TargetId { get; set; }
    public string? GateCode { get; set; }
    public int FileVersion { get; set; } = 1;
    public string FileSha256 { get; set; } = "";
    public long? TargetMajorId { get; set; }
    public long AuthorUserId { get; set; }
    public string AuthorRole { get; set; } = "PRIMARY"; // PRIMARY | DISCIPLINE_MENTOR | STAGE_REVIEWER
    public int PageNumber { get; set; } = 1;
    public string AnchorType { get; set; } = "TEXT_HIGHLIGHT"; // TEXT_HIGHLIGHT | AREA_BOX
    public string RectsJson { get; set; } = "[]";
    public string? QuoteText { get; set; }
    public string Severity { get; set; } = "MUST_FIX"; // MUST_FIX | CLARIFY | SUGGESTION
    public long? RubricCriterionId { get; set; }
    public string CommentBody { get; set; } = "";
    public string Visibility { get; set; } = "DRAFT"; // DRAFT | PUBLISHED
    public string Status { get; set; } = "OPEN"; // OPEN | RESOLVED_BY_STUDENT | VERIFIED | REOPENED
    public string? ResolutionNote { get; set; }
    public long? ResolvedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public long? VerifiedBy { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public long? LinkedTaskId { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public ICollection<DocumentAnnotationReply> Replies { get; set; } = [];
}

public sealed class DocumentAnnotationReply
{
    public long Id { get; set; }
    public long AnnotationId { get; set; }
    public long AuthorUserId { get; set; }
    public string Body { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DocumentAnnotation Annotation { get; set; } = null!;
}

public sealed class ProjectDecision
{
    public long Id { get; set; }
    public long ProjectId { get; set; }
    public string SourceType { get; set; } = "CHAT"; // CHAT | MANUAL
    public long? SourceConversationId { get; set; }
    public long? SourceMessageId { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public long DecidedBy { get; set; }
    public DateTime DecidedAt { get; set; }
    public long? SupersededById { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class ChatMessageLink
{
    public long Id { get; set; }
    public long ConversationId { get; set; }
    public long MessageId { get; set; }
    public long ProjectId { get; set; }
    public string LinkType { get; set; } = ""; // TASK | DECISION | TASK_EVIDENCE
    public long TargetId { get; set; }
    public long? SecondaryTaskId { get; set; }
    public string? TargetLabel { get; set; }
    public long CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class SupervisorBroadcast
{
    public long Id { get; set; }
    public long LecturerUserId { get; set; }
    public string SenderRole { get; set; } = "PRIMARY"; // PRIMARY | DISCIPLINE_MENTOR
    public string Title { get; set; } = "";
    public string Instructions { get; set; } = "";
    public bool RequireAttachment { get; set; }
    public DateTime? DueAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public ICollection<SupervisorBroadcastTarget> Targets { get; set; } = [];
}

public sealed class SupervisorBroadcastTarget
{
    public long Id { get; set; }
    public long BroadcastId { get; set; }
    public long ProjectId { get; set; }
    public string Status { get; set; } = "UNREAD"; // UNREAD | ACKNOWLEDGED | SUBMITTED | VERIFIED | NEEDS_REVISION
    public long? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? ResponseNote { get; set; }
    public long? EvidenceFileId { get; set; }
    public long? LinkedTaskId { get; set; }
    public long? RespondedBy { get; set; }
    public DateTime? RespondedAt { get; set; }
    public string? ReviewerNote { get; set; }
    public long? VerifiedBy { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public DateTime? LastRemindedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public SupervisorBroadcast Broadcast { get; set; } = null!;
}

public sealed class WeeklyFocusTask
{
    public long Id { get; set; }
    public long ProjectId { get; set; }
    public long? ProgressReportPeriodId { get; set; }
    public DateOnly WeekStartDate { get; set; }
    public long TaskId { get; set; }
    public long PinnedBy { get; set; }
    public string PinnedByRole { get; set; } = "STUDENT"; // STUDENT | PRIMARY | DISCIPLINE_MENTOR
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}
