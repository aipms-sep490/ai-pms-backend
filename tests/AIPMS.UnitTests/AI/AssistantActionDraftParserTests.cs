using System.Text.Json;
using AIPMS.Infrastructure.Services;

namespace AIPMS.UnitTests.AI;

public sealed class AssistantActionDraftParserTests
{
    [Fact]
    public void Empty_titles_do_not_produce_actionable_drafts()
    {
        using var doc = JsonDocument.Parse("""{"kind":"TASK","title":"   ","description":"Check API"}""");
        Assert.Null(AssistantActionDraftParser.Parse(doc.RootElement, "TASK"));
    }

    [Fact]
    public void Task_keeps_names_and_explicit_dates_but_never_accepts_entity_ids()
    {
        using var doc = JsonDocument.Parse("""{"kind":"TASK","title":"Test API","description":"Check access","task":{"dueAt":"2026-11-06T12:00:00+07:00","priority":"HIGH","milestoneTitle":"Testing","assigneeNames":["Hung","Hung",2],"primaryMajorName":"IT","assigneeUserIds":[999]}}""");
        var result = AssistantActionDraftParser.Parse(doc.RootElement, "TASK")!;
        Assert.Equal(new DateTimeOffset(2026,11,6,5,0,0,TimeSpan.Zero), result.Task!.DueAt);
        Assert.Equal("Hung", Assert.Single(result.Task.AssigneeNames));
        Assert.Equal("HIGH", result.Task.Priority);
        Assert.Null(AssistantActionDraftParser.Parse(doc.RootElement, "WEEKLY_REPORT"));
    }

    [Fact]
    public void Weekly_fields_are_separate_and_invalid_periods_are_not_invented()
    {
        using var doc = JsonDocument.Parse("""{"kind":"WEEKLY_REPORT","title":"Week","description":"Summary","report":{"periodStart":"2026-11-08","periodEnd":"2026-11-02","completedWork":"API done","blockers":"Waiting review"}}""");
        var result = AssistantActionDraftParser.Parse(doc.RootElement, "WEEKLY_REPORT")!;
        Assert.Null(result.Report!.PeriodStart); Assert.Null(result.Report.PeriodEnd);
        Assert.Equal("API done", result.Report.CompletedWork); Assert.Null(result.Report.Risks);
    }

    [Fact]
    public void Plan_accepts_only_bounded_task_children_without_recursing_into_plans()
    {
        using var doc = JsonDocument.Parse("""{"kind":"WORK_PLAN","title":"Plan","description":"Next steps","tasks":[{"kind":"TASK","title":"Test","description":"Check API","task":{"priority":"FAKE","dueAt":"tomorrow"}},{"kind":"MEETING","title":"Call","description":"Call"},null]}""");
        var result = AssistantActionDraftParser.Parse(doc.RootElement, "WORK_PLAN")!;
        var task = Assert.Single(result.Tasks!); Assert.Null(task.Task!.Priority); Assert.Null(task.Task.DueAt);
    }

    [Fact]
    public void Task_parses_five_axis_taxonomy_labels_story_points_supporting_majors_and_criteria_and_rejects_invalid_values()
    {
        using var doc = JsonDocument.Parse("""
        {
          "kind": "TASK",
          "title": "Khảo sát thị trường sản phẩm AI-PMS",
          "description": "Thu thập insight khách hàng mục tiêu",
          "task": {
            "startAt": "2026-12-06T08:00:00+07:00",
            "dueAt": "2026-12-10T17:00:00+07:00",
            "priority": "HIGH",
            "milestoneTitle": "Mốc 1",
            "assigneeNames": ["Trần Thảo Vy"],
            "primaryMajorName": "【TEST】Marketing",
            "supportingMajorNames": ["【TEST】Kỹ thuật phần mềm", "【TEST】Marketing"],
            "taskCategory": "market research",
            "disciplineSubStatus": "drafting",
            "handoffFlag": "waiting_for_mkt",
            "labels": ["Documentation", "pilot_data", "invalid label!!!", "documentation"],
            "storyPoints": 5,
            "acceptanceCriteria": ["Khảo sát tối thiểu 50 người dùng", "Có báo cáo tổng hợp insight"]
          }
        }
        """);

        var result = AssistantActionDraftParser.Parse(doc.RootElement, "TASK")!;
        Assert.NotNull(result.Task);
        Assert.Equal("Market Research", result.Task!.TaskCategory);
        Assert.Equal("DRAFTING", result.Task.DisciplineSubStatus);
        Assert.Equal("WAITING_FOR_MKT", result.Task.HandoffFlag);
        Assert.Equal(["documentation", "pilot-data"], result.Task.Labels);
        Assert.Equal(5, result.Task.StoryPoints);
        Assert.Equal(["[TEST] Kỹ thuật phần mềm"], result.Task.SupportingMajorNames);
        Assert.Equal(2, result.Task.AcceptanceCriteria!.Count);
        Assert.NotNull(result.Task.StartAt);

        using var bad = JsonDocument.Parse("""{"kind":"TASK","title":"Test","description":"Desc","task":{"taskCategory":"UnknownCat","disciplineSubStatus":"BOGUS","handoffFlag":"BOGUS","storyPoints":4}}""");
        var badRes = AssistantActionDraftParser.Parse(bad.RootElement, "TASK")!;
        Assert.Null(badRes.Task!.TaskCategory);
        Assert.Null(badRes.Task.DisciplineSubStatus);
        Assert.Null(badRes.Task.HandoffFlag);
        Assert.Null(badRes.Task.StoryPoints);
    }

