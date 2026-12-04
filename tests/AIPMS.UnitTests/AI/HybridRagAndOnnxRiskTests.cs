using System.Text.Json;
using AIPMS.AI.Configuration;
using AIPMS.AI.Embeddings;
using AIPMS.AI.Retrieval;
using AIPMS.AI.Services;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Features.Topics.DTOs;
using AIPMS.Infrastructure.Services.Topics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIPMS.UnitTests.AI;

public sealed class HybridRagAndOnnxRiskTests
{
    [Fact]
    public void Bm25HybridRrf_HandlesDiacriticInsensitiveVietnameseAndSemanticFusion()
    {
        var retriever = new Bm25HybridRrfRetriever();
        var corpus = new[]
        {
            new HybridDocumentItem("doc-plagiarism", "Quy định kiểm tra đạo văn khóa luận tốt nghiệp tối đa 20% trùng lặp.", null, [0.95f, 0.10f, 0.05f]),
            new HybridDocumentItem("doc-defense", "Hội đồng bảo vệ đồ án gồm 5 thành viên và thời lượng trình bày 15 phút.", null, [0.10f, 0.95f, 0.05f]),
            new HybridDocumentItem("doc-appeal", "Sinh viên có quyền gửi đơn phúc khảo kết quả chấm trong vòng 7 ngày.", null, [0.05f, 0.10f, 0.95f]),
        };

        // Query without Vietnamese diacritics
        var hits = retriever.Rank(
            "quy dinh dao van khoa luan",
            queryEmbedding: [0.92f, 0.12f, 0.04f],
            corpus,
            topK: 3);

        Assert.NotEmpty(hits);
        Assert.Equal("doc-plagiarism", hits[0].Id);
        Assert.True(hits[0].Bm25Score > 0);
        Assert.True(hits[0].DenseScore > 0.9);
        Assert.True(hits[0].RrfScore > hits[^1].RrfScore);

        // Pure semantic paraphrase query (zero lexical overlap with doc-defense)
        var semanticHits = retriever.Rank(
            "presentation duration before graduation jury",
            queryEmbedding: [0.08f, 0.96f, 0.04f],
            corpus,
            topK: 2,
            minBm25OrDenseFloor: 0.75);

        Assert.NotEmpty(semanticHits);
        Assert.Equal("doc-defense", semanticHits[0].Id);
    }

    [Fact]
    public void Bm25HybridRrf_FiltersOutOfScopeWhenBelowDenseFloorAndNoLexicalMatch()
    {
        var retriever = new Bm25HybridRrfRetriever();
        var corpus = new[]
        {
            new HybridDocumentItem("doc-1", "Quy chế chấm điểm Review Gate 2 theo rubric bộ môn.", null, [1.0f, 0.0f, 0.0f]),
        };

        var hits = retriever.Rank(
            "gia gui xe may o bai do xe truong",
            queryEmbedding: [0.20f, 0.95f, 0.24f],
            corpus,
            topK: 3,
            minBm25OrDenseFloor: 0.78);

        Assert.Empty(hits);
    }

    [Fact]
    public async Task HashedNgramFallback_ProducesNormalized384DimVectors()
    {
        var provider = new HashedNgramEmbeddingProvider();
        var v1 = await provider.EmbedQueryAsync("Quy định nộp khóa luận tốt nghiệp");
        var v2 = await provider.EmbedPassageAsync("Quy định nộp khóa luận tốt nghiệp và tài liệu bàn giao");
        var v3 = await provider.EmbedPassageAsync("Lịch thi đấu bóng đá ngoại hạng anh");

        Assert.Equal(384, v1.Length);
        var norm = Math.Sqrt(v1.Sum(x => x * x));
        Assert.InRange(norm, 0.99, 1.01);
        Assert.True(Bm25HybridRrfRetriever.CosineSimilarity(v1, v2) > Bm25HybridRrfRetriever.CosineSimilarity(v1, v3));
    }

