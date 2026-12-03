using System.Text.Json;
using System.Text.Json.Serialization;
using AIPMS.AI.Configuration;
using AIPMS.Application.Abstractions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AIPMS.AI.Services;

/// <summary>
/// Thread-safe in-process ONNX Runtime predictor for the trained Soft-Voting
/// Ensemble capstone project progress risk model (FEATURE_SET_2.0, 4 classes:
/// LOW / MEDIUM / HIGH / CRITICAL).
/// </summary>
public sealed class OnnxProgressRiskPredictor : IMlProgressRiskPredictor, IDisposable
{
    private static readonly string[] DefaultClassLabels = ["LOW", "MEDIUM", "HIGH", "CRITICAL"];
    private static readonly double[] DefaultClassRiskWeights = [0.0, 35.0, 70.0, 100.0];
    private static readonly HashSet<string> ProtectiveFeatures = new(StringComparer.Ordinal)
    {
        "milestone_completion_rate",
        "meeting_frequency_count",
        "deadline_coverage_ratio",
        "task_completion_rate"
    };

    private readonly InferenceSession? session;
    private readonly RiskMetadataFile? metadata;
    private readonly string inputName = "float_input";
    private readonly ILogger<OnnxProgressRiskPredictor> logger;

    public bool IsAvailable => session is not null;

