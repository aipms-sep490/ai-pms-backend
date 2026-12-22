using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Generated;

public partial class AipmsDbContext
{
    public virtual DbSet<ExternalPortalConfig> ExternalPortalConfigs { get; set; } = null!;
    public virtual DbSet<ProjectGateReviewSession> ProjectGateReviewSessions { get; set; } = null!;
    public virtual DbSet<FinalSubmissionDraftReview> FinalSubmissionDraftReviews { get; set; } = null!;
    public virtual DbSet<LecturerAvailabilityBlock> LecturerAvailabilityBlocks { get; set; } = null!;
    public virtual DbSet<DefenseCouncilPlan> DefenseCouncilPlans { get; set; } = null!;
    public virtual DbSet<DefenseCouncilPlanNomination> DefenseCouncilPlanNominations { get; set; } = null!;
    public virtual DbSet<DefenseCouncilPlanRoom> DefenseCouncilPlanRooms { get; set; } = null!;
    public virtual DbSet<SecondDefenseRegistration> SecondDefenseRegistrations { get; set; } = null!;
    public virtual DbSet<DefenseCouncilExportVersion> DefenseCouncilExportVersions { get; set; } = null!;
    public virtual DbSet<CouncilProposalIdempotencyKey> CouncilProposalIdempotencyKeys { get; set; } = null!;
    public virtual DbSet<DefenseCouncilProposal> DefenseCouncilProposals { get; set; } = null!;
    public virtual DbSet<DefenseCouncilProposalMember> DefenseCouncilProposalMembers { get; set; } = null!;
    public virtual DbSet<DefenseCouncilProposalProject> DefenseCouncilProposalProjects { get; set; } = null!;

    private static void ConfigureV52BusinessCore(ModelBuilder b)
    {
        b.Entity<Project>(e =>
        {
            e.Property(x => x.DefenseEligibility).HasColumnName("defense_eligibility").HasMaxLength(24).HasDefaultValue("PENDING");
            e.Property(x => x.DefenseEligibilityNote).HasColumnName("defense_eligibility_note").HasMaxLength(500);
            e.Property(x => x.DefenseEligibilityUpdatedAt).HasColumnName("defense_eligibility_updated_at").HasPrecision(0);
        });

        b.Entity<FinalSubmissionDraft>(e =>
        {
            e.Property(x => x.SubmissionCycle).HasColumnName("submission_cycle").HasDefaultValue(0);
        });

        b.Entity<FinalSubmission>(e =>
        {
            e.Property(x => x.EdunextSubmissionUrl).HasColumnName("edunext_submission_url").HasMaxLength(500);
            e.Property(x => x.EdunextReceiptCode).HasColumnName("edunext_receipt_code").HasMaxLength(120);
            e.Property(x => x.EdunextSubmittedAt).HasColumnName("edunext_submitted_at").HasPrecision(0);
        });

        b.Entity<ProjectActionItem>(e =>
        {
            e.Property(x => x.MeetingActionItemId).HasColumnName("meeting_action_item_id");
        });

        b.Entity<PeerRound>(e =>
        {
            e.Property(x => x.Status).HasMaxLength(30).IsUnicode(false);
            e.Property(x => x.TriggerStage).HasMaxLength(32).HasDefaultValue("MILESTONE_4");
            e.Property(x => x.VotingMode).HasMaxLength(32).HasDefaultValue("BOX_CONSTANT_SUM_100");
            e.Property(x => x.OverrideCloseReason).HasMaxLength(500);
        });

        b.Entity<PeerRoundMember>(e =>
        {
            e.Property(x => x.IsWaived).HasDefaultValue(false);
        });

        b.Entity<PeerSubmissionItem>(e =>
        {
            e.Property(x => x.IsChampionVote).HasDefaultValue(false);
        });

        b.Entity<ExternalPortalConfig>(e =>
        {
            e.ToTable("external_portal_configs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrganizationId).HasColumnName("organization_id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.DepartmentId).HasColumnName("department_id");
            e.Property(x => x.MajorId).HasColumnName("major_id");
            e.Property(x => x.PortalType).HasColumnName("portal_type").HasMaxLength(24);
            e.Property(x => x.Url).HasColumnName("url").HasMaxLength(500);
            e.Property(x => x.Label).HasColumnName("label").HasMaxLength(200);
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
        });

        b.Entity<ProjectGateReviewSession>(e =>
        {
            e.ToTable("project_gate_review_sessions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.GateInstanceId).HasColumnName("gate_instance_id");
            e.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16);
            e.Property(x => x.ScheduledStartAt).HasColumnName("scheduled_start_at").HasPrecision(0);
            e.Property(x => x.ScheduledEndAt).HasColumnName("scheduled_end_at").HasPrecision(0);
            e.Property(x => x.RoomId).HasColumnName("room_id");
            e.Property(x => x.RoomCode).HasColumnName("room_code").HasMaxLength(80);
            e.Property(x => x.MeetingUrl).HasColumnName("meeting_url").HasMaxLength(500);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24);
            e.Property(x => x.PublishedAt).HasColumnName("published_at").HasPrecision(0);
            e.Property(x => x.PublishedBy).HasColumnName("published_by");
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
        });

