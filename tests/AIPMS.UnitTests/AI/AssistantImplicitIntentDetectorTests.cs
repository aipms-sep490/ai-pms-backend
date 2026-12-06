using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Features.AcademicKnowledge;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using AIPMS.Application.Features.AiAssistant.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.AI;

public sealed class AssistantImplicitIntentDetectorTests
{
    [Theory]
    [InlineData("Tạo cuộc họp nhóm online tối nay lúc 20h, mời tất cả", "MEETING", null)]
    [InlineData("Tạo họp nhóm chiều mai lúc 14h với GVHD", "MEETING", null)]
    [InlineData("Hẹn họp với GVHD sáng thứ 4 lúc 9h", "MEETING", null)]
    [InlineData("Mời cả nhóm họp online lúc 20h tối nay", "MEETING", null)]
    [InlineData("Họp nhóm tối nay lúc 20h online mời cả nhóm", "MEETING", null)]
    [InlineData("Book lịch họp nhóm mai 10h", "MEETING", null)]
    [InlineData("Tạo task thiết kế API thanh toán cho Khải hạn thứ 6", "TASK", null)]
    [InlineData("Thêm một công việc kiểm thử chức năng đăng nhập ưu tiên cao", "TASK", null)]
    [InlineData("Giao đầu việc làm slide bảo vệ cho Thảo Vy", "TASK", null)]
    [InlineData("Tạo task kiểm tra báo cáo tuần cho Khải", "TASK", null)]
    [InlineData("Create a task to implement OAuth login", "TASK", null)]
    [InlineData("Soạn báo cáo tiến độ tuần này giúp nhóm", null, "WEEKLY_REPORT")]
    [InlineData("Viết giúp mình báo cáo tuần này từ dữ liệu đồ án", null, "WEEKLY_REPORT")]
    [InlineData("Soạn biên bản họp nhóm hôm nay: đã chốt API và phân công test", null, "MEETING_MINUTES")]
    [InlineData("Viết biên bản cuộc họp với GVHD chiều nay", null, "MEETING_MINUTES")]
    [InlineData("Lập kế hoạch công việc tuần sau cho nhóm", null, "WORK_PLAN")]
    [InlineData("Chia nhỏ module thanh toán thành các task cụ thể", null, "WORK_PLAN")]
    [InlineData("Tạo 4 công việc cho sprint tiếp theo", null, "WORK_PLAN")]
    [InlineData("Tự động setup đồ án giúp nhóm", null, "PROJECT_SETUP")]
    [InlineData("Thiết lập các mốc tiến độ và danh sách công việc cho đồ án này", null, "PROJECT_SETUP")]
    [InlineData("Đề xuất mốc tiến độ, hạng mục tài liệu và công việc cho đồ án", null, "PROJECT_SETUP")]
    [InlineData("/task Thiết kế ERD", "TASK", null)]
    [InlineData("/lichhop Tối nay 20h online", "MEETING", null)]
    [InlineData("/baocao Tuần này đã xong API", null, "WEEKLY_REPORT")]
    [InlineData("/bienban Họp sprint 2", null, "MEETING_MINUTES")]
    [InlineData("/kehoach Hoàn thành MVP trong 2 tuần", null, "WORK_PLAN")]
    [InlineData("/setup Thiết lập giai đoạn triển khai", null, "PROJECT_SETUP")]
    [InlineData("/tiendo", null, "PROGRESS")]
    public void Detects_natural_language_and_typed_slash_intents_for_student_leader_in_project(
        string query,
        string? expectedDraftKind,
        string? expectedToolMode)
    {
        var result = AssistantImplicitIntentDetector.Detect(
            query,
            hasProject: true,
            scope: "COMBINED",
            hasFiles: false,
            isStudent: true,
            isDepartmentStaff: false);

        Assert.Equal(expectedDraftKind, result.DraftKind);
        Assert.Equal(expectedToolMode, result.ToolMode);
    }

