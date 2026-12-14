using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Generated;

public partial class AipmsDbContext
{
    public virtual DbSet<DocumentAnnotation> DocumentAnnotations { get; set; } = null!;
    public virtual DbSet<DocumentAnnotationReply> DocumentAnnotationReplies { get; set; } = null!;
    public virtual DbSet<ProjectDecision> ProjectDecisions { get; set; } = null!;
    public virtual DbSet<ChatMessageLink> ChatMessageLinks { get; set; } = null!;
    public virtual DbSet<SupervisorBroadcast> SupervisorBroadcasts { get; set; } = null!;
    public virtual DbSet<SupervisorBroadcastTarget> SupervisorBroadcastTargets { get; set; } = null!;
    public virtual DbSet<WeeklyFocusTask> WeeklyFocusTasks { get; set; } = null!;

    private static void ConfigureV53SeamlessExecution(ModelBuilder b)
    {
        b.Entity<ProgressReport>(e =>
        {
            e.Property(x => x.WeeklyFocusSnapshotJson).HasColumnName("weekly_focus_snapshot_json");
        });

        b.Entity<ProjectActionItem>(e =>
        {
            e.Property(x => x.DocumentAnnotationId).HasColumnName("document_annotation_id");
            e.Property(x => x.BroadcastTargetId).HasColumnName("broadcast_target_id");
        });

        b.Entity<DocumentAnnotation>(e =>
        {
            e.ToTable("document_annotations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.TargetType).HasColumnName("target_type").HasMaxLength(32);
            e.Property(x => x.TargetId).HasColumnName("target_id");
            e.Property(x => x.GateCode).HasColumnName("gate_code").HasMaxLength(20);
            e.Property(x => x.FileVersion).HasColumnName("file_version").HasDefaultValue(1);
            e.Property(x => x.FileSha256).HasColumnName("file_sha256").HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.TargetMajorId).HasColumnName("target_major_id");
            e.Property(x => x.AuthorUserId).HasColumnName("author_user_id");
            e.Property(x => x.AuthorRole).HasColumnName("author_role").HasMaxLength(24);
            e.Property(x => x.PageNumber).HasColumnName("page_number");
            e.Property(x => x.AnchorType).HasColumnName("anchor_type").HasMaxLength(24);
            e.Property(x => x.RectsJson).HasColumnName("rects_json");
            e.Property(x => x.QuoteText).HasColumnName("quote_text").HasMaxLength(1000);
            e.Property(x => x.Severity).HasColumnName("severity").HasMaxLength(20).HasDefaultValue("MUST_FIX");
            e.Property(x => x.RubricCriterionId).HasColumnName("rubric_criterion_id");
            e.Property(x => x.CommentBody).HasColumnName("comment_body").HasMaxLength(2000);
            e.Property(x => x.Visibility).HasColumnName("visibility").HasMaxLength(20).HasDefaultValue("DRAFT");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24).HasDefaultValue("OPEN");
            e.Property(x => x.ResolutionNote).HasColumnName("resolution_note").HasMaxLength(1000);
            e.Property(x => x.ResolvedBy).HasColumnName("resolved_by");
            e.Property(x => x.ResolvedAt).HasColumnName("resolved_at").HasPrecision(0);
            e.Property(x => x.VerifiedBy).HasColumnName("verified_by");
            e.Property(x => x.VerifiedAt).HasColumnName("verified_at").HasPrecision(0);
            e.Property(x => x.LinkedTaskId).HasColumnName("linked_task_id");
            e.Property(x => x.PublishedAt).HasColumnName("published_at").HasPrecision(0);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
            e.HasIndex(x => new { x.ProjectId, x.TargetType, x.TargetId, x.FileVersion, x.Visibility });
            e.HasIndex(x => new { x.ProjectId, x.Visibility, x.Status });
            e.HasMany(x => x.Replies).WithOne(r => r.Annotation).HasForeignKey(r => r.AnnotationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DocumentAnnotationReply>(e =>
        {
            e.ToTable("document_annotation_replies");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AnnotationId).HasColumnName("annotation_id");
            e.Property(x => x.AuthorUserId).HasColumnName("author_user_id");
            e.Property(x => x.Body).HasColumnName("body").HasMaxLength(2000);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.HasIndex(x => new { x.AnnotationId, x.CreatedAt });
        });

        b.Entity<ProjectDecision>(e =>
        {
            e.ToTable("project_decisions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.SourceType).HasColumnName("source_type").HasMaxLength(24).HasDefaultValue("CHAT");
            e.Property(x => x.SourceConversationId).HasColumnName("source_conversation_id");
            e.Property(x => x.SourceMessageId).HasColumnName("source_message_id");
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(300);
            e.Property(x => x.Content).HasColumnName("content").HasMaxLength(4000);
            e.Property(x => x.DecidedBy).HasColumnName("decided_by");
            e.Property(x => x.DecidedAt).HasColumnName("decided_at").HasPrecision(0);
            e.Property(x => x.SupersededById).HasColumnName("superseded_by_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.HasIndex(x => new { x.ProjectId, x.DecidedAt });
        });

        b.Entity<ChatMessageLink>(e =>
        {
            e.ToTable("chat_message_links");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ConversationId).HasColumnName("conversation_id");
            e.Property(x => x.MessageId).HasColumnName("message_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.LinkType).HasColumnName("link_type").HasMaxLength(24);
            e.Property(x => x.TargetId).HasColumnName("target_id");
            e.Property(x => x.SecondaryTaskId).HasColumnName("secondary_task_id");
            e.Property(x => x.TargetLabel).HasColumnName("target_label").HasMaxLength(300);
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.HasIndex(x => new { x.MessageId, x.LinkType, x.TargetId }).IsUnique();
            e.HasIndex(x => new { x.ConversationId, x.MessageId });
            e.HasIndex(x => new { x.LinkType, x.TargetId });
        });

        b.Entity<SupervisorBroadcast>(e =>
        {
            e.ToTable("supervisor_broadcasts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.LecturerUserId).HasColumnName("lecturer_user_id");
            e.Property(x => x.SenderRole).HasColumnName("sender_role").HasMaxLength(24);
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(250);
            e.Property(x => x.Instructions).HasColumnName("instructions").HasMaxLength(3000);
            e.Property(x => x.RequireAttachment).HasColumnName("require_attachment").HasDefaultValue(false);
            e.Property(x => x.DueAt).HasColumnName("due_at").HasPrecision(0);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.HasIndex(x => new { x.LecturerUserId, x.CreatedAt });
            e.HasMany(x => x.Targets).WithOne(t => t.Broadcast).HasForeignKey(t => t.BroadcastId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SupervisorBroadcastTarget>(e =>
        {
            e.ToTable("supervisor_broadcast_targets");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.BroadcastId).HasColumnName("broadcast_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24).HasDefaultValue("UNREAD");
            e.Property(x => x.AcknowledgedBy).HasColumnName("acknowledged_by");
            e.Property(x => x.AcknowledgedAt).HasColumnName("acknowledged_at").HasPrecision(0);
            e.Property(x => x.ResponseNote).HasColumnName("response_note").HasMaxLength(2000);
            e.Property(x => x.EvidenceFileId).HasColumnName("evidence_file_id");
            e.Property(x => x.LinkedTaskId).HasColumnName("linked_task_id");
            e.Property(x => x.RespondedBy).HasColumnName("responded_by");
            e.Property(x => x.RespondedAt).HasColumnName("responded_at").HasPrecision(0);
            e.Property(x => x.ReviewerNote).HasColumnName("reviewer_note").HasMaxLength(1000);
            e.Property(x => x.VerifiedBy).HasColumnName("verified_by");
            e.Property(x => x.VerifiedAt).HasColumnName("verified_at").HasPrecision(0);
            e.Property(x => x.LastRemindedAt).HasColumnName("last_reminded_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
            e.HasIndex(x => new { x.BroadcastId, x.ProjectId }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.Status });
            e.HasIndex(x => new { x.BroadcastId, x.Status });
        });

        b.Entity<WeeklyFocusTask>(e =>
        {
            e.ToTable("weekly_focus_tasks");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.ProgressReportPeriodId).HasColumnName("progress_report_period_id");
            e.Property(x => x.WeekStartDate).HasColumnName("week_start_date");
            e.Property(x => x.TaskId).HasColumnName("task_id");
            e.Property(x => x.PinnedBy).HasColumnName("pinned_by");
            e.Property(x => x.PinnedByRole).HasColumnName("pinned_by_role").HasMaxLength(24);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(500);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.HasIndex(x => new { x.ProjectId, x.WeekStartDate, x.TaskId }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.WeekStartDate });
            e.HasIndex(x => x.ProgressReportPeriodId);
        });
    }
}