        b.Entity<FinalSubmissionDraftReview>(e =>
        {
            e.ToTable("final_submission_draft_reviews");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.DraftId).HasColumnName("draft_id");
            e.Property(x => x.SubmissionCycle).HasColumnName("submission_cycle");
            e.Property(x => x.SupervisorAssignmentId).HasColumnName("supervisor_assignment_id");
            e.Property(x => x.ReviewerUserId).HasColumnName("reviewer_user_id");
            e.Property(x => x.MajorId).HasColumnName("major_id");
            e.Property(x => x.Decision).HasColumnName("decision").HasMaxLength(24);
            e.Property(x => x.FeedbackNotes).HasColumnName("feedback_notes").HasMaxLength(2000);
            e.Property(x => x.ReviewedAt).HasColumnName("reviewed_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
        });

        b.Entity<LecturerAvailabilityBlock>(e =>
        {
            e.ToTable("lecturer_availability_blocks");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.LecturerUserId).HasColumnName("lecturer_user_id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.StartAt).HasColumnName("start_at").HasPrecision(0);
            e.Property(x => x.EndAt).HasColumnName("end_at").HasPrecision(0);
            e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(300);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
        });

        b.Entity<DefenseCouncilPlan>(e =>
        {
            e.ToTable("defense_council_plans");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.LeadDepartmentId).HasColumnName("lead_department_id");
            e.Property(x => x.DefenseRound).HasColumnName("defense_round").HasMaxLength(24);
            e.Property(x => x.VersionNumber).HasColumnName("version_number");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24);
            e.Property(x => x.MinutesPerProject).HasColumnName("minutes_per_project");
            e.Property(x => x.RoomSwitchBufferMinutes).HasColumnName("room_switch_buffer_minutes");
            e.Property(x => x.AllowEarlyDraft).HasColumnName("allow_early_draft");
            e.Property(x => x.WorkingWindowsJson).HasColumnName("working_windows_json");
            e.Property(x => x.SourceDataVersion).HasColumnName("source_data_version");
            e.Property(x => x.LastValidatedAt).HasColumnName("last_validated_at").HasPrecision(0);
            e.Property(x => x.LastValidatedSourceVersion).HasColumnName("last_validated_source_version");
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
            e.HasIndex(x => new { x.AcademicSemesterId, x.LeadDepartmentId, x.DefenseRound, x.VersionNumber }).IsUnique();
            e.HasMany(x => x.Nominations).WithOne().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(x => x.PlanRooms).WithOne().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(x => x.Proposals).WithOne().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(x => x.ExportVersions).WithOne().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<DefenseCouncilPlanNomination>(e =>
        {
            e.ToTable("defense_council_plan_nominations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PlanId).HasColumnName("plan_id");
            e.Property(x => x.LecturerUserId).HasColumnName("lecturer_user_id");
            e.Property(x => x.DepartmentId).HasColumnName("department_id");
            e.Property(x => x.MajorId).HasColumnName("major_id");
            e.Property(x => x.AllowedRolesCsv).HasColumnName("allowed_roles_csv").HasMaxLength(64);
            e.Property(x => x.MaxCouncils).HasColumnName("max_councils");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24);
            e.Property(x => x.WithdrawalReason).HasColumnName("withdrawal_reason").HasMaxLength(500);
            e.Property(x => x.NominatedBy).HasColumnName("nominated_by");
            e.Property(x => x.NominatedAt).HasColumnName("nominated_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.HasIndex(x => new { x.PlanId, x.LecturerUserId }).IsUnique();
        });

        b.Entity<DefenseCouncilPlanRoom>(e =>
        {
            e.ToTable("defense_council_plan_rooms");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PlanId).HasColumnName("plan_id");
            e.Property(x => x.RoomId).HasColumnName("room_id");
            e.Property(x => x.AddedBy).HasColumnName("added_by");
            e.Property(x => x.AddedAt).HasColumnName("added_at").HasPrecision(0);
            e.HasIndex(x => new { x.PlanId, x.RoomId }).IsUnique();
        });

