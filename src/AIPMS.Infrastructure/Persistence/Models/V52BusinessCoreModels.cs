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

public sealed class DefenseCouncilProposal
{
    public long Id { get; set; }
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
    public int SlotOrder { get; set; } = 1;
    public DateTime? SlotStartAt { get; set; }
    public DateTime? SlotEndAt { get; set; }
    public long AssignedBy { get; set; }
    public DateTime AssignedAt { get; set; }
}