    [Theory]
    [InlineData("Thiết lập bộ tiêu chí chấm điểm Rubric tổng 100% cho ngành SE", null, "RUBRIC_SETUP")]
    [InlineData("Tạo rubric đánh giá bảo vệ đồ án liên ngành", null, "RUBRIC_SETUP")]
    [InlineData("/rubric Đánh giá phản biện cuối kỳ", null, "RUBRIC_SETUP")]
    public void Detects_rubric_setup_only_for_department_staff(
        string query,
        string? expectedDraftKind,
        string? expectedToolMode)
    {
        var staffResult = AssistantImplicitIntentDetector.Detect(
            query, hasProject: false, scope: "ACADEMIC", hasFiles: false, isStudent: false, isDepartmentStaff: true);
        Assert.Equal(expectedDraftKind, staffResult.DraftKind);
        Assert.Equal(expectedToolMode, staffResult.ToolMode);

        var studentResult = AssistantImplicitIntentDetector.Detect(
            query, hasProject: true, scope: "COMBINED", hasFiles: false, isStudent: true, isDepartmentStaff: false);
        Assert.False(studentResult.HasIntent);
    }

    [Fact]
    public void Respects_role_and_project_scope_eligibility_without_false_403_or_400()
    {
        // Lecturer asking about weekly report must NOT infer WEEKLY_REPORT (which is student-only)
        var lecturerWeekly = AssistantImplicitIntentDetector.Detect(
            "Soạn báo cáo tiến độ tuần này", hasProject: true, scope: "COMBINED", hasFiles: false, isStudent: false, isDepartmentStaff: false);
        Assert.Null(lecturerWeekly.ToolMode);

        // Student outside project context must NOT infer PROJECT_SETUP (which requires projectId)
        var academicSetup = AssistantImplicitIntentDetector.Detect(
            "Tự động setup đồ án giúp nhóm", hasProject: false, scope: "ACADEMIC", hasFiles: false, isStudent: true, isDepartmentStaff: false);
        Assert.False(academicSetup.HasIntent);
    }

    [Theory]
    [InlineData("Hiện tại tôi đang role leader sao không tạo được cuộc họp?")]
    [InlineData("Tại sao tạo task không được?")]
    [InlineData("Cách tạo task và phân công thành viên như thế nào?")]
    [InlineData("Task nào trong đồ án đang bị chặn hoặc quá hạn?")]
    [InlineData("Tài liệu bàn giao và Review Gates đã làm đến đâu rồi?")]
    [InlineData("Xem danh sách công việc tuần này")]
    [InlineData("Xóa task kiểm thử đăng nhập giúp tôi")]
    [InlineData("Hủy lịch họp tối nay")]
    [InlineData("Nhận xét báo cáo tuần đính kèm")]
    [InlineData("Rubric của ngành tôi gồm những tiêu chí nào?")]
    [InlineData("Họp nhóm hôm qua đã chốt những gì?")]
    [InlineData("Họp nhóm tối nay có những ai?")]
    [InlineData("Tôi có thể tạo task không?")]
    [InlineData("Sinh viên có được setup đồ án không?")]
    public void Does_not_trigger_draft_intent_for_questions_diagnostics_reviews_or_deletions(string query)
    {
        var result = AssistantImplicitIntentDetector.Detect(
            query, hasProject: true, scope: "COMBINED", hasFiles: false, isStudent: true, isDepartmentStaff: true);
        Assert.False(result.HasIntent);
    }

    [Fact]
    public async Task AskAsync_infers_TASK_draft_without_quick_command_and_populates_five_axis_taxonomy()
    {
        await using var db = SeedDb();
        var provider = new CapturingProvider(
            """{"answer":"Mình đã soạn sẵn bản nháp công việc kiểm thử API đăng nhập cho bạn kiểm tra và lưu vào đồ án.","answerType":"GENERAL","citationIds":[],"insufficientEvidence":false,"draft":{"kind":"TASK","title":"Kiểm thử API đăng nhập","description":"Kiểm thử luồng JWT và refresh token","task":{"priority":"HIGH","taskCategory":"Testing/QA","handoffFlag":"NONE","labels":["testing"],"storyPoints":3,"acceptanceCriteria":["Đạt 100% test case đăng nhập hợp lệ và sai mật khẩu"]}}}""");
        var service = CreateService(db, provider);

        var response = await service.AskAsync(
            new("Tạo task kiểm thử API đăng nhập ưu tiên cao", Scope: "COMBINED", ProjectId: 101, DraftKind: null, ToolMode: null),
            CancellationToken.None);

        Assert.Equal("COMPLETED", response.GenerationStatus);
        Assert.NotNull(response.Draft);
        Assert.Equal("TASK", response.Draft!.Kind);
        Assert.Equal("Kiểm thử API đăng nhập", response.Draft.Title);
        Assert.Equal("Testing/QA", response.Draft.Task!.TaskCategory);
        Assert.Equal(3, response.Draft.Task.StoryPoints);
        Assert.Contains("\"expectedDraftKind\":\"TASK\"", provider.LastUserPrompt);
    }

