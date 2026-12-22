using AIPMS.Application.Abstractions.AI;

namespace AIPMS.Application.Features.AiTelemetry.DTOs;

public sealed record AiTelemetrySummaryDto(
    DateTime GeneratedAtUtc,
    int WindowDays,
    AiTelemetryKpiDto Kpi,
    AiVectorIndexHealthDto VectorIndexHealth,
    ProgressRiskModelInfo RiskModelInfo,
    AiEmbeddingRuntimeInfoDto EmbeddingRuntime,
    IReadOnlyList<AiModelVersionBreakdownDto> ByModelVersion,
    IReadOnlyList<AiFeatureKindBreakdownDto> ByFeatureKind,
    IReadOnlyList<AiDailyTrendPointDto> DailyTrends,
    IReadOnlyList<AiEvalRunDto> RecentEvalRuns,
    AiSafetyFlagsSnapshotDto? SafetyFlags = null);

public sealed record AiSafetyFlagsSnapshotDto(
    DateTime VerifiedAtUtc,
    bool ScoringAiEnabled,
    bool AutoGradingEnabled,
    bool RubricScoreSuggestionEnabled,
    bool PeerScoreWeightingEnabled,
    bool DefenseScorePredictionEnabled,
    bool RiskAlertEnabled);

public sealed record AiTelemetryKpiDto(
    int TotalRuns,
    int CompletedRuns,
    int FallbackRuns,
    int InsufficientEvidenceRuns,
    int FailedRuns,
    double CompletionRate,
    double FallbackRate,
    double? LatencyP50Ms,
    double? LatencyP95Ms,
    int RatedFeedbackCount,
    int PositiveFeedbackCount,
    int NegativeFeedbackCount,
    double? SatisfactionRate);

public sealed record AiVectorIndexHealthDto(
    int PublishedDocuments,
    int PublishedChunks,
    int EmbeddedChunks,
    double CoverageRate,
    string? ActiveEmbeddingModel,
    int? ActiveEmbeddingDim);

public sealed record AiEmbeddingRuntimeInfoDto(
    string ModelId,
    int Dimension,
    bool IsSemanticActive,
    string ProviderMode);

public sealed record AiModelVersionBreakdownDto(
    string ModelVersion,
    int TotalRuns,
    int CompletedRuns,
    int FallbackRuns,
    int InsufficientEvidenceRuns,
    double CompletionRate,
    double? LatencyP50Ms,
    double? LatencyP95Ms,
    int PositiveFeedback,
    int NegativeFeedback);

public sealed record AiFeatureKindBreakdownDto(
    string FeatureKind,
    string LabelVi,
    int TotalRuns,
    int CompletedRuns,
    int FallbackRuns,
    double CompletionRate,
    double? LatencyP50Ms);

public sealed record AiDailyTrendPointDto(
    string Date,
    int TotalRuns,
    int CompletedRuns,
    int FallbackRuns,
    double? AvgLatencyMs);

public sealed record AiEvalRunDto(
    long Id,
    string EvalKind,
    string ModelVersion,
    string DatasetVersion,
    string Status,
    double? PrimaryMetricValue,
    string? PrimaryMetricName,
    double? BaselineMetricValue,
    double? GainOverBaseline,
    string MetricsJson,
    DateTime CreatedAtUtc);

public sealed record ReindexKnowledgeEmbeddingsResultDto(
    int ProcessedDocuments,
    int ReindexedChunks,
    string EmbeddingModel,
    int EmbeddingDim,
    bool IsSemanticActive,
    DateTime CompletedAtUtc);
