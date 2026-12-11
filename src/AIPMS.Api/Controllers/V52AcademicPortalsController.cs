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
public sealed class V52AcademicPortalsController(IV52AcademicPortalService service) : ControllerBase
{
    [HttpGet("api/v1/projects/{projectId:long}/external-result")]
    [ProducesResponseType<ExternalResultDto>(200)]
    public Task<ExternalResultDto> ExternalResult(long projectId, CancellationToken ct) =>
        service.GetExternalResultAsync(projectId, ct);

    [HttpGet("api/v1/projects/{projectId:long}/external-portals")]
    [ProducesResponseType<ExternalPortalsDto>(200)]
    public Task<ExternalPortalsDto> ExternalPortals(long projectId, CancellationToken ct) =>
        service.GetProjectExternalPortalsAsync(projectId, ct);

    [HttpPut("api/v1/departments/academic-setup/external-portals")]
    [ProducesResponseType<ExternalPortalConfigDto>(200)]
    public Task<ExternalPortalConfigDto> UpsertExternalPortal([FromBody] UpsertExternalPortalRequest request, CancellationToken ct) =>
        service.UpsertExternalPortalAsync(request, ct);

    [HttpPost("api/v1/projects/{projectId:long}/complete-defense")]
    [ProducesResponseType<CompleteDefenseResultDto>(200)]
    public Task<CompleteDefenseResultDto> CompleteDefense(long projectId, [FromBody] CompleteDefenseRequest? request, CancellationToken ct) =>
        service.CompleteDefenseAsync(projectId, request, ct);

    [HttpPost("api/v1/project-periods/{periodId:long}/projects/complete-defense")]
    [ProducesResponseType<BatchCompleteDefenseResultDto>(200)]
    public Task<BatchCompleteDefenseResultDto> BatchCompleteDefense(long periodId, [FromBody] CompleteDefenseRequest? request, CancellationToken ct) =>
        service.BatchCompleteDefenseAsync(periodId, request, ct);

    [HttpPatch("api/v1/projects/{projectId:long}/defense-eligibility")]
    [ProducesResponseType<DefenseEligibilityDto>(200)]
    public Task<DefenseEligibilityDto> UpdateDefenseEligibility(long projectId, [FromBody] UpdateDefenseEligibilityRequest request, CancellationToken ct) =>
        service.UpdateDefenseEligibilityAsync(projectId, request, ct);

    [HttpGet("api/v1/rubrics/reference")]
    [ProducesResponseType<IReadOnlyList<ReferenceRubricDto>>(200)]
    public Task<IReadOnlyList<ReferenceRubricDto>> ReferenceRubrics([FromQuery] long projectId, CancellationToken ct) =>
        service.GetReferenceRubricsAsync(projectId, ct);

    [HttpPost("api/v1/departments/teams/{teamId:long}/assign-orphan-student")]
    [ProducesResponseType<AssignOrphanStudentResultDto>(200)]
    public Task<AssignOrphanStudentResultDto> AssignOrphanStudent(long teamId, [FromBody] AssignOrphanStudentRequest request, CancellationToken ct) =>
        service.AssignOrphanStudentAsync(teamId, request, ct);
}