    [Fact]
    public async Task AskAsync_infers_PROJECT_SETUP_without_quick_command_for_leader()
    {
        await using var db = SeedDb();
        var provider = new CapturingProvider(
            """{"answer":"Mình đã đề xuất gói thiết lập gồm mốc và công việc cho đồ án để bạn duyệt áp dụng.","answerType":"GENERAL","citationIds":[],"insufficientEvidence":false,"draft":{"kind":"PROJECT_SETUP","title":"Kế hoạch thiết lập đồ án","description":"Đề xuất mốc và task","setupPlan":{"summary":"Thiết lập giai đoạn 1","milestones":[{"tempKey":"M1","existingMilestoneId":null,"title":"Mốc 1: Phân tích","description":"Khởi động"}],"deliverables":[],"tasks":[{"tempKey":"T1","title":"Đặc tả SRS","description":"Viết SRS","priority":"HIGH","milestoneRef":"M1","storyPoints":5,"assigneeNames":[],"taskCategory":"Requirement/SRS","handoffFlag":"NONE","labels":["documentation"],"acceptanceCriteria":["Có đủ use case"],"dependsOnRefs":[]}],"warnings":[]}}}""");
        var service = CreateService(db, provider);

        var response = await service.AskAsync(
            new("Tự động setup đồ án giúp nhóm gồm các mốc và task", Scope: "COMBINED", ProjectId: 101, DraftKind: null, ToolMode: null),
            CancellationToken.None);

        Assert.Equal("COMPLETED", response.GenerationStatus);
        Assert.NotNull(response.Draft);
        Assert.Equal("PROJECT_SETUP", response.Draft!.Kind);
        Assert.NotNull(response.Draft.SetupPlan);
        Assert.Single(response.Draft.SetupPlan!.Tasks);
        Assert.Contains("\"toolMode\":\"PROJECT_SETUP\"", provider.LastUserPrompt);
    }

    private static AipmsDbContext SeedDb()
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"assistant-implicit-intent-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AipmsDbContext(options);
        var now = new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc);
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT University", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Departments.Add(new M.Department { Id = 1, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Roles.Add(new M.Role { Id = 1, Code = "STUDENT", Name = "Student", CreatedAt = now });
        db.Users.Add(new M.User { Id = 10, Email = "leader@fpt.edu.vn", FullName = "Trưởng nhóm Test", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1, CreatedAt = now, UpdatedAt = now });
        db.UserRoles.Add(new M.UserRole { Id = 1, UserId = 10, RoleId = 1, AssignedAt = now });
        db.SaveChanges();
        return db;
    }

    private static AcademicKnowledgeService CreateService(AipmsDbContext db, IAiTextGenerationProvider provider)
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiAssistant:KnowledgeEnabled"] = "true",
                ["AiAssistant:TimeoutSeconds"] = "30"
            })
            .Build();
        return new AcademicKnowledgeService(
            db,
            new StubCurrentUser(10, "STUDENT"),
            new StubAudit(),
            provider,
            new StubProjectContext(),
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 6, 3, 0, 0, TimeSpan.Zero)),
            cfg);
    }

    private sealed class CapturingProvider(string response) : IAiTextGenerationProvider
    {
        public string ModelVersion => "OPENAI_gpt-4o-mini";
        public string ConfigurationVersion => "OPENAI_T30";
        public string LastSystemPrompt { get; private set; } = string.Empty;
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            return Task.FromResult(response);
        }
    }

    private sealed class StubCurrentUser(long id, params string[] roles) : ICurrentUser
    {
        public long? UserId => id;
        public string? Email => "leader@fpt.edu.vn";
        public string? FullName => "Trưởng nhóm Test";
        public IReadOnlyCollection<string> Roles => roles;
        public bool IsAuthenticated => true;
    }

    private sealed class StubAudit : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubProjectContext : IAiContextRetriever
    {
        public Task<ProjectBoundedContext> RetrieveProjectContextAsync(long projectId, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProjectBoundedContext(projectId, "ACTIVE", [], "{}", false, 0, 0, 0, false));

        public Task<ReportBoundedContext> RetrieveReportContextAsync(long projectId, long reportId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
