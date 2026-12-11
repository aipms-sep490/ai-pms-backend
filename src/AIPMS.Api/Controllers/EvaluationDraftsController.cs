using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Evaluations.Commands;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Evaluations.Queries;
using AIPMS.Application.Features.Files;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[AIPMS.Api.Filters.V5Decommissioned]
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
public sealed class EvaluationDraftsController(ISender sender, IEvaluationAssignmentAccessService assignmentAccess) : ControllerBase
{
    /// <summary>Lists assignable evaluators for the selected evaluation period, in persisted academic scope.</summary>
    [HttpGet("api/v1/projects/{projectId:long}/eligible-evaluators")]
    [ProducesResponseType<PagedResult<EligibleEvaluatorDto>>(200)]
    public async Task<ActionResult<PagedResult<EligibleEvaluatorDto>>> EligibleEvaluators(long projectId,
        [FromQuery] long periodId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] long? componentId = null, [FromQuery] string? scope = null,
        [FromQuery] long? majorId = null, [FromQuery] long? studentId = null,
        [FromQuery] long? replacingAssignmentId = null, CancellationToken ct = default) =>
        Ok(await sender.Send(new GetEligibleEvaluatorsQuery(projectId, periodId, page, pageSize, componentId, scope, majorId, studentId, replacingAssignmentId), ct));

    [HttpPost("api/v1/projects/{projectId:long}/evaluation-assignments")]
    [ProducesResponseType<EvaluationAssignmentDto>(201)]
    public async Task<ActionResult<EvaluationAssignmentDto>> Assign(long projectId, AssignEvaluatorRequest request, CancellationToken ct) =>
        StatusCode(201, await sender.Send(new AssignEvaluatorCommand(projectId, request), ct));

    [HttpGet("api/v1/projects/{projectId:long}/evaluation-assignments")]
    [ProducesResponseType<PagedResult<EvaluationAssignmentDto>>(200)]
    public async Task<ActionResult<PagedResult<EvaluationAssignmentDto>>> Assignments(long projectId,
        [FromQuery] string? status = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await sender.Send(new GetEvaluationAssignmentsQuery(projectId, status, page, pageSize), ct));

    [HttpGet("api/v1/evaluation-assignments/my")]
    [ProducesResponseType<PagedResult<EvaluationAssignmentDto>>(200)]
    public async Task<ActionResult<PagedResult<EvaluationAssignmentDto>>> MyAssignments(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await sender.Send(new GetEvaluationAssignmentsQuery(null, "ACTIVE", page, pageSize), ct));

    [HttpPost("api/v1/evaluation-assignments/{id:long}/revoke")]
    [ProducesResponseType<EvaluationAssignmentDto>(200)]
    public async Task<ActionResult<EvaluationAssignmentDto>> Revoke(long id, RevokeEvaluatorRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new RevokeEvaluatorCommand(id, request), ct));

    [HttpPost("api/v1/evaluation-assignments/{id:long}/replace")]
    [ProducesResponseType<ReplaceEvaluatorResponse>(200)]
    public async Task<ActionResult<ReplaceEvaluatorResponse>> Replace(long id, ReplaceEvaluatorRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new ReplaceEvaluatorCommand(id, request), ct));

    [HttpGet("api/v1/evaluation-assignments/{id:long}")]
    public Task<EvaluationAssignmentDetailDto> AssignmentDetail(long id, CancellationToken ct) => assignmentAccess.GetAsync(id, ct);

    [HttpGet("api/v1/evaluation-assignments/{id:long}/evidence")]
    [ProducesResponseType<EvaluationAssignmentEvidenceDto>(200)]
    public Task<EvaluationAssignmentEvidenceDto> AssignmentEvidence(long id, CancellationToken ct) => assignmentAccess.EvidenceAsync(id, ct);

    [HttpGet("api/v1/evaluation-assignments/{id:long}/evidence/files/{fileId:long}")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    public async Task<IActionResult> DownloadEvidenceFile(long id, long fileId, CancellationToken ct)
    {
        var file = await assignmentAccess.DownloadEvidenceFileAsync(id, fileId, ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpGet("api/v1/evaluation-assignments/{id:long}/evidence/files/{fileId:long}/safe-preview")]
    [ProducesResponseType<OfficePreviewDto>(200)]
    public async Task<ActionResult<OfficePreviewDto>> SafePreviewEvidenceFile(long id, long fileId, CancellationToken ct) =>
        Ok(await assignmentAccess.SafePreviewEvidenceFileAsync(id, fileId, ct));

    [HttpPost("api/v1/evaluation-assignments/{id:long}/evaluation")]
    [ProducesResponseType<EvaluationDraftDto>(201)]
    public async Task<ActionResult<EvaluationDraftDto>> Create(long id, CancellationToken ct)
    {
        var draft = await sender.Send(new CreateEvaluationDraftCommand(id), ct);
        return CreatedAtAction(nameof(Get), new { id = draft.Id }, draft);
    }

    [HttpGet("api/v1/evaluations/{id:long}")]
    [ProducesResponseType<EvaluationDraftDto>(200)]
    public async Task<ActionResult<EvaluationDraftDto>> Get(long id, CancellationToken ct) =>
        Ok(await sender.Send(new GetEvaluationDraftQuery(id), ct));

    [HttpPut("api/v1/evaluations/{id:long}/draft")]
    [ProducesResponseType<EvaluationDraftDto>(200)]
    public async Task<ActionResult<EvaluationDraftDto>> Save(long id, SaveEvaluationDraftRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new SaveEvaluationDraftCommand(id, request), ct));

    [HttpGet("api/v1/projects/{projectId:long}/evaluations")]
    [ProducesResponseType<PagedResult<EvaluationDraftDto>>(200)]
    public async Task<ActionResult<PagedResult<EvaluationDraftDto>>> List(long projectId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await sender.Send(new GetProjectEvaluationsQuery(projectId, page, pageSize), ct));

    [HttpPost("api/v1/evaluations/{id:long}/finalize")]
    [ProducesResponseType<EvaluationDraftDto>(200)]
    public async Task<ActionResult<EvaluationDraftDto>> FinalizeEvaluation(long id, FinalizeEvaluationRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new FinalizeEvaluationCommand(id, request), ct));

    [HttpPost("api/v1/projects/{projectId:long}/evaluations/batch-finalize")]
    [ProducesResponseType<BatchFinalizeEvaluationsResponse>(200)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<ActionResult<BatchFinalizeEvaluationsResponse>> BatchFinalize(long projectId, BatchFinalizeEvaluationsRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new BatchFinalizeEvaluationsCommand(projectId, request), ct));

    [HttpGet("api/v1/projects/{projectId:long}/scoring-workbench")]
    [ProducesResponseType<ProjectScoringWorkbenchDto>(200)]
    public Task<ProjectScoringWorkbenchDto> ScoringWorkbench(long projectId, CancellationToken ct) =>
        assignmentAccess.GetWorkbenchAsync(projectId, ct);
}
