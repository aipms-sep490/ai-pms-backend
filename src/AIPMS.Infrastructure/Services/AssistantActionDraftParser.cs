using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIPMS.Application.Features.AcademicKnowledge;

namespace AIPMS.Infrastructure.Services;

internal static class AssistantActionDraftParser
{
    public static AssistantDraftDto? Parse(JsonElement value, string expected)
    {
        if (value.ValueKind != JsonValueKind.Object || Text(value, "kind", 32) != expected) return null;
        var title = Text(value, "title", 255);
        var description = Text(value, "description", 4000);
        if (string.IsNullOrWhiteSpace(title) || description is null) return null;
        AssistantTaskDraftDto? task = null;
        AssistantReportDraftDto? report = null;
        List<AssistantDraftDto>? tasks = null;
        AssistantProjectSetupPlanDto? setupPlan = null;
        AssistantRubricSetupPlanDto? rubricSetup = null;
        AssistantReviewGateSetupPlanDto? reviewGateSetup = null;
        AssistantTopicBatchPlanDto? topicBatchSetup = null;
        AssistantColdTemplateSetupPlanDto? coldTemplateSetup = null;
        AssistantMilestoneTemplateSetupPlanDto? milestoneTemplateSetup = null;
        if (expected == "TASK" && Object(value, "task", out var t))
        {
            var names = new List<string>();
            if (t.TryGetProperty("assigneeNames", out var a) && a.ValueKind == JsonValueKind.Array)
                names.AddRange(a.EnumerateArray().Take(30).Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()!.Trim()).Where(x => x.Length is > 0 and <= 255).Distinct(StringComparer.OrdinalIgnoreCase));
            var priority = Text(t, "priority", 16)?.ToUpperInvariant();
            task = new(Instant(Text(t, "dueAt", 64)), priority is "LOW" or "MEDIUM" or "HIGH" or "CRITICAL" ? priority : null,
                NormalizeBrackets(Text(t, "milestoneTitle", 255)), names.Select(n => NormalizeBrackets(n)!).ToList(), NormalizeBrackets(Text(t, "primaryMajorName", 255)));
        }
        if (expected == "WEEKLY_REPORT" && Object(value, "report", out var r))
        {
            var start = Day(Text(r, "periodStart", 10));
            var end = Day(Text(r, "periodEnd", 10));
            if (start is null || end is null || string.CompareOrdinal(end, start) < 0) start = end = null;
            report = new(start, end, Text(r, "completedWork", 4000), Text(r, "inProgressWork", 4000),
                Text(r, "blockers", 4000), Text(r, "risks", 4000), Text(r, "nextActions", 4000), Text(r, "plannedWork", 4000));
        }
        if (expected == "WORK_PLAN" && value.TryGetProperty("tasks", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            tasks = [];
            foreach (var item in items.EnumerateArray().Take(8))
                if (Parse(item, "TASK") is { } child) tasks.Add(child);
        }
        if (expected == "PROJECT_SETUP" && Object(value, "setupPlan", out var sp))
        {
            setupPlan = AssistantSetupPlanParser.ParseProjectSetup(sp);
            if (setupPlan is null) return null;
        }
        if (expected == "RUBRIC_SETUP" && Object(value, "rubricSetup", out var rs))
        {
            rubricSetup = AssistantSetupPlanParser.ParseRubricSetup(rs);
            if (rubricSetup is null) return null;
        }
        if (expected == "REVIEW_GATE_SETUP" && Object(value, "reviewGateSetup", out var rgs))
        {
            reviewGateSetup = AssistantSetupPlanParser.ParseReviewGateSetup(rgs);
            if (reviewGateSetup is null) return null;
        }
        if (expected == "TOPIC_BATCH_SETUP" && Object(value, "topicBatchSetup", out var tbs))
        {
            topicBatchSetup = AssistantSetupPlanParser.ParseTopicBatchSetup(tbs);
            if (topicBatchSetup is null) return null;
        }
        if (expected == "COLD_TEMPLATE_SETUP" && Object(value, "coldTemplateSetup", out var cts))
        {
            coldTemplateSetup = AssistantSetupPlanParser.ParseColdTemplateSetup(cts);
            if (coldTemplateSetup is null) return null;
        }
        if (expected == "MILESTONE_TEMPLATE_SETUP" && Object(value, "milestoneTemplateSetup", out var mts))
        {
            milestoneTemplateSetup = AssistantSetupPlanParser.ParseMilestoneTemplateSetup(mts);
            if (milestoneTemplateSetup is null) return null;
        }
        return new(expected, title, description, expected == "MEETING" ? AssistantMeetingDraftParser.Parse(value) : null, task, report, tasks, setupPlan, rubricSetup, reviewGateSetup, topicBatchSetup, coldTemplateSetup, milestoneTemplateSetup);
    }

    private static bool Object(JsonElement value, string key, out JsonElement child) => value.TryGetProperty(key, out child) && child.ValueKind == JsonValueKind.Object;
    private static string? Text(JsonElement value, string key, int max) => value.TryGetProperty(key, out var t)
        && t.ValueKind == JsonValueKind.String && t.GetString()?.Trim() is { } text && text.Length <= max ? text : null;
    private static string? Day(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    private static string? NormalizeBrackets(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var normalized = text
            .Replace('【', '[').Replace('】', ']')
            .Replace('［', '[').Replace('］', ']')
            .Replace('（', '(').Replace('）', ')')
            .Replace('：', ':');
        normalized = Regex.Replace(normalized, @"\](\S)", "] $1");
        return Regex.Replace(normalized, @"\s+", " ").Trim();
    }

    private static DateTimeOffset? Instant(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:\d{2})$")
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.ToUniversalTime();
        if (Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?$")
            && DateTimeOffset.TryParse(text + "+07:00", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDate))
            return localDate.ToUniversalTime();
        if (Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}$")
            && DateTimeOffset.TryParse(text + "T23:59:00+07:00", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dayEnd))
            return dayEnd.ToUniversalTime();
        return null;
    }
}
