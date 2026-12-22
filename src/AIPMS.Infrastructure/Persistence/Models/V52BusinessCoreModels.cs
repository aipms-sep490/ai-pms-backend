namespace AIPMS.Infrastructure.Persistence.Models;

public sealed class ExternalPortalConfig
{
    public long Id { get; set; }
    public long OrganizationId { get; set; }
    public long AcademicSemesterId { get; set; }
    public long? DepartmentId { get; set; }
    public long? MajorId { get; set; }
    public string PortalType { get; set; } = ""; // FLM | EDUNEXT | FAP
    public string Url { get; set; } = "";
    public string? Label { get; set; }
    public long UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}

public sealed class ProjectGateReviewSession
{
    public long Id { get; set; }
    public long GateInstanceId { get; set; }
    public string Mode { get; set; } = "ONLINE"; // ONLINE | OFFLINE
    public DateTime ScheduledStartAt { get; set; }
    public DateTime ScheduledEndAt { get; set; }
    public long? RoomId { get; set; }
    public string? RoomCode { get; set; }
    public string? MeetingUrl { get; set; }
    public string Status { get; set; } = "DRAFT"; // DRAFT | PUBLISHED | CANCELLED
    public DateTime? PublishedAt { get; set; }
    public long? PublishedBy { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}

public sealed class FinalSubmissionDraftReview
{
    public long Id { get; set; }
    public long DraftId { get; set; }
    public int SubmissionCycle { get; set; }
    public long SupervisorAssignmentId { get; set; }
    public long ReviewerUserId { get; set; }
    public long? MajorId { get; set; }
    public string Decision { get; set; } = "PENDING"; // PENDING | APPROVED | RETURNED
    public string? FeedbackNotes { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}

public sealed class LecturerAvailabilityBlock
{
    public long Id { get; set; }
    public long LecturerUserId { get; set; }
    public long AcademicSemesterId { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class DefenseCouncilPlan
{
    public long Id { get; set; }
    public long AcademicSemesterId { get; set; }
    public long LeadDepartmentId { get; set; }
    public string DefenseRound { get; set; } = "MAIN"; // MAIN | SECOND_DEFENSE
    public int VersionNumber { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public string Status { get; set; } = "DRAFT"; // DRAFT | HAS_CONFLICTS | CONFLICT_FREE | EXPORTED
    public int MinutesPerProject { get; set; } = 45;
    public int RoomSwitchBufferMinutes { get; set; } = 15;
    public bool AllowEarlyDraft { get; set; }
    public string? WorkingWindowsJson { get; set; }
    public int SourceDataVersion { get; set; } = 1;
    public DateTime? LastValidatedAt { get; set; }
    public int? LastValidatedSourceVersion { get; set; }
    public long CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public ICollection<DefenseCouncilPlanNomination> Nominations { get; set; } = [];
    public ICollection<DefenseCouncilPlanRoom> PlanRooms { get; set; } = [];
    public ICollection<DefenseCouncilProposal> Proposals { get; set; } = [];
    public ICollection<DefenseCouncilExportVersion> ExportVersions { get; set; } = [];
}

public sealed class DefenseCouncilPlanNomination
{
    public long Id { get; set; }
    public long PlanId { get; set; }
    public long LecturerUserId { get; set; }
    public long DepartmentId { get; set; }
    public long? MajorId { get; set; }
    public string AllowedRolesCsv { get; set; } = "CHAIR,SECRETARY,MEMBER";
    public int? MaxCouncils { get; set; }
    public string Status { get; set; } = "ACTIVE"; // ACTIVE | WITHDRAWAL_REQUESTED | WITHDRAWN
    public string? WithdrawalReason { get; set; }
    public long NominatedBy { get; set; }
    public DateTime NominatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class DefenseCouncilPlanRoom
{
    public long Id { get; set; }
    public long PlanId { get; set; }
    public long RoomId { get; set; }
    public long AddedBy { get; set; }
    public DateTime AddedAt { get; set; }
}

public sealed class SecondDefenseRegistration
{
    public long Id { get; set; }
    public long AcademicSemesterId { get; set; }
    public long ProjectId { get; set; }
    public string RegistrationStatus { get; set; } = "PENDING"; // PENDING | CONFIRMED | REJECTED
    public DateOnly? FirstDefenseActualDate { get; set; }
    public int? FirstCouncilMemberCount { get; set; }
    public string? SchoolReferenceCode { get; set; }
    public DateOnly? SchoolDeadlineDate { get; set; }
    public string? Reason { get; set; }
    public long? ConfirmedBy { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public long CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}

public sealed class DefenseCouncilExportVersion
{
    public long Id { get; set; }
    public long PlanId { get; set; }
    public long AcademicSemesterId { get; set; }
    public long LeadDepartmentId { get; set; }
    public string DefenseRound { get; set; } = "MAIN";
    public int ExportVersion { get; set; }
    public string FileName { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public byte[] FileContent { get; set; } = [];
    public string SnapshotJson { get; set; } = "{}";
    public int CouncilCount { get; set; }
    public int ProjectCount { get; set; }
    public int SourceDataVersion { get; set; }
    public bool HasPostExportWarning { get; set; }
    public string? PostExportWarningNote { get; set; }
    public long ExportedBy { get; set; }
    public DateTime ExportedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

public sealed class CouncilProposalIdempotencyKey
{
    public long Id { get; set; }
    public long ActorUserId { get; set; }
    public string Operation { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public int ResponseStatus { get; set; }
    public string ResponseJson { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public sealed class DefenseCouncilProposal
{
    public long Id { get; set; }
    public long? PlanId { get; set; }
    public long AcademicSemesterId { get; set; }
    public long LeadDepartmentId { get; set; }
    public string CouncilCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string DefenseRound { get; set; } = "MAIN"; // MAIN | SECOND_DEFENSE
    public DateTime? ScheduledStartAt { get; set; }
    public DateTime? ScheduledEndAt { get; set; }
    public long? RoomId { get; set; }
    public string? RoomCode { get; set; }
    public string Status { get; set; } = "DRAFT"; // DRAFT | CONFLICT_FREE | HAS_CONFLICTS | EXPORTED
    public bool IsLocked { get; set; }
    public long? LockedBy { get; set; }
    public DateTime? LockedAt { get; set; }
    public string? LockReason { get; set; }
    public long CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public ICollection<DefenseCouncilProposalMember> Members { get; set; } = [];
    public ICollection<DefenseCouncilProposalProject> Projects { get; set; } = [];
}

public sealed class DefenseCouncilProposalMember
{
    public long Id { get; set; }
    public long ProposalId { get; set; }
    public long LecturerUserId { get; set; }
    public long DepartmentId { get; set; }
    public long? MajorId { get; set; }
    public string RoleCode { get; set; } = "MEMBER"; // CHAIR | SECRETARY | MEMBER
    public long NominatedBy { get; set; }
    public DateTime NominatedAt { get; set; }
}

public sealed class DefenseCouncilProposalProject
{
    public long Id { get; set; }
    public long ProposalId { get; set; }
    public long ProjectId { get; set; }
    public long? AcademicSemesterId { get; set; }
    public string? DefenseRound { get; set; }
    public int SlotOrder { get; set; } = 1;
    public DateTime? SlotStartAt { get; set; }
    public DateTime? SlotEndAt { get; set; }
    public long AssignedBy { get; set; }
    public DateTime AssignedAt { get; set; }
}
