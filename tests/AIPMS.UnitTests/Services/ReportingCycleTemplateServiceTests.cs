using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ProgressReports.DTOs;
using AIPMS.Application.Features.Semesters;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class ReportingCycleTemplateServiceTests
{
    private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);

    [Fact]
    public void BuildSlots_WeeklySaturday2359_AlignsEveryWeekEndAndDeadlineToSaturdayWithoutShiftingToMonday()
    {
        // Execution window: Sun 2026-11-29 00:00 VN -> Sun 2026-12-20 23:59 VN (3 weeks)
        var startUtc = new DateTimeOffset(2026, 11, 29, 0, 0, 0, VnOffset).UtcDateTime;
        var endUtc = new DateTimeOffset(2026, 12, 20, 23, 59, 0, VnOffset).UtcDateTime;

        var rule = BulkReportingCycleService.NormalizeRule(
            rawCadence: "WEEKLY",
            rawLatePolicy: "FLAG",
            deadlineOffsetDays: 0,
            reportDayOfWeek: (int)DayOfWeek.Saturday,
            rawDeadlineTimeVn: "23:59",
            adjustForHolidayOrWeekend: false);

        var slots = BulkReportingCycleService.BuildSlots(startUtc, endUtc, rule, workingDaysMask: 62, holidays: []);

        Assert.Equal(3, slots.Count); // 3 full Sat weeks; trailing <24h Sun Dec 20 is not turned into a stub week
        for (var i = 0; i < 3; i++)
        {
            var endVn = new DateTimeOffset(slots[i].PeriodEnd, TimeSpan.Zero).ToOffset(VnOffset);
            var dueVn = new DateTimeOffset(slots[i].Deadline, TimeSpan.Zero).ToOffset(VnOffset);
            Assert.Equal(DayOfWeek.Saturday, endVn.DayOfWeek);
            Assert.Equal(23, endVn.Hour);
            Assert.Equal(59, endVn.Minute);
            Assert.Equal(endVn, dueVn);
            Assert.False(slots[i].AdjustedForHolidayOrWeekend);
        }

        // Consecutive weeks have no overlap and Week 2 begins Sunday 00:00 VN
        var w2StartVn = new DateTimeOffset(slots[1].PeriodStart, TimeSpan.Zero).ToOffset(VnOffset);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 0, 0, 0, VnOffset), w2StartVn);
        Assert.True(slots[0].PeriodEnd < slots[1].PeriodStart);
    }

    [Fact]
    public void BuildSlots_WeeklySaturday_WhenAdjustEnabled_ShiftsDeadlineToMonday()
    {
        var startUtc = new DateTimeOffset(2026, 11, 29, 0, 0, 0, VnOffset).UtcDateTime;
        var endUtc = new DateTimeOffset(2026, 12, 13, 23, 59, 0, VnOffset).UtcDateTime;

        var rule = BulkReportingCycleService.NormalizeRule(
            "WEEKLY", "FLAG", 0, (int)DayOfWeek.Saturday, "23:59", adjustForHolidayOrWeekend: true);

        var slots = BulkReportingCycleService.BuildSlots(startUtc, endUtc, rule, workingDaysMask: 62, holidays: []);

        var firstDueVn = new DateTimeOffset(slots[0].Deadline, TimeSpan.Zero).ToOffset(VnOffset);
        Assert.Equal(DayOfWeek.Monday, firstDueVn.DayOfWeek);
        Assert.True(slots[0].AdjustedForHolidayOrWeekend);
    }

    [Fact]
    public void BuildSlots_Monthly_ProducesCalendarMonthSlotsAtConfiguredVnTime()
    {
        var startUtc = new DateTimeOffset(2026, 10, 1, 0, 0, 0, VnOffset).UtcDateTime;
        var endUtc = new DateTimeOffset(2026, 12, 31, 23, 59, 0, VnOffset).UtcDateTime;

        var rule = BulkReportingCycleService.NormalizeRule(
            "MONTHLY", "BLOCK", 0, reportDayOfWeek: 6, rawDeadlineTimeVn: "22:00", adjustForHolidayOrWeekend: false);

        Assert.Null(rule.ReportDayOfWeek);
        Assert.Equal("MONTHLY", rule.ReportType);

        var slots = BulkReportingCycleService.BuildSlots(startUtc, endUtc, rule, 62, []);
        Assert.Equal(3, slots.Count);
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 22, 0, 0, VnOffset), new DateTimeOffset(slots[0].PeriodEnd, TimeSpan.Zero).ToOffset(VnOffset));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 22, 0, 0, VnOffset), new DateTimeOffset(slots[1].PeriodEnd, TimeSpan.Zero).ToOffset(VnOffset));
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 22, 0, 0, VnOffset), new DateTimeOffset(slots[2].PeriodEnd, TimeSpan.Zero).ToOffset(VnOffset));
    }

    [Fact]
    public async Task SaveTemplate_AppliesToAllDepartmentActiveProjects_AndAutoAppliesToNewlyActivatedProject()
    {
        await using var db = SeedDb();
        var audit = new StubAudit();
        var clock = new FixedClock();
        var staffService = new BulkReportingCycleService(db, new StubUser(10, [AppRoles.DepartmentStaff]), audit, clock);

        // 1. Save Saturday 23:59 template and apply to existing ACTIVE projects in IT department (project 101 only; 102 is APPROVED, 201 is MKT)
        var saved = await staffService.SaveTemplateForPeriodAsync(
            1000,
            new SaveReportingCycleTemplateRequest(
                Cadence: "WEEKLY",
                ReportDayOfWeek: (int)DayOfWeek.Saturday,
                DeadlineTimeVn: "23:59",
                LatePolicy: "FLAG",
                DeadlineOffsetDays: 0,
                AdjustForHolidayOrWeekend: false,
                AutoApplyOnActivation: true,
                IsActive: true,
                ApplyToActiveProjects: true));

        Assert.Equal("WEEKLY", saved.Template.Cadence);
        Assert.Equal((int)DayOfWeek.Saturday, saved.Template.ReportDayOfWeek);
        Assert.Equal("23:59", saved.Template.DeadlineTimeVn);
        Assert.True(saved.Template.AutoApplyOnActivation);
        Assert.NotNull(saved.AppliedResult);
        Assert.Equal(1, saved.AppliedResult!.ProjectsProcessed);
        Assert.Equal(3, saved.AppliedResult.CyclesCreated);
        Assert.Equal(0, saved.AppliedResult.CyclesSkipped);

        // Verify project 101 has 3 cycles, project 102 (not yet ACTIVE) has 0, project 201 (other dept) has 0
        Assert.Equal(3, await db.ProgressReportPeriods.CountAsync(c => c.ProjectId == 101));
        Assert.Equal(0, await db.ProgressReportPeriods.CountAsync(c => c.ProjectId == 102));
        Assert.Equal(0, await db.ProgressReportPeriods.CountAsync(c => c.ProjectId == 201));

        // 2. Re-running Save+Apply is idempotent (0 new, 3 skipped)
        var replay = await staffService.SaveTemplateForPeriodAsync(
            1000,
            new SaveReportingCycleTemplateRequest("WEEKLY", (int)DayOfWeek.Saturday, "23:59", "FLAG", 0, false, true, true, true));
        Assert.Equal(0, replay.AppliedResult!.CyclesCreated);
        Assert.Equal(3, replay.AppliedResult.CyclesSkipped);

        // 3. GetTemplateForProjectAsync resolves execution period + coverage for project 101
        var view = await staffService.GetTemplateForProjectAsync(101);
        Assert.True(view.HasExecutionPeriod);
        Assert.Equal(1000, view.ProjectPeriodId);
        Assert.True(view.Configured);
        Assert.Equal(1, view.ActiveProjectCount);
        Assert.Equal(1, view.ProjectsWithCyclesCount);

        // 4. Project 102 transitions to ACTIVE later -> auto-materializes cycles from saved template!
        var proj102 = await db.Projects.SingleAsync(p => p.Id == 102);
        proj102.Status = "ACTIVE";
        await db.SaveChangesAsync();

        var autoCreated = await staffService.ApplyTemplateToProjectAsync(102, 10, clock.GetUtcNow().UtcDateTime);
        Assert.Equal(3, autoCreated);
        Assert.Equal(3, await db.ProgressReportPeriods.CountAsync(c => c.ProjectId == 102));

        // Re-running auto-apply on project 102 is idempotent
        var autoReplay = await staffService.ApplyTemplateToProjectAsync(102, 10, clock.GetUtcNow().UtcDateTime);
        Assert.Equal(0, autoReplay);
    }

    [Fact]
    public async Task TemplateEndpoints_EnforceDepartmentStaffAuthorization_AndLeadDepartmentScope()
    {
        await using var db = SeedDb();
        var audit = new StubAudit();
        var clock = new FixedClock();

        var adminOnly = new BulkReportingCycleService(db, new StubUser(10, [AppRoles.Admin]), audit, clock);
        await Assert.ThrowsAsync<ForbiddenException>(() => adminOnly.GetTemplateForPeriodAsync(1000));

        var student = new BulkReportingCycleService(db, new StubUser(1, [AppRoles.Student]), audit, clock);
        await Assert.ThrowsAsync<ForbiddenException>(() => student.SaveTemplateForPeriodAsync(1000, new SaveReportingCycleTemplateRequest()));

        // IT staff cannot access MKT project's template view via project endpoint
        var itStaff = new BulkReportingCycleService(db, new StubUser(10, [AppRoles.DepartmentStaff]), audit, clock);
        await Assert.ThrowsAsync<ForbiddenException>(() => itStaff.GetTemplateForProjectAsync(201));
    }

    private static AipmsDbContext SeedDb()
    {
        var db = new AipmsDbContext(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

        var now = new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPTU", Name = "FPT University", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Departments.AddRange(
            new M.Department { Id = 1, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Department { Id = 2, OrganizationId = 1, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Majors.AddRange(
            new M.Major { Id = 1, DepartmentId = 1, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Major { Id = 2, DepartmentId = 2, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Users.AddRange(
            new M.User { Id = 1, Email = "student@test.local", FullName = "Student", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1, MajorId = 1, CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 10, Email = "staff.it@test.local", FullName = "Staff IT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1, CreatedAt = now, UpdatedAt = now });

        db.AcademicSemesters.Add(new M.AcademicSemester
        {
            Id = 100, OrganizationId = 1, Code = "FA26", Name = "Fall 2026",
            StartDate = new DateOnly(2026, 11, 1), EndDate = new DateOnly(2027, 2, 28),
            Status = "ACTIVE", CreatedAt = now, UpdatedAt = now
        });

        // 3 full Saturday weeks: Sun 2026-11-29 00:00 VN -> Sat 2026-12-19 23:59 VN
        db.ProjectPeriods.Add(new M.ProjectPeriod
        {
            Id = 1000, AcademicSemesterId = 100, Code = "EXEC-FA26", Name = "Đợt thực hiện FA26",
            PeriodType = "EXECUTION", Status = "ACTIVE",
            StartAt = new DateTimeOffset(2026, 11, 29, 0, 0, 0, VnOffset).UtcDateTime,
            EndAt = new DateTimeOffset(2026, 12, 19, 23, 59, 0, VnOffset).UtcDateTime,
            CreatedAt = now, UpdatedAt = now
        });

        db.Teams.AddRange(
            new M.Team { Id = 1, AcademicSemesterId = 100, Code = "T1", Name = "Team 1", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now },
            new M.Team { Id = 2, AcademicSemesterId = 100, Code = "T2", Name = "Team 2", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now },
            new M.Team { Id = 3, AcademicSemesterId = 100, Code = "T3", Name = "Team 3", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now });

        db.Projects.AddRange(
            new M.Project { Id = 101, TeamId = 1, Code = "P101", Title = "IT Active", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now, RegisteredAt = now, RowVersion = [1] },
            new M.Project { Id = 102, TeamId = 2, Code = "P102", Title = "IT Pending", Status = "SUPERVISOR_PENDING", CreatedBy = 1, CreatedAt = now, UpdatedAt = now, RegisteredAt = now, RowVersion = [1] },
            new M.Project { Id = 201, TeamId = 3, Code = "P201", Title = "MKT Active", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now, RegisteredAt = now, RowVersion = [1] });

        db.ProjectMajors.AddRange(
            new M.ProjectMajor { Id = 1, ProjectId = 101, MajorId = 1, CreatedAt = now },
            new M.ProjectMajor { Id = 2, ProjectId = 102, MajorId = 1, CreatedAt = now },
            new M.ProjectMajor { Id = 3, ProjectId = 201, MajorId = 2, CreatedAt = now });

        db.SaveChanges();
        return db;
    }

    private sealed class StubUser(long id, string[] roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => "staff.it@test.local";
        public string? FullName => "Staff IT";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class StubAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    }
}
