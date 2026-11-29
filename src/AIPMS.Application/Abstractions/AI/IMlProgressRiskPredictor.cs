namespace AIPMS.Application.Abstractions.AI;

/// <summary>
/// FEATURE_SET_2.0 — 14 operational numeric features fed into the trained
/// ONNX Soft-Voting Ensemble model for 4-class capstone project risk prediction.
/// </summary>
public sealed record ProgressRiskMlFeatures(
    double OverdueTaskRatio,
    double AverageTaskDelayDays,
    double BlockedTaskRatio,
    double MilestoneCompletionRate,
    double MilestoneDelayDays,
    double MilestoneNearDueCount,
    double MeetingFrequencyCount,
    double UnassignedTaskRatio,
    double StaleTaskRatio,
    double MissingDeliverableRatio,
    double RepeatedReturnRatio,
    double MissedMeetingCount,
    double DeadlineCoverageRatio,
    double TaskCompletionRate)
{
    public float[] ToOrderedVector() =>
    [
        (float)Math.Clamp(OverdueTaskRatio, 0.0, 1.0),
        (float)Math.Clamp(AverageTaskDelayDays, 0.0, 60.0),
        (float)Math.Clamp(BlockedTaskRatio, 0.0, 1.0),
        (float)Math.Clamp(MilestoneCompletionRate, 0.0, 1.0),
        (float)Math.Clamp(MilestoneDelayDays, 0.0, 60.0),
        (float)Math.Clamp(MilestoneNearDueCount, 0.0, 10.0),
        (float)Math.Clamp(MeetingFrequencyCount, 0.0, 20.0),
        (float)Math.Clamp(UnassignedTaskRatio, 0.0, 1.0),
        (float)Math.Clamp(StaleTaskRatio, 0.0, 1.0),
        (float)Math.Clamp(MissingDeliverableRatio, 0.0, 1.0),
        (float)Math.Clamp(RepeatedReturnRatio, 0.0, 1.0),
        (float)Math.Clamp(MissedMeetingCount, 0.0, 10.0),
        (float)Math.Clamp(DeadlineCoverageRatio, 0.0, 1.0),
        (float)Math.Clamp(TaskCompletionRate, 0.0, 1.0),
    ];
}

public sealed record MlFeatureContributionDto(
    string Feature,
    string LabelVi,
    double ObservedValue,
    double GlobalImportance,
    double ImpactScore,
    string Direction);

public sealed record ProgressRiskMlPrediction(
    string RiskLevel,
    double RiskScore,
    double CalibratedConfidence,
    IReadOnlyDictionary<string, double> ClassProbabilities,
    IReadOnlyList<MlFeatureContributionDto> TopContributors,
    string ModelVersion,
    string FeatureVersion);

public sealed record ProgressRiskModelInfo(
    bool IsLoaded,
    string ModelVersion,
    string FeatureVersion,
    string Architecture,
    string Augmentation,
    string? TrainedAtUtc,
    double? Accuracy,
    double? MacroF1,
    double? RocAucOvr,
    double? BrierScore,
    double? RuleBaselineMacroF1,
    double? MacroF1GainOverRule,
    double? OnnxSizeKb,
    IReadOnlyList<MlGlobalFeatureImportanceDto> TopShapFeatures);

public sealed record MlGlobalFeatureImportanceDto(
    string Feature,
    string LabelVi,
    double MeanAbsShap,
    double NormalizedWeight);

public interface IMlProgressRiskPredictor
{
    bool IsAvailable { get; }
    ProgressRiskModelInfo GetModelInfo();
    ProgressRiskMlPrediction? Predict(ProgressRiskMlFeatures features);
}
