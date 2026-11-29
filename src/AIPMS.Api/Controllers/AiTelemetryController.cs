using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.AiTelemetry.Abstractions;
using AIPMS.Application.Features.AiTelemetry.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Route("api/v1/ai/telemetry")]
[Authorize(Roles = $"{AppRoles.Admin},{AppRoles.DepartmentStaff}")]
public sealed class AiTelemetryController(IAiTelemetryService telemetryService) : ControllerBase
{
    [HttpGet("summary")]
    [ProducesResponseType<AiTelemetrySummaryDto>(200)]
    public Task<AiTelemetrySummaryDto> GetSummary([FromQuery] int days = 30, CancellationToken ct = default) =>
        telemetryService.GetSummaryAsync(days, ct);

    [HttpGet("eval-reports")]
    [ProducesResponseType<IReadOnlyList<AiEvalRunDto>>(200)]
    public Task<IReadOnlyList<AiEvalRunDto>> GetEvalReports([FromQuery] int limit = 20, CancellationToken ct = default) =>
        telemetryService.GetEvalRunsAsync(limit, ct);

    [HttpPost("reindex-knowledge-embeddings")]
    [ProducesResponseType<ReindexKnowledgeEmbeddingsResultDto>(200)]
    public Task<ReindexKnowledgeEmbeddingsResultDto> ReindexKnowledgeEmbeddings(CancellationToken ct = default) =>
        telemetryService.ReindexPublishedKnowledgeEmbeddingsAsync(ct);
}
