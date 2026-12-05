using System.Text.Json;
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

public sealed class AssistantMeetingDraftParserTests
{
    [Fact]
    public void Converts_explicit_Vietnam_time_and_keeps_invitation_intent_without_ids()
    {
        using var json = JsonDocument.Parse("""{"meeting":{"startAt":"2026-11-04T12:00:00+07:00","meetingDeliveryMode":"REMOTE","videoChannel":"IN_APP_VIDEO","inviteAll":true,"participantUserIds":[999]}}""");
        var result = AssistantMeetingDraftParser.Parse(json.RootElement)!;
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 5, 0, 0, TimeSpan.Zero), result.StartAt);
        Assert.Null(result.EndAt);
        Assert.Equal("REMOTE", result.MeetingDeliveryMode);
        Assert.Equal("IN_APP_VIDEO", result.VideoChannel);
        Assert.True(result.InviteAll);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"meeting\":null}")]
    [InlineData("{\"meeting\":[]}")]
    public void Old_or_non_object_drafts_do_not_invent_fields(string input)
    {
        using var json = JsonDocument.Parse(input);
        Assert.Null(AssistantMeetingDraftParser.Parse(json.RootElement));
    }

    [Fact]
    public void Invalid_types_dates_modes_and_unsafe_links_are_ignored()
    {
        using var json = JsonDocument.Parse("""{"meeting":{"startAt":"2026-02-30T12:00:00+07:00","endAt":"2026-11-04T12:00:00","meetingDeliveryMode":"MYSTERY","videoChannel":"EXTERNAL_LINK","onlineUrl":"https://user:secret@example.com","inviteAll":"true","location":123}}""");
        var result = AssistantMeetingDraftParser.Parse(json.RootElement)!;
        Assert.Null(result.StartAt); Assert.Null(result.EndAt); Assert.Null(result.MeetingDeliveryMode);
        Assert.Null(result.OnlineUrl); Assert.Null(result.Location); Assert.False(result.InviteAll);
    }

    [Fact]
    public void Drops_end_before_start_and_incompatible_onsite_channel()
    {
        using var json = JsonDocument.Parse("""{"meeting":{"startAt":"2026-11-04T12:00:00+07:00","endAt":"2026-11-04T11:00:00+07:00","meetingDeliveryMode":"ONSITE","videoChannel":"IN_APP_VIDEO","location":"Room 1"}}""");
        var result = AssistantMeetingDraftParser.Parse(json.RootElement)!;
        Assert.Null(result.EndAt); Assert.Equal("NONE", result.VideoChannel); Assert.Equal("Room 1", result.Location);
    }

    [Fact]
    public void ParseForAssistant_recovers_missing_meeting_object_from_vietnamese_query()
    {
        using var json = JsonDocument.Parse("""{"kind":"MEETING","title":"Họp nhóm","description":"Báo cáo tuần"}""");
        var vnNow = new DateTimeOffset(2026, 12, 5, 15, 20, 0, TimeSpan.FromHours(7));
        var result = AssistantMeetingDraftParser.ParseForAssistant(
            json.RootElement,
            "Tạo lịch cho tối nay lúc 8 giờ tối, mời tất cả thành viên, mời giảng viên và mentor. Bàn về báo cáo tuần.",
            vnNow);

        Assert.Equal(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), result.StartAt);
        Assert.Null(result.EndAt);
        Assert.True(result.InviteAll);
        Assert.Null(result.MeetingDeliveryMode);
    }

    [Fact]
    public void ParseForAssistant_handles_flattened_fields_local_iso_and_online_range()
    {
        using var json = JsonDocument.Parse("""{"kind":"MEETING","title":"Họp online","description":"Review","startAt":"2026-12-06T09:00:00","meetingDeliveryMode":"remote","videoChannel":"in_app_video","inviteAll":true}""");
        var vnNow = new DateTimeOffset(2026, 12, 5, 15, 20, 0, TimeSpan.FromHours(7));
        var result = AssistantMeetingDraftParser.ParseForAssistant(
            json.RootElement,
            "Họp online ngày mai từ 9h sáng đến 10h30, mời tất cả",
            vnNow);

        Assert.Equal(new DateTimeOffset(2026, 12, 6, 2, 0, 0, TimeSpan.Zero), result.StartAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 3, 30, 0, TimeSpan.Zero), result.EndAt);
        Assert.Equal("REMOTE", result.MeetingDeliveryMode);
        Assert.Equal("IN_APP_VIDEO", result.VideoChannel);
        Assert.True(result.InviteAll);
    }

    [Fact]
    public void EnrichFromQuery_extracts_explicit_date_range_and_external_link()
    {
        var vnNow = new DateTimeOffset(2026, 12, 5, 15, 20, 0, TimeSpan.FromHours(7));
        var result = AssistantMeetingDraftParser.EnrichFromQuery(
            null,
            "Tạo lịch họp ngày 08/12 từ 14h30 đến 16h qua Google Meet https://meet.google.com/abc-defg-hij mời cả nhóm",
            vnNow);

        Assert.Equal(new DateTimeOffset(2026, 12, 8, 7, 30, 0, TimeSpan.Zero), result.StartAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), result.EndAt);
        Assert.Equal("REMOTE", result.MeetingDeliveryMode);
        Assert.Equal("EXTERNAL_LINK", result.VideoChannel);
        Assert.Equal("https://meet.google.com/abc-defg-hij", result.OnlineUrl);
        Assert.True(result.InviteAll);
    }

    [Theory]
    [InlineData("Tạo lịch họp tối nay lúc 20h")]
    [InlineData("Tạo lịch cho tối nay lúc 8 giờ tối, mời tất cả thành viên, mời giảng viên và mentor. Bàn về báo cáo tuần.")]
    [InlineData("Đặt lịch họp với GVHD sáng thứ 3 tuần sau lúc 8 giờ rưỡi")]
    [InlineData("Lên lịch họp nhóm chiều thứ 6 lúc 14h30 online")]
    [InlineData("Bạn có thể tạo giúp mình lịch họp tối mai 19h30 không?")]
    [InlineData("tao lich hop toi nay 20h moi ca nhom")]
    [InlineData("tao lich chieu mai 15h online voi gvhd")]
    [InlineData("/lichhop tối nay 20h, mời tất cả")]
    [InlineData("Tạo lịch họp báo cáo tiến độ tuần tối nay 20h")]
    [InlineData("Schedule a team meeting tomorrow at 3pm")]
    public void InferImplicitDraftKind_detects_natural_meeting_creation_prompts(string query)
    {
        Assert.Equal("MEETING", AssistantMeetingDraftParser.InferImplicitDraftKind(query));
    }

    [Theory]
    [InlineData("Cách tạo lịch họp như thế nào?")]
    [InlineData("Làm sao để đặt lịch họp với GVHD?")]
    [InlineData("Khi tạo lịch họp có gửi mail không?")]
    [InlineData("Tạo lịch họp thì có tự gửi mail về không?")]
    [InlineData("Tại sao tạo lịch họp chưa thấy gửi email?")]
    [InlineData("Sinh viên có được tạo lịch họp không?")]
    [InlineData("Tôi có thể tạo lịch họp không?")]
    [InlineData("Soạn biên bản họp nhóm hôm nay")]
    [InlineData("Tóm tắt cuộc họp vừa rồi")]
    [InlineData("Hủy lịch họp tối nay giúp mình")]
    [InlineData("Xóa cuộc họp ngày mai")]
    [InlineData("Xem lịch họp tuần này")]
    [InlineData("Nhóm có cuộc họp nào sắp tới?")]
    [InlineData("Tạo lịch bảo vệ đồ án ngày 20/12 lúc 8h")]
    [InlineData("Tạo lịch báo cáo đồ án cho học kỳ này")]
    [InlineData("Lập lịch trình thực hiện đồ án 12 tuần")]
    [InlineData("Tạo lịch sử thay đổi cho nhóm")]
    [InlineData("Tạo task kiểm thử chức năng đăng nhập")]
    [InlineData("How to schedule a meeting in AI-PMS?")]
    [InlineData("Can I create a meeting?")]
    public void InferImplicitDraftKind_ignores_questions_minutes_cancellations_and_non_meeting_schedules(string query)
    {
        Assert.Null(AssistantMeetingDraftParser.InferImplicitDraftKind(query));
    }

    [Fact]
    public void EnrichFromQuery_extracts_vietnamese_weekdays_half_hour_and_unaccented_time()
    {
        // Saturday, 2026-12-05 15:20 +07:00
        var vnNow = new DateTimeOffset(2026, 12, 5, 15, 20, 0, TimeSpan.FromHours(7));

        var nextWeekTue = AssistantMeetingDraftParser.EnrichFromQuery(
            null,
            "Đặt lịch họp với GVHD sáng thứ 3 tuần sau lúc 8 giờ rưỡi",
            vnNow);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 1, 30, 0, TimeSpan.Zero), nextWeekTue.StartAt);

        var afternoonRange = AssistantMeetingDraftParser.EnrichFromQuery(
            null,
            "tao lich hop nhom 2 chieu chu nhat tu 2h den 4h chieu online moi tat ca",
            vnNow);
        // Must NOT confuse "nhom 2" with hour=2, must resolve Sunday 2026-12-06 14:00-16:00+07:00
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 7, 0, 0, TimeSpan.Zero), afternoonRange.StartAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero), afternoonRange.EndAt);
        Assert.Equal("REMOTE", afternoonRange.MeetingDeliveryMode);
        Assert.Equal("IN_APP_VIDEO", afternoonRange.VideoChannel);
        Assert.True(afternoonRange.InviteAll);

        var englishPm = AssistantMeetingDraftParser.EnrichFromQuery(
            null,
            "Schedule a meeting tomorrow at 3pm",
            vnNow);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero), englishPm.StartAt);
    }

    [Fact]
    public void TryRecoverDraft_handles_lowercase_kind_and_missing_description()
    {
        using var json = JsonDocument.Parse("""{"kind":"meeting","title":"Họp review sprint","meeting":{"startAt":"2026-12-05T20:00:00+07:00","inviteAll":true}}""");
        var vnNow = new DateTimeOffset(2026, 12, 5, 15, 20, 0, TimeSpan.FromHours(7));

        var recovered = AssistantMeetingDraftParser.TryRecoverDraft(json.RootElement, "Tạo lịch họp tối nay 20h, mời cả nhóm", vnNow);
        Assert.NotNull(recovered);
        Assert.Equal("MEETING", recovered!.Kind);
        Assert.Equal("Họp review sprint", recovered.Title);
        Assert.False(string.IsNullOrWhiteSpace(recovered.Description));
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), recovered.Meeting!.StartAt);
        Assert.True(recovered.Meeting.InviteAll);

        using var wrongKind = JsonDocument.Parse("""{"kind":"TASK","title":"Task","description":"Desc"}""");
        Assert.Null(AssistantMeetingDraftParser.TryRecoverDraft(wrongKind.RootElement, "Tạo task", vnNow));
    }

    [Fact]
    public async Task AskAsync_infers_MEETING_draft_from_natural_prompt_without_slash_command_and_never_auto_saves()
    {
        await using var db = SeedAssistantDb();
        var provider = new CapturingProvider(
            """{"answer":"Mình đã soạn bản nháp lịch họp tối nay 20:00 và chọn sẵn tất cả thành viên. Bạn kiểm tra lại trước khi lưu nhé.","answerType":"GENERAL","citationIds":[],"insufficientEvidence":false,"draft":{"kind":"MEETING","title":"Họp báo cáo tuần","description":"Bàn về báo cáo tuần","meeting":{"startAt":"2026-12-05T20:00:00+07:00","inviteAll":true}}}""");
        var service = CreateService(db, provider);

        var response = await service.AskAsync(
            new("Tạo lịch cho tối nay lúc 8 giờ tối, mời tất cả thành viên. Bàn về báo cáo tuần.", DraftKind: null, ToolMode: null),
            CancellationToken.None);

        Assert.Equal("COMPLETED", response.GenerationStatus);
        Assert.NotNull(response.Draft);
        Assert.Equal("MEETING", response.Draft!.Kind);
        Assert.Equal("Họp báo cáo tuần", response.Draft.Title);
        Assert.NotNull(response.Draft.Meeting);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), response.Draft.Meeting!.StartAt);
        Assert.True(response.Draft.Meeting.InviteAll);
        Assert.Contains("\"expectedDraftKind\":\"MEETING\"", provider.LastUserPrompt);
        Assert.Contains("MANDATORY MEETING DRAFT SCHEMA", provider.LastSystemPrompt);
        Assert.Equal(0, await db.Meetings.CountAsync());
    }

    [Fact]
    public async Task AskAsync_recovers_MEETING_draft_with_local_fallback_when_provider_returns_non_draft_or_local_mode()
    {
        await using var db = SeedAssistantDb();
        var localProvider = new CapturingProvider("{}", modelVersion: "GROUNDED_LOCAL_V1");
        var service = CreateService(db, localProvider);

        var response = await service.AskAsync(
            new("/lichhop tối nay lúc 20h online, mời cả nhóm bàn về báo cáo tuần", DraftKind: null, ToolMode: null),
            CancellationToken.None);

        Assert.Equal("COMPLETED", response.GenerationStatus);
        Assert.NotNull(response.Draft);
        Assert.Equal("MEETING", response.Draft!.Kind);
        Assert.Contains("báo cáo tuần", response.Draft.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), response.Draft.Meeting!.StartAt);
        Assert.Equal("REMOTE", response.Draft.Meeting.MeetingDeliveryMode);
        Assert.Equal("IN_APP_VIDEO", response.Draft.Meeting.VideoChannel);
        Assert.True(response.Draft.Meeting.InviteAll);
        Assert.Equal(0, await db.Meetings.CountAsync());
    }

    [Fact]
    public async Task AskAsync_does_not_infer_MEETING_draft_for_policy_or_howto_questions()
    {
        await using var db = SeedAssistantDb();
        var provider = new CapturingProvider(
            """{"answer":"Khi bạn lưu cuộc họp trên biểu mẫu, hệ thống sẽ gửi thông báo và email mời họp cho người tham gia.","answerType":"GENERAL","citationIds":[],"insufficientEvidence":false,"draft":null}""");
        var service = CreateService(db, provider);

        var response = await service.AskAsync(
            new("Khi tạo lịch họp có gửi mail không?", DraftKind: null, ToolMode: null),
            CancellationToken.None);

        Assert.Equal("COMPLETED", response.GenerationStatus);
        Assert.Null(response.Draft);
        Assert.Contains("\"expectedDraftKind\":null", provider.LastUserPrompt);
        Assert.DoesNotContain("MANDATORY MEETING DRAFT SCHEMA", provider.LastSystemPrompt);
    }

    private static AipmsDbContext SeedAssistantDb()
    {
        var db = new AipmsDbContext(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        var now = new DateTime(2026, 12, 5, 8, 20, 0, DateTimeKind.Utc);
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT University", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Departments.Add(new M.Department { Id = 1, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Roles.Add(new M.Role { Id = 1, Code = "STUDENT", Name = "Student", CreatedAt = now });
        db.Users.Add(new M.User { Id = 1, Email = "student@test.local", FullName = "Nguyễn Văn A", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1, CreatedAt = now, UpdatedAt = now });
        db.UserRoles.Add(new M.UserRole { Id = 1, UserId = 1, RoleId = 1, AssignedAt = now });
        db.SaveChanges();
        return db;
    }

    private static AcademicKnowledgeService CreateService(AipmsDbContext db, IAiTextGenerationProvider provider)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiAssistant:KnowledgeEnabled"] = "true",
                ["AiAssistant:TimeoutSeconds"] = "30"
            })
            .Build();
        return new AcademicKnowledgeService(
            db,
            new StubCurrentUser(),
            new StubAuditTrail(),
            provider,
            new StubContextRetriever(),
            new FixedVnClock(),
            config);
    }

    private sealed class CapturingProvider(string output, string modelVersion = "TEST_REMOTE_MODEL") : IAiTextGenerationProvider
    {
        public string ModelVersion => modelVersion;
        public string LastSystemPrompt { get; private set; } = string.Empty;
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            return Task.FromResult(output);
        }
    }

    private sealed class StubCurrentUser : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => 1;
        public string? Email => "student@test.local";
        public string? FullName => "Nguyễn Văn A";
        public IReadOnlyCollection<string> Roles => ["STUDENT"];
    }

    private sealed class StubAuditTrail : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubContextRetriever : IAiContextRetriever
    {
        public Task<ProjectBoundedContext> RetrieveProjectContextAsync(long projectId, string query, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReportBoundedContext> RetrieveReportContextAsync(long projectId, long reportId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedVnClock : TimeProvider
    {
        // 2026-12-05 15:20:00 +07:00
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 5, 8, 20, 0, TimeSpan.Zero);
    }
}
