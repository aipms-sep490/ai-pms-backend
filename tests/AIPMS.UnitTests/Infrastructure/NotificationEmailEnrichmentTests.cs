using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Notifications.Abstractions;
using AIPMS.Infrastructure.Email;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using AppDelivery = AIPMS.Application.Features.Notifications.Abstractions.NotificationEmailDelivery;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Infrastructure;

public sealed class NotificationEmailEnrichmentTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static AipmsDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("NotifEnrich_" + Guid.NewGuid().ToString("N"))
            .Options);

    [Fact]
    public async Task ScheduleNotificationQueue_Defense_IncludesTimeRoomCommitteeMembersAndTeam()
    {
        await using var db = CreateDb();
        SeedCommonScenario(db);
        db.Set<Room>().Add(new Room { Id = 80, Code = "A-201", Building = "A", Floor = 2, Capacity = 30, Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.Set<DefenseCommittee>().Add(new DefenseCommittee
        {
            Id = 200,
            ProjectId = 10,
            Name = "Hội đồng CNTT-MKT 01",
            Status = "CONFIRMED",
            CreatedBy = 5,
            CreatedAt = Now,
            Members =
            [
                new DefenseCommitteeMember { CommitteeId = 200, UserId = 3, MajorId = 1, Role = "CHAIR" },
                new DefenseCommitteeMember { CommitteeId = 200, UserId = 4, MajorId = 2, Role = "SECRETARY" }
            ]
        });
        db.Set<DefenseSession>().Add(new DefenseSession
        {
            Id = 601,
            ProjectId = 10,
            CommitteeId = 200,
            StartAt = new DateTime(2026, 12, 10, 1, 30, 0, DateTimeKind.Utc), // 08:30 VN
            EndAt = new DateTime(2026, 12, 10, 2, 45, 0, DateTimeKind.Utc),   // 09:45 VN
            Room = "A-201",
            RoomId = 80,
            Status = "SCHEDULED",
            SlotDurationMinutes = 75,
            CreatedBy = 5,
            CreatedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        await ScheduleNotificationQueue.Defense(db, actor: 5, projectId: 10, committeeId: 200, sessionId: 601, Now, changed: false, Ct);

        var notif = await db.Notifications.SingleAsync(n => n.NotificationType == "DEFENSE_SCHEDULED", Ct);
        Assert.Equal("Lịch bảo vệ đồ án PRJ-261C94E1 đã được công bố", notif.Title);
        Assert.Contains("• Đồ án: PRJ-261C94E1 - Nền tảng gợi ý sản phẩm AI (IT × MKT)", notif.Content);
        Assert.Contains("• Nhóm thực hiện: Nhóm SE28", notif.Content);
        Assert.Contains("• Thời gian: 10/12/2026, 08:30 – 09:45 (Việt Nam, UTC+7)", notif.Content);
        Assert.Contains("• Phòng bảo vệ: Phòng A-201 (Tòa A, Tầng 2)", notif.Content);
        Assert.Contains("• Thời lượng dự kiến: 75 phút", notif.Content);
        Assert.Contains("• Hội đồng bảo vệ: Hội đồng CNTT-MKT 01", notif.Content);
        Assert.Contains("TS. Nguyễn Chủ Tịch (Chủ tịch)", notif.Content);
        Assert.Contains("ThS. Lê Thư Ký (Thư ký)", notif.Content);
    }

    [Fact]
    public async Task ScheduleNotificationQueue_Gate3_IncludesModeRoomTimeAndReviewers()
    {
        await using var db = CreateDb();
        SeedCommonScenario(db);
        db.Set<Room>().Add(new Room { Id = 81, Code = "B-305", Building = "B", Floor = 3, Capacity = 20, Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = 100, ProjectId = 10, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3,
            Title = "Kiểm duyệt trước bảo vệ", Status = "IN_REVIEW", ReviewEligibility = "READY", CreatedAt = Now
        });
        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment { Id = 1, GateInstanceId = 100, ReviewerId = 3, Scope = "COMMON", SessionRole = "CHAIR", Status = "PENDING_REVIEW", CreatedAt = Now },
            new GateReviewerAssignment { Id = 2, GateInstanceId = 100, ReviewerId = 4, Scope = "COMMON", SessionRole = "SECRETARY", Status = "PENDING_REVIEW", CreatedAt = Now });
        db.Set<GateSessionScript>().Add(new GateSessionScript
        {
            Id = 501,
            ProjectGateInstanceId = 100,
            Mode = "OFFLINE",
            RoomId = 81,
            ScheduledStartAt = new DateTimeOffset(2026, 12, 8, 7, 0, 0, TimeSpan.Zero), // 14:00 VN
            ScheduledEndAt = new DateTimeOffset(2026, 12, 8, 7, 45, 0, TimeSpan.Zero),  // 14:45 VN
            CreatedAt = Now,
            UpdatedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        await ScheduleNotificationQueue.Gate3(db, actor: 5, projectId: 10, gateId: 100, scriptId: 501, Now, changed: false, Ct);

        var notif = await db.Notifications.SingleAsync(n => n.NotificationType == "REVIEW_GATE_3_SCHEDULED", Ct);
        Assert.Contains("Cổng kiểm duyệt 3 (G3)", notif.Title);
        Assert.DoesNotContain("Review Gate 3", notif.Content);
        Assert.Contains("• Thời gian: 08/12/2026, 14:00 – 14:45 (Việt Nam, UTC+7)", notif.Content);
        Assert.Contains("• Hình thức: Trực tiếp tại phòng", notif.Content);
        Assert.Contains("• Phòng / Địa điểm: Phòng B-305 (Tòa B, Tầng 3)", notif.Content);
        Assert.Contains("TS. Nguyễn Chủ Tịch (Chủ trì)", notif.Content);
        Assert.Contains("ThS. Lê Thư Ký (Thư ký)", notif.Content);
    }

    [Fact]
    public async Task NotificationEmailEnricher_ResolvesRoleSpecificLinksAndEnrichesLegacyDefenseBody()
    {
        await using var db = CreateDb();
        SeedCommonScenario(db);
        db.Set<Room>().Add(new Room { Id = 80, Code = "A-201", Building = "A", Floor = 2, Capacity = 30, Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.Set<DefenseCommittee>().Add(new DefenseCommittee
        {
            Id = 200, ProjectId = 10, Name = "Hội đồng 01", Status = "CONFIRMED", CreatedBy = 5, CreatedAt = Now,
            Members = [new DefenseCommitteeMember { CommitteeId = 200, UserId = 3, MajorId = 1, Role = "CHAIR" }]
        });
        db.Set<DefenseSession>().Add(new DefenseSession
        {
            Id = 601, ProjectId = 10, CommitteeId = 200,
            StartAt = new DateTime(2026, 12, 10, 1, 30, 0, DateTimeKind.Utc),
            EndAt = new DateTime(2026, 12, 10, 2, 45, 0, DateTimeKind.Utc),
            Room = "A-201", RoomId = 80, Status = "SCHEDULED", SlotDurationMinutes = 75, CreatedBy = 5, CreatedAt = Now
        });
        db.ProgressReports.Add(new M.ProgressReport
        {
            Id = 701, ProjectId = 10, SubmittedBy = 1, ReportType = "WEEKLY", Summary = "Tuần 5",
            PeriodStart = new DateOnly(2026, 12, 1), PeriodEnd = new DateOnly(2026, 12, 7),
            Status = "SUBMITTED", SubmittedAt = Now, CreatedAt = Now, UpdatedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        const string baseUrl = "https://aipims.khaidz.com";

        // 1. Legacy sparse defense notification body gets dynamically enriched + role-aware CTA URLs
        var legacyDelivery = new AppDelivery(
            1, 1, "sv@test.vn", "Nguyễn Văn Anh",
            "Lịch bảo vệ đồ án PRJ-261C94E1 đã được công bố",
            "Xem lịch bảo vệ của đồ án PRJ-261C94E1 trên hệ thống để biết thời gian và phòng cụ thể.",
            true);

        var studentDefense = await NotificationEmailEnricher.EnrichAsync(
            db, legacyDelivery, userId: 1, "DEFENSE_SCHEDULED", "DEFENSE_SESSION", 601, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/project/defense", studentDefense.ActionUrl);
        Assert.Contains("• Thời gian: 10/12/2026, 08:30 – 09:45 (Việt Nam, UTC+7)", studentDefense.Body);
        Assert.Contains("• Phòng bảo vệ: Phòng A-201 (Tòa A, Tầng 2)", studentDefense.Body);
        Assert.Contains("• Hội đồng bảo vệ: Hội đồng 01", studentDefense.Body);

        var committeeDefense = await NotificationEmailEnricher.EnrichAsync(
            db, legacyDelivery, userId: 3, "DEFENSE_SCHEDULED", "DEFENSE_SESSION", 601, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/lecturer/defense-sessions/601", committeeDefense.ActionUrl);

        var primarySupDefense = await NotificationEmailEnricher.EnrichAsync(
            db, legacyDelivery, userId: 2, "DEFENSE_SCHEDULED", "DEFENSE_SESSION", 601, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/supervisor/projects/10/defense", primarySupDefense.ActionUrl);

        var mentorDefense = await NotificationEmailEnricher.EnrichAsync(
            db, legacyDelivery, userId: 6, "DEFENSE_SCHEDULED", "DEFENSE_SESSION", 601, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/mentor/projects/10/majors/2/workspace", mentorDefense.ActionUrl);

        var staffDefense = await NotificationEmailEnricher.EnrichAsync(
            db, legacyDelivery, userId: 5, "DEFENSE_SCHEDULED", "DEFENSE_SESSION", 601, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/department/projects/10/defense", staffDefense.ActionUrl);

        // 2. Progress report submitted -> supervisor deep link vs student deep link
        var reportDelivery = legacyDelivery with { Body = "Báo cáo mới" };
        var supReport = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 2, "PROGRESS_REPORT_SUBMITTED", "PROGRESS_REPORT", 701, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/supervisor/projects/10/reports/701", supReport.ActionUrl);

        var mentorReport = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 6, "PROGRESS_REPORT_SUBMITTED", "PROGRESS_REPORT", 701, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/mentor/projects/10/majors/2/reports/701", mentorReport.ActionUrl);

        // 3. Evaluator assignment -> exact assignment page
        var evalAssign = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 3, "COLD_EVALUATOR_ASSIGNED", "EVALUATION_ASSIGNMENT", 912, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/evaluator/assignments/912", evalAssign.ActionUrl);

        // 4. Appeal window -> student result page vs staff corrections page
        var studentAppeal = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 1, "APPEAL_WINDOW_OPENED", "PROJECT", 10, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/project/result", studentAppeal.ActionUrl);

        var staffAppeal = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 5, "APPEAL_REQUESTED", "PROJECT", 10, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/review/projects/10/corrections", staffAppeal.ActionUrl);

        // 5. Final submission locked by GVHD -> routes department staff straight to evaluator assignment
        var staffLocked = await NotificationEmailEnricher.EnrichAsync(
            db, reportDelivery, userId: 5, "FINAL_SUBMISSION_LOCKED", "PROJECT", 10, baseUrl, Ct);
        Assert.Equal("https://aipims.khaidz.com/department/projects/10/evaluators", staffLocked.ActionUrl);
        Assert.Equal("Phân công người chấm ngay", staffLocked.ActionLabel);
    }

    [Fact]
    public void SmtpNotificationEmailSender_RendersStructuredBulletInfoCardAndCta()
    {
        var delivery = new AppDelivery(
            1, 1, "sv@fpt.edu.vn", "Nguyễn Văn Anh",
            "Lịch bảo vệ đồ án PRJ-261C94E1 đã được công bố",
            "Lịch bảo vệ của đồ án PRJ-261C94E1 đã được công bố.\n• Đồ án: PRJ-261C94E1 - AI & MKT\n• Thời gian: 10/12/2026, 08:30 – 09:45 (Việt Nam, UTC+7)\n• Phòng bảo vệ: Phòng A-201 (Tòa A, Tầng 2)",
            true,
            "https://aipims.khaidz.com/project/defense",
            "Xem lịch bảo vệ đồ án");

        var html = SmtpNotificationEmailSender.BuildHtmlBody(delivery);
        Assert.Contains("background:#f8fafc;border:1px solid #e2e8f0;border-radius:10px;", html);
        Assert.Contains("• Đồ án:</span> <span style=\"color:#334155;\">PRJ-261C94E1 - AI &amp; MKT</span>", html);
        Assert.Contains("• Thời gian:</span>", html);
        Assert.Contains("href=\"https://aipims.khaidz.com/project/defense\"", html);
        Assert.Contains("Xem lịch bảo vệ đồ án", html);

        var plain = SmtpNotificationEmailSender.BuildPlainBody(delivery);
        Assert.Contains("• Phòng bảo vệ: Phòng A-201 (Tòa A, Tầng 2)", plain);
        Assert.Contains("Xem lịch bảo vệ đồ án: https://aipims.khaidz.com/project/defense", plain);
    }

    private static void SeedCommonScenario(AipmsDbContext db)
    {
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.Student, Name = "Student" },
            new M.Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer" },
            new M.Role { Id = 3, Code = AppRoles.DepartmentStaff, Name = "Department Staff" });
        db.Users.AddRange(
            new M.User { Id = 1, Email = "sv@test.vn", FullName = "Nguyễn Văn Anh", PasswordHash = "h", Status = "ACTIVE" },
            new M.User { Id = 2, Email = "gvhd@test.vn", FullName = "TS. Phạm Hướng Dẫn", PasswordHash = "h", Status = "ACTIVE" },
            new M.User { Id = 3, Email = "chair@test.vn", FullName = "TS. Nguyễn Chủ Tịch", PasswordHash = "h", Status = "ACTIVE" },
            new M.User { Id = 4, Email = "sec@test.vn", FullName = "ThS. Lê Thư Ký", PasswordHash = "h", Status = "ACTIVE" },
            new M.User { Id = 5, Email = "staff@test.vn", FullName = "Cán bộ Khoa CNTT", PasswordHash = "h", Status = "ACTIVE" },
            new M.User { Id = 6, Email = "mentor@test.vn", FullName = "ThS. Trần Mentor MKT", PasswordHash = "h", Status = "ACTIVE" });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 1, RoleId = 1 },
            new M.UserRole { UserId = 2, RoleId = 2 },
            new M.UserRole { UserId = 3, RoleId = 2 },
            new M.UserRole { UserId = 4, RoleId = 2 },
            new M.UserRole { UserId = 5, RoleId = 3 },
            new M.UserRole { UserId = 6, RoleId = 2 });
        db.Teams.Add(new M.Team { Id = 1, AcademicSemesterId = 1, Code = "SE28", Name = "Nhóm SE28", Status = "ACTIVE", CreatedBy = 1 });
        db.TeamMembers.Add(new M.TeamMember { Id = 1, TeamId = 1, UserId = 1, IsLeader = true, AcademicSemesterId = 1 });
        db.Projects.Add(new M.Project
        {
            Id = 10, TeamId = 1, Code = "PRJ-261C94E1",
            Title = "Nền tảng gợi ý sản phẩm AI (IT × MKT)",
            Status = "ACTIVE", RowVersion = [1]
        });
        db.SupervisorProfiles.AddRange(
            new M.SupervisorProfile { Id = 40, UserId = 2, IsAvailable = true },
            new M.SupervisorProfile { Id = 41, UserId = 6, IsAvailable = true });
        db.SupervisorAssignments.AddRange(
            new M.SupervisorAssignment { Id = 50, ProjectId = 10, SupervisorProfileId = 40, IsPrimary = true, AssignmentType = "PRIMARY" },
            new M.SupervisorAssignment { Id = 51, ProjectId = 10, SupervisorProfileId = 41, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", MajorId = 2 });
    }
}