    [Fact]
    public async Task TopicSimilarity_HybridSelectSurfacesSemanticMatchOverUnrelatedCandidates()
    {
        var provider = new StubSemanticTopicEmbeddingProvider();
        var retriever = new Bm25HybridRrfRetriever();

        var input = new TopicAiSimilarityRequest(
            TeamId: 1,
            Title: "Hệ thống điểm danh sinh viên bằng nhận diện khuôn mặt",
            ProblemStatement: "Điểm danh thủ công tốn thời gian.",
            Objectives: "Tự động điểm danh qua camera.",
            ExpectedOutput: "Ứng dụng AI điểm danh.",
            Domain: "Computer Vision",
            Keywords: ["face recognition", "attendance"]);

        var candidates = Enumerable.Range(1, 15)
            .Select(i => new TopicSimilarityCandidate(
                Id: i,
                SourceType: "TOPIC",
                Title: i == 14
                    ? "Facial recognition student attendance management platform"
                    : $"Unrelated commerce inventory system number {i}",
                SemesterCode: "2026A",
                ProblemStatement: i == 14 ? "Automated classroom check-in using camera AI" : "Retail warehouse tracking",
                Objectives: null,
                ExpectedOutput: null,
                Domain: i == 14 ? "AI" : "ERP",
                Keywords: i == 14 ? ["camera", "student"] : ["erp", "retail"]))
            .ToArray();

        var selected = await TopicSimilarityAnalyzer.SelectHybridAsync(input, candidates, provider, retriever, CancellationToken.None);

        Assert.Equal(TopicSimilarityAnalyzer.MaxCandidates, selected.Length);
        Assert.Contains(selected, c => c.Id == 14);
        Assert.Equal(14, selected[0].Id);
    }

    [Fact]
    public void OnnxProgressRiskPredictor_LoadsArtifactAndMatchesPythonParityVectors()
    {
        var repoRoot = FindRepoRoot();
        var onnxPath = Path.Combine(repoRoot, "src", "AIPMS.AI", "Models", "Artifacts", "progress_risk_ensemble.onnx");
        var parityPath = Path.Combine(repoRoot, "ml", "progress-risk", "artifacts", "onnx_parity_vectors.json");

        Assert.True(File.Exists(onnxPath), $"Expected ONNX model artifact at {onnxPath}");
        Assert.True(File.Exists(parityPath), $"Expected ONNX parity vectors at {parityPath}");

        var options = Options.Create(new AiAssistantOptions { ProgressRiskOnnxModelPath = onnxPath });
        using var predictor = new OnnxProgressRiskPredictor(options, NullLogger<OnnxProgressRiskPredictor>.Instance);

        Assert.True(predictor.IsAvailable);
        var info = predictor.GetModelInfo();
        Assert.True(info.IsLoaded);
        Assert.Equal("ONNX_ENSEMBLE_V1", info.ModelVersion);
        Assert.Equal("FEATURE_SET_2.0", info.FeatureVersion);
        Assert.NotEmpty(info.TopShapFeatures);
        Assert.True(info.MacroF1 >= 0.80);

        using var doc = JsonDocument.Parse(File.ReadAllText(parityPath));
        var vectors = doc.RootElement.GetProperty("vectors").EnumerateArray().ToArray();
        Assert.NotEmpty(vectors);

        foreach (var v in vectors)
        {
            var f = v.GetProperty("features").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var expectedLabel = v.GetProperty("expected_label").GetString()!;
            var expectedProbs = v.GetProperty("expected_probabilities").EnumerateArray().Select(x => x.GetDouble()).ToArray();

            var features = new ProgressRiskMlFeatures(
                f[0], f[1], f[2], f[3], f[4], f[5], f[6],
                f[7], f[8], f[9], f[10], f[11], f[12], f[13]);

            var pred = predictor.Predict(features);
            Assert.NotNull(pred);
            Assert.Equal(expectedLabel, pred!.RiskLevel);
            Assert.InRange(pred.RiskScore, 0.0, 100.0);
            Assert.NotEmpty(pred.TopContributors);

            string[] labels = ["LOW", "MEDIUM", "HIGH", "CRITICAL"];
            for (var c = 0; c < 4; c++)
            {
                var diff = Math.Abs(pred.ClassProbabilities[labels[c]] - expectedProbs[c]);
                Assert.True(diff < 1e-3, $"Parity drift for class {labels[c]}: actual={pred.ClassProbabilities[labels[c]]}, expected={expectedProbs[c]}");
            }
        }

        // Domain sanity checks: Healthy vs Crisis
        var healthy = predictor.Predict(new ProgressRiskMlFeatures(
            OverdueTaskRatio: 0.02, AverageTaskDelayDays: 0.0, BlockedTaskRatio: 0.0,
            MilestoneCompletionRate: 0.90, MilestoneDelayDays: 0.0, MilestoneNearDueCount: 0,
            MeetingFrequencyCount: 8, UnassignedTaskRatio: 0.0, StaleTaskRatio: 0.02,
            MissingDeliverableRatio: 0.0, RepeatedReturnRatio: 0.0, MissedMeetingCount: 0,
            DeadlineCoverageRatio: 0.98, TaskCompletionRate: 0.88));
        Assert.Equal("LOW", healthy!.RiskLevel);

        var crisis = predictor.Predict(new ProgressRiskMlFeatures(
            OverdueTaskRatio: 0.75, AverageTaskDelayDays: 18.0, BlockedTaskRatio: 0.50,
            MilestoneCompletionRate: 0.15, MilestoneDelayDays: 14.0, MilestoneNearDueCount: 3,
            MeetingFrequencyCount: 0, UnassignedTaskRatio: 0.40, StaleTaskRatio: 0.65,
            MissingDeliverableRatio: 0.85, RepeatedReturnRatio: 0.45, MissedMeetingCount: 4,
            DeadlineCoverageRatio: 0.50, TaskCompletionRate: 0.10));
        Assert.Equal("CRITICAL", crisis!.RiskLevel);
        Assert.True(crisis.RiskScore > healthy.RiskScore + 50.0);
    }

