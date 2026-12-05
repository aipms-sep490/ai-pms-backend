using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicTracking;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class DefenseScheduling3GateAndNotificationTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task OfflineGateEligibility_ThreeGateV4Project_AllowsInsideEvaluationPeriodAndRejectsOutside()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: true, evalStart: Now.AddDays(-1), evalEnd: Now.AddDays(20));
        SeedThreeGates(db, g3Status: "PASSED");
        await db.SaveChangesAsync(Ct);

        // Positive: No Gate 4 row, G3 PASSED, slot inside EVALUATION period -> succeeds
        await OfflineGateEligibility.RequirePreviousGateAndWindow(
            db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct);

        // Negative: Slot outside EVALUATION period -> DEFENSE_OUTSIDE_GATE_WINDOW
        var outside = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(25)), new DateTimeOffset(Now.AddDays(25).AddHours(1)), Ct));
        Assert.Equal("DEFENSE_OUTSIDE_GATE_WINDOW", outside.Code);
    }

    [Fact]
    public async Task OfflineGateEligibility_ThreeGateV4Project_StillBlocksWhenGate3OrBlockingGateNotPassed()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: true, evalStart: Now.AddDays(-1), evalEnd: Now.AddDays(20));
        SeedThreeGates(db, g3Status: "IN_REVIEW");
        await db.SaveChangesAsync(Ct);

        var notPassed = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct));
        Assert.Equal("REVIEW_GATE_3_NOT_PASSED", notPassed.Code);

        // Gate 3 PASSED, but Gate 2 has BlocksDefense = true and is REVISION_REQUIRED -> still blocked
        var g2 = await db.ProjectGateInstances.SingleAsync(g => g.ProjectId == 500 && g.Sequence == 2, Ct);
        var g3 = await db.ProjectGateInstances.SingleAsync(g => g.ProjectId == 500 && g.Sequence == 3, Ct);
        g2.BlocksDefense = true;
        g2.Status = "REVISION_REQUIRED";
        g3.Status = "PASSED";
        await db.SaveChangesAsync(Ct);

        var blockedByG2 = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct));
        Assert.Equal("REVIEW_GATE_3_NOT_PASSED", blockedByG2.Code);
    }

    [Fact]
    public async Task OfflineGateEligibility_ThreeGateV4Project_RequiresValidFallbackPeriodWindow()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: false, evalStart: Now, evalEnd: Now);
        SeedThreeGates(db, g3Status: "PASSED");
        await db.SaveChangesAsync(Ct);

        // Without EVALUATION period or snapshot period, fail closed with DEFENSE_GATE_WINDOW_REQUIRED
        var missing = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct));
        Assert.Equal("DEFENSE_GATE_WINDOW_REQUIRED", missing.Code);

        // Adding a registration snapshot pointing to a valid period allows fallback
        db.ProjectPeriods.Add(new M.ProjectPeriod
        {
            Id = 51, AcademicSemesterId = 1, Code = "REG-FB", Name = "Đăng ký",
            PeriodType = "REGISTRATION", Status = "ACTIVE",
            StartAt = Now.AddDays(-5), EndAt = Now.AddDays(15),
            CreatedAt = Now, UpdatedAt = Now
        });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 1, ProjectId = 500, ProjectPeriodId = 51, LeadDepartmentId = 10,
            SubmittedBy = 31, SubmittedAt = Now.AddDays(-2), SnapshotJson = "{}"
        });
        await db.SaveChangesAsync(Ct);

        await OfflineGateEligibility.RequirePreviousGateAndWindow(
            db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct);
    }

    [Fact]
    public async Task OfflineGateEligibility_LegacyFourGateProject_StillEnforcesExplicitGate4Window()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: true, evalStart: Now.AddDays(-1), evalEnd: Now.AddDays(30));
        SeedThreeGates(db, g3Status: "PASSED");
        var gate4 = new ProjectGateInstance
        {
            Id = 404, ProjectId = 500, TemplateId = 1, TemplateVersion = 1,
            Code = "R4", Sequence = 4, Title = "Defense", Status = "PLANNED",
            ReviewEligibility = "READY", WindowStart = null, WindowEnd = null, CreatedAt = Now
        };
        db.ProjectGateInstances.Add(gate4);
        await db.SaveChangesAsync(Ct);

        // Explicit Gate 4 row with null window must NOT silently fall back to EVALUATION period
        var missingWindow = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct));
        Assert.Equal("DEFENSE_GATE_WINDOW_REQUIRED", missingWindow.Code);

        // Explicit Gate 4 row with tighter window than EVALUATION period enforces Gate 4 window
        gate4.WindowStart = Now.AddDays(1);
        gate4.WindowEnd = Now.AddDays(3);
        await db.SaveChangesAsync(Ct);

        await OfflineGateEligibility.RequirePreviousGateAndWindow(
            db, 500, 4, new DateTimeOffset(Now.AddDays(2)), new DateTimeOffset(Now.AddDays(2).AddHours(1)), Ct);

        var outsideGate4 = await Assert.ThrowsAsync<ConflictException>(() =>
            OfflineGateEligibility.RequirePreviousGateAndWindow(
                db, 500, 4, new DateTimeOffset(Now.AddDays(5)), new DateTimeOffset(Now.AddDays(5).AddHours(1)), Ct));
        Assert.Equal("DEFENSE_OUTSIDE_GATE_WINDOW", outsideGate4.Code);
    }

    [Fact]
    public async Task AutoScheduleService_Preview_ThreeGateV4Project_ResolvesEvaluationWindowWithoutGate4Conflict()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: true, evalStart: Now.AddDays(-1), evalEnd: Now.AddDays(20), enableRoomScheduling: true);
        SeedThreeGates(db, g3Status: "PASSED");
        db.Set<Room>().Add(new Room
        {
            Id = 801, Code = "A-201", Building = "A", Floor = 2, Capacity = 30,
            Status = "ACTIVE", RoomClusterType = "GENERAL", CreatedAt = Now, UpdatedAt = Now
        });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 1, ProjectId = 500, ProjectPeriodId = 55, LeadDepartmentId = 10,
            SubmittedBy = 31, SubmittedAt = Now.AddDays(-2), SnapshotJson = "{}"
        });
        await db.SaveChangesAsync(Ct);

        var service = new AutoScheduleService(
            db,
            new FixedUser(11, ["DEPARTMENT_STAFF"]),
            new NoopAudit(),
            new FixedClock(Now),
            null!);

        var day = new DateOnly(2026, 12, 7); // Monday inside [2026-12-04, 2026-12-25]
        var preview = await service.Preview(55, new AutoSchedulePreviewRequest(day, day, [801]), Ct);

        // Should advance PAST Gate 4 window check to DEFENSE_COMMITTEE_REQUIRED (no DEFENSE_GATE_WINDOW_REQUIRED)
        Assert.DoesNotContain(preview.Conflicts, c => c.Reason == "DEFENSE_GATE_WINDOW_REQUIRED");
        Assert.Contains(preview.Conflicts, c => c.ProjectId == 500 && c.Reason == "DEFENSE_COMMITTEE_REQUIRED");

        // When explicit Gate 4 row exists with missing window, legacy DEFENSE_GATE_WINDOW_REQUIRED still triggers
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = 404, ProjectId = 500, TemplateId = 1, TemplateVersion = 1,
            Code = "R4", Sequence = 4, Title = "Defense", Status = "PLANNED",
            ReviewEligibility = "READY", WindowStart = null, WindowEnd = null, CreatedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        var legacyBlocked = await service.Preview(55, new AutoSchedulePreviewRequest(day, day, [801]), Ct);
        Assert.Contains(legacyBlocked.Conflicts, c => c.ProjectId == 500 && c.Reason == "DEFENSE_GATE_WINDOW_REQUIRED");
    }

    [Fact]
    public async Task ScheduleNotificationQueue_Defense_QueuesInAppNotificationAndPendingEmailsForActiveRecipients()
    {
        await using var db = CreateDb();
        SeedBaseProject(db, includeEvaluationPeriod: true, evalStart: Now.AddDays(-1), evalEnd: Now.AddDays(20));

        // Additional active student, left student, committee evaluator, active supervisor, ended supervisor
        db.Users.AddRange(
            new M.User { Id = 32, Email = "sv2@fpt.edu.vn", FullName = "Sinh viên 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 33, Email = "left@fpt.edu.vn", FullName = "SV đã rời", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 41, Email = "eval1@fpt.edu.vn", FullName = "Giám khảo 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 42, Email = "sup1@fpt.edu.vn", FullName = "GVHD 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 43, Email = "sup_ended@fpt.edu.vn", FullName = "GVHD cũ", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 2, TeamId = 500, AcademicSemesterId = 1, UserId = 32, IsLeader = false },
            new M.TeamMember { Id = 3, TeamId = 500, AcademicSemesterId = 1, UserId = 33, IsLeader = false, LeftAt = Now.AddDays(-5) });
        db.Set<DefenseCommittee>().Add(new DefenseCommittee
        {
            Id = 701, ProjectId = 500, Name = "Hội đồng V4", Status = "CONFIRMED", CreatedBy = 11, CreatedAt = Now,
            Members = [new DefenseCommitteeMember { CommitteeId = 701, UserId = 41, MajorId = 101, Role = "CHAIR" }]
        });
        db.SupervisorProfiles.AddRange(
            new M.SupervisorProfile { Id = 91, UserId = 42, IsAvailable = true },
            new M.SupervisorProfile { Id = 92, UserId = 43, IsAvailable = true });
        db.SupervisorAssignments.AddRange(
            new M.SupervisorAssignment { Id = 1, ProjectId = 500, SupervisorProfileId = 91, IsPrimary = true, AssignedAt = Now.AddDays(-20) },
            new M.SupervisorAssignment { Id = 2, ProjectId = 500, SupervisorProfileId = 92, IsPrimary = false, AssignedAt = Now.AddDays(-20), EndedAt = Now.AddDays(-10) });
        await db.SaveChangesAsync(Ct);

        await ScheduleNotificationQueue.Defense(db, actor: 11, projectId: 500, committeeId: 701, sessionId: 901, Now, changed: false, Ct);

        var notification = await db.Notifications
            .Include(n => n.NotificationRecipients)
            .SingleAsync(n => n.NotificationType == "DEFENSE_SCHEDULED" && n.RelatedEntityType == "DEFENSE_SESSION" && n.RelatedEntityId == 901, Ct);
        var recipientUserIds = notification.NotificationRecipients.Select(r => r.UserId).OrderBy(id => id).ToArray();
        Assert.Equal([31L, 32L, 41L, 42L], recipientUserIds);

        var recipientIds = notification.NotificationRecipients.Select(r => r.Id).ToArray();
        var deliveries = await db.Set<NotificationEmailDelivery>()
            .Where(d => recipientIds.Contains(d.NotificationRecipientId))
            .ToArrayAsync(Ct);
        Assert.Equal(4, deliveries.Length);
        Assert.All(deliveries, d => Assert.Equal("PENDING", d.Status));
    }

    private static AipmsDbContext CreateDb() => new(
        new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("Defense3Gate_" + Guid.NewGuid().ToString("N"))
            .Options);

    private static void SeedBaseProject(AipmsDbContext db, bool includeEvaluationPeriod, DateTime evalStart, DateTime evalEnd, bool enableRoomScheduling = false)
    {
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = "DEPARTMENT_STAFF", Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 2, Code = "STUDENT", Name = "Student", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = 11, Email = "staff@fpt.edu.vn", FullName = "Staff IT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "sv1@fpt.edu.vn", FullName = "Sinh viên 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 11, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 2, AssignedAt = Now });
        db.AcademicSemesters.Add(new M.AcademicSemester
        {
            Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026",
            StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2027, 1, 31),
            Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now
        });
        if (includeEvaluationPeriod)
        {
            db.ProjectPeriods.Add(new M.ProjectPeriod
            {
                Id = 55, AcademicSemesterId = 1, Code = "EV26", Name = "Đợt đánh giá",
                PeriodType = "EVALUATION", Status = "ACTIVE",
                StartAt = evalStart, EndAt = evalEnd,
                EnableDefenseRoomScheduling = enableRoomScheduling,
                CreatedAt = Now, UpdatedAt = Now
            });
        }
        db.Teams.Add(new M.Team { Id = 500, AcademicSemesterId = 1, Code = "T500", Name = "Nhóm 500", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 1, TeamId = 500, AcademicSemesterId = 1, UserId = 31, IsLeader = true });
        db.Projects.Add(new M.Project
        {
            Id = 500, TeamId = 500, Code = "PRJ-V4-3G", Title = "Đồ án 3 cổng V4",
            Status = "FINAL_SUBMISSION", TrackCode = "IT_MKT", CreatedBy = 31,
            RowVersion = [1], CreatedAt = Now, UpdatedAt = Now
        });
        db.ProjectMajors.Add(new M.ProjectMajor { ProjectId = 500, MajorId = 101 });
    }

    private static void SeedThreeGates(AipmsDbContext db, string g3Status)
    {
        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance { Id = 401, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "Gate 1", Status = "PASSED", ReviewEligibility = "READY", CreatedAt = Now },
            new ProjectGateInstance { Id = 402, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G2", Sequence = 2, Title = "Gate 2", Status = "PASSED", ReviewEligibility = "READY", CreatedAt = Now },
            new ProjectGateInstance { Id = 403, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3, Title = "Gate 3", Status = g3Status, ReviewEligibility = "READY", BlocksDefense = true, CreatedAt = Now });
    }

    private sealed class FixedUser(long id, string[] roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => "staff@fpt.edu.vn";
        public string? FullName => "Staff IT";
        public IReadOnlyCollection<string> Roles => roles;
        public bool IsInRole(string role) => roles.Contains(role, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private sealed class NoopAudit : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken ct = default) => Task.CompletedTask;
    }
}
