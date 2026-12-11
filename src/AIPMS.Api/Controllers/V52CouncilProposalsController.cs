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
    public async Task<IActionResult> ExportExcel(long semesterId, CancellationToken ct) => File(
        await service.ExportExcelAsync(semesterId, ct),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        $"de-xuat-da-hoi-dong-hk-{semesterId}.xlsx");
}