    [Fact]
    public void Task_enrichment_fills_missing_taxonomy_and_respects_major_discipline_constraints()
    {
        using var doc = JsonDocument.Parse("""{"kind":"TASK","title":"Nghiên cứu thị trường & đối thủ","description":"Tổng hợp tài liệu khảo sát khách hàng chờ MKT chốt","task":{"priority":"HIGH"}}""");
        var parsed = AssistantActionDraftParser.Parse(doc.RootElement, "TASK")!;
        var enriched = AssistantTaskTaxonomyHelper.EnrichTaskDraftForAssistant(
            parsed,
            doc.RootElement,
            "Tạo task nghiên cứu thị trường chờ MKT và gắn nhãn documentation",
            ["bug", "documentation", "enhancement", "integration", "pilot-data"],
            [("SE", "[TEST] Kỹ thuật phần mềm"), ("MKT", "[TEST] Marketing")],
            isInterdisciplinary: true);

        Assert.Equal("Market Research", enriched.Task!.TaskCategory);
        Assert.Equal("WAITING_FOR_MKT", enriched.Task.HandoffFlag);
        Assert.Contains("documentation", enriched.Task.Labels!);
        Assert.Equal(5, enriched.Task.StoryPoints);
        Assert.Equal("[TEST] Marketing", enriched.Task.PrimaryMajorName);
    }

    [Fact]
    public void Project_setup_parser_extracts_task_five_axis_taxonomy_and_related_metadata()
    {
        using var doc = JsonDocument.Parse("""
        {
          "summary": "Kế hoạch thiết lập liên ngành",
          "milestones": [{"tempKey":"M1","title":"Mốc 1"}],
          "deliverables": [],
          "tasks": [
            {
              "tempKey": "T1",
              "title": "Thiết kế sự kiện tracking GA4",
              "description": "Đồng bộ IT và MKT",
              "priority": "HIGH",
              "milestoneRef": "M1",
              "startAt": "2026-12-06",
              "dueAt": "2026-12-12",
              "storyPoints": 8,
              "primaryMajorName": "【TEST】Kỹ thuật phần mềm",
              "supportingMajorNames": ["【TEST】Marketing"],
              "taskCategory": "Event & Tracking Spec",
              "disciplineSubStatus": "CODING",
              "handoffFlag": "WAITING_FOR_MKT",
              "labels": ["integration", "documentation"],
              "acceptanceCriteria": ["Có bảng mapping sự kiện"]
            }
          ]
        }
        """);

        var plan = AssistantSetupPlanParser.ParseProjectSetup(doc.RootElement)!;
        var t = Assert.Single(plan.Tasks);
        Assert.Equal("Event & Tracking Spec", t.TaskCategory);
        Assert.Equal("CODING", t.DisciplineSubStatus);
        Assert.Equal("WAITING_FOR_MKT", t.HandoffFlag);
        Assert.Equal(["integration", "documentation"], t.Labels);
        Assert.Equal(8, t.StoryPoints);
        Assert.Equal("[TEST] Kỹ thuật phần mềm", t.PrimaryMajorName);
        Assert.Equal(["[TEST] Marketing"], t.SupportingMajorNames);
        Assert.NotNull(t.StartAt);
        Assert.NotNull(t.DueAt);
    }
}
