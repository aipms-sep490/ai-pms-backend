namespace AIPMS.Application.Features.V52;

public sealed record ExternalResultDto(
    long ProjectId,
    string Provider,
    string ConnectionStatus,
    string FapPortalUrl,
    DateTime? LastSyncedAt,
    string Message);

public sealed record ExternalPortalsDto(
    string FlmUrl,
    string EduNextUrl,
    string FapUrl,
    string? FlmLabel = null,
    string? EduNextLabel = null,
    string? FapLabel = null);

public sealed record UpsertExternalPortalRequest(
    long AcademicSemesterId,
    long? DepartmentId,
    long? MajorId,
    string PortalType,
    string Url,
    string? Label = null,
    string? ConcurrencyToken = null);

public sealed record ExternalPortalConfigDto(
    long Id,
    long OrganizationId,
    long AcademicSemesterId,
    long? DepartmentId,
    long? MajorId,
    string PortalType,
    string Url,
    string? Label,
    long UpdatedBy,
    DateTime UpdatedAt,
    string ConcurrencyToken);

public sealed record CompleteDefenseRequest(string? Reason = null);

public sealed record CompleteDefenseResultDto(
    long ProjectId,
    string PreviousStatus,
    string NewStatus,
    DateTime CompletedAt,
    string? Reason);

public sealed record BatchCompleteDefenseResultDto(
    long ProjectPeriodId,
    int CompletedCount,
    int SkippedCount,
    IReadOnlyList<long> CompletedProjectIds);

public sealed record UpdateDefenseEligibilityRequest(
    string Eligibility,
    string? Note = null);

public sealed record DefenseEligibilityDto(
    long ProjectId,
    string DefenseEligibility,
    string? DefenseEligibilityNote,
    DateTime? DefenseEligibilityUpdatedAt);

public sealed record ReferenceRubricCriterionDto(
    long Id,
    string Name,
    string? Description,
    decimal WeightPercent,
    decimal MaxScore,
    int SortOrder);

public sealed record ReferenceRubricDto(
    long Id,
    string Name,
    string? Description,
    long DepartmentId,
    long? MajorId,
    string Status,
    IReadOnlyList<ReferenceRubricCriterionDto> Criteria);

public sealed record AssignOrphanStudentRequest(long StudentUserId, string Reason);

public sealed record AssignOrphanStudentResultDto(long TeamId, long StudentUserId, int ActiveMemberCount, DateTime AssignedAt);
