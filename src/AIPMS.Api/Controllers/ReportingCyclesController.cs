using System;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.ProgressReports.Commands;
using AIPMS.Application.Features.ProgressReports.DTOs;
using AIPMS.Application.Features.ProgressReports.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/projects/{projectId:long}/reporting-cycles")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
public sealed class ReportingCyclesController(
    ISender sender,
    AIPMS.Infrastructure.Services.Projects.IBulkReportingCycleService? bulkService = null) : ControllerBase
{
    [HttpPost("/api/v1/project-periods/{periodId:long}/reporting-cycles/generate")]
    [ProducesResponseType<GenerateReportingCyclesResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<GenerateReportingCyclesResultDto>> BulkGenerate(
        long periodId,
        [FromBody] GenerateReportingCyclesRequest request,
        CancellationToken cancellationToken)
    {
        if (bulkService is null)
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Bulk reporting cycle service unavailable.");
        return Ok(await bulkService.GenerateForPeriodAsync(periodId, request ?? new(), cancellationToken));
    }

    [HttpGet("/api/v1/project-periods/{periodId:long}/reporting-cycle-template")]
    [ProducesResponseType<ReportingCycleTemplateViewDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportingCycleTemplateViewDto>> GetPeriodTemplate(
        long periodId,
        CancellationToken cancellationToken)
    {
        if (bulkService is null)
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Bulk reporting cycle service unavailable.");
        return Ok(await bulkService.GetTemplateForPeriodAsync(periodId, cancellationToken));
    }

    [HttpPut("/api/v1/project-periods/{periodId:long}/reporting-cycle-template")]
    [ProducesResponseType<SaveReportingCycleTemplateResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SaveReportingCycleTemplateResultDto>> SavePeriodTemplate(
        long periodId,
        [FromBody] SaveReportingCycleTemplateRequest request,
        CancellationToken cancellationToken)
    {
        if (bulkService is null)
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Bulk reporting cycle service unavailable.");
        return Ok(await bulkService.SaveTemplateForPeriodAsync(periodId, request ?? new(), cancellationToken));
    }

    [HttpGet("/api/v1/projects/{projectId:long}/reporting-cycle-template")]
    [ProducesResponseType<ReportingCycleTemplateViewDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportingCycleTemplateViewDto>> GetProjectTemplate(
        long projectId,
        CancellationToken cancellationToken)
    {
        if (bulkService is null)
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Bulk reporting cycle service unavailable.");
        return Ok(await bulkService.GetTemplateForProjectAsync(projectId, cancellationToken));
    }
    [HttpGet]
    [ProducesResponseType<PagedResult<ReportingCycleDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<ReportingCycleDto>>> List(
        long projectId,
        [FromQuery] string? reportType = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.Send(new GetReportingCyclesQuery(
            projectId, reportType, from, to, page, pageSize), cancellationToken);
        return Ok(result);
    }

    [HttpGet("{id:long}")]
    [ProducesResponseType<ReportingCycleDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportingCycleDto>> GetById(
        long projectId,
        long id,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetReportingCycleByIdQuery(projectId, id), cancellationToken);
        return Ok(result);
    }

    [HttpPost]
    [ProducesResponseType<ReportingCycleDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<ReportingCycleDto>> Create(
        long projectId,
        [FromBody] CreateReportingCycleRequest request,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new CreateReportingCycleCommand(projectId, request), cancellationToken);
        return CreatedAtAction(nameof(GetById), new { projectId, id = result.Id }, result);
    }

    [HttpPut("{id:long}")]
    [ProducesResponseType<ReportingCycleDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportingCycleDto>> Update(
        long projectId,
        long id,
        [FromBody] UpdateReportingCycleRequest request,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new UpdateReportingCycleCommand(projectId, id, request), cancellationToken);
        return Ok(result);
    }
}