        b.Entity<SecondDefenseRegistration>(e =>
        {
            e.ToTable("second_defense_registrations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.RegistrationStatus).HasColumnName("registration_status").HasMaxLength(24);
            e.Property(x => x.FirstDefenseActualDate).HasColumnName("first_defense_actual_date");
            e.Property(x => x.FirstCouncilMemberCount).HasColumnName("first_council_member_count");
            e.Property(x => x.SchoolReferenceCode).HasColumnName("school_reference_code").HasMaxLength(120);
            e.Property(x => x.SchoolDeadlineDate).HasColumnName("school_deadline_date");
            e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(500);
            e.Property(x => x.ConfirmedBy).HasColumnName("confirmed_by");
            e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at").HasPrecision(0);
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
            e.HasIndex(x => new { x.AcademicSemesterId, x.ProjectId }).IsUnique();
        });

        b.Entity<DefenseCouncilExportVersion>(e =>
        {
            e.ToTable("defense_council_export_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PlanId).HasColumnName("plan_id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.LeadDepartmentId).HasColumnName("lead_department_id");
            e.Property(x => x.DefenseRound).HasColumnName("defense_round").HasMaxLength(24);
            e.Property(x => x.ExportVersion).HasColumnName("export_version");
            e.Property(x => x.FileName).HasColumnName("file_name").HasMaxLength(260);
            e.Property(x => x.ContentSha256).HasColumnName("content_sha256").HasMaxLength(64);
            e.Property(x => x.FileContent).HasColumnName("file_content");
            e.Property(x => x.SnapshotJson).HasColumnName("snapshot_json");
            e.Property(x => x.CouncilCount).HasColumnName("council_count");
            e.Property(x => x.ProjectCount).HasColumnName("project_count");
            e.Property(x => x.SourceDataVersion).HasColumnName("source_data_version");
            e.Property(x => x.HasPostExportWarning).HasColumnName("has_post_export_warning");
            e.Property(x => x.PostExportWarningNote).HasColumnName("post_export_warning_note").HasMaxLength(500);
            e.Property(x => x.ExportedBy).HasColumnName("exported_by");
            e.Property(x => x.ExportedAt).HasColumnName("exported_at").HasPrecision(0);
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            e.HasIndex(x => new { x.PlanId, x.ExportVersion }).IsUnique();
        });

        b.Entity<CouncilProposalIdempotencyKey>(e =>
        {
            e.ToTable("council_proposal_idempotency_keys");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            e.Property(x => x.Operation).HasColumnName("operation").HasMaxLength(64);
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
            e.Property(x => x.ResponseStatus).HasColumnName("response_status");
            e.Property(x => x.ResponseJson).HasColumnName("response_json");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at").HasPrecision(0);
            e.HasIndex(x => new { x.ActorUserId, x.Operation, x.IdempotencyKey }).IsUnique();
        });

        b.Entity<DefenseCouncilProposal>(e =>
        {
            e.ToTable("defense_council_proposals");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PlanId).HasColumnName("plan_id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.LeadDepartmentId).HasColumnName("lead_department_id");
            e.Property(x => x.CouncilCode).HasColumnName("council_code").HasMaxLength(60);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(200);
            e.Property(x => x.DefenseRound).HasColumnName("defense_round").HasMaxLength(24);
            e.Property(x => x.ScheduledStartAt).HasColumnName("scheduled_start_at").HasPrecision(0);
            e.Property(x => x.ScheduledEndAt).HasColumnName("scheduled_end_at").HasPrecision(0);
            e.Property(x => x.RoomId).HasColumnName("room_id");
            e.Property(x => x.RoomCode).HasColumnName("room_code").HasMaxLength(80);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24);
            e.Property(x => x.IsLocked).HasColumnName("is_locked");
            e.Property(x => x.LockedBy).HasColumnName("locked_by");
            e.Property(x => x.LockedAt).HasColumnName("locked_at").HasPrecision(0);
            e.Property(x => x.LockReason).HasColumnName("lock_reason").HasMaxLength(500);
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasPrecision(0);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasPrecision(0);
            e.Property(x => x.ConcurrencyToken).HasColumnName("concurrency_token").IsConcurrencyToken();
            e.HasMany(x => x.Members).WithOne().HasForeignKey(x => x.ProposalId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(x => x.Projects).WithOne().HasForeignKey(x => x.ProposalId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<DefenseCouncilProposalMember>(e =>
        {
            e.ToTable("defense_council_proposal_members");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ProposalId).HasColumnName("proposal_id");
            e.Property(x => x.LecturerUserId).HasColumnName("lecturer_user_id");
            e.Property(x => x.DepartmentId).HasColumnName("department_id");
            e.Property(x => x.MajorId).HasColumnName("major_id");
            e.Property(x => x.RoleCode).HasColumnName("role_code").HasMaxLength(32);
            e.Property(x => x.NominatedBy).HasColumnName("nominated_by");
            e.Property(x => x.NominatedAt).HasColumnName("nominated_at").HasPrecision(0);
            e.HasIndex(x => new { x.ProposalId, x.LecturerUserId }).IsUnique();
        });

        b.Entity<DefenseCouncilProposalProject>(e =>
        {
            e.ToTable("defense_council_proposal_projects");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ProposalId).HasColumnName("proposal_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.AcademicSemesterId).HasColumnName("academic_semester_id");
            e.Property(x => x.DefenseRound).HasColumnName("defense_round").HasMaxLength(24);
            e.Property(x => x.SlotOrder).HasColumnName("slot_order");
            e.Property(x => x.SlotStartAt).HasColumnName("slot_start_at").HasPrecision(0);
            e.Property(x => x.SlotEndAt).HasColumnName("slot_end_at").HasPrecision(0);
            e.Property(x => x.AssignedBy).HasColumnName("assigned_by");
            e.Property(x => x.AssignedAt).HasColumnName("assigned_at").HasPrecision(0);
            e.HasIndex(x => new { x.ProposalId, x.ProjectId }).IsUnique();
        });
    }
}
