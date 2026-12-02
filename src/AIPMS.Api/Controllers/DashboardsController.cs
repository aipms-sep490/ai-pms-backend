using AIPMS.Application.Features.Dashboards.DTOs;
using AIPMS.Application.Features.Dashboards.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[Route("api/v1/dashboards")]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(422)]
public sealed class DashboardsController(ISender sender, AIPMS.Application.Features.Dashboards.Abstractions.IActorDashboardService actorDashboard) : ControllerBase
{
    [HttpGet("me"), ProducesResponseType<ActorDashboardDto>(200)]
    public Task<ActorDashboardDto> Me(CancellationToken ct, long? semesterId = null) => actorDashboard.ReadAsync(semesterId, ct);
    [HttpGet("student")]
    public Task<StudentDashboardDto> Student(CancellationToken ct, [FromQuery] long? semesterId = null) =>
        sender.Send(new GetStudentDashboardQuery(semesterId), ct);

    [HttpGet("supervisor")]
    public Task<SupervisorDashboardDto> Supervisor(CancellationToken ct, [FromQuery] long? semesterId = null,
        [FromQuery] string? status = null, [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20) =>
        sender.Send(new GetSupervisorDashboardQuery(semesterId, status, search, page, pageSize), ct);

    [HttpGet("department")]
    public Task<PortfolioDashboardDto> Department(CancellationToken ct, [FromQuery] long? semesterId = null,
        [FromQuery] long? majorId = null, [FromQuery] string? status = null, [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? riskLevel = null, [FromQuery] long? supervisorId = null) =>
        sender.Send(new GetDepartmentDashboardQuery(semesterId, majorId, status, search, page, pageSize, riskLevel, supervisorId), ct);

    [HttpGet("admin")]
    public Task<PortfolioDashboardDto> Admin(CancellationToken ct, [FromQuery] long? semesterId = null,
        [FromQuery] long? departmentId = null, [FromQuery] long? majorId = null, [FromQuery] string? status = null,
        [FromQuery] string? search = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? riskLevel = null, [FromQuery] long? supervisorId = null) =>
        sender.Send(new GetAdminDashboardQuery(semesterId, departmentId, majorId, status, search, page, pageSize, riskLevel, supervisorId), ct);

    [HttpGet("portfolio/export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export(CancellationToken ct, [FromQuery] long? semesterId = null,
        [FromQuery] long? departmentId = null, [FromQuery] long? majorId = null, [FromQuery] string? status = null,
        [FromQuery] string? search = null, [FromQuery] string format = "csv",
        [FromQuery] string? riskLevel = null, [FromQuery] long? supervisorId = null)
    {
        var result = await sender.Send(new ExportPortfolioDashboardQuery(semesterId, departmentId, majorId, status, search, format, riskLevel, supervisorId), ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        return File(result.Content, result.ContentType, result.FileName);
    }
}