    public OnnxProgressRiskPredictor(
        IOptions<AiAssistantOptions> options,
        ILogger<OnnxProgressRiskPredictor> logger)
    {
        this.logger = logger;
        var configuredPath = options.Value.ProgressRiskOnnxModelPath;
        var hasExplicitPath = !string.IsNullOrWhiteSpace(configuredPath);
        var onnxPath = ResolveModelFile(configuredPath, "progress_risk_ensemble.onnx", allowFallbackWhenConfigured: false);
        if (hasExplicitPath && onnxPath is null)
        {
            logger.LogWarning("Configured ONNX Progress Risk model path was not found; skipping bundled fallback so readiness reflects unavailable state.");
        }

        var metaPath = onnxPath is not null
            ? ResolveMetadataFile(configuredPath, onnxPath, "progress_risk_metadata.json")
            : null;

        if (metaPath is not null)
        {
            try
            {
                metadata = JsonSerializer.Deserialize<RiskMetadataFile>(
                    File.ReadAllText(metaPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to parse progress_risk_metadata.json from {MetaPath}.", metaPath);
            }
        }

        if (onnxPath is not null)
        {
            try
            {
                var sessOpts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = 1,
                    InterOpNumThreads = 1
                };
                session = new InferenceSession(onnxPath, sessOpts);
                inputName = session.InputMetadata.Keys.FirstOrDefault() ?? "float_input";
                logger.LogInformation("Loaded ONNX Progress Risk Ensemble from {OnnxPath} (version={Version}).",
                    onnxPath, metadata?.ModelVersion ?? "ONNX_ENSEMBLE_V1");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load ONNX Progress Risk model from {OnnxPath}; falling back to rule baseline.", onnxPath);
                session?.Dispose();
                session = null;
            }
        }
    }

    public ProgressRiskModelInfo GetModelInfo()
    {
        var shapList = (metadata?.ShapGlobalImportance ?? [])
            .Take(8)
            .Select(s => new MlGlobalFeatureImportanceDto(s.Feature, s.LabelVi, s.MeanAbsShap, s.NormalizedWeight))
            .ToArray();

        return new ProgressRiskModelInfo(
            IsLoaded: IsAvailable,
            ModelVersion: metadata?.ModelVersion ?? "ONNX_ENSEMBLE_V1",
            FeatureVersion: metadata?.FeatureVersion ?? "FEATURE_SET_2.0",
            Architecture: metadata?.Architecture ?? "SoftVotingEnsemble(LogisticRegression + RandomForest + HistGradientBoosting)",
            Augmentation: metadata?.Augmentation ?? "BorderlineSMOTE + BoundedGaussianJitter (train-fold only)",
            TrainedAtUtc: metadata?.TrainedAtUtc,
            Accuracy: metadata?.ChampionMetrics?.Accuracy,
            MacroF1: metadata?.ChampionMetrics?.MacroF1,
            RocAucOvr: metadata?.ChampionMetrics?.RocAucOvr,
            BrierScore: metadata?.ChampionMetrics?.BrierScore,
            RuleBaselineMacroF1: metadata?.RuleBaselineMetrics?.MacroF1,
            MacroF1GainOverRule: metadata?.MacroF1GainOverRule,
            OnnxSizeKb: metadata?.OnnxSizeKb,
            TopShapFeatures: shapList);
    }

    public ProgressRiskMlPrediction? Predict(ProgressRiskMlFeatures features)
    {
        if (session is null) return null;

        try
        {
            var vector = features.ToOrderedVector();
            var tensor = new DenseTensor<float>(vector, [1, vector.Length]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(inputName, tensor)
            };

            using var outputs = session.Run(inputs);
            var probs = ExtractProbabilities(outputs);
            var labels = metadata?.ClassLabels is { Length: 4 } ? metadata.ClassLabels : DefaultClassLabels;
            var weights = metadata?.ClassRiskScoreWeights is { Length: 4 } ? metadata.ClassRiskScoreWeights : DefaultClassRiskWeights;

            var bestIdx = 0;
            var bestProb = probs[0];
            double expectedScore = 0.0;
            var probMap = new Dictionary<string, double>(4, StringComparer.Ordinal);
            for (var i = 0; i < 4; i++)
            {
                var p = Math.Clamp(probs[i], 0.0, 1.0);
                probMap[labels[i]] = Math.Round(p, 4);
                expectedScore += p * weights[i];
                if (p > bestProb)
                {
                    bestProb = p;
                    bestIdx = i;
                }
            }

            var riskScore = Math.Round(Math.Clamp(expectedScore, 0.0, 100.0), 1);
            var coverageFactor = 0.55 + 0.45 * Math.Clamp(features.DeadlineCoverageRatio, 0.0, 1.0);
            var calibratedConfidence = Math.Round(Math.Clamp(bestProb * coverageFactor, 0.25, 0.99), 2);
            var contributors = ComputeLocalContributors(vector);

            return new ProgressRiskMlPrediction(
                RiskLevel: labels[bestIdx],
                RiskScore: riskScore,
                CalibratedConfidence: calibratedConfidence,
                ClassProbabilities: probMap,
                TopContributors: contributors,
                ModelVersion: metadata?.ModelVersion ?? "ONNX_ENSEMBLE_V1",
                FeatureVersion: metadata?.FeatureVersion ?? "FEATURE_SET_2.0");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ONNX progress risk inference failed; caller will fall back to deterministic rules.");
            return null;
        }
    }

    private static double[] ExtractProbabilities(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs)
    {
        // Output[1] is float[1, 4] when exported with zipmap=False
        foreach (var item in outputs)
        {
            if (item.Value is Tensor<float> fTensor && fTensor.Length == 4)
            {
                return [fTensor[0, 0], fTensor[0, 1], fTensor[0, 2], fTensor[0, 3]];
            }
            if (item.Value is Tensor<double> dTensor && dTensor.Length == 4)
            {
                return [dTensor[0, 0], dTensor[0, 1], dTensor[0, 2], dTensor[0, 3]];
            }
        }
        // Fallback if output[0] only has label
        var labelIdx = outputs[0].AsTensor<long>().FirstOrDefault();
        var fallback = new double[4];
        fallback[Math.Clamp((int)labelIdx, 0, 3)] = 1.0;
        return fallback;
    }

    private IReadOnlyList<MlFeatureContributionDto> ComputeLocalContributors(float[] vector)
    {
        if (metadata?.FeatureOrder is null || metadata.ShapGlobalImportance is null) return [];
        var shapLookup = metadata.ShapGlobalImportance.ToDictionary(s => s.Feature, StringComparer.Ordinal);
        var list = new List<MlFeatureContributionDto>(vector.Length);

        for (var i = 0; i < Math.Min(vector.Length, metadata.FeatureOrder.Length); i++)
        {
            var feat = metadata.FeatureOrder[i];
            if (!shapLookup.TryGetValue(feat, out var shap)) continue;
            var mean = metadata.FeatureMeans?.GetValueOrDefault(feat, 0.0) ?? 0.0;
            var std = metadata.FeatureStds?.GetValueOrDefault(feat, 1.0) ?? 1.0;
            if (std < 1e-6) std = 1.0;

            var z = (vector[i] - mean) / std;
            var signedRiskShift = ProtectiveFeatures.Contains(feat) ? -z : z;
            var impact = Math.Round(signedRiskShift * shap.NormalizedWeight, 4);
            var direction = impact >= 0.015 ? "INCREASES_RISK" : impact <= -0.015 ? "REDUCES_RISK" : "NEUTRAL";

            list.Add(new MlFeatureContributionDto(
                feat,
                shap.LabelVi,
                Math.Round(vector[i], 4),
                shap.NormalizedWeight,
                impact,
                direction));
        }

        return list
            .OrderByDescending(c => Math.Abs(c.ImpactScore))
            .ThenByDescending(c => c.GlobalImportance)
            .Take(5)
            .ToArray();
    }

    private static string? ResolveModelFile(string configuredPath, string fileName, bool allowFallbackWhenConfigured = true)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (File.Exists(configuredPath))
                return configuredPath;
            if (!allowFallbackWhenConfigured)
                return null;
        }

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Models", "Artifacts", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine("/var/lib/aipms/models/progress-risk", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "AIPMS.AI", "Models", "Artifacts", fileName),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? ResolveMetadataFile(string configuredOnnxPath, string resolvedOnnxPath, string defaultMetadataFileName)
    {
        if (!string.IsNullOrWhiteSpace(configuredOnnxPath))
        {
            var sidecarByName = Path.ChangeExtension(configuredOnnxPath, ".json");
            if (File.Exists(sidecarByName))
                return sidecarByName;
        }

        var onnxDir = Path.GetDirectoryName(resolvedOnnxPath);
        if (!string.IsNullOrWhiteSpace(onnxDir))
        {
            var siblingMeta = Path.Combine(onnxDir, defaultMetadataFileName);
            if (File.Exists(siblingMeta))
                return siblingMeta;
        }

        return ResolveModelFile("", defaultMetadataFileName, allowFallbackWhenConfigured: true);
    }

