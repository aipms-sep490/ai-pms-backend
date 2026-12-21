using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.AiTelemetry.Abstractions;
using AIPMS.Application.Features.AiTelemetry.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AIPMS.Infrastructure.Services;

internal sealed class AiTelemetryService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IAuditTrail audit,
    IMlProgressRiskPredictor riskPredictor,
    IEmbeddingProvider embeddingProvider,
    IHybridTextRetriever hybridRetriever,
    IConfiguration configuration,
    TimeProvider clock) : IAiTelemetryService
{
    private static readonly Dictionary<string, string> FeatureLabelsVi = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ACADEMIC_RAG"] = "Trợ lý học vụ & Hybrid RAG",
        ["PROGRESS_ANALYSIS"] = "Dự báo rủi ro tiến độ (ML/Rule)",
        ["PROJECT_ASK"] = "Hỏi đáp ngữ cảnh đồ án",
        ["DELIVERABLE_REVIEW"] = "Rà soát hạng mục theo Rubric",
        ["REPORT_SUMMARY"] = "Tóm tắt báo cáo tiến độ",
        ["AI_COPILOT_SNAPSHOT"] = "AI Suite Copilot (Đề tài/Chấm điểm/Lịch)",
        ["DEFENSE_PREP"] = "Luyện phản biện bảo vệ",
        ["GATE_SCRIPT_DRAFT"] = "Soạn kịch bản phiên Gate",
        ["RUBRIC_GRADING_COPILOT"] = "Rà soát minh chứng theo Rubric",
        ["SCORE_CALIBRATION"] = "Kiểm tra nhất quán điểm hội đồng",
        ["SUBMISSION_PREFLIGHT"] = "Kiểm tra sẵn sàng nộp hồ sơ",
        ["DEPARTMENT_BRIEF"] = "Bản tin điều hành Khoa",
        ["TEAM_SKILL_GAP"] = "Phân tích năng lực đội hình",
        ["WORKING_AGREEMENT"] = "Soạn thỏa thuận nhóm",
        ["REPORT_DRAFT"] = "Soạn nháp báo cáo tiến độ",
        ["CONTRIBUTION_FAIRNESS"] = "Rà soát công bằng đóng góp",
    };

    public async Task<AiTelemetrySummaryDto> GetSummaryAsync(int windowDays = 30, CancellationToken ct = default)
    {
        var viewer = await RequireTelemetryViewerAsync(ct);
        var clampedDays = Math.Clamp(windowDays, 1, 365);
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-clampedDays);

        var aiRunsQuery = db.Set<AiRun>().AsNoTracking().Where(r => r.StartedAt >= since);
        var knowledgeRunsQuery = db.AcademicKnowledgeQueryRuns.AsNoTracking().Where(r => r.StartedAt >= since);
        var copilotRunsQuery = db.Set<AiCopilotSnapshot>().AsNoTracking().Where(s => s.CreatedAt >= since);

        // E2E-58: Scope telemetry to actor's department when viewer is DEPARTMENT_STAFF (not ADMIN).
        if (!viewer.IsAdmin && viewer.DepartmentId is long deptId)
        {
            var deptProjectIds = db.Projects.AsNoTracking()
                .Where(p => p.ProjectMajors.Any(pm => pm.Major.DepartmentId == deptId)
                    || db.Set<ProjectRegistrationSnapshot>().Any(s => s.ProjectId == p.Id && s.LeadDepartmentId == deptId))
                .Select(p => p.Id);
            var deptUserIds = db.Users.AsNoTracking().Where(u => u.DepartmentId == deptId).Select(u => u.Id);
            aiRunsQuery = aiRunsQuery.Where(r => deptProjectIds.Contains(r.ProjectId));
            knowledgeRunsQuery = knowledgeRunsQuery.Where(r => deptUserIds.Contains(r.ActorId));
            copilotRunsQuery = copilotRunsQuery.Where(s => (s.ProjectId.HasValue && deptProjectIds.Contains(s.ProjectId.Value)) || deptUserIds.Contains(s.CreatedBy));
        }

        var aiRuns = await aiRunsQuery
            .Select(r => new RunSample(
                r.Kind,
                r.Status,
                r.ModelVersion ?? "UNKNOWN",
                r.StartedAt,
                r.CompletedAt,
                null))
            .ToArrayAsync(ct);

        var knowledgeRuns = await knowledgeRunsQuery
            .Select(r => new RunSample(
                "ACADEMIC_RAG",
                r.Status,
                r.ModelVersion ?? "UNKNOWN",
                r.StartedAt,
                r.CompletedAt,
                r.FeedbackRating))
            .ToArrayAsync(ct);

        // REM-01: Pass CompletedAt = null (snapshots have no duration) and group by actual FeatureKey instead of a single bucket.
        var copilotRuns = await copilotRunsQuery
            .Select(s => new RunSample(
                string.IsNullOrWhiteSpace(s.FeatureKey) ? "AI_COPILOT_SNAPSHOT" : s.FeatureKey,
                s.Status,
                s.ModelVersion ?? "UNKNOWN",
                s.CreatedAt,
                null,
                null))
            .ToArrayAsync(ct);

        var allRuns = aiRuns.Concat(knowledgeRuns).Concat(copilotRuns).ToArray();

        // KPI metrics
        var total = allRuns.Length;
        var completed = allRuns.Count(r => string.Equals(r.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase));
        var fallback = allRuns.Count(r => string.Equals(r.Status, "FALLBACK", StringComparison.OrdinalIgnoreCase));
        var insufficient = allRuns.Count(r => string.Equals(r.Status, "INSUFFICIENT_EVIDENCE", StringComparison.OrdinalIgnoreCase));
        var failed = allRuns.Count(r => string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(r.Status, "ERROR", StringComparison.OrdinalIgnoreCase));

        var latencies = allRuns
            .Select(GetLatencyMs)
            .Where(ms => ms.HasValue)
            .Select(ms => ms!.Value)
            .OrderBy(v => v)
            .ToArray();

        var rated = knowledgeRuns.Where(r => r.FeedbackRating is 1 or -1).ToArray();
        var positive = rated.Count(r => r.FeedbackRating == 1);
        var negative = rated.Count(r => r.FeedbackRating == -1);

        var kpi = new AiTelemetryKpiDto(
            TotalRuns: total,
            CompletedRuns: completed,
            FallbackRuns: fallback,
            InsufficientEvidenceRuns: insufficient,
            FailedRuns: failed,
            CompletionRate: total > 0 ? Math.Round((double)completed / total, 4) : 0.0,
            FallbackRate: total > 0 ? Math.Round((double)fallback / total, 4) : 0.0,
            LatencyP50Ms: Percentile(latencies, 0.50),
            LatencyP95Ms: Percentile(latencies, 0.95),
            RatedFeedbackCount: rated.Length,
            PositiveFeedbackCount: positive,
            NegativeFeedbackCount: negative,
            SatisfactionRate: rated.Length > 0 ? Math.Round((double)positive / rated.Length, 4) : null);

        // Vector index health across published knowledge docs
        var publishedDocs = await db.AcademicKnowledgeDocuments.AsNoTracking()
            .CountAsync(d => d.Status == "PUBLISHED", ct);
        var chunkStats = await db.AcademicKnowledgeChunks.AsNoTracking()
            .Where(c => c.DocumentVersion.Status == "PUBLISHED" && c.DocumentVersion.Document.Status == "PUBLISHED")
            .Select(c => new { HasEmb = c.EmbeddingJson != null && c.EmbeddingJson != "", c.EmbeddingModel, c.EmbeddingDim })
            .ToArrayAsync(ct);

        var embeddedCount = chunkStats.Count(c => c.HasEmb);
        var vectorHealth = new AiVectorIndexHealthDto(
            PublishedDocuments: publishedDocs,
            PublishedChunks: chunkStats.Length,
            EmbeddedChunks: embeddedCount,
            CoverageRate: chunkStats.Length > 0 ? Math.Round((double)embeddedCount / chunkStats.Length, 4) : 0.0,
            ActiveEmbeddingModel: chunkStats.FirstOrDefault(c => c.HasEmb)?.EmbeddingModel ?? embeddingProvider.ModelId,
            ActiveEmbeddingDim: chunkStats.FirstOrDefault(c => c.HasEmb)?.EmbeddingDim ?? embeddingProvider.Dimension);

        var embeddingRuntime = new AiEmbeddingRuntimeInfoDto(
            ModelId: embeddingProvider.ModelId,
            Dimension: embeddingProvider.Dimension,
            IsSemanticActive: embeddingProvider.IsSemanticActive,
            ProviderMode: configuration["AiAssistant:Embedding:Provider"] ?? "LocalOnnx");

        // Breakdown by ModelVersion
        var byModel = allRuns
            .GroupBy(r => string.IsNullOrWhiteSpace(r.ModelVersion) ? "UNKNOWN" : r.ModelVersion, StringComparer.Ordinal)
            .Select(g =>
            {
                var gRuns = g.ToArray();
                var gComp = gRuns.Count(r => string.Equals(r.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase));
                var gFall = gRuns.Count(r => string.Equals(r.Status, "FALLBACK", StringComparison.OrdinalIgnoreCase));
                var gIns = gRuns.Count(r => string.Equals(r.Status, "INSUFFICIENT_EVIDENCE", StringComparison.OrdinalIgnoreCase));
                var gLat = gRuns.Select(GetLatencyMs).Where(ms => ms.HasValue).Select(ms => ms!.Value).OrderBy(v => v).ToArray();
                return new AiModelVersionBreakdownDto(
                    ModelVersion: g.Key,
                    TotalRuns: gRuns.Length,
                    CompletedRuns: gComp,
                    FallbackRuns: gFall,
                    InsufficientEvidenceRuns: gIns,
                    CompletionRate: gRuns.Length > 0 ? Math.Round((double)gComp / gRuns.Length, 4) : 0.0,
                    LatencyP50Ms: Percentile(gLat, 0.50),
                    LatencyP95Ms: Percentile(gLat, 0.95),
                    PositiveFeedback: gRuns.Count(r => r.FeedbackRating == 1),
                    NegativeFeedback: gRuns.Count(r => r.FeedbackRating == -1));
            })
            .OrderByDescending(x => x.TotalRuns)
            .ToArray();

        // Breakdown by FeatureKind
        var byKind = allRuns
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Kind) ? "OTHER" : r.Kind, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var gRuns = g.ToArray();
                var gComp = gRuns.Count(r => string.Equals(r.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase));
                var gFall = gRuns.Count(r => string.Equals(r.Status, "FALLBACK", StringComparison.OrdinalIgnoreCase));
                var gLat = gRuns.Select(GetLatencyMs).Where(ms => ms.HasValue).Select(ms => ms!.Value).OrderBy(v => v).ToArray();
                return new AiFeatureKindBreakdownDto(
                    FeatureKind: g.Key,
                    LabelVi: FeatureLabelsVi.GetValueOrDefault(g.Key, g.Key),
                    TotalRuns: gRuns.Length,
                    CompletedRuns: gComp,
                    FallbackRuns: gFall,
                    CompletionRate: gRuns.Length > 0 ? Math.Round((double)gComp / gRuns.Length, 4) : 0.0,
                    LatencyP50Ms: Percentile(gLat, 0.50));
            })
            .OrderByDescending(x => x.TotalRuns)
            .ToArray();

        // Daily trend (last 14 active days or window)
        var daily = allRuns
            .GroupBy(r => r.StartedAt.ToString("yyyy-MM-dd"))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .TakeLast(14)
            .Select(g =>
            {
                var gRuns = g.ToArray();
                var gLat = gRuns.Select(GetLatencyMs).Where(ms => ms.HasValue).Select(ms => ms!.Value).ToArray();
                return new AiDailyTrendPointDto(
                    Date: g.Key,
                    TotalRuns: gRuns.Length,
                    CompletedRuns: gRuns.Count(r => string.Equals(r.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)),
                    FallbackRuns: gRuns.Count(r => string.Equals(r.Status, "FALLBACK", StringComparison.OrdinalIgnoreCase)),
                    AvgLatencyMs: gLat.Length > 0 ? Math.Round(gLat.Average(), 1) : null);
            })
            .ToArray();

        var evalRuns = await ReadEvalRunsInternalAsync(15, ct);

        var safetyFlags = new AiSafetyFlagsSnapshotDto(
            VerifiedAtUtc: now,
            ScoringAiEnabled: configuration.GetValue<bool?>("AiAssistant:ScoringAiEnabled") ?? false,
            AutoGradingEnabled: configuration.GetValue<bool?>("AiAssistant:AutoGradingEnabled") ?? false,
            RubricScoreSuggestionEnabled: configuration.GetValue<bool?>("AiAssistant:RubricScoreSuggestionEnabled") ?? false,
            PeerScoreWeightingEnabled: configuration.GetValue<bool?>("AiAssistant:PeerScoreWeightingEnabled") ?? false,
            DefenseScorePredictionEnabled: configuration.GetValue<bool?>("AiAssistant:DefenseScorePredictionEnabled") ?? false,
            RiskAlertEnabled: (configuration.GetValue<bool?>("RiskAlert:Enabled") ?? true)
                && (configuration.GetValue<bool?>("AiAssistant:ProgressRiskEnabled") ?? true));

        return new AiTelemetrySummaryDto(
            GeneratedAtUtc: now,
            WindowDays: clampedDays,
            Kpi: kpi,
            VectorIndexHealth: vectorHealth,
            RiskModelInfo: riskPredictor.GetModelInfo(),
            EmbeddingRuntime: embeddingRuntime,
            ByModelVersion: byModel,
            ByFeatureKind: byKind,
            DailyTrends: daily,
            RecentEvalRuns: evalRuns,
            SafetyFlags: safetyFlags);
    }

    public async Task<IReadOnlyList<AiEvalRunDto>> GetEvalRunsAsync(int limit = 20, CancellationToken ct = default)
    {
        await RequireTelemetryViewerAsync(ct);
        return await ReadEvalRunsInternalAsync(Math.Clamp(limit, 1, 100), ct);
    }

    public async Task<ReindexKnowledgeEmbeddingsResultDto> ReindexPublishedKnowledgeEmbeddingsAsync(CancellationToken ct = default)
    {
        var actorId = await RequireTelemetryViewerAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;

        var publishedVersions = await db.AcademicKnowledgeDocumentVersions
            .Include(v => v.Document)
            .Include(v => v.Chunks)
            .Where(v => v.Status == "PUBLISHED" && v.Document.Status == "PUBLISHED")
            .ToArrayAsync(ct);

        var chunkCount = 0;
        foreach (var version in publishedVersions)
        {
            if (version.Chunks.Count == 0 && !string.IsNullOrWhiteSpace(version.Content))
            {
                version.Chunks.Add(new AcademicKnowledgeChunk
                {
                    Ordinal = 0,
                    Heading = "Nội dung chính",
                    Content = version.Content.Trim(),
                    SearchText = version.Content.Trim().ToLowerInvariant()
                });
            }

            foreach (var chunk in version.Chunks)
            {
                var combined = string.IsNullOrWhiteSpace(chunk.Heading)
                    ? $"{version.Document.Title}\n{chunk.Content}"
                    : $"{version.Document.Title} - {chunk.Heading}\n{chunk.Content}";
                chunk.SearchText = chunk.Content.Trim().ToLowerInvariant();
                chunk.NormalizedSearchText = hybridRetriever.NormalizeForSearch(combined);
                var vec = await embeddingProvider.EmbedPassageAsync(combined, ct);
                chunk.EmbeddingJson = JsonSerializer.Serialize(vec);
                chunk.EmbeddingModel = embeddingProvider.ModelId;
                chunk.EmbeddingDim = vec.Length;
                chunkCount++;
            }

            db.Add(new AcademicKnowledgeIndexJob
            {
                DocumentVersionId = version.Id,
                Status = "COMPLETED",
                CreatedAt = now,
                CompletedAt = now
            });
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry(
            actorId.UserId,
            "AI_KNOWLEDGE_EMBEDDINGS_REINDEXED",
            "KNOWLEDGE_CORPUS",
            null,
            new Dictionary<string, object?>
            {
                ["documents"] = publishedVersions.Length,
                ["chunks"] = chunkCount,
                ["embeddingModel"] = embeddingProvider.ModelId,
                ["semanticActive"] = embeddingProvider.IsSemanticActive
            }), ct);

        return new ReindexKnowledgeEmbeddingsResultDto(
            ProcessedDocuments: publishedVersions.Length,
            ReindexedChunks: chunkCount,
            EmbeddingModel: embeddingProvider.ModelId,
            EmbeddingDim: embeddingProvider.Dimension,
            IsSemanticActive: embeddingProvider.IsSemanticActive,
            CompletedAtUtc: now);
    }

    private async Task<IReadOnlyList<AiEvalRunDto>> ReadEvalRunsInternalAsync(int limit, CancellationToken ct)
    {
        try
        {
            var rows = await db.AiEvalRuns.AsNoTracking()
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.Id)
                .Take(limit)
                .ToArrayAsync(ct);

            return rows.Select(e => new AiEvalRunDto(
                e.Id,
                e.EvalKind,
                e.ModelVersion,
                e.DatasetVersion,
                e.Status,
                e.PrimaryMetricValue,
                e.PrimaryMetricName,
                e.BaselineMetricValue,
                e.GainOverBaseline,
                e.MetricsJson,
                e.CreatedAt)).ToArray();
        }
        catch
        {
            // Graceful fallback if ai_eval_runs migration has not been applied yet on a legacy test DB.
            return [];
        }
    }

    private async Task<(long UserId, bool IsAdmin, long? DepartmentId)> RequireTelemetryViewerAsync(CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not long userId)
            throw new UnauthorizedException();

        var allowed = new[] { AppRoles.Admin, AppRoles.DepartmentStaff };
        var userInfo = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.DepartmentId,
                Roles = u.UserRoleUsers.Select(r => r.Role.Code).ToArray()
            })
            .SingleOrDefaultAsync(ct);
        var isAdmin = userInfo?.Roles.Contains(AppRoles.Admin, StringComparer.Ordinal) == true;
        var isStaff = userInfo?.Roles.Contains(AppRoles.DepartmentStaff, StringComparer.Ordinal) == true;
        if (!isAdmin && !isStaff)
            throw new ForbiddenException("Chỉ Quản trị viên hoặc Cán bộ bộ môn được xem bảng giám sát chất lượng AI / MLOps.");

        return (userId, isAdmin, userInfo?.DepartmentId);
    }

    private static double? GetLatencyMs(RunSample r)
    {
        if (!r.CompletedAt.HasValue) return null;
        var ms = (r.CompletedAt.Value - r.StartedAt).TotalMilliseconds;
        return ms is >= 0 and <= 600_000 ? Math.Round(ms, 1) : null;
    }

    private static double? Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return null;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        idx = Math.Clamp(idx, 0, sorted.Length - 1);
        return Math.Round(sorted[idx], 1);
    }

    private sealed record RunSample(
        string Kind,
        string Status,
        string ModelVersion,
        DateTime StartedAt,
        DateTime? CompletedAt,
        short? FeedbackRating);
}
