using System;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.WeeklyFocus;
using AIPMS.Application.Features.WeeklyFocus.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/projects/{projectId:long}/weekly-focus")]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
[ProducesResponseType<ProblemDetails>(422)]
public sealed class WeeklyFocusController(IWeeklyFocusService service) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<WeeklyFocusWeekDto>(200)]
    public Task<WeeklyFocusWeekDto> Get(
        long projectId,
        [FromQuery] DateOnly? weekStartDate = null,
        [FromQuery] long? progressReportPeriodId = null,
        CancellationToken ct = default) =>
        service.GetAsync(projectId, weekStartDate, progressReportPeriodId, ct);

    [HttpPost]
    [ProducesResponseType<WeeklyFocusTaskDto>(201)]
    public async Task<ActionResult<WeeklyFocusTaskDto>> Pin(
        long projectId,
        [FromBody] PinWeeklyFocusRequest request,
        CancellationToken ct = default)
    {
        var item = await service.PinAsync(projectId, request, ct);
        return StatusCode(StatusCodes.Status201Created, item);
    }

    [HttpDelete("{taskId:long}")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Unpin(
        long projectId,
        long taskId,
        [FromQuery] DateOnly? weekStartDate = null,
        CancellationToken ct = default)
    {
        await service.UnpinAsync(projectId, taskId, weekStartDate, ct);
        return NoContent();
    }
}
