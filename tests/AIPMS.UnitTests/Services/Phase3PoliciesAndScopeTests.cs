using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Evaluations.Services;
using AIPMS.Application.Features.Topics.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class Phase3PoliciesAndScopeTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void EvaluateOutcome_PolInter404020_ChecksFloorPerMajorAndHonorsRoundingMode_E2E43()
    {
        var policy = new SchemePolicyInput(
            Formula: "POL_INTER_40_40_20",
            CalculationVersion: "DECIMAL_V2",
            FailingComponentThreshold: 4.0m,
            DecimalPlaces: 2,
            RoundingMode: "TO_EVEN");

        // Negative: IT = 8.0, MKT = 2.0 -> average would be 5.0, but MKT is below 4.0 floor -> MUST FAIL
        var failingComponents = new[]
        {
            new ResultComponentScoreDto(1, "Common", "COMMON", null, 40m, 8.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(2, "IT Major", "MAJOR_SPECIFIC", 101, 20m, 8.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(3, "MKT Major", "MAJOR_SPECIFIC", 102, 20m, 2.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(4, "Process", "INDIVIDUAL", null, 20m, 8.0m, 1, 1, "INDIVIDUAL_PROCESS"),
        };
        var failResult = VersionedResultCalculator.EvaluateOutcome(6.80m, 5.0m, failingComponents, policy);
        Assert.Equal("FAILED", failResult.Outcome);
        Assert.Equal("FAILED_COMPONENT_FLOOR", failResult.OutcomeDetail);

        // Positive: IT = 8.0, MKT = 5.0 -> both majors >= 4.0 floor -> PASSED
        var passingComponents = new[]
        {
            new ResultComponentScoreDto(1, "Common", "COMMON", null, 40m, 8.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(2, "IT Major", "MAJOR_SPECIFIC", 101, 20m, 8.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(3, "MKT Major", "MAJOR_SPECIFIC", 102, 20m, 5.0m, 2, 2, "DEFENSE"),
            new ResultComponentScoreDto(4, "Process", "INDIVIDUAL", null, 20m, 8.0m, 1, 1, "INDIVIDUAL_PROCESS"),
        };
        var passResult = VersionedResultCalculator.EvaluateOutcome(7.40m, 5.0m, passingComponents, policy);
        Assert.Equal("PASSED", passResult.Outcome);
        Assert.Equal("PASSED", passResult.OutcomeDetail);
    }

    [Fact]
    public async Task TopicRepository_ListAsync_DefaultNullStatusShowsAllForStaff_OnlyPublishedForStudent_E2E15()
    {
        await using var db = CreateDb();
        SeedOrgAndTopics(db);
        var repo = new TopicRepository(db);

        var staffActor = new TopicActor(11, 10, 1, null, false, true, false, false, true, false);
        var staffAll = await repo.ListAsync(staffActor, new TopicFilter(null, null, null, null, null, Status: null), Ct);
        Assert.Equal(2, staffAll.TotalCount); // DRAFT + PUBLISHED visible when status omitted

        var studentActor = new TopicActor(31, 10, 1, 101, false, false, false, true, true, true);
        var studentAll = await repo.ListAsync(studentActor, new TopicFilter(null, null, null, null, null, Status: null), Ct);
        Assert.Equal(1, studentAll.TotalCount); // Student only ever sees PUBLISHED
        Assert.All(studentAll.Items, item => Assert.Equal("PUBLISHED", item.Status));
    }

    [Fact]
    public async Task DashboardRepository_HidesHealthPulseForStudents_AndResolvesLeadDepartmentFromSnapshot_NEW01_E2E25()
    {
        await using var db = CreateDb();
        SeedInterdisciplinaryProject(db);
        var repo = new DashboardRepository(db);

        // NEW-01: Student dashboard never attaches internal HealthPulse diagnostics
        var studentFacts = await repo.GetStudentAsync(31, 500, Now, Ct);
        Assert.NotNull(studentFacts.Project);
        Assert.Null(studentFacts.Project!.HealthPulse);

        // E2E-25: Portfolio resolves authoritative LeadDepartmentId=20 (MKT) from snapshot instead of Min(DeptId)=10 (IT)
        var staffFacts = await repo.GetPortfolioAsync(12, isAdmin: false, new(null, null, null, null, null), Now, Ct);
        var proj = Assert.Single(staffFacts.Projects);
        Assert.Equal(20L, proj.LeadDepartmentId);
        Assert.Equal("Khoa MKT", proj.LeadDepartmentName);
    }

    [Fact]
    public async Task DefenseCatalogService_BlocksPureAdmin_AndFallsBackToSemesterOnEvaluationPeriod_E2E42()
    {
        await using var db = CreateDb();
        SeedInterdisciplinaryProject(db);
        var evalPeriod = new M.ProjectPeriod
        {
            Id = 55, AcademicSemesterId = 1, Code = "EV26", Name = "Đánh giá",
            PeriodType = "EVALUATION", Status = "ACTIVE", StartAt = Now.AddDays(-5), EndAt = Now.AddDays(30),
            CreatedAt = Now, UpdatedAt = Now
        };
        db.ProjectPeriods.Add(evalPeriod);
        db.Set<DefenseCommittee>().Add(new DefenseCommittee
        {
            Id = 701, ProjectId = 500, Name = "HĐ 1", Status = "CONFIRMED", CreatedBy = 12, CreatedAt = Now
        });
        db.Set<Room>().Add(new Room
        {
            Id = 801, Code = "A-201", Building = "A", Floor = 2, Capacity = 30, Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now
        });
        // V4 interdisciplinary slot 2: 09:15-10:15 VN (+07:00) = 02:15-03:15 UTC
        db.Set<DefenseSession>().Add(new DefenseSession
        {
            Id = 901, ProjectId = 500, CommitteeId = 701, RoomId = 801, Room = "A-201",
            StartAt = new DateTime(2026, 12, 10, 2, 15, 0, DateTimeKind.Utc),
            EndAt = new DateTime(2026, 12, 10, 3, 15, 0, DateTimeKind.Utc),
            Status = "SCHEDULED", CreatedBy = 12, CreatedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        // Negative: Pure ADMIN blocked with ADMIN_NOT_ACADEMIC_AUTHORITY
        var adminSvc = new DefenseCatalogService(db, new FixedUser(1, ["ADMIN"]), new NoopAudit(), new FixedClock());
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() => adminSvc.PeriodSessions(55, null, Ct));
        Assert.Equal(WorkflowErrorCodes.AdminNotAcademicAuthority, ex.Code);

        // Positive: Staff on EVALUATION period resolves session via semester fallback & maps V4 slot 2
        var staffSvc = new DefenseCatalogService(db, new FixedUser(12, ["DEPARTMENT_STAFF"]), new NoopAudit(), new FixedClock());
        var sessions = await staffSvc.PeriodSessions(55, null, Ct);
        var s = Assert.Single(sessions);
        Assert.Equal(901L, s.Id);
        Assert.Equal(2, s.SlotNumber);
    }

    private static AipmsDbContext CreateDb() => new(
        new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("Phase3_" + Guid.NewGuid().ToString("N"))
            .Options);

    private static void SeedOrgAndTopics(AipmsDbContext db)
    {
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "REG26", Name = "Đăng ký", PeriodType = "REGISTRATION", Status = "ACTIVE", StartAt = Now.AddDays(-10), EndAt = Now.AddDays(30), CreatedAt = Now, UpdatedAt = Now });
        db.Set<ProjectTopic>().AddRange(
            new ProjectTopic { Id = 1, ProjectPeriodId = 50, LeadDepartmentId = 10, Code = "TOP-1", Title = "Đề tài Nháp", ProjectMode = "SINGLE_MAJOR", Status = "DRAFT", CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now },
            new ProjectTopic { Id = 2, ProjectPeriodId = 50, LeadDepartmentId = 10, Code = "TOP-2", Title = "Đề tài Công bố", ProjectMode = "SINGLE_MAJOR", Status = "PUBLISHED", CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now });
        db.SaveChanges();
    }

    private static void SeedInterdisciplinaryProject(AipmsDbContext db)
    {
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.AddRange(
            new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now },
            new M.Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Khoa MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.AddRange(
            new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now },
            new M.Major { Id = 102, DepartmentId = 20, Code = "MKT", Name = "Digital Marketing", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = "ADMIN", Name = "Admin", CreatedAt = Now },
            new M.Role { Id = 2, Code = "DEPARTMENT_STAFF", Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 3, Code = "STUDENT", Name = "Student", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = 1, Email = "admin@fpt.edu.vn", FullName = "Admin", PasswordHash = "x", Status = "ACTIVE", RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 12, Email = "staff.mkt@fpt.edu.vn", FullName = "Staff MKT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "sv@fpt.edu.vn", FullName = "Sinh viên 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 1, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = 12, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = Now });
        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "REG26", Name = "Đăng ký", PeriodType = "REGISTRATION", Status = "ACTIVE", StartAt = Now.AddDays(-20), EndAt = Now.AddDays(-1), CreatedAt = Now, UpdatedAt = Now });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 401, TeamId = 400, UserId = 31, AcademicSemesterId = 1, IsLeader = true, JoinedAt = Now });
        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-INT", Title = "Đồ án Liên ngành", TrackCode = "IT_MKT", Status = "ACTIVE", CreatedBy = 31, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 },
            new M.ProjectMajor { Id = 502, ProjectId = 500, MajorId = 102 });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 20, SubmittedBy = 31, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"INTERDISCIPLINARY","LeadDepartmentId":20,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":4,"Responsibility":"SE"},{"MajorId":102,"MinMembers":1,"MaxMembers":4,"Responsibility":"MKT"}]},"DepartmentIds":[10,20],"MajorDepartmentIds":{"101":10,"102":20}}"""
        });
        db.SaveChanges();
    }

    private sealed class FixedUser(long id, IReadOnlyCollection<string> roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class NoopAudit : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
