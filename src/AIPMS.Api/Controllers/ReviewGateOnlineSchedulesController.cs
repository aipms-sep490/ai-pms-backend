using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.AcademicTracking;
using AIPMS.Application.Features.AcademicTracking.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[Route("api/v1/project-periods/{id:long}/review-gates/online-schedule")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReviewGateOnlineSchedulesController(IReviewGateOnlineScheduleService schedules) : ControllerBase
{
    [HttpPost("preview")]
    public Task<ReviewGateOnlinePreviewDto> Preview(long id, ReviewGateOnlinePreviewRequest input, CancellationToken ct) =>
        schedules.PreviewAsync(id, input, ct);

    [HttpPost("apply")]
    public Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> Apply(long id, ReviewGateOnlineApplyRequest input, CancellationToken ct) =>
        schedules.ApplyAsync(id, input, ct);

    [HttpGet]
    public Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> List(long id, [FromQuery] int? gateSequence, CancellationToken ct) =>
        schedules.ListAsync(id, gateSequence, ct);

    [HttpPut("{gateInstanceId:long}")]
    public Task<ReviewGateOnlineScheduleDto> Change(long id, long gateInstanceId, ReviewGateOnlineChangeRequest input, CancellationToken ct) =>
        schedules.ChangeAsync(id, gateInstanceId, input, ct);

    [HttpPost("{gateInstanceId:long}/cancel")]
    public async Task<IActionResult> Cancel(long id, long gateInstanceId, ReviewGateOnlineCancelRequest input, CancellationToken ct)
    {
        await schedules.CancelAsync(id, gateInstanceId, input, ct);
        return NoContent();
    }
}
