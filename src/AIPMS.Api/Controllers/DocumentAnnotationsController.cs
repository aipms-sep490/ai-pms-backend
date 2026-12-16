using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.DocumentAnnotations;
using AIPMS.Application.Features.DocumentAnnotations.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/projects/{projectId:long}/document-annotations")]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
[ProducesResponseType<ProblemDetails>(422)]
public sealed class DocumentAnnotationsController(IDocumentAnnotationService service) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<DocumentAnnotationListDto>(200)]
    public Task<DocumentAnnotationListDto> List(
        long projectId,
        [FromQuery] string targetType,
        [FromQuery] long targetId,
        [FromQuery] int fileVersion = 1,
        [FromQuery] string? visibility = null,
        [FromQuery] string? status = null,
        CancellationToken ct = default) =>
        service.ListAsync(projectId, targetType, targetId, fileVersion, visibility, status, ct);

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<DocumentAnnotationDto>(201)]
    public async Task<ActionResult<DocumentAnnotationDto>> Create(
        long projectId,
        [FromBody] CreateDocumentAnnotationRequest request,
        CancellationToken ct = default)
    {
        var created = await service.CreateAsync(projectId, request, ct);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    [HttpPost("publish-batch")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType<PublishAnnotationBatchResultDto>(200)]
    public Task<PublishAnnotationBatchResultDto> PublishBatch(
        long projectId,
        [FromBody] PublishAnnotationBatchRequest request,
        CancellationToken ct = default) =>
        service.PublishBatchAsync(projectId, request, ct);

    [HttpPatch("{id:long}")]
    [ProducesResponseType<DocumentAnnotationDto>(200)]
    public Task<DocumentAnnotationDto> Update(
        long projectId,
        long id,
        [FromBody] UpdateDocumentAnnotationRequest request,
        CancellationToken ct = default) =>
        service.UpdateAsync(projectId, id, request, ct);

    [HttpDelete("{id:long}")]
    [Authorize(Policy = AuthorizationPolicies.LecturerOnly)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Delete(long projectId, long id, CancellationToken ct = default)
    {
        await service.DeleteAsync(projectId, id, ct);
        return NoContent();
    }

    [HttpPost("{id:long}/replies")]
    [ProducesResponseType<DocumentAnnotationReplyDto>(201)]
    public async Task<ActionResult<DocumentAnnotationReplyDto>> AddReply(
        long projectId,
        long id,
        [FromBody] AddAnnotationReplyRequest request,
        CancellationToken ct = default)
    {
        var created = await service.AddReplyAsync(projectId, id, request, ct);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    [HttpPost("{id:long}/convert-to-task")]
    [Authorize(Policy = AuthorizationPolicies.StudentOnly)]
    [ProducesResponseType<ConvertAnnotationToTaskResultDto>(201)]
    public async Task<ActionResult<ConvertAnnotationToTaskResultDto>> ConvertToTask(
        long projectId,
        long id,
        [FromBody] ConvertAnnotationToTaskRequest request,
        CancellationToken ct = default)
    {
        var result = await service.ConvertToTaskAsync(projectId, id, request, ct);
        return StatusCode(StatusCodes.Status201Created, result);
    }

    [HttpGet("revision-checklist")]
    [ProducesResponseType<RevisionChecklistDto>(200)]
    public Task<RevisionChecklistDto> RevisionChecklist(
        long projectId,
        [FromQuery] string targetType,
        [FromQuery] long targetId,
        [FromQuery] int previousVersion = 1,
        CancellationToken ct = default) =>
        service.GetRevisionChecklistAsync(projectId, targetType, targetId, previousVersion, ct);

    [HttpGet("summary")]
    [ProducesResponseType<DocumentAnnotationSummaryDto>(200)]
    public Task<DocumentAnnotationSummaryDto> Summary(
        long projectId,
        [FromQuery] string? targetType = null,
        [FromQuery] string? targetIds = null,
        [FromQuery] bool includeItems = false,
        CancellationToken ct = default)
    {
        long[]? parsedIds = null;
        if (!string.IsNullOrWhiteSpace(targetIds))
        {
            parsedIds = targetIds
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => long.TryParse(s, out var id) && id > 0 ? id : 0L)
                .Where(id => id > 0)
                .Distinct()
                .ToArray();
        }
        return service.GetSummaryAsync(projectId, targetType, parsedIds, includeItems, ct);
    }
}
