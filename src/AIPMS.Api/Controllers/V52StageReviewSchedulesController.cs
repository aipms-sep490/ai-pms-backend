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
public sealed class V52StageReviewSchedulesController(IV52StageReviewScheduleService service) : ControllerBase
{
    [HttpGet("api/v1/projects/{projectId:long}/stage-review-sessions")]
    [ProducesResponseType<IReadOnlyList<StageReviewSessionDto>>(200)]
    public Task<IReadOnlyList<StageReviewSessionDto>> List(long projectId, CancellationToken ct) =>
        service.ListByProjectAsync(projectId, ct);

    [HttpPost("api/v1/projects/{projectId:long}/stage-review-sessions")]
    [ProducesResponseType<StageReviewSessionDto>(200)]
    public Task<StageReviewSessionDto> Schedule(long projectId, [FromBody] SaveStageReviewSessionRequest request, CancellationToken ct) =>
        service.ScheduleAsync(projectId, request, ct);

    [HttpPost("api/v1/stage-review-sessions/{sessionId:long}/publish")]
    [ProducesResponseType<StageReviewSessionDto>(200)]
    public Task<StageReviewSessionDto> Publish(long sessionId, [FromBody] PublishStageReviewSessionRequest? request = null, CancellationToken ct = default) =>
        service.PublishAsync(sessionId, request?.ConcurrencyToken, ct);

    [HttpPost("api/v1/project-periods/{periodId:long}/stage-review-sessions/auto-slot")]
    [ProducesResponseType<AutoSlotStageReviewsResultDto>(200)]
    public Task<AutoSlotStageReviewsResultDto> AutoSlot(long periodId, [FromBody] AutoSlotStageReviewsRequest? request = null, CancellationToken ct = default) =>
        service.AutoSlotAsync(periodId, request ?? new AutoSlotStageReviewsRequest(), ct);
}
