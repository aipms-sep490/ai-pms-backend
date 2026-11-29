using AIPMS.Application.Features.AiTelemetry.DTOs;

namespace AIPMS.Application.Features.AiTelemetry.Abstractions;

public interface IAiTelemetryService
{
    Task<AiTelemetrySummaryDto> GetSummaryAsync(int windowDays = 30, CancellationToken ct = default);
    Task<IReadOnlyList<AiEvalRunDto>> GetEvalRunsAsync(int limit = 20, CancellationToken ct = default);
    Task<ReindexKnowledgeEmbeddingsResultDto> ReindexPublishedKnowledgeEmbeddingsAsync(CancellationToken ct = default);
}
