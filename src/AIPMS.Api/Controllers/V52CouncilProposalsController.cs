using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
public sealed class V52CouncilProposalsController(IV52CouncilProposalService service) : ControllerBase
{
    [HttpGet("api/v1/lecturer/availability-blocks")]
    [ProducesResponseType<IReadOnlyList<LecturerAvailabilityBlockDto>>(200)]
    public Task<IReadOnlyList<LecturerAvailabilityBlockDto>> ListMyAvailability([FromQuery] long semesterId, CancellationToken ct) =>
        service.ListMyAvailabilityAsync(semesterId, ct);

    [HttpPost("api/v1/lecturer/availability-blocks")]
    [ProducesResponseType<LecturerAvailabilityBlockDto>(201)]
    public async Task<ActionResult<LecturerAvailabilityBlockDto>> AddMyAvailability([FromBody] CreateLecturerAvailabilityBlockRequest request, CancellationToken ct) =>
        StatusCode(201, await service.AddMyAvailabilityAsync(request, ct));

    [HttpDelete("api/v1/lecturer/availability-blocks/{blockId:long}")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> DeleteMyAvailability(long blockId, CancellationToken ct)
    {
        await service.DeleteMyAvailabilityAsync(blockId, ct);
        return NoContent();
    }

    // ─── V5-T12 Extended Plan, Candidates, Validator, Solver, Atomic Edits & Versioned Export ───

    [HttpGet("api/v1/council-plans/active")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> GetOrCreatePlan(
        [FromQuery] long semesterId,
        [FromQuery] string defenseRound = "MAIN",
        [FromQuery] long? leadDepartmentId = null,
        CancellationToken ct = default) =>
        service.GetOrCreatePlanAsync(semesterId, defenseRound, leadDepartmentId, ct);

    [HttpPut("api/v1/council-plans/{planId:long}")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> UpdatePlan(long planId, [FromBody] UpsertCouncilPlanRequest request, CancellationToken ct) =>
        service.UpdatePlanAsync(planId, request, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/nominations")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> NominatePlanLecturer(long planId, [FromBody] NominatePlanLecturerRequest request, CancellationToken ct) =>
        service.NominatePlanLecturerAsync(planId, request, ct);

    [HttpDelete("api/v1/council-plans/{planId:long}/nominations/{lecturerUserId:long}")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> WithdrawPlanLecturer(long planId, long lecturerUserId, [FromQuery] string? reason = null, CancellationToken ct = default) =>
        service.WithdrawPlanLecturerAsync(planId, lecturerUserId, new WithdrawPlanLecturerRequest(reason), ct);

    [HttpPut("api/v1/council-plans/{planId:long}/rooms")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> SetPlanRooms(long planId, [FromBody] SetPlanRoomsRequest request, CancellationToken ct) =>
        service.SetPlanRoomsAsync(planId, request, ct);

    [HttpPut("api/v1/council-plans/second-defense-registrations")]
    [ProducesResponseType<SecondDefenseRegistrationDto>(200)]
    public Task<SecondDefenseRegistrationDto> UpsertSecondDefenseRegistration([FromBody] UpsertSecondDefenseRegistrationRequest request, CancellationToken ct) =>
        service.UpsertSecondDefenseRegistrationAsync(request, ct);

    [HttpGet("api/v1/council-plans/{planId:long}/candidates")]
    [ProducesResponseType<CouncilCandidatePageDto>(200)]
    public Task<CouncilCandidatePageDto> ListPlanCandidates(
        long planId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? bucket = null,
        [FromQuery] long? majorId = null,
        CancellationToken ct = default) =>
        service.ListPlanCandidatesAsync(planId, page, pageSize, search, bucket, majorId, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/validate")]
    [ProducesResponseType<CouncilPlanValidationResultDto>(200)]
    public Task<CouncilPlanValidationResultDto> ValidatePlan(long planId, CancellationToken ct) =>
        service.ValidatePlanAsync(planId, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/auto-schedule/preview")]
    [ProducesResponseType<CouncilAutoSchedulePreviewDto>(200)]
    public Task<CouncilAutoSchedulePreviewDto> PreviewAutoSchedule(long planId, [FromBody] CouncilAutoSchedulePreviewRequest? request = null, CancellationToken ct = default) =>
        service.PreviewAutoScheduleAsync(planId, request, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/auto-schedule/apply")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> ApplyAutoSchedule(long planId, [FromBody] ApplyCouncilAutoScheduleRequest request, CancellationToken ct) =>
        service.ApplyAutoScheduleAsync(planId, request, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/move-project")]
    [ProducesResponseType<CouncilPlanDetailDto>(200)]
    public Task<CouncilPlanDetailDto> MoveProjectBetweenCouncils(long planId, [FromBody] MoveProjectBetweenCouncilsRequest request, CancellationToken ct) =>
        service.MoveProjectBetweenCouncilsAsync(planId, request, ct);

    [HttpPost("api/v1/council-proposals/{proposalId:long}/members/replace-or-swap")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> ReplaceOrSwapMember(long proposalId, [FromBody] ReplaceOrSwapCouncilMemberRequest request, CancellationToken ct) =>
        service.ReplaceOrSwapMemberAsync(proposalId, request, ct);

    [HttpPut("api/v1/council-proposals/{proposalId:long}/projects/reorder")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> ReorderProjects(long proposalId, [FromBody] ReorderCouncilProjectsRequest request, CancellationToken ct) =>
        service.ReorderCouncilProjectsAsync(proposalId, request, ct);

    [HttpPut("api/v1/council-proposals/{proposalId:long}/lock")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> ToggleLock(long proposalId, [FromBody] ToggleCouncilLockRequest request, CancellationToken ct) =>
        service.ToggleCouncilLockAsync(proposalId, request, ct);

    [HttpPost("api/v1/council-plans/{planId:long}/exports")]
    [ProducesResponseType<CouncilExportVersionDto>(201)]
    public async Task<ActionResult<CouncilExportVersionDto>> CreatePlanExport(long planId, [FromBody] CreateCouncilExportRequest? request = null, CancellationToken ct = default) =>
        StatusCode(201, await service.CreatePlanExportAsync(planId, request, ct));

    [HttpGet("api/v1/council-plans/{planId:long}/exports")]
    [ProducesResponseType<IReadOnlyList<CouncilExportVersionDto>>(200)]
    public Task<IReadOnlyList<CouncilExportVersionDto>> ListPlanExports(long planId, CancellationToken ct) =>
        service.ListPlanExportsAsync(planId, ct);

    [HttpGet("api/v1/council-plans/{planId:long}/exports/{exportVersionId:long}/download")]
    [Produces("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    public async Task<IActionResult> DownloadPlanExport(long planId, long exportVersionId, CancellationToken ct)
    {
        var res = await service.DownloadPlanExportAsync(planId, exportVersionId, ct);
        return File(res.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", res.FileName);
    }

    [HttpPost("api/v1/council-plans/{planId:long}/revisions")]
    [ProducesResponseType<CouncilPlanDetailDto>(201)]
    public async Task<ActionResult<CouncilPlanDetailDto>> CreatePlanRevision(long planId, [FromBody] CreatePlanRevisionRequest? request = null, CancellationToken ct = default) =>
        StatusCode(201, await service.CreatePlanRevisionAsync(planId, request, ct));

    // ─── Existing V5.2 Council Proposal Routes (wired to shared constraints & locks) ───

    [HttpGet("api/v1/council-proposals")]
    [ProducesResponseType<IReadOnlyList<CouncilProposalDto>>(200)]
    public Task<IReadOnlyList<CouncilProposalDto>> List([FromQuery] long semesterId, [FromQuery] string? defenseRound = null, CancellationToken ct = default) =>
        service.ListProposalsAsync(semesterId, defenseRound, ct);

    [HttpPost("api/v1/council-proposals")]
    [ProducesResponseType<CouncilProposalDto>(201)]
    public async Task<ActionResult<CouncilProposalDto>> Create([FromBody] CreateCouncilProposalRequest request, CancellationToken ct) =>
        StatusCode(201, await service.CreateProposalAsync(request, ct));

    [HttpPut("api/v1/council-proposals/{proposalId:long}")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> Update(long proposalId, [FromBody] UpdateCouncilProposalRequest request, CancellationToken ct) =>
        service.UpdateProposalAsync(proposalId, request, ct);

    [HttpPost("api/v1/council-proposals/{proposalId:long}/members")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> NominateMember(long proposalId, [FromBody] NominateCouncilMemberRequest request, CancellationToken ct) =>
        service.NominateMemberAsync(proposalId, request, ct);

    [HttpDelete("api/v1/council-proposals/{proposalId:long}/members/{lecturerUserId:long}")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> RemoveMember(long proposalId, long lecturerUserId, [FromQuery] string? concurrencyToken = null, CancellationToken ct = default) =>
        service.RemoveMemberAsync(proposalId, lecturerUserId, concurrencyToken, ct);

    [HttpPost("api/v1/council-proposals/{proposalId:long}/projects")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> AssignProject(long proposalId, [FromBody] AssignCouncilProjectRequest request, CancellationToken ct) =>
        service.AssignProjectAsync(proposalId, request, ct);

    [HttpDelete("api/v1/council-proposals/{proposalId:long}/projects/{projectId:long}")]
    [ProducesResponseType<CouncilProposalDto>(200)]
    public Task<CouncilProposalDto> RemoveProject(long proposalId, long projectId, [FromQuery] string? concurrencyToken = null, CancellationToken ct = default) =>
        service.RemoveProjectAsync(proposalId, projectId, concurrencyToken, ct);

    [HttpPost("api/v1/council-proposals/auto-solve")]
    [ProducesResponseType<AutoSolveCouncilsResultDto>(200)]
    public Task<AutoSolveCouncilsResultDto> AutoSolve([FromBody] AutoSolveCouncilsRequest request, CancellationToken ct) =>
        service.AutoSolveAsync(request, ct);

    [HttpGet("api/v1/council-proposals/{semesterId:long}/export-excel")]
    [Produces("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    public async Task<IActionResult> ExportExcel(long semesterId, [FromQuery] string defenseRound = "MAIN", CancellationToken ct = default)
    {
        var plan = await service.GetOrCreatePlanAsync(semesterId, defenseRound, null, ct);
        var exportMeta = await service.CreatePlanExportAsync(plan.Id, null, ct);
        var file = await service.DownloadPlanExportAsync(plan.Id, exportMeta.Id, ct);
        return File(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.FileName);
    }
}
