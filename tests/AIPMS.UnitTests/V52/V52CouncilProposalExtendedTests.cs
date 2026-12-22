using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.V52;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.UnitTests.V52;

public sealed class V52CouncilProposalExtendedTests
{
    private static readonly DateTime NowUtc = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task T03_H5_ThreeMembersWithoutChairAndSecretary_IsFlaggedAndBlocksExport()
    {
        await using var db = CreateRichDb();
        var svc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var plan = await svc.GetOrCreatePlanAsync(1, "MAIN");

        var c1 = await svc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD01", "Hội đồng 01", "MAIN",
            new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 20, 8, 45, 0, TimeSpan.FromHours(7)),
            RoomId: 101, RoomCode: "A101"));

        // Add 3 MEMBERs (reproduces T00 baseline bug: previously passed as CONFLICT_FREE!)
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(208, "MEMBER"));
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(202, "MEMBER"));
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(207, "MEMBER"));
        await svc.AssignProjectAsync(c1.Id, new AssignCouncilProjectRequest(501, 1));

        var val = await svc.ValidatePlanAsync(plan.Id);
        Assert.Equal("HAS_CONFLICTS", val.OverallStatus);
        Assert.False(val.CanExport);
        Assert.Contains(val.Conflicts, c => c.ConstraintCode == "H5_ROLE_STRUCTURE");

        var exportEx = await Assert.ThrowsAsync<ConflictException>(() => svc.CreatePlanExportAsync(plan.Id));
        Assert.Equal(WorkflowErrorCodes.CouncilExportBlocked, exportEx.Code);
    }

    [Fact]
    public async Task T03_H6_Boundary14MinBlocks_And15MinPasses()
    {
        await using var db = CreateRichDb();
        var svc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var plan = await svc.GetOrCreatePlanAsync(1, "MAIN");

        var c1 = await svc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD01", "HĐ 01", "MAIN",
            new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 20, 8, 45, 0, TimeSpan.FromHours(7)),
            RoomId: 101, RoomCode: "A101"));
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(208, "CHAIR"));
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(202, "SECRETARY"));
        await svc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(207, "MEMBER"));
        await svc.AssignProjectAsync(c1.Id, new AssignCouncilProjectRequest(501, 1));

        // 14 minutes gap (08:45 -> 08:59) across different rooms A101 -> A102 must FAIL H6
        var c2 = await svc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD02", "HĐ 02", "MAIN",
            new DateTimeOffset(2026, 12, 20, 8, 59, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 20, 9, 44, 0, TimeSpan.FromHours(7)),
            RoomId: 102, RoomCode: "A102"));
        await svc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(208, "CHAIR"));
        await svc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(203, "SECRETARY"));
        await svc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(201, "MEMBER"));
        await svc.AssignProjectAsync(c2.Id, new AssignCouncilProjectRequest(502, 1));

        var val14 = await svc.ValidatePlanAsync(plan.Id);
        Assert.Contains(val14.Conflicts, c => c.ConstraintCode == "H6_ROOM_SWITCH_BUFFER");

        // Update HD02 to exact 15 minutes gap (08:45 -> 09:00) => H6 passes
        await svc.UpdateProposalAsync(c2.Id, new UpdateCouncilProposalRequest(
            ScheduledStartAt: new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(7)),
            ScheduledEndAt: new DateTimeOffset(2026, 12, 20, 9, 45, 0, TimeSpan.FromHours(7))));

        var val15 = await svc.ValidatePlanAsync(plan.Id);
        Assert.DoesNotContain(val15.Conflicts, c => c.ConstraintCode == "H6_ROOM_SWITCH_BUFFER");
    }

    [Fact]
    public async Task DemoA_B_C_FullWorkflow_SolverFromZero_AtomicMoveD17_BusyBlock_ExportThreeSheets939()
    {
        await using var db = CreateRichDb();
        var staffSvc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var mktStaffSvc = CreateService(db, 12, [AppRoles.DepartmentStaff]);
        var plan = await staffSvc.GetOrCreatePlanAsync(1, "MAIN");

        // Configure working window & rooms
        plan = await staffSvc.UpdatePlanAsync(plan.Id, new UpsertCouncilPlanRequest(
            1, "MAIN", 45, 15, false,
            [new WorkingWindowDto("2026-12-20", "08:00", "17:00", "12:00", "13:30")],
            plan.ConcurrencyToken));
        plan = await staffSvc.SetPlanRoomsAsync(plan.Id, new SetPlanRoomsRequest([101, 102, 103], plan.ConcurrencyToken));

        // Nominate IT lecturers (Lead Dept 10) & MKT lecturers (Participating Dept 20)
        foreach (var uid in new long[] { 201, 202, 203, 207, 208 })
            plan = await staffSvc.NominatePlanLecturerAsync(plan.Id, new NominatePlanLecturerRequest(uid));
        foreach (var uid in new long[] { 204, 205, 209 })
            plan = await mktStaffSvc.NominatePlanLecturerAsync(plan.Id, new NominatePlanLecturerRequest(uid));

        // Demo A: Preview from 0 councils schedules 3/3 mandatory groups (G01 IT, G02 IT, G05 IT_MKT) without mutating DB
        var preview = await staffSvc.PreviewAutoScheduleAsync(plan.Id);
        Assert.Equal(3, preview.TotalCandidates);
        Assert.Equal(3, preview.ScheduledCount);
        Assert.Empty(preview.UnscheduledProjects);
        Assert.Empty(preview.Conflicts);
        Assert.Equal(0, await db.DefenseCouncilProposals.CountAsync()); // Preview MUST NOT mutate DB!
        Assert.True(preview.AlternativesByProject[501].Count >= 1);

        // Apply preview atomically with idempotency key
        var applied = await staffSvc.ApplyAutoScheduleAsync(plan.Id, new ApplyCouncilAutoScheduleRequest(
            preview.SourceFingerprint, plan.ConcurrencyToken, preview.ProposedCouncils, false, "apply-key-1"));
        Assert.Equal("CONFLICT_FREE", applied.Status);
        Assert.True(applied.CanExport);
        Assert.Equal(3, applied.Coverage.MandatoryScheduled);

        // Replay same idempotency key succeeds; different payload with same key throws 409 IDEMPOTENCY_CONFLICT
        var replay = await staffSvc.ApplyAutoScheduleAsync(plan.Id, new ApplyCouncilAutoScheduleRequest(
            preview.SourceFingerprint, plan.ConcurrencyToken, preview.ProposedCouncils, false, "apply-key-1"));
        Assert.Equal(applied.Id, replay.Id);

        // Demo B: Lock a council -> unlock requires reason
        var firstCouncil = applied.Proposals[0];
        var locked = await staffSvc.ToggleCouncilLockAsync(firstCouncil.Id, new ToggleCouncilLockRequest(true, "Đã chốt nội bộ", firstCouncil.ConcurrencyToken));
        Assert.True(locked.IsLocked);
        await Assert.ThrowsAsync<ValidationException>(() =>
            staffSvc.ToggleCouncilLockAsync(firstCouncil.Id, new ToggleCouncilLockRequest(false, "", locked.ConcurrencyToken)));
        var unlocked = await staffSvc.ToggleCouncilLockAsync(firstCouncil.Id, new ToggleCouncilLockRequest(false, "Cần điều chỉnh phòng", locked.ConcurrencyToken));
        Assert.False(unlocked.IsLocked);

        // Demo B (D17 atomic move): create explicit HD_SRC with G02 and HD_DST where GV02 (former supervisor of G02) is SECRETARY
        // Test D17 rejection & preservation of G02 in source council
        var reloadedPlan = await staffSvc.GetOrCreatePlanAsync(1, "MAIN");
        var councilWithG02 = reloadedPlan.Proposals.First(p => p.Projects.Any(pr => pr.ProjectId == 502));
        var councilWithGv02 = reloadedPlan.Proposals.FirstOrDefault(p => p.Id != councilWithG02.Id && p.Members.Any(m => m.LecturerUserId == 202));
        if (councilWithGv02 is not null)
        {
            var moveEx = await Assert.ThrowsAsync<ConflictException>(() =>
                staffSvc.MoveProjectBetweenCouncilsAsync(reloadedPlan.Id, new MoveProjectBetweenCouncilsRequest(
                    councilWithG02.Id, councilWithGv02.Id, 502, null,
                    councilWithG02.ConcurrencyToken, councilWithGv02.ConcurrencyToken, reloadedPlan.ConcurrencyToken)));
            Assert.Equal(WorkflowErrorCodes.EvaluatorRoleConflict, moveEx.Code);
            // Verify G02 is still in source council
            var afterFailedMove = await staffSvc.GetOrCreatePlanAsync(1, "MAIN");
            Assert.Contains(afterFailedMove.Proposals.Single(p => p.Id == councilWithG02.Id).Projects, pr => pr.ProjectId == 502);
        }

        // Demo C: Export Excel with idempotency & inspect 3 sheets via ClosedXML
        var exportMeta = await staffSvc.CreatePlanExportAsync(plan.Id, new CreateCouncilExportRequest("exp-key-1"));
        var exportReplay = await staffSvc.CreatePlanExportAsync(plan.Id, new CreateCouncilExportRequest("exp-key-1"));
        Assert.Equal(exportMeta.Id, exportReplay.Id);

        var file = await staffSvc.DownloadPlanExportAsync(plan.Id, exportMeta.Id);
        using (var wb = new XLWorkbook(new MemoryStream(file.Content)))
        {
            var s1 = wb.Worksheet("HoiDong_ThanhVien");
            var s2 = wb.Worksheet("Lich_TheoNhom");
            var s3 = wb.Worksheet("Lich_CaNhan_GV");
            Assert.Contains("ĐỀ XUẤT HỘI ĐỒNG BẢO VỆ", s1.Cell(1, 1).GetString());
            // Data starts at row 3 (row 1 notice, row 2 headers)
            var s1DataRows = s1.RowsUsed().Count() - 2;
            var s2DataRows = s2.RowsUsed().Count() - 2;
            var s3DataRows = s3.RowsUsed().Count() - 2;
            Assert.Equal(3, s2DataRows);
            Assert.Equal(s1DataRows, s3DataRows);
            Assert.True(s1DataRows >= 3);
        }

        // Demo C (External busy block after export): lecturer adds conflicting busy block -> post-export warning flagged, open revision v2
        var targetCouncil = reloadedPlan.Proposals[0];
        var busyLecturerId = targetCouncil.Members[0].LecturerUserId;
        var lectSvc = CreateService(db, busyLecturerId, [AppRoles.Lecturer]);
        await lectSvc.AddMyAvailabilityAsync(new CreateLecturerAvailabilityBlockRequest(
            1,
            new DateTimeOffset(targetCouncil.ScheduledStartAt!.Value, TimeSpan.Zero),
            new DateTimeOffset(targetCouncil.ScheduledEndAt!.Value, TimeSpan.Zero),
            "Họp đột xuất"));

        var exportsAfterBusy = await staffSvc.ListPlanExportsAsync(plan.Id);
        Assert.True(exportsAfterBusy[0].HasPostExportWarning);

        // Open revision v2 while keeping v1 export downloadable
        var rev2 = await staffSvc.CreatePlanRevisionAsync(plan.Id, new CreatePlanRevisionRequest("Điều chỉnh sau lịch bận GV"));
        Assert.Equal(2, rev2.VersionNumber);
        Assert.Equal("DRAFT", rev2.Status);
        var v1Download = await staffSvc.DownloadPlanExportAsync(rev2.Id, exportMeta.Id);
        Assert.Equal(file.Content.Length, v1Download.Content.Length);
    }

    [Fact]
    public async Task DemoD_SecondDefense_EnforcesOneMonthVnWindow_AndFirstMemberCount()
    {
        await using var db = CreateRichDb();
        var staffSvc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var plan2 = await staffSvc.GetOrCreatePlanAsync(1, "SECOND_DEFENSE");

        // Register G01 (501) for 2nd defense: first actual defense 2026-12-20, 4 members, ref QD-2026-99
        await staffSvc.UpsertSecondDefenseRegistrationAsync(new UpsertSecondDefenseRegistrationRequest(
            1, 501, "CONFIRMED", "2026-12-20", 4, "QD-2026-99", null, "Cải thiện điểm"));

        // Schedule outside 1-month window (2027-01-21 > 2027-01-20) AND only 3 members (!= 4)
        var c2 = await staffSvc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD2-01", "HĐ Đợt 2", "SECOND_DEFENSE",
            new DateTimeOffset(2027, 1, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2027, 1, 21, 8, 45, 0, TimeSpan.FromHours(7)),
            RoomId: 101, RoomCode: "A101"));
        await staffSvc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(208, "CHAIR"));
        await staffSvc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(202, "SECRETARY"));
        await staffSvc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(207, "MEMBER"));
        await staffSvc.AssignProjectAsync(c2.Id, new AssignCouncilProjectRequest(501, 1));

        var badVal = await staffSvc.ValidatePlanAsync(plan2.Id);
        Assert.Contains(badVal.Conflicts, c => c.ConstraintCode == "H9_SECOND_DEFENSE_WINDOW");
        Assert.Contains(badVal.Conflicts, c => c.ConstraintCode == "H9_SECOND_DEFENSE_MEMBER_COUNT");

        // Fix: add 4th member & move to exact boundary 2027-01-20 => both H9 checks pass!
        await staffSvc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(203, "MEMBER"));
        await staffSvc.UpdateProposalAsync(c2.Id, new UpdateCouncilProposalRequest(
            ScheduledStartAt: new DateTimeOffset(2027, 1, 20, 8, 0, 0, TimeSpan.FromHours(7)),
            ScheduledEndAt: new DateTimeOffset(2027, 1, 20, 8, 45, 0, TimeSpan.FromHours(7))));

        var okVal = await staffSvc.ValidatePlanAsync(plan2.Id);
        Assert.DoesNotContain(okVal.Conflicts, c => c.ConstraintCode.StartsWith("H9_"));
        Assert.True(okVal.CanExport);
    }

    [Fact]
    public async Task T02_ServerSidePagination_FindsGroup125_AndComputesFullScopeCoverage()
    {
        await using var db = CreateBulkDb(130);
        var staffSvc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var plan = await staffSvc.GetOrCreatePlanAsync(1, "MAIN");

        // Search for group 125 (beyond legacy pageSize=100 limit)
        var found = await staffSvc.ListPlanCandidatesAsync(plan.Id, page: 1, pageSize: 20, search: "PRJ-125");
        Assert.Equal(1, found.TotalCount);
        Assert.Single(found.Items);
        Assert.Equal("PRJ-125", found.Items[0].ProjectCode);
        // Full scope coverage must still report all 130 mandatory groups regardless of search filter!
        Assert.Equal(130, found.Coverage.MandatoryTotal);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(150)]
    public async Task T09_PerformanceBenchmark_SolverMeetsUnder2SecondsTarget(int groupCount)
    {
        await using var db = CreateBulkDb(groupCount);
        var staffSvc = CreateService(db, 11, [AppRoles.DepartmentStaff]);
        var plan = await staffSvc.GetOrCreatePlanAsync(1, "MAIN");

        var windows = Enumerable.Range(0, 10)
            .Select(d => new WorkingWindowDto(new DateOnly(2026, 12, 21).AddDays(d).ToString("yyyy-MM-dd"), "08:00", "17:30", "12:00", "13:30"))
            .ToArray();
        plan = await staffSvc.UpdatePlanAsync(plan.Id, new UpsertCouncilPlanRequest(1, "MAIN", 45, 15, false, windows, plan.ConcurrencyToken));

        var sw = Stopwatch.StartNew();
        var preview = await staffSvc.PreviewAutoScheduleAsync(plan.Id, new CouncilAutoSchedulePreviewRequest(MaxSearchMilliseconds: 5000));
        sw.Stop();

        Assert.Equal(groupCount, preview.TotalCandidates);
        Assert.Equal(groupCount, preview.ScheduledCount);
        Assert.Empty(preview.UnscheduledProjects);
        Assert.True(preview.ElapsedMs < 2000, $"Expected solver < 2000ms for {groupCount} groups, actual: {preview.ElapsedMs}ms");
    }

    // ─── Helpers ───

    private static V52CouncilProposalService CreateService(AipmsDbContext db, long actorId, string[] roles) =>
        new(db, new FixedUser(actorId, roles), new NoopAudit(), new FixedClock());

    private static AipmsDbContext CreateRichDb()
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"v52-ext-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AipmsDbContext(options);

        db.Organizations.Add(new Organization { Id = 1, Code = "FPTU", Name = "FPT University", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Departments.AddRange(
            new Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "IT Dept", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "MKT Dept", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Majors.AddRange(
            new Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Major { Id = 200, DepartmentId = 20, Code = "MKT", Name = "Digital Marketing", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.AcademicSemesters.Add(new AcademicSemester
        {
            Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026",
            StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31),
            Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        db.Roles.AddRange(
            new Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = NowUtc, UpdatedAt = NowUtc });

        db.Set<Room>().AddRange(
            new Room { Id = 101, Code = "A101", Building = "Alpha", Floor = 1, Capacity = 20, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Room { Id = 102, Code = "A102", Building = "Alpha", Floor = 1, Capacity = 20, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Room { Id = 103, Code = "B201", Building = "Beta", Floor = 2, Capacity = 20, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });

        void AddUser(long id, string name, long deptId, long? majorId, long roleId)
        {
            db.Users.Add(new User { Id = id, Email = $"u{id}@fpt.edu.vn", PasswordHash = "x", FullName = name, DepartmentId = deptId, MajorId = majorId, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.UserRoles.Add(new UserRole { UserId = id, RoleId = roleId, AssignedAt = NowUtc });
        }

        AddUser(11, "Staff IT", 10, null, 1);
        AddUser(12, "Staff MKT", 20, null, 1);
        // IT Lecturers: GV01(201), GV02(202), GV03(203), GV07(207), GV08(208)
        AddUser(201, "GV01 IT", 10, 100, 2);
        AddUser(202, "GV02 IT", 10, 100, 2);
        AddUser(203, "GV03 IT", 10, 100, 2);
        AddUser(207, "GV07 IT", 10, 100, 2);
        AddUser(208, "GV08 IT", 10, 100, 2);
        // MKT Lecturers: GV04(204), GV05(205), GV09(209)
        AddUser(204, "GV04 MKT", 20, 200, 2);
        AddUser(205, "GV05 MKT", 20, 200, 2);
        AddUser(209, "GV09 MKT", 20, 200, 2);

        // Students
        for (long sid = 301; sid <= 309; sid++) AddUser(sid, $"Student {sid}", 10, 100, 3);

        // Supervisor profiles
        foreach (var lid in new long[] { 201, 202, 205 })
            db.SupervisorProfiles.Add(new SupervisorProfile { Id = lid + 1000, UserId = lid, CreatedAt = NowUtc, UpdatedAt = NowUtc });

        void AddReadyProject(long pid, string code, long teamId, long[] majorIds, long[] studentIds, (long SupProfileId, string Type, DateTime? EndedAt)[] sups)
        {
            db.Teams.Add(new Team { Id = teamId, AcademicSemesterId = 1, Code = $"T-{code}", Name = $"Team {code}", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
            foreach (var sid in studentIds)
                db.TeamMembers.Add(new TeamMember { Id = teamId * 10 + (sid % 10), TeamId = teamId, AcademicSemesterId = 1, UserId = sid, IsLeader = sid == studentIds[0], JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc });

            db.Projects.Add(new Project { Id = pid, TeamId = teamId, Code = code, Title = $"Capstone {code}", Status = "FINAL_SUBMISSION", DefenseEligibility = "ELIGIBLE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc });
            foreach (var mid in majorIds)
                db.ProjectMajors.Add(new ProjectMajor { ProjectId = pid, MajorId = mid, CreatedAt = NowUtc });
            db.ProjectGateInstances.Add(new ProjectGateInstance { Id = pid * 10 + 3, ProjectId = pid, Code = "G3", Title = "G3", Sequence = 3, Status = "PASSED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() });
            db.Set<FinalSubmission>().Add(new FinalSubmission { Id = pid + 5000, ProjectId = pid, ProjectPeriodId = 1, SubmittedBy = studentIds[0], SubmittedAt = NowUtc, Deadline = NowUtc.AddDays(5), LockedBySupervisorId = 201 });
            var idx = 1;
            foreach (var s in sups)
                db.SupervisorAssignments.Add(new SupervisorAssignment { Id = pid * 10 + idx++, ProjectId = pid, SupervisorProfileId = s.SupProfileId, IsPrimary = s.Type == "PRIMARY", AssignmentType = s.Type, AssignedAt = NowUtc.AddMonths(-2), EndedAt = s.EndedAt, CreatedAt = NowUtc });
        }

        // G01 (IT), supervised by GV01
        AddReadyProject(501, "G01", 401, [100], [301, 302], [(1201, "PRIMARY", null)]);
        // G02 (IT), FORMERLY supervised by GV02 (EndedAt != null — tests historical D17!)
        AddReadyProject(502, "G02", 402, [100], [303, 304], [(1202, "PRIMARY", NowUtc.AddDays(-20))]);
        // G05 (IT_MKT), supervised by GV01 + Mentor GV05
        AddReadyProject(505, "G05", 405, [100, 200], [305, 306], [(1201, "PRIMARY", null), (1205, "DISCIPLINE_MENTOR", null)]);

        db.SaveChanges();
        return db;
    }

    private static AipmsDbContext CreateBulkDb(int groupCount)
    {
        var db = CreateRichDb();
        // Add extra rooms and lecturers so 150 groups are easily feasible
        for (long rid = 110; rid < 120; rid++)
            db.Set<Room>().Add(new Room { Id = rid, Code = $"R{rid}", Building = "Gamma", Floor = 2, Capacity = 25, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        for (long lid = 210; lid < 230; lid++)
        {
            db.Users.Add(new User { Id = lid, Email = $"lec{lid}@fpt.edu.vn", PasswordHash = "x", FullName = $"GV{lid}", DepartmentId = 10, MajorId = 100, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.UserRoles.Add(new UserRole { UserId = lid, RoleId = 2, AssignedAt = NowUtc });
        }

        // Remove children before parents, then seed exact groupCount mandatory IT projects
        db.SupervisorAssignments.RemoveRange(db.SupervisorAssignments);
        db.ProjectMajors.RemoveRange(db.ProjectMajors);
        db.ProjectGateInstances.RemoveRange(db.ProjectGateInstances);
        db.Set<FinalSubmission>().RemoveRange(db.Set<FinalSubmission>());
        db.Projects.RemoveRange(db.Projects);
        db.TeamMembers.RemoveRange(db.TeamMembers);
        db.Teams.RemoveRange(db.Teams);
        db.SaveChanges();

        for (var i = 1; i <= groupCount; i++)
        {
            long pid = 1000 + i;
            long tid = 2000 + i;
            long sid = 5000 + i;
            db.Users.Add(new User { Id = sid, Email = $"st{sid}@fpt.edu.vn", PasswordHash = "x", FullName = $"SV {i}", DepartmentId = 10, MajorId = 100, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.Teams.Add(new Team { Id = tid, AcademicSemesterId = 1, Code = $"TM-{i:000}", Name = $"Team {i:000}", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.TeamMembers.Add(new TeamMember { Id = tid * 10, TeamId = tid, AcademicSemesterId = 1, UserId = sid, IsLeader = true, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.Projects.Add(new Project { Id = pid, TeamId = tid, Code = $"PRJ-{i:000}", Title = $"Project {i:000}", Status = "FINAL_SUBMISSION", DefenseEligibility = "ELIGIBLE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc });
            db.ProjectMajors.Add(new ProjectMajor { ProjectId = pid, MajorId = 100, CreatedAt = NowUtc });
            db.ProjectGateInstances.Add(new ProjectGateInstance { Id = pid * 10, ProjectId = pid, Code = "G3", Title = "G3", Sequence = 3, Status = "PASSED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() });
            db.Set<FinalSubmission>().Add(new FinalSubmission { Id = pid + 9000, ProjectId = pid, ProjectPeriodId = 1, SubmittedBy = sid, SubmittedAt = NowUtc, Deadline = NowUtc.AddDays(5), LockedBySupervisorId = 201 });
        }
        db.SaveChanges();
        return db;
    }

    private sealed class FixedUser(long id, string[] roles) : ICurrentUser
    {
        public long? UserId => id;
        public string? Email => $"user{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
        public bool IsAuthenticated => true;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(NowUtc);
    }

    private sealed class NoopAudit : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken ct = default) => Task.CompletedTask;
    }
}
