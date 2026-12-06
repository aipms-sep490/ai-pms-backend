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
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class ReviewGateOnlineScheduleTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    // 2026-12-07 00:00 UTC = 2026-12-07 07:00 Vietnam (Monday)
    private static readonly DateTimeOffset NowUtc = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OnlineGateSlotGenerator_GeneratesOfficeSlotsWithBuffersAndNoLunchOverlap()
    {
        var day = new DateOnly(2026, 12, 7);
        var slots = OnlineGateSlotGenerator.GenerateDaySlots(day, durationMinutes: 30, bufferMinutes: 10, includeEveningSlots: false);

        // Morning 08:00-11:30 with 30m + 10m buffer: 08:00-08:30, 08:40-09:10, 09:20-09:50, 10:00-10:30, 10:40-11:10 (5 slots)
        // Afternoon 13:30-17:00: 13:30-14:00, 14:10-14:40, 14:50-15:20, 15:30-16:00, 16:10-16:40 (5 slots)
        Assert.Equal(10, slots.Count);
        Assert.Equal(5, slots.Count(s => s.SessionPeriod == "MORNING"));
        Assert.Equal(5, slots.Count(s => s.SessionPeriod == "AFTERNOON"));

        var vnOffset = TimeSpan.FromHours(7);
        Assert.All(slots, s =>
        {
            var start = TimeOnly.FromDateTime(s.Start.ToOffset(vnOffset).DateTime);
            var end = TimeOnly.FromDateTime(s.End.ToOffset(vnOffset).DateTime);
            Assert.True(
                (start >= new TimeOnly(8, 0) && end <= new TimeOnly(11, 30))
                || (start >= new TimeOnly(13, 30) && end <= new TimeOnly(17, 0)),
                $"Slot {start}-{end} violated office windows");
        });

        var withEvening = OnlineGateSlotGenerator.GenerateDaySlots(day, durationMinutes: 30, bufferMinutes: 10, includeEveningSlots: true);
        Assert.True(withEvening.Count > slots.Count);
        Assert.Contains(withEvening, s => s.SessionPeriod == "EVENING");
    }

    [Fact]
    public void OnlineGateSlotGenerator_ClustersSameReviewerPairContiguously_AndRunsDisjointPairsInParallel()
    {
        var day = new DateOnly(2026, 12, 8);
        var pairA = new[]
        {
            new ReviewGateOnlineReviewerDto(101, "GV A1", "CHAIR"),
            new ReviewGateOnlineReviewerDto(102, "GV A2", "SECRETARY")
        };
        var pairB = new[]
        {
            new ReviewGateOnlineReviewerDto(103, "GV B1", "MEMBER"),
            new ReviewGateOnlineReviewerDto(104, "GV B2", "MEMBER")
        };

        var candidates = new[]
        {
            MakeCandidate(1, "PRJ-1", pairA, [201], isInter: false),
            MakeCandidate(2, "PRJ-2", pairB, [202], isInter: false),
            MakeCandidate(3, "PRJ-3", pairA, [203], isInter: false),
            MakeCandidate(4, "PRJ-4", pairB, [204], isInter: false),
            MakeCandidate(5, "PRJ-5", pairA, [205], isInter: false),
        };

        var result = OnlineGateSlotGenerator.Schedule(
            candidates,
            [day],
            [],
            earliestAllowedStart: NowUtc,
            singleMajorDurationMinutes: 30,
            interdisciplinaryDurationMinutes: 45,
            bufferMinutes: 10,
            maxSessionsPerReviewerPerDay: 6,
            maxConcurrentSessions: 10,
            includeEveningSlots: false,
            respectGateWindow: false);

        Assert.Equal(5, result.Allocations.Count);
        Assert.Empty(result.Unscheduled);

        // Pair A's 3 projects must be packed contiguously in the MORNING with 10-min buffers (08:00, 08:40, 09:20)
        var pairAAllocs = result.Allocations.Where(a => a.Reviewers.Any(r => r.UserId == 101)).OrderBy(a => a.StartAt).ToArray();
        Assert.Equal(3, pairAAllocs.Length);
        Assert.All(pairAAllocs, a => Assert.Equal("MORNING", a.SessionPeriod));
        Assert.Equal(pairAAllocs[0].EndAt.AddMinutes(10), pairAAllocs[1].StartAt);
        Assert.Equal(pairAAllocs[1].EndAt.AddMinutes(10), pairAAllocs[2].StartAt);

        // Pair B's 2 projects can run IN PARALLEL with Pair A starting at the very first morning slot!
        var pairBAllocs = result.Allocations.Where(a => a.Reviewers.Any(r => r.UserId == 103)).OrderBy(a => a.StartAt).ToArray();
        Assert.Equal(2, pairBAllocs.Length);
        Assert.Equal(pairAAllocs[0].StartAt, pairBAllocs[0].StartAt);
        Assert.Equal(pairBAllocs[0].EndAt.AddMinutes(10), pairBAllocs[1].StartAt);

        // Workload summaries accurately report 3 sessions for Pair A and 2 sessions for Pair B
        Assert.Equal(3, result.ReviewerWorkloads.Single(w => w.ReviewerId == 101).TotalSessions);
        Assert.Equal(2, result.ReviewerWorkloads.Single(w => w.ReviewerId == 103).TotalSessions);
    }

    [Fact]
    public void OnlineGateSlotGenerator_AvoidsBusyBlocks_AndEnforcesReviewerDailyCap()
    {
        var day1 = new DateOnly(2026, 12, 8);
        var day2 = new DateOnly(2026, 12, 9);
        var pair = new[]
        {
            new ReviewGateOnlineReviewerDto(101, "GV A1", "MEMBER"),
            new ReviewGateOnlineReviewerDto(102, "GV A2", "MEMBER")
        };

        var candidates = new[]
        {
            MakeCandidate(1, "PRJ-1", pair, [201], isInter: false),
            MakeCandidate(2, "PRJ-2", pair, [202], isInter: false),
            MakeCandidate(3, "PRJ-3", pair, [203], isInter: false),
        };

        // Block 08:00-09:00 VN on day1 for Reviewer 101 (e.g., an existing defense/meeting)
        var busyStart = new DateTimeOffset(day1.ToDateTime(new TimeOnly(8, 0)), OnlineGateSlotGenerator.VietnamOffset);
        var busyEnd = new DateTimeOffset(day1.ToDateTime(new TimeOnly(9, 0)), OnlineGateSlotGenerator.VietnamOffset);
        var busy = new[] { new OnlineGateSlotGenerator.BusyBlock(busyStart, busyEnd, [101]) };

        var result = OnlineGateSlotGenerator.Schedule(
            candidates,
            [day1, day2],
            busy,
            earliestAllowedStart: NowUtc,
            singleMajorDurationMinutes: 30,
            interdisciplinaryDurationMinutes: 45,
            bufferMinutes: 10,
            maxSessionsPerReviewerPerDay: 2, // max 2 sessions/day -> 3rd project must spill onto day2
            maxConcurrentSessions: 10,
            includeEveningSlots: false,
            respectGateWindow: false);

        Assert.Equal(3, result.Allocations.Count);
        Assert.All(result.Allocations, a => Assert.True(a.EndAt <= busyStart || a.StartAt >= busyEnd));
        Assert.Equal(2, result.Allocations.Count(a => a.Date == day1));
        Assert.Equal(1, result.Allocations.Count(a => a.Date == day2));
    }

    [Fact]
    public async Task OnlineScheduleService_PreviewApplyChangeCancel_AndLeastPrivilegeReviewerAccess()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var staffSvc = new ReviewGateOnlineScheduleService(db, new FixedUser(10, ["DEPARTMENT_STAFF"]), audit, new FixedClock(NowUtc));

        // 1. Preview Gate 1 across 2026-12-08..2026-12-09
        var preview = await staffSvc.PreviewAsync(50, new ReviewGateOnlinePreviewRequest(
            GateSequence: 1,
            StartDate: new DateOnly(2026, 12, 8),
            EndDate: new DateOnly(2026, 12, 9),
            SingleMajorDurationMinutes: 30,
            InterdisciplinaryDurationMinutes: 45,
            BufferMinutes: 10), Ct);

        // Project 501 (single-major, 2 reviewers) + Project 502 (interdisciplinary, 2 reviewers from 2 depts) are schedulable.
        // Project 503 has only 1 reviewer -> REVIEW_GATE_REVIEWERS_REQUIRED.
        Assert.Equal(2, preview.ScheduledCount);
        Assert.Equal(1, preview.UnscheduledCount);
        Assert.Contains(preview.Conflicts, c => c.ProjectId == 503 && c.Reason == "REVIEW_GATE_REVIEWERS_REQUIRED");

        var alloc501 = preview.Allocations.Single(a => a.ProjectId == 501);
        var alloc502 = preview.Allocations.Single(a => a.ProjectId == 502);
        Assert.Equal(30, alloc501.DurationMinutes);
        Assert.Equal(45, alloc502.DurationMinutes);

        // 2. Apply preview -> creates GateSessionScript (ONLINE) + Meeting (REMOTE / IN_APP_VIDEO) + Participants (Students + 2 Reviewers)
        var applied = await staffSvc.ApplyAsync(50, new ReviewGateOnlineApplyRequest(
            GateSequence: 1,
            Allocations: preview.Allocations.Select(a => new ReviewGateOnlineApplyAllocation(
                a.ProjectId, a.GateInstanceId, a.Date, a.SlotNumber, a.StartAt, a.EndAt)).ToArray(),
            ConcurrencyToken: preview.ConcurrencyToken), Ct);

        Assert.Equal(2, applied.Count);
        var sched501 = applied.Single(s => s.ProjectId == 501);
        Assert.NotNull(sched501.MeetingId);
        Assert.Equal("SCHEDULED", sched501.MeetingStatus);

        var meeting501 = await db.Meetings.Include(m => m.MeetingParticipants).SingleAsync(m => m.Id == sched501.MeetingId!.Value, Ct);
        Assert.Equal("REMOTE", meeting501.MeetingDeliveryMode);
        Assert.Equal("IN_APP_VIDEO", meeting501.VideoChannel);
        var invitedIds = meeting501.MeetingParticipants.Select(p => p.UserId).OrderBy(x => x).ToArray();
        // Student 301 + Reviewers 201 & 202 (NOT supervisor 150 since InvitePrimarySupervisor = false)
        Assert.Equal([201L, 202L, 301L], invitedIds);

        // Notifications & email delivery rows were queued for all stakeholders
        Assert.True(await db.Notifications.AnyAsync(n => n.NotificationType == "REVIEW_GATE_ONLINE_SCHEDULED", Ct));

        // 3. Least-privilege check for Gate Reviewer 201 on Project 501
        var projectAccess = new ProjectAccessService(db, new FixedClock(NowUtc));
        var meetingRepo = new MeetingRepository(db);
        Assert.False(await projectAccess.CanAccessAsync(201, 501, Ct)); // still blocked from tasks/files!
        Assert.True(await meetingRepo.CanAccessMeetingAsGateReviewerAsync(meeting501.Id, 501, 201, Ct));
        Assert.True(await meetingRepo.IsProjectMemberOrSupervisorAsync(501, 201, Ct));
        Assert.True(await meetingRepo.CanManageMeetingAsync(meeting501.Id, 201, Ct));
        var candidates = await meetingRepo.GetActiveGateReviewerCandidatesAsync(501, Ct);
        Assert.Equal(2, candidates.Count);

        // 4. Reviewer replacement sync: replace Reviewer 202 with Reviewer 204 on gate 601 -> MeetingParticipants auto-syncs!
        var assign202 = await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 601 && a.ReviewerId == 202, Ct);
        assign202.Status = "REVOKED";
        db.GateReviewerAssignments.Add(new GateReviewerAssignment
        {
            Id = 999, GateInstanceId = 601, ReviewerId = 204, Scope = "COMMON", SessionRole = "SECRETARY",
            Status = "PENDING_REVIEW", CreatedAt = NowUtc.UtcDateTime, ConcurrencyToken = Guid.NewGuid()
        });
        await db.SaveChangesAsync(Ct);
        await MeetingAccessHelper.SyncGateMeetingParticipantsAsync(db, [601], NowUtc.UtcDateTime, Ct);

        var syncedParticipantIds = await db.MeetingParticipants.AsNoTracking()
            .Where(p => p.MeetingId == meeting501.Id).Select(p => p.UserId).OrderBy(x => x).ToArrayAsync(Ct);
        Assert.Equal([201L, 204L, 301L], syncedParticipantIds);

        // 5. Reschedule (ChangeAsync) updates BOTH GateSessionScript and linked Meeting
        var newStart = new DateTimeOffset(new DateOnly(2026, 12, 9).ToDateTime(new TimeOnly(14, 0)), OnlineGateSlotGenerator.VietnamOffset);
        var newEnd = newStart.AddMinutes(30);
        var changed = await staffSvc.ChangeAsync(50, 601, new ReviewGateOnlineChangeRequest(
            newStart, newEnd, "Điều chuyển sang chiều ngày 09/12", sched501.ConcurrencyToken), Ct);
        Assert.Equal(newStart, changed.StartAt);
        var reloadedMeeting = await db.Meetings.AsNoTracking().SingleAsync(m => m.Id == meeting501.Id, Ct);
        Assert.Equal(newStart.UtcDateTime, reloadedMeeting.StartAt);

        // 6. Cancel (CancelAsync) marks Meeting CANCELLED, removes script, and makes Project 501 schedulable again
        await staffSvc.CancelAsync(50, 601, new ReviewGateOnlineCancelRequest("Hủy để xếp lại lịch bộ môn", changed.ConcurrencyToken), Ct);
        var cancelledMeeting = await db.Meetings.AsNoTracking().SingleAsync(m => m.Id == meeting501.Id, Ct);
        Assert.Equal("CANCELLED", cancelledMeeting.Status);
        Assert.False(await db.Set<GateSessionScript>().AnyAsync(s => s.ProjectGateInstanceId == 601, Ct));

        var previewAfterCancel = await staffSvc.PreviewAsync(50, new ReviewGateOnlinePreviewRequest(
            GateSequence: 1,
            StartDate: new DateOnly(2026, 12, 8),
            EndDate: new DateOnly(2026, 12, 9)), Ct);
        Assert.Equal(1, previewAfterCancel.ScheduledCount);
        Assert.Equal(1, previewAfterCancel.AlreadyScheduledCount);
        Assert.Single(previewAfterCancel.Allocations, a => a.ProjectId == 501);
    }

    private static OnlineGateSlotGenerator.SchedulableCandidate MakeCandidate(
        long projectId,
        string code,
        IReadOnlyList<ReviewGateOnlineReviewerDto> reviewers,
        long[] students,
        bool isInter) =>
        new(
            projectId, code, $"Project {code}", $"Team {code}",
            projectId + 1000, "G1", 1, isInter,
            WindowStart: null, WindowEnd: null,
            reviewers,
            reviewers.Select(r => r.UserId).Concat(students).Distinct().ToArray());

    private static AipmsDbContext SeedDb()
    {
        var now = NowUtc.UtcDateTime;
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("OnlineGateSchedule_" + Guid.NewGuid().ToString("N"))
            .Options;
        var db = new AipmsDbContext(options);

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Departments.AddRange(
            new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Khoa MKT", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Majors.AddRange(
            new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "Kỹ thuật phần mềm", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Major { Id = 201, DepartmentId = 20, Code = "DM", Name = "Digital Marketing", IsActive = true, CreatedAt = now, UpdatedAt = now });

        db.Roles.AddRange(
            new M.Role { Id = 1, Code = "DEPARTMENT_STAFF", Name = "Department Staff", CreatedAt = now },
            new M.Role { Id = 2, Code = "LECTURER", Name = "Lecturer", CreatedAt = now },
            new M.Role { Id = 3, Code = "STUDENT", Name = "Student", CreatedAt = now });

        db.Users.AddRange(
            new M.User { Id = 10, Email = "hod@fpt.edu.vn", FullName = "Trưởng bộ môn CNTT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 150, Email = "sup@fpt.edu.vn", FullName = "GVHD Chính", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 201, Email = "rev1@fpt.edu.vn", FullName = "TS. Nguyễn Phản Biện 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 202, Email = "rev2@fpt.edu.vn", FullName = "ThS. Trần Phản Biện 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 203, Email = "rev3@fpt.edu.vn", FullName = "ThS. Lê Phản Biện MKT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 204, Email = "rev4@fpt.edu.vn", FullName = "ThS. Phạm Phản Biện Thay Thế", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 301, Email = "sv1@fpt.edu.vn", FullName = "SV Nhóm 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 302, Email = "sv2@fpt.edu.vn", FullName = "SV Nhóm 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 303, Email = "sv3@fpt.edu.vn", FullName = "SV Nhóm 3", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = now, UpdatedAt = now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = 10, RoleId = 1, AssignedAt = now },
            new M.UserRole { UserId = 150, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 201, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 202, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 203, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 204, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 301, RoleId = 3, AssignedAt = now },
            new M.UserRole { UserId = 302, RoleId = 3, AssignedAt = now },
            new M.UserRole { UserId = 303, RoleId = 3, AssignedAt = now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = now, UpdatedAt = now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EX26", Name = "Kỳ Thực Thi", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = now.AddDays(-10), EndAt = now.AddDays(60), CreatedAt = now, UpdatedAt = now });

        db.SupervisorProfiles.Add(new M.SupervisorProfile { Id = 1500, UserId = 150, MaxActiveProjects = 5, IsAvailable = true, CreatedAt = now, UpdatedAt = now });

        // 3 Teams & 3 Projects
        db.Teams.AddRange(
            new M.Team { Id = 401, AcademicSemesterId = 1, Code = "T1", Name = "Alpha", Status = "LOCKED", CreatedBy = 301, CreatedAt = now, UpdatedAt = now },
            new M.Team { Id = 402, AcademicSemesterId = 1, Code = "T2", Name = "Beta", Status = "LOCKED", CreatedBy = 302, CreatedAt = now, UpdatedAt = now },
            new M.Team { Id = 403, AcademicSemesterId = 1, Code = "T3", Name = "Gamma", Status = "LOCKED", CreatedBy = 303, CreatedAt = now, UpdatedAt = now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 411, TeamId = 401, UserId = 301, AcademicSemesterId = 1, IsLeader = true, JoinedAt = now },
            new M.TeamMember { Id = 412, TeamId = 402, UserId = 302, AcademicSemesterId = 1, IsLeader = true, JoinedAt = now },
            new M.TeamMember { Id = 413, TeamId = 403, UserId = 303, AcademicSemesterId = 1, IsLeader = true, JoinedAt = now });

        db.Projects.AddRange(
            new M.Project { Id = 501, TeamId = 401, Code = "PRJ-01", Title = "Đồ án Đơn ngành", TrackCode = "IT_ONLY", Description = "d", Status = "ACTIVE", CreatedBy = 301, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.Project { Id = 502, TeamId = 402, Code = "PRJ-02", Title = "Đồ án Liên ngành", TrackCode = "IT_MKT", Description = "d", Status = "ACTIVE", CreatedBy = 302, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.Project { Id = 503, TeamId = 403, Code = "PRJ-03", Title = "Đồ án Thiếu phản biện", TrackCode = "IT_ONLY", Description = "d", Status = "ACTIVE", CreatedBy = 303, RowVersion = [1], CreatedAt = now, UpdatedAt = now });

        db.ProjectMajors.AddRange(
            new M.ProjectMajor { Id = 511, ProjectId = 501, MajorId = 101 },
            new M.ProjectMajor { Id = 512, ProjectId = 502, MajorId = 101 },
            new M.ProjectMajor { Id = 513, ProjectId = 502, MajorId = 201 },
            new M.ProjectMajor { Id = 514, ProjectId = 503, MajorId = 101 });

        db.SupervisorAssignments.Add(new M.SupervisorAssignment
        {
            Id = 551, ProjectId = 501, SupervisorProfileId = 1500, IsPrimary = true, AssignmentType = "PRIMARY",
            AssignedBy = 10, AssignedAt = now, CreatedAt = now, UpdatedAt = now
        });

        db.Set<ProjectRegistrationSnapshot>().AddRange(
            new ProjectRegistrationSnapshot { Id = 561, ProjectId = 501, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 301, SubmittedAt = now, SnapshotJson = "{}" },
            new ProjectRegistrationSnapshot { Id = 562, ProjectId = 502, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 302, SubmittedAt = now, SnapshotJson = "{}" },
            new ProjectRegistrationSnapshot { Id = 563, ProjectId = 503, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 303, SubmittedAt = now, SnapshotJson = "{}" });

        var winStart = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var winEnd = new DateTime(2026, 12, 15, 17, 0, 0, DateTimeKind.Utc);
        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance { Id = 601, ProjectId = 501, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "Gate 1", Objective = "SRS", Status = "IN_REVIEW", ReviewEligibility = "READY", WindowStart = winStart, WindowEnd = winEnd, CreatedAt = now },
            new ProjectGateInstance { Id = 602, ProjectId = 502, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "Gate 1", Objective = "SRS", Status = "PLANNED", ReviewEligibility = "READY", WindowStart = winStart, WindowEnd = winEnd, CreatedAt = now },
            new ProjectGateInstance { Id = 603, ProjectId = 503, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "Gate 1", Objective = "SRS", Status = "PLANNED", ReviewEligibility = "READY", WindowStart = winStart, WindowEnd = winEnd, CreatedAt = now });

        db.GateReviewerAssignments.AddRange(
            // Project 501: 2 active reviewers (201, 202)
            new GateReviewerAssignment { Id = 701, GateInstanceId = 601, ReviewerId = 201, Scope = "COMMON", SessionRole = "CHAIR", Status = "PENDING_REVIEW", CreatedAt = now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 702, GateInstanceId = 601, ReviewerId = 202, Scope = "COMMON", SessionRole = "SECRETARY", Status = "PENDING_REVIEW", CreatedAt = now, ConcurrencyToken = Guid.NewGuid() },
            // Project 502 (interdisciplinary): 2 active reviewers from IT (201) + MKT (203) both MEMBER
            new GateReviewerAssignment { Id = 703, GateInstanceId = 602, ReviewerId = 201, Scope = "MAJOR_SPECIFIC", MajorId = 101, SessionRole = "MEMBER", Status = "PENDING_REVIEW", CreatedAt = now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 704, GateInstanceId = 602, ReviewerId = 203, Scope = "MAJOR_SPECIFIC", MajorId = 201, SessionRole = "MEMBER", Status = "PENDING_REVIEW", CreatedAt = now, ConcurrencyToken = Guid.NewGuid() },
            // Project 503: only 1 reviewer -> ineligible
            new GateReviewerAssignment { Id = 705, GateInstanceId = 603, ReviewerId = 201, Scope = "COMMON", SessionRole = "MEMBER", Status = "PENDING_REVIEW", CreatedAt = now, ConcurrencyToken = Guid.NewGuid() });

        db.SaveChanges();
        return db;
    }

    private sealed class FixedUser(long id, string[] roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }
}