    [Fact]
    public void OnnxProgressRiskPredictor_WhenExplicitPathMissing_DoesNotFallbackToBundledModel()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-onnx-{Guid.NewGuid():N}", "progress_risk_ensemble.onnx");
        var options = Options.Create(new AiAssistantOptions { ProgressRiskOnnxModelPath = missingPath });
        using var predictor = new OnnxProgressRiskPredictor(options, NullLogger<OnnxProgressRiskPredictor>.Instance);

        Assert.False(predictor.IsAvailable);
        Assert.False(predictor.GetModelInfo().IsLoaded);
        var pred = predictor.Predict(new ProgressRiskMlFeatures(
            0.1, 1.0, 0.0, 0.8, 0.0, 0, 4, 0.0, 0.05, 0.0, 0.0, 0, 0.9, 0.8));
        Assert.Null(pred);
    }

    [Fact]
    public async Task OnnxMultilingualEmbeddingProvider_LoadsRealE5ModelWhenPresentOnHost()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("AIPMS_E5_MODEL_DIR") ?? "",
            "/var/lib/aipms/models/multilingual-e5-small",
            @"\\wsl.localhost\Ubuntu-24.04\home\khaine161\.local\share\aipms\models\multilingual-e5-small",
        };
        var modelDir = candidates.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "model_quantized.onnx")));
        if (modelDir is null) return; // Skip cleanly on machines without local 115MB model

        var opts = Options.Create(new AiAssistantOptions
        {
            Embedding = new EmbeddingOptions { Provider = "LocalOnnx", ModelPath = modelDir }
        });
        using var provider = new OnnxMultilingualEmbeddingProvider(opts, NullLogger<OnnxMultilingualEmbeddingProvider>.Instance);

        Assert.True(provider.IsSemanticActive, "Expected OnnxMultilingualEmbeddingProvider to load real E5 ONNX + SentencePiece model.");
        var q = await provider.EmbedQueryAsync("Hệ thống điểm danh sinh viên bằng nhận diện khuôn mặt");
        var pSame = await provider.EmbedPassageAsync("Facial recognition student attendance management platform");
        var pDiff = await provider.EmbedPassageAsync("Sàn thương mại điện tử bán sách cũ trực tuyến");

        Assert.Equal(384, q.Length);
        var simSame = Bm25HybridRrfRetriever.CosineSimilarity(q, pSame);
        var simDiff = Bm25HybridRrfRetriever.CosineSimilarity(q, pDiff);
        Assert.True(simSame > simDiff, $"Expected semantic similarity ({simSame:F4}) > unrelated ({simDiff:F4})");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "AIPMS.AI")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class StubSemanticTopicEmbeddingProvider : IEmbeddingProvider
    {
        public string ModelId => "stub-semantic";
        public int Dimension => 3;
        public bool IsSemanticActive => true;

        public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) => Task.FromResult(Encode(text));
        public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) => Task.FromResult(Encode(text));

        private static float[] Encode(string text)
        {
            if (text.Contains("khuôn mặt", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Facial recognition", StringComparison.OrdinalIgnoreCase)
                || text.Contains("attendance", StringComparison.OrdinalIgnoreCase))
            {
                return [0.98f, 0.14f, 0.14f];
            }
            return [0.05f, 0.99f, 0.10f];
        }
    }
}
