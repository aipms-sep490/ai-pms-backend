using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Projects.Commands;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.Projects.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/projects")]
public sealed class ProjectsController(ISender sender) : ControllerBase
{
    [HttpGet("{id:long}/academic-review")]
    public async Task<ActionResult<ProjectAcademicReviewDto>> AcademicReview(long id, CancellationToken ct) =>
        Ok(await sender.Send(new GetProjectAcademicReviewQuery(id), ct));

    [HttpPost("{id:long}/department-decisions")]
    public async Task<ActionResult<ProjectAcademicReviewDto>> DepartmentDecision(long id, DepartmentDecisionRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new RecordDepartmentDecisionCommand(id, request), ct));

    [HttpGet("lifecycle")]
    [ProducesResponseType<ProjectLifecycleDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectLifecycleDto>> GetLifecycle(CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectLifecycleQuery(), cancellationToken));

    [HttpPost]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<ProjectDto>> CreateDraft(
        [FromBody] CreateProjectDraftRequest request,
        CancellationToken cancellationToken)
    {
        var command = new CreateProjectDraftCommand(
            request.Title,
            request.Description,
            request.Objectives,
            request.ProblemStatement,
            request.ExpectedOutput,
            request.RequiredMajorIds,
            request.Domain,
            request.Technologies,
            request.Keywords,
            request.TopicId,
            request.IntegrationDeliverableSummary,
            request.MktAttributionLimits);

        var result = await sender.Send(command, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = result.Id }, result);
    }

    [HttpPost("from-topic/{topicId:long}")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectDto>> CreateDraftFromTopic(
        long topicId,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new CreateProjectFromTopicCommand(topicId), cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = result.Id }, result);
    }

    [HttpPut("{id}")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> UpdateDraft(
        long id,
        [FromBody] UpdateProjectDraftRequest request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateProjectDraftCommand(
            id,
            request.ConcurrencyToken,
            request.Title,
            request.Description,
            request.Objectives,
            request.ProblemStatement,
            request.ExpectedOutput,
            request.RequiredMajorIds,
            request.Domain,
            request.Technologies,
            request.Keywords,
            request.IntegrationDeliverableSummary,
            request.MktAttributionLimits);

        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPut("{id}/majors")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> SetMajors(
        long id,
        [FromBody] SetProjectMajorsRequest request,
        CancellationToken cancellationToken)
    {
        var command = new SetProjectMajorsCommand(
            id,
            request.ConcurrencyToken,
            request.RequiredMajorIds);

        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPut("{id:long}/topic")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectDto>> SelectTopic(
        long id,
        [FromBody] SelectProjectTopicRequest request,
        CancellationToken cancellationToken)
    {
        var command = new SelectProjectTopicCommand(
            id,
            request.TopicId,
            request.ConcurrencyToken);

        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpDelete("{id:long}/topic")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectDto>> DeselectTopic(
        long id,
        [FromQuery] string? concurrencyToken = null,
        CancellationToken cancellationToken = default) =>
        Ok(await sender.Send(new DeselectProjectTopicCommand(id, concurrencyToken), cancellationToken));

    [HttpGet("{id}")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> GetById(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectByIdQuery(id), cancellationToken));

    [HttpGet]
    [ProducesResponseType<PagedResult<ProjectSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<ProjectSummaryDto>>> GetProjects(
        [FromQuery] string? status,
        [FromQuery] long? teamId,
        [FromQuery] long? semesterId,
        [FromQuery] long? majorId,
        [FromQuery] string? tag,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var query = new GetProjectsQuery(status, teamId, semesterId, majorId, tag, search, page, pageSize);
        return Ok(await sender.Send(query, cancellationToken));
    }

    [HttpGet("review-queue")]
    [ProducesResponseType<PagedResult<ProjectSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<ProjectSummaryDto>>> GetReviewQueue(
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var query = new GetProjectReviewQueueQuery(search, page, pageSize);
        return Ok(await sender.Send(query, cancellationToken));
    }

    [HttpPost("{id}/submit")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> Submit(
        long id,
        [FromBody] SubmitProjectRequest request,
        CancellationToken cancellationToken)
    {
        var command = new SubmitProjectCommand(id, request.ConcurrencyToken);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id}/resubmit")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> Resubmit(
        long id,
        [FromBody] SubmitProjectRequest request,
        CancellationToken cancellationToken)
    {
        var command = new ResubmitProjectCommand(id, request.ConcurrencyToken);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id}/start-review")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> StartReview(
        long id,
        [FromBody] SubmitProjectRequest request,
        CancellationToken cancellationToken)
    {
        var command = new StartReviewProjectCommand(id, request.ConcurrencyToken);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id}/revision")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> RequestRevision(
        long id,
        [FromBody] ProjectReviewRequest request,
        CancellationToken cancellationToken)
    {
        var command = new RequestProjectRevisionCommand(id, request.ConcurrencyToken, request.Reason ?? string.Empty);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id}/approve")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> Approve(
        long id,
        [FromBody] SubmitProjectRequest request,
        CancellationToken cancellationToken)
    {
        var command = new ApproveProjectCommand(id, request.ConcurrencyToken);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id:long}/lead-override-approve")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ProjectDto>> LeadOverrideApprove(
        long id,
        [FromBody] LeadOverrideApproveRequest request,
        CancellationToken cancellationToken)
    {
        var command = new LeadOverrideApproveProjectCommand(id, request.ConcurrencyToken, request.Reason);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id}/reject")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectDto>> Reject(
        long id,
        [FromBody] ProjectReviewRequest request,
        CancellationToken cancellationToken)
    {
        var command = new RejectProjectCommand(id, request.ConcurrencyToken, request.Reason ?? string.Empty);
        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpPost("{id:long}/archive")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectDto>> Archive(
        long id,
        [FromBody] ArchiveProjectRequest request,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new ArchiveProjectCommand(id, request.ConcurrencyToken, request.Reason), cancellationToken));

    [HttpPost("{id:long}/unarchive")]
    [ProducesResponseType<ProjectDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectDto>> Unarchive(
        long id,
        [FromBody] UnarchiveProjectRequest request,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new UnarchiveProjectCommand(id, request.ConcurrencyToken, request.Reason), cancellationToken));

    [HttpGet("{id:long}/archive-dossier")]
    [ProducesResponseType<ProjectArchiveDossierDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProjectArchiveDossierDto>> ArchiveDossier(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectArchiveDossierQuery(id), cancellationToken));

    [HttpGet("{id}/history")]
    [ProducesResponseType<IReadOnlyList<ProjectStatusHistoryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ProjectStatusHistoryDto>>> GetHistory(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectStatusHistoryQuery(id), cancellationToken));

    [HttpGet("{id:long}/progress-analysis")]
    [AIPMS.Api.Filters.AiFeatureGate(AIPMS.Api.Filters.AiFeatureArea.ProgressRisk)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("ai-assistant")]
    [ProducesResponseType<ProjectProgressAnalysisDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProjectProgressAnalysisDto>> GetProgressAnalysis(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectProgressAnalysisQuery(id), cancellationToken));
}
