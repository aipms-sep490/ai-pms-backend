using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Broadcasts;
using AIPMS.Application.Features.Broadcasts.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
[ProducesResponseType<ProblemDetails>(422)]
[ProducesResponseType<ProblemDetails>(429)]
public sealed class SupervisorBroadcastsController(ISupervisorBroadcastService service) : ControllerBase
{
    [HttpPost("api/v1/lecturer/broadcasts")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<SupervisorBroadcastDto>(201)]
    public async Task<ActionResult<SupervisorBroadcastDto>> Create(
        [FromBody] CreateSupervisorBroadcastRequest request,
        CancellationToken ct = default)
    {
        var created = await service.CreateAsync(request, ct);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    [HttpGet("api/v1/lecturer/broadcasts")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<IReadOnlyList<SupervisorBroadcastDto>>(200)]
    public Task<IReadOnlyList<SupervisorBroadcastDto>> ListForLecturer(CancellationToken ct = default) =>
        service.ListForLecturerAsync(ct);

    [HttpPost("api/v1/lecturer/broadcasts/{broadcastId:long}/targets/{targetId:long}/verify")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<SupervisorBroadcastTargetDto>(200)]
    public Task<SupervisorBroadcastTargetDto> VerifyTarget(
        long broadcastId,
        long targetId,
        [FromBody] VerifyBroadcastTargetRequest request,
        CancellationToken ct = default) =>
        service.VerifyTargetAsync(broadcastId, targetId, request, ct);

    [HttpPost("api/v1/lecturer/broadcasts/{broadcastId:long}/targets/{targetId:long}/remind")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<SupervisorBroadcastTargetDto>(200)]
    public Task<SupervisorBroadcastTargetDto> RemindTarget(
        long broadcastId,
        long targetId,
        CancellationToken ct = default) =>
        service.RemindTargetAsync(broadcastId, targetId, ct);

    [HttpGet("api/v1/projects/{projectId:long}/broadcasts")]
    [ProducesResponseType<IReadOnlyList<ProjectBroadcastItemDto>>(200)]
    public Task<IReadOnlyList<ProjectBroadcastItemDto>> ListForProject(
        long projectId,
        CancellationToken ct = default) =>
        service.ListForProjectAsync(projectId, ct);

    [HttpPost("api/v1/projects/{projectId:long}/broadcasts/{targetId:long}/acknowledge")]
    [Authorize(Policy = AuthorizationPolicies.StudentOnly)]
    [ProducesResponseType<ProjectBroadcastItemDto>(200)]
    public Task<ProjectBroadcastItemDto> Acknowledge(
        long projectId,
        long targetId,
        [FromBody] AcknowledgeBroadcastRequest? request = null,
        CancellationToken ct = default) =>
        service.AcknowledgeAsync(projectId, targetId, request, ct);

    [HttpPost("api/v1/projects/{projectId:long}/broadcasts/{targetId:long}/respond")]
    [Authorize(Policy = AuthorizationPolicies.StudentOnly)]
    [ProducesResponseType<ProjectBroadcastItemDto>(200)]
    public Task<ProjectBroadcastItemDto> Respond(
        long projectId,
        long targetId,
        [FromBody] RespondBroadcastRequest request,
        CancellationToken ct = default) =>
        service.RespondAsync(projectId, targetId, request, ct);
}
