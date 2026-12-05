namespace AIPMS.Application.Features.Supervisors.Models;

public sealed record SupervisorCandidateProject(long Id, long AcademicSemesterId,
    string Status, bool HasActiveSemester, bool HasActiveAssignment,
    IReadOnlyList<long> DepartmentIds, IReadOnlyList<long>? RequiredMajorIds = null,
    IReadOnlyList<SupervisorMajorScope>? MajorScopes = null, IReadOnlyList<long>? OccupiedMentorMajors = null,
    IReadOnlyList<long>? PrimaryCoveredMajorIds = null);

public sealed record SupervisorMajorScope(long Id, long DepartmentId, string Code, string Name);

public sealed record SupervisorSelectionPolicy(long PeriodId, int? MaxProjectsPerSupervisor,
    int SupervisorInvitationExpiryDays = 7, int MaxPendingSupervisorRequestsPerSlot = 2);

public sealed record SupervisorCandidateSearch(long ProjectId, long AcademicSemesterId,
    IReadOnlyList<long> DepartmentIds, int SemesterLimit, string? Search,
    string? Expertise, int Page, int PageSize, string AssignmentType = "PRIMARY", long? MajorId = null,
    long? ExcludedProfileId = null, IReadOnlyList<long>? RankingMajorIds = null,
    IReadOnlyList<long>? ProfileIds = null);

public sealed record SupervisorCandidateModel(SupervisorProfileModel Profile,
    int? ProfileLimit, int ActiveProjects, int SemesterActiveProjects, bool AlreadyAssignedToProject = false);
