using System;
using System.Collections.Generic;

namespace AIPMS.Application.Features.Projects.DTOs;

public sealed record ProjectProgressAnalysisDto(
    long ProjectId,
    DateTime GeneratedAtUtc,
    DateTime AnalysisTimeUtc,
    string DataStatus,
    string RiskLevel,
    double? RiskScore,
    double? Confidence,
    string TrendStatus,
    ProgressSummaryDto ProgressSummary,
    FeatureSnapshotDto FeatureSnapshot,
    IReadOnlyList<RiskFactorDto> Factors,
    IReadOnlyList<string> Recommendations,
    string RuleVersion,
    string FeatureVersion,
    string ModelVersion,
    string? Limitations)
{
    public long? RunId { get; init; }
    public string ContextScope { get; init; } = "PROJECT";
    public IReadOnlyList<long> MajorIds { get; init; } = [];
    public IReadOnlyList<string> UnavailableMetrics { get; init; } = [];
    public string Trend => TrendStatus;
    public string? Summary { get; init; }
    public string GenerationStatus { get; init; } = "COMPLETED";
    public IReadOnlyList<ProgressRiskSignalDto> Signals { get; init; } = [];
    public IReadOnlyList<AIPMS.Application.Features.AiAssistant.Models.EvidenceReferenceDto> ProjectEvidence { get; init; } = [];
    public string? HealthPulseStatus { get; init; }
    public AIPMS.Application.Features.ProjectHub.HealthPulseSignalsDto? HealthPulseSignals { get; init; }
    public string InferenceMode { get; init; } = "RULE_BASED";
    public IReadOnlyDictionary<string, double>? ClassProbabilities { get; init; }
    public IReadOnlyList<AIPMS.Application.Abstractions.AI.MlFeatureContributionDto>? MlFeatureContributions { get; init; }
    public IReadOnlyList<RiskFactorDto> Reasons => Factors;
}

public sealed record ProgressRiskSignalDto(string Code, string Severity, int Count, string Description);

public sealed record ProgressSummaryDto(
    int? TotalMilestones,
    int? CompletedMilestones,
    int TotalTasks,
    int DoneTasks,
    int BlockedTasks,
    int OverdueTasks,
    int UnassignedTasks,
    double ProgressPercentage);

public sealed record FeatureSnapshotDto(
    double? OverdueTaskRatio,
    double? AverageTaskDelayDays,
    double? BlockedTaskRatio,
    double? MilestoneCompletionRate,
    double? MilestoneDelayDays,
    int? MilestoneNearDueCount,
    double? ReportSubmissionDelayDays,
    int? MissingReportCount,
    int? MeetingFrequencyCount,
    double? UnassignedTaskRatio,
    double? ContributionVariance);

public sealed record RiskFactorDto(
    string Code,
    string Feature,
    double ObservedValue,
    string Severity,
    string Explanation);