    public void Dispose() => session?.Dispose();

    private sealed class RiskMetadataFile
    {
        [JsonPropertyName("model_version")] public string? ModelVersion { get; set; }
        [JsonPropertyName("feature_version")] public string? FeatureVersion { get; set; }
        [JsonPropertyName("trained_at_utc")] public string? TrainedAtUtc { get; set; }
        [JsonPropertyName("architecture")] public string? Architecture { get; set; }
        [JsonPropertyName("augmentation")] public string? Augmentation { get; set; }
        [JsonPropertyName("feature_order")] public string[]? FeatureOrder { get; set; }
        [JsonPropertyName("feature_means")] public Dictionary<string, double>? FeatureMeans { get; set; }
        [JsonPropertyName("feature_stds")] public Dictionary<string, double>? FeatureStds { get; set; }
        [JsonPropertyName("class_labels")] public string[]? ClassLabels { get; set; }
        [JsonPropertyName("class_risk_score_weights")] public double[]? ClassRiskScoreWeights { get; set; }
        [JsonPropertyName("onnx_size_kb")] public double? OnnxSizeKb { get; set; }
        [JsonPropertyName("macro_f1_gain_over_rule")] public double? MacroF1GainOverRule { get; set; }
        [JsonPropertyName("champion_metrics")] public MetricBlock? ChampionMetrics { get; set; }
        [JsonPropertyName("rule_baseline_metrics")] public MetricBlock? RuleBaselineMetrics { get; set; }
        [JsonPropertyName("shap_global_importance")] public List<ShapItem>? ShapGlobalImportance { get; set; }
    }

    private sealed class MetricBlock
    {
        [JsonPropertyName("accuracy")] public double? Accuracy { get; set; }
        [JsonPropertyName("macro_f1")] public double? MacroF1 { get; set; }
        [JsonPropertyName("roc_auc_ovr")] public double? RocAucOvr { get; set; }
        [JsonPropertyName("brier_score")] public double? BrierScore { get; set; }
    }

    private sealed class ShapItem
    {
        [JsonPropertyName("feature")] public string Feature { get; set; } = "";
        [JsonPropertyName("label_vi")] public string LabelVi { get; set; } = "";
        [JsonPropertyName("mean_abs_shap")] public double MeanAbsShap { get; set; }
        [JsonPropertyName("normalized_weight")] public double NormalizedWeight { get; set; }
    }
}
