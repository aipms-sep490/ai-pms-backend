using System.Threading.Tasks;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.AiAssistant.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AIPMS.Infrastructure.Services.Projects;

internal static class ProgressRiskEnricher
{
    internal static async Task<ProjectProgressAnalysisDto> Enrich(AipmsDbContext db, AiActorScope access, AiScope scope,
        ProjectProgressAnalysisDto result, AiEvidenceCapture capture, DateTime now, CancellationToken ct,
        IMlProgressRiskPredictor? mlPredictor = null, IConfiguration? configuration = null)
    {
        var tasks = await access.Tasks(scope).OrderBy(t => t.Id).Take(2001).Select(t => new {
            t.Id, t.Title, t.Status, t.DueAt, t.UpdatedAt,
            Returns = t.TaskStatusHistories.Count(h => h.OldStatus == "IN_REVIEW" && h.NewStatus == "IN_PROGRESS")
        }).ToArrayAsync(ct);
        var deliverables = await db.Deliverables.AsNoTracking().Where(d => d.ProjectId == scope.ProjectId &&
            (scope.Whole || d.EvidenceScope == null || d.EvidenceScope == "COMMON" || d.EvidenceScope == "INTEGRATION" || (d.TargetMajorId.HasValue && scope.Majors.Contains(d.TargetMajorId.Value))))
            .OrderBy(d => d.Id).Take(2001).Select(d => new { d.Id, d.Title, d.DueAt, HasVersion = d.DeliverableVersions.Any() }).ToArrayAsync(ct);
        var sprints = scope.Whole ? await db.Set<Sprint>().AsNoTracking().Where(s => s.ProjectId == scope.ProjectId &&
            (s.Status == "ACTIVE" || s.Status == "PLANNED") && s.EndAt < now).OrderBy(s => s.Id).Take(2001).ToArrayAsync(ct) : [];
        if (tasks.Length > 2000 || deliverables.Length > 2000 || sprints.Length > 2000)
            throw new ArgumentException("AI_ANALYSIS_SOURCE_LIMIT");
        var active = tasks.Where(t => t.Status is not ("DONE" or "CANCELLED")).ToArray();
        var nearAll = deliverables.Where(d => d.DueAt <= now.AddDays(7)).ToArray();
        var near = nearAll.Where(d => !d.HasVersion).ToArray();
        var lateMilestones = scope.Whole ? await db.Milestones.CountAsync(m => m.ProjectId == scope.ProjectId &&
            m.Status != "COMPLETED" && m.Status != "CANCELLED" && m.DueDate < DateOnly.FromDateTime(now), ct) : 0;
        var activeMemberIds = scope.Whole
            ? await db.Projects.AsNoTracking()
                .Where(p => p.Id == scope.ProjectId)
                .SelectMany(p => p.Team.TeamMembers.Where(tm => tm.LeftAt == null).Select(tm => tm.UserId))
                .ToArrayAsync(ct)
            : [];
        var missed = scope.Whole && activeMemberIds.Length > 0
            ? await db.Meetings.CountAsync(m => m.ProjectId == scope.ProjectId && m.Status == "COMPLETED" &&
                m.StartAt >= now.AddDays(-30) && m.EndAt < now &&
                m.MeetingParticipants.Any(p => activeMemberIds.Contains(p.UserId) && p.AttendanceStatus == "ABSENT"), ct)
            : 0;
        var evidence = active.Where(t => t.DueAt < now || t.Status == "BLOCKED" || t.UpdatedAt < now.AddDays(-7) || t.Returns >= 2)
            .Select(t => new EvidenceReferenceDto("TASK", $"TASK-{t.Id}", t.Title, null, null, t.Status)).ToList();
        evidence.AddRange(near.Select(d => new EvidenceReferenceDto("DELIVERABLE", $"D-{d.Id}", d.Title, null, null, "Chưa có phiên bản")));
        evidence.AddRange(sprints.Select(s => new EvidenceReferenceDto("SPRINT", $"SPRINT-{s.Id}", s.Name, null, null, "Trễ hạn")));
        capture.Evidence = evidence.Concat(capture.Evidence).DistinctBy(e => e.SourceId).ToArray();
        var counts = new ProgressRiskCounts(tasks.Length, result.ProgressSummary.TotalMilestones ?? 0,
            active.Count(t => t.DueAt < now), active.Count(t => t.Status == "BLOCKED"), lateMilestones + sprints.Length,
            active.Count(t => t.UpdatedAt < now.AddDays(-7)), near.Length, active.Count(t => t.Returns >= 2), missed, active.Count(t => t.DueAt == null));
        var updated = ProgressRiskRules.Apply(result, counts);
        // A mentor's partial evidence must never be presented as the project's overall risk.
        if (!scope.Whole) updated = updated with { DataStatus = "INSUFFICIENT_DATA", RiskLevel = "INSUFFICIENT_DATA",
            HealthPulseStatus = "INSUFFICIENT_DATA",
            RiskScore = null, Confidence = null, Summary = "Chỉ có dữ liệu ngành được phân công; chưa đủ căn cứ dự báo toàn đồ án.",
            Limitations = "Chỉ xem công việc và hạng mục thuộc ngành được phân công. Không suy diễn dữ liệu ngành khác." };
        else
        {
            var pulse = await new ProjectHealthPulseCalculator(db).CalculateAsync(scope.ProjectId, now, ct);
            double? alignedRiskScore = pulse.Status switch
            {
                "RED" => 80.0,
                "YELLOW" => 45.0,
                "GREEN" => 15.0,
                _ => null
            };
            updated = updated with
            {
                DataStatus = AIPMS.Application.Features.Projects.Abstractions.HealthPulseMapping.ToDataStatus(pulse.Status),
                RiskLevel = AIPMS.Application.Features.Projects.Abstractions.HealthPulseMapping.ToRiskLevel(pulse.Status),
                RiskScore = alignedRiskScore,
                HealthPulseStatus = pulse.Status,
                HealthPulseSignals = pulse.Signals,
                Summary = pulse.Summary
            };

            // Hybrid Supervised ML Ensemble (ONNX Runtime) + Hard Safety Guardrails
            // E2E-53: Never override INSUFFICIENT_DATA with ML guesses, and never downgrade HealthPulse RED below HIGH.
            var mlEnabled = configuration?.GetValue<bool?>("AiAssistant:ProgressRiskMlEnabled") ?? false;
            if (mlEnabled && mlPredictor is { IsAvailable: true }
                && !string.Equals(pulse.Status, "INSUFFICIENT_DATA", StringComparison.OrdinalIgnoreCase)
                && (counts.Tasks + counts.Milestones > 0))
            {
                var snap = result.FeatureSnapshot;
                var activeCount = Math.Max(1, active.Length);
                var totalTasksCount = Math.Max(1, tasks.Length);
                var deadlineCoverage = active.Length == 0 ? 1.0 : (double)(active.Length - counts.MissingDeadlines) / active.Length;
                var taskCompletionRate = tasks.Length == 0 ? 0.0 : (double)result.ProgressSummary.DoneTasks / totalTasksCount;
                var overdueRatio = snap.OverdueTaskRatio ?? (active.Length > counts.MissingDeadlines
                    ? (double)counts.Overdue / Math.Max(1, active.Length - counts.MissingDeadlines)
                    : 0.0);
                var blockedRatio = snap.BlockedTaskRatio ?? ((double)counts.Blocked / activeCount);

                var mlFeatures = new ProgressRiskMlFeatures(
                    OverdueTaskRatio: overdueRatio,
                    AverageTaskDelayDays: snap.AverageTaskDelayDays ?? 0.0,
                    BlockedTaskRatio: blockedRatio,
                    MilestoneCompletionRate: snap.MilestoneCompletionRate ?? 0.0,
                    MilestoneDelayDays: snap.MilestoneDelayDays ?? 0.0,
                    MilestoneNearDueCount: snap.MilestoneNearDueCount ?? 0,
                    MeetingFrequencyCount: snap.MeetingFrequencyCount ?? 0,
                    UnassignedTaskRatio: snap.UnassignedTaskRatio ?? 0.0,
                    StaleTaskRatio: active.Length == 0 ? 0.0 : (double)counts.Stale / activeCount,
                    MissingDeliverableRatio: nearAll.Length == 0 ? 0.0 : (double)counts.MissingDeliverables / nearAll.Length,
                    RepeatedReturnRatio: tasks.Length == 0 ? 0.0 : (double)counts.RepeatedReturns / totalTasksCount,
                    MissedMeetingCount: counts.MissedMeetings,
                    DeadlineCoverageRatio: deadlineCoverage,
                    TaskCompletionRate: taskCompletionRate);

                var mlPred = mlPredictor.Predict(mlFeatures);
                if (mlPred is not null)
                {
                    var finalLevel = mlPred.RiskLevel;
                    var finalScore = mlPred.RiskScore;
                    // Deterministic safety floor guardrail for HealthPulse RED or extreme overdue/blocked states
                    if (string.Equals(pulse.Status, "RED", StringComparison.OrdinalIgnoreCase) && finalLevel is "LOW" or "MEDIUM")
                    {
                        finalLevel = "HIGH";
                        finalScore = Math.Max(finalScore, 70.0);
                    }
                    else if ((blockedRatio >= 0.40 || overdueRatio >= 0.50) && finalLevel is "LOW" or "MEDIUM")
                    {
                        finalLevel = "HIGH";
                        finalScore = Math.Max(finalScore, 65.0);
                    }
                    var limitedNote = counts.MissingDeadlines > 0
                        ? $" Có {counts.MissingDeadlines} công việc chưa có hạn nộp nên độ tin cậy đã được điều chỉnh giảm."
                        : "";
                    updated = updated with
                    {
                        DataStatus = "SUFFICIENT",
                        RiskLevel = finalLevel,
                        RiskScore = finalScore,
                        Confidence = mlPred.CalibratedConfidence,
                        InferenceMode = "ONNX_ENSEMBLE_HYBRID",
                        ClassProbabilities = mlPred.ClassProbabilities,
                        MlFeatureContributions = mlPred.TopContributors,
                        FeatureVersion = mlPred.FeatureVersion,
                        ModelVersion = mlPred.ModelVersion,
                        Limitations = "Dự báo sử dụng mô hình ML Soft-Voting Ensemble (ONNX) kết hợp rào chắn quy tắc an toàn trên 14 chỉ số tiến độ; chỉ dùng để hỗ trợ tham khảo." + limitedNote
                    };
                }
            }
        }
        return updated with { ProjectEvidence = evidence.Take(50).ToArray() };
    }
}
