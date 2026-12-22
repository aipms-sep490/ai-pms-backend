using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.V52.Abstractions;

public interface IExternalResultSyncAdapter
{
    Task<ExternalResultDto> GetProjectExternalResultAsync(long projectId, string fapUrl, CancellationToken ct = default);
}

public interface IV52AcademicPortalService
{
    Task<ExternalResultDto> GetExternalResultAsync(long projectId, CancellationToken ct = default);
    Task<ExternalPortalsDto> GetProjectExternalPortalsAsync(long projectId, CancellationToken ct = default);
    Task<ExternalPortalConfigDto> UpsertExternalPortalAsync(UpsertExternalPortalRequest request, CancellationToken ct = default);
    Task<CompleteDefenseResultDto> CompleteDefenseAsync(long projectId, CompleteDefenseRequest? request, CancellationToken ct = default);
    Task<BatchCompleteDefenseResultDto> BatchCompleteDefenseAsync(long periodId, CompleteDefenseRequest? request, CancellationToken ct = default);
    Task<DefenseEligibilityDto> UpdateDefenseEligibilityAsync(long projectId, UpdateDefenseEligibilityRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<ReferenceRubricDto>> GetReferenceRubricsAsync(long projectId, CancellationToken ct = default);
    Task<AssignOrphanStudentResultDto> AssignOrphanStudentAsync(long teamId, AssignOrphanStudentRequest request, CancellationToken ct = default);
}

public interface IV52StageReviewScheduleService
{
    Task<IReadOnlyList<StageReviewSessionDto>> ListByProjectAsync(long projectId, CancellationToken ct = default);
    Task<StageReviewSessionDto> ScheduleAsync(long projectId, SaveStageReviewSessionRequest request, CancellationToken ct = default);
    Task<StageReviewSessionDto> PublishAsync(long sessionId, string? concurrencyToken = null, CancellationToken ct = default);
    Task<AutoSlotStageReviewsResultDto> AutoSlotAsync(long periodId, AutoSlotStageReviewsRequest request, CancellationToken ct = default);
}

public interface IV52CouncilProposalService
{
    Task<IReadOnlyList<LecturerAvailabilityBlockDto>> ListMyAvailabilityAsync(long semesterId, CancellationToken ct = default);
    Task<LecturerAvailabilityBlockDto> AddMyAvailabilityAsync(CreateLecturerAvailabilityBlockRequest request, CancellationToken ct = default);
    Task DeleteMyAvailabilityAsync(long blockId, CancellationToken ct = default);

    Task<IReadOnlyList<CouncilProposalDto>> ListProposalsAsync(long semesterId, string? defenseRound = null, CancellationToken ct = default);
    Task<CouncilProposalDto> CreateProposalAsync(CreateCouncilProposalRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> UpdateProposalAsync(long proposalId, UpdateCouncilProposalRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> NominateMemberAsync(long proposalId, NominateCouncilMemberRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> RemoveMemberAsync(long proposalId, long lecturerUserId, string? concurrencyToken = null, CancellationToken ct = default);
    Task<CouncilProposalDto> AssignProjectAsync(long proposalId, AssignCouncilProjectRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> RemoveProjectAsync(long proposalId, long projectId, string? concurrencyToken = null, CancellationToken ct = default);
    Task<AutoSolveCouncilsResultDto> AutoSolveAsync(AutoSolveCouncilsRequest request, CancellationToken ct = default);
    Task<byte[]> ExportExcelAsync(long semesterId, CancellationToken ct = default);

    // Extended V5-T12 Plan, Candidates, Shared H1-H9 Validator, Solver, Atomic Edits & Versioned Export
    Task<CouncilPlanDetailDto> GetOrCreatePlanAsync(long semesterId, string defenseRound = "MAIN", long? leadDepartmentId = null, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> UpdatePlanAsync(long planId, UpsertCouncilPlanRequest request, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> NominatePlanLecturerAsync(long planId, NominatePlanLecturerRequest request, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> WithdrawPlanLecturerAsync(long planId, long lecturerUserId, WithdrawPlanLecturerRequest? request = null, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> SetPlanRoomsAsync(long planId, SetPlanRoomsRequest request, CancellationToken ct = default);
    Task<SecondDefenseRegistrationDto> UpsertSecondDefenseRegistrationAsync(UpsertSecondDefenseRegistrationRequest request, CancellationToken ct = default);
    Task<CouncilCandidatePageDto> ListPlanCandidatesAsync(long planId, int page = 1, int pageSize = 20, string? search = null, string? bucket = null, long? majorId = null, CancellationToken ct = default);
    Task<CouncilPlanValidationResultDto> ValidatePlanAsync(long planId, CancellationToken ct = default);
    Task<CouncilAutoSchedulePreviewDto> PreviewAutoScheduleAsync(long planId, CouncilAutoSchedulePreviewRequest? request = null, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> ApplyAutoScheduleAsync(long planId, ApplyCouncilAutoScheduleRequest request, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> MoveProjectBetweenCouncilsAsync(long planId, MoveProjectBetweenCouncilsRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> ReplaceOrSwapMemberAsync(long proposalId, ReplaceOrSwapCouncilMemberRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> ReorderCouncilProjectsAsync(long proposalId, ReorderCouncilProjectsRequest request, CancellationToken ct = default);
    Task<CouncilProposalDto> ToggleCouncilLockAsync(long proposalId, ToggleCouncilLockRequest request, CancellationToken ct = default);
    Task<CouncilExportVersionDto> CreatePlanExportAsync(long planId, CreateCouncilExportRequest? request = null, CancellationToken ct = default);
    Task<IReadOnlyList<CouncilExportVersionDto>> ListPlanExportsAsync(long planId, CancellationToken ct = default);
    Task<CouncilExportFileResult> DownloadPlanExportAsync(long planId, long exportVersionId, CancellationToken ct = default);
    Task<CouncilPlanDetailDto> CreatePlanRevisionAsync(long planId, CreatePlanRevisionRequest? request = null, CancellationToken ct = default);
}

public interface IEduNextReminderService
{
    public const string NotificationType = "EDUNEXT_SUBMISSION_REMINDER";
    Task<IReadOnlyList<long>> GetPendingProjectIdsAsync(long afterId, int batchSize, CancellationToken ct = default);
    Task<bool> ProcessProjectAsync(long projectId, DateTime nowUtc, CancellationToken ct = default);
}
