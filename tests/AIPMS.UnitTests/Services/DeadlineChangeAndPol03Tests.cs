using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicBlueprints;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.Semesters.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class DeadlineChangeAndPol03Tests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task CreateDeadlineChangeRequest_RejectsPassedGate_WithConflict()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var svc = CreateBlueprintService(db, actorId: 31, audit);

        var ex = await Assert.ThrowsAsync<ConflictException>(() => svc.CreateDeadlineChangeRequestAsync(
            500,
            "G1",
            new CreateGateDeadlineChangeRequest(Now.AddDays(5), Now.AddDays(7), Now.AddDays(10), "Xin dời hạn G1"),
            Ct));

        Assert.Equal(WorkflowErrorCodes.GateDeadlineChangeClosed, ex.Code);
    }

    [Fact]
    public async Task CreateDeadlineChangeRequest_RejectsNonActiveProject_AndOversizedReason_STG09_STG15()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var svc = CreateBlueprintService(db, actorId: 31, audit);

        // STG-15: Reason exceeding 2000 chars rejected
        await Assert.ThrowsAsync<ValidationException>(() => svc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(10), Now.AddDays(13), Now.AddDays(16), new string('a', 2001)),
            Ct));

        // STG-09 / D18: Non-ACTIVE project rejected with PROJECT_NOT_ACTIVE
        var proj = await db.Projects.SingleAsync(p => p.Id == 500, Ct);
        proj.Status = "FINAL_SUBMISSION";
        await db.SaveChangesAsync(Ct);

        var ex = await Assert.ThrowsAsync<ConflictException>(() => svc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(10), Now.AddDays(13), Now.AddDays(16), "Đề nghị sau khi khóa final"),
            Ct));
        Assert.Equal(WorkflowErrorCodes.ProjectNotActive, ex.Code);
    }

    [Fact]
    public async Task CreateDeadlineChangeRequest_RejectsDuplicatePending_AndEnforcesStrictOrder()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var svc = CreateBlueprintService(db, actorId: 31, audit);

        // Equal dates rejected (must be strictly submission < review < revision)
        await Assert.ThrowsAsync<DomainException>(() => svc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(10), Now.AddDays(10), Now.AddDays(15), "Trùng hạn nộp và hạn chấm"),
            Ct));

        // First PENDING request on PLANNED gate G2 succeeds
        var first = await svc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(10), Now.AddDays(13), Now.AddDays(16), "Nhóm cần thêm thời gian khảo sát thực tế"),
            Ct);
        Assert.Equal("PENDING", first.Status);
        Assert.Equal("G2", first.GateCode);
        Assert.Equal("PRJ-TEST", first.ProjectCode);
        Assert.Equal("SV Trưởng Nhóm", first.RequestedByName);
        Assert.NotNull(first.CurrentSubmissionDueAt);

        // Second parallel PENDING request on same gate G2 rejected with 409 Conflict
        var dupEx = await Assert.ThrowsAsync<ConflictException>(() => svc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(11), Now.AddDays(14), Now.AddDays(17), "Spam đơn thứ 2"),
            Ct));
        Assert.Equal(WorkflowErrorCodes.DuplicatePendingDeadlineRequest, dupEx.Code);

        // Department Staff sees the PENDING request in the department queue with old & new deadlines
        var staffSvc = CreateBlueprintService(db, actorId: 11, audit);
        var queue = await staffSvc.ListDepartmentDeadlineChangeRequestsAsync("PENDING", Ct);
        var item = Assert.Single(queue);
        Assert.Equal(first.Id, item.Id);
        Assert.Equal("PRJ-TEST", item.ProjectCode);
        Assert.True(item.CanReview);
        Assert.Equal(Now.AddDays(5), item.CurrentSubmissionDueAt);
        Assert.Equal(Now.AddDays(10), item.RequestedSubmissionDueAt);
    }

    [Fact]
    public async Task CancelDeadlineChangeRequest_RemovesPendingAndRejectsApproved()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var studentSvc = CreateBlueprintService(db, actorId: 31, audit);
        var staffSvc = CreateBlueprintService(db, actorId: 11, audit);

        var created = await studentSvc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(10), Now.AddDays(13), Now.AddDays(16), "Gửi nhầm ngày"),
            Ct);

        // Unrelated student cannot cancel
        var outsiderSvc = CreateBlueprintService(db, actorId: 99, audit);
        await Assert.ThrowsAsync<ForbiddenException>(() => outsiderSvc.CancelDeadlineChangeRequestAsync(500, created.Id, Ct));

        // Co-Department staff (not Lead Department) cannot cancel or review (STG-08)
        db.Departments.Add(new M.Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Khoa MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Users.Add(new M.User { Id = 12, Email = "staff.mkt@fpt.edu.vn", FullName = "Staff MKT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.Add(new M.UserRole { UserId = 12, RoleId = 1, AssignedAt = Now });
        await db.SaveChangesAsync(Ct);
        var coDeptStaffSvc = CreateBlueprintService(db, actorId: 12, audit);
        await Assert.ThrowsAsync<ForbiddenException>(() => coDeptStaffSvc.CancelDeadlineChangeRequestAsync(500, created.Id, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => coDeptStaffSvc.ReviewDeadlineChangeRequestAsync(
            500,
            created.Id,
            new ReviewGateDeadlineChangeRequest("APPROVED", "Thử duyệt trái khoa", created.ConcurrencyToken),
            Ct));

        // Requester can cancel PENDING request
        await studentSvc.CancelDeadlineChangeRequestAsync(500, created.Id, Ct);
        Assert.Empty(await studentSvc.ListDeadlineChangeRequestsAsync(500, null, Ct));
        Assert.Contains(audit.Entries, e => e.Action == "GATE_DEADLINE_CHANGE_CANCELLED");

        // After cancellation, student can submit a fresh request and staff approves it
        var second = await studentSvc.CreateDeadlineChangeRequestAsync(
            500,
            "G2",
            new CreateGateDeadlineChangeRequest(Now.AddDays(12), Now.AddDays(15), Now.AddDays(18), "Đề nghị chính xác"),
            Ct);
        await staffSvc.ReviewDeadlineChangeRequestAsync(
            500,
            second.Id,
            new ReviewGateDeadlineChangeRequest("APPROVED", "Đồng ý gia hạn", second.ConcurrencyToken),
            Ct);

        // Cannot cancel APPROVED request
        await Assert.ThrowsAsync<ConflictException>(() => studentSvc.CancelDeadlineChangeRequestAsync(500, second.Id, Ct));
    }

    [Fact]
    public async Task IndividualProcessScoring_BlocksNonPassedGates_AndAllowsPassedGates()
    {
        await using var db = SeedDb();
        var audit = new RecordingAudit();
        var svc = CreateScoringService(db, actorId: 25, audit);

        // G2 is PLANNED (id 602) -> SaveDraft MUST fail with 409 GATE_NOT_PASSED
        var g2DraftEx = await Assert.ThrowsAsync<ConflictException>(() => svc.SaveDraftAsync(
            500,
            602,
            31,
            new UpsertIndividualProcessScoreRequest(8.5m, "Chấm trước khi đạt G2"),
            Ct));
        Assert.Equal(WorkflowErrorCodes.GateNotPassed, g2DraftEx.Code);

        // G3 is LOCKED (id 603) -> Finalize MUST also fail with 409 GATE_NOT_PASSED
        var g3FinEx = await Assert.ThrowsAsync<ConflictException>(() => svc.FinalizeAsync(
            500,
            603,
            31,
            new FinalizeIndividualProcessScoreRequest(Guid.NewGuid().ToString("N")),
            Ct));
        Assert.Equal(WorkflowErrorCodes.GateNotPassed, g3FinEx.Code);

        // G1 is PASSED (id 601) -> SaveDraft + Finalize succeed
        var draft = await svc.SaveDraftAsync(
            500,
            601,
            31,
            new UpsertIndividualProcessScoreRequest(8.5m, "Hoàn thành tốt G1"),
            Ct);
        Assert.Equal("DRAFT", draft.Status);

        var finalized = await svc.FinalizeAsync(
            500,
            601,
            31,
            new FinalizeIndividualProcessScoreRequest(draft.ConcurrencyToken),
            Ct);
        Assert.Equal("FINALIZED", finalized.Status);

        // Read DTO exposes authoritative GateStatuses
        var board = await svc.GetProjectScoresAsync(500, Ct);
        Assert.NotNull(board.GateStatuses);
        Assert.Equal("PASSED", board.GateStatuses!.Single(g => g.GateNumber == 1).Status);
        Assert.Equal("PLANNED", board.GateStatuses!.Single(g => g.GateNumber == 2).Status);
        Assert.Equal("LOCKED", board.GateStatuses!.Single(g => g.GateNumber == 3).Status);
    }

    [Fact]
    public async Task ReviewGate_WhenGateTransitionsToPassed_NotifiesPrimarySupervisorWithProjectDeepLinkOnce()
    {
        await using var db = SeedDb();
        // Prepare G2 in IN_REVIEW with 2 reviewers; reviewer 1 already PASSED, reviewer 2 about to PASS
        var g2 = await db.ProjectGateInstances.SingleAsync(g => g.Id == 602, Ct);
        g2.Status = "IN_REVIEW";
        var tok2 = Guid.NewGuid();
        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment
            {
                Id = 801, GateInstanceId = 602, ReviewerId = 21, Scope = "COMMON",
                Status = "DECIDED", LatestDecision = "PASSED", ReviewerNotes = "Đạt",
                CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            },
            new GateReviewerAssignment
            {
                Id = 802, GateInstanceId = 602, ReviewerId = 22, Scope = "COMMON",
                Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = tok2
            });
        db.Set<ReviewGatePackage>().Add(new ReviewGatePackage
        {
            Id = 901, ProjectId = 500, GateInstanceId = 602, RoundNumber = 1,
            IdempotencyKey = "k-1", RequestHash = "h-1", SubmittedBy = 31, SubmittedAt = Now
        });
        await db.SaveChangesAsync(Ct);

        var audit = new RecordingAudit();
        var reviewer2Svc = CreateReviewGateService(db, actorId: 22, audit);
        await reviewer2Svc.Decide(802, new SubmitReviewGateDecisionRequest("PASSED", "Đạt yêu cầu G2", tok2.ToString("N")), Ct);

        var notifications = await db.Notifications
            .Include(n => n.NotificationRecipients)
            .Where(n => n.NotificationType == "GATE_PASSED_PROCESS_SCORING_READY")
            .ToListAsync(Ct);

        var notif = Assert.Single(notifications);
        Assert.Equal("PROJECT", notif.RelatedEntityType);
        Assert.Equal(500, notif.RelatedEntityId);
        Assert.Contains("G2", notif.Title);
        Assert.Contains("PRJ-TEST", notif.Title);
        Assert.Contains(notif.NotificationRecipients, r => r.UserId == 25);

        // Overriding an already-PASSED gate to PASSED does NOT send a duplicate reminder
        var staffSvc = CreateReviewGateService(db, actorId: 11, audit);
        var updatedG2 = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == 602, Ct);
        await staffSvc.OverrideDecision(
            500,
            "G2",
            new OverrideReviewGateRequest("PASSED", "Xác nhận lại trạng thái đạt cho cổng G2 sau đối chiếu.", updatedG2.ConcurrencyToken.ToString("N")),
            Ct);

        var countAfterRepeat = await db.Notifications.CountAsync(n => n.NotificationType == "GATE_PASSED_PROCESS_SCORING_READY", Ct);
        Assert.Equal(1, countAfterRepeat);
    }

    private static AcademicBlueprintService CreateBlueprintService(AipmsDbContext db, long actorId, IAuditTrail audit) =>
        new(db, new FixedUser(actorId), audit, new FixedClock(), new StubWorkingDayCalculator());

    private static IndividualProcessScoringService CreateScoringService(AipmsDbContext db, long actorId, IAuditTrail audit) =>
        new(db, DirectEvalTransactionProxy.Create(), new FixedUser(actorId), audit, new FixedClock());

    private static ReviewGateService CreateReviewGateService(AipmsDbContext db, long actorId, IAuditTrail audit) =>
        new(db, new FixedUser(actorId), DirectTransactionProxy.Create(), audit, new FixedClock(), new NoopStorage(), null!, null!, null!, null!);

    private static AipmsDbContext SeedDb()
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("DeadlineAndPol03_" + Guid.NewGuid().ToString("N"))
            .Options;
        var db = new AipmsDbContext(options);

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "Kỹ thuật phần mềm", IsActive = true, CreatedAt = Now, UpdatedAt = Now });

        db.Roles.AddRange(
            new M.Role { Id = 1, Code = "DEPARTMENT_STAFF", Name = "Department Staff", CreatedAt = Now },
            new M.Role { Id = 2, Code = "LECTURER", Name = "Lecturer", CreatedAt = Now },
            new M.Role { Id = 3, Code = "STUDENT", Name = "Student", CreatedAt = Now });

        db.Users.AddRange(
            new M.User { Id = 11, Email = "staff.it@fpt.edu.vn", FullName = "Staff IT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 21, Email = "rev1@fpt.edu.vn", FullName = "Reviewer 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 22, Email = "rev2@fpt.edu.vn", FullName = "Reviewer 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 25, Email = "primary@fpt.edu.vn", FullName = "GVHD Chính", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "leader@fpt.edu.vn", FullName = "SV Trưởng Nhóm", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 99, Email = "outsider@fpt.edu.vn", FullName = "SV Ngoài Nhóm", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = 11, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = 21, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 22, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 25, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = 99, RoleId = 3, AssignedAt = Now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EX26", Name = "Thực thi", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = Now.AddDays(-10), EndAt = Now.AddDays(60), CreatedAt = Now, UpdatedAt = Now });

        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 401, TeamId = 400, UserId = 31, AcademicSemesterId = 1, IsLeader = true, JoinedAt = Now });

        db.Projects.Add(new M.Project
        {
            Id = 500, TeamId = 400, Code = "PRJ-TEST", Title = "Đồ án kiểm thử Q-X-18 & POL-03",
            Description = "Desc", Status = "ACTIVE",
            CreatedBy = 31, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now
        });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });

        db.SupervisorProfiles.Add(new M.SupervisorProfile
        {
            Id = 700, UserId = 25, IsAvailable = true, CreatedAt = Now, UpdatedAt = Now
        });
        db.SupervisorAssignments.Add(new M.SupervisorAssignment
        {
            Id = 701, ProjectId = 500, SupervisorProfileId = 700, AssignmentType = "PRIMARY",
            IsPrimary = true, AssignedBy = 11, AssignedAt = Now
        });

        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50,
            LeadDepartmentId = 10, SubmittedBy = 31, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });

        db.ReviewGateTemplates.Add(new ReviewGateTemplate
        {
            Id = 600, ProjectPeriodId = 50, Code = "TPL-1", Name = "Template 1", Mode = "SINGLE_MAJOR",
            Major = "SE", Version = 1, Status = "PUBLISHED", CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now
        });

        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance
            {
                Id = 601, ProjectId = 500, TemplateId = 600, TemplateVersion = 1, Code = "G1", Sequence = 1,
                Title = "Gate 1", Objective = "G1", Status = "PASSED", ReviewEligibility = "READY",
                SubmissionDueAt = Now.AddDays(-5), ReviewWindowEndAt = Now.AddDays(-3), RevisionDueAt = Now.AddDays(-1),
                WindowEnd = Now.AddDays(-1), CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            },
            new ProjectGateInstance
            {
                Id = 602, ProjectId = 500, TemplateId = 600, TemplateVersion = 1, Code = "G2", Sequence = 2,
                Title = "Gate 2", Objective = "G2", Status = "PLANNED", ReviewEligibility = "READY",
                SubmissionDueAt = Now.AddDays(5), ReviewWindowEndAt = Now.AddDays(7), RevisionDueAt = Now.AddDays(9),
                WindowEnd = Now.AddDays(9), CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            },
            new ProjectGateInstance
            {
                Id = 603, ProjectId = 500, TemplateId = 600, TemplateVersion = 1, Code = "G3", Sequence = 3,
                Title = "Gate 3", Objective = "G3", Status = "LOCKED", ReviewEligibility = "BLOCKED",
                SubmissionDueAt = Now.AddDays(20), ReviewWindowEndAt = Now.AddDays(22), RevisionDueAt = Now.AddDays(24),
                WindowEnd = Now.AddDays(24), CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            });

        db.SaveChanges();
        return db;
    }

    private sealed class FixedUser(long id) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => ["DEPARTMENT_STAFF", "LECTURER", "STUDENT"];
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class StubWorkingDayCalculator : IWorkingDayCalculator
    {
        public DateTimeOffset AddWorkingDays(DateTimeOffset from, int workingDays, long projectPeriodId) => from.AddDays(workingDays);
        public DateTimeOffset AddWorkingHours(DateTimeOffset from, int workingHours, long projectPeriodId) => from.AddHours(workingHours);
    }

    private sealed class NoopStorage : IFileStorage
    {
        public Task WriteAsync(string key, Stream content, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    private class DirectTransactionProxy : DispatchProxy
    {
        public static IProjectRepository Create() => DispatchProxy.Create<IProjectRepository, DirectTransactionProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "InTransactionAsync" && args is { Length: >= 1 } && args[0] is Delegate fn)
            {
                var pCount = fn.Method.GetParameters().Length;
                return pCount == 0
                    ? fn.DynamicInvoke()
                    : fn.DynamicInvoke(args.Length > 1 ? args[1] : CancellationToken.None);
            }
            if (targetMethod?.Name == "LockProjectAsync")
                return Task.CompletedTask;
            if (targetMethod?.Name == "GetActorAsync" && args is { Length: >= 1 } && args[0] is long id)
                return Task.FromResult<EvaluationActor?>(new EvaluationActor(id, 10, false, false, true));
            if (targetMethod?.Name == "GetProjectAsync" && args is { Length: >= 1 } && args[0] is long pid)
                return Task.FromResult<EvaluationProject?>(new EvaluationProject(pid, 1, 1, "ACTIVE", true, [10], 10));
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private class DirectEvalTransactionProxy : DispatchProxy
    {
        public static IEvaluationDraftRepository Create() => DispatchProxy.Create<IEvaluationDraftRepository, DirectEvalTransactionProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "InTransactionAsync" && args is { Length: >= 1 } && args[0] is Delegate fn)
            {
                var pCount = fn.Method.GetParameters().Length;
                return pCount == 0
                    ? fn.DynamicInvoke()
                    : fn.DynamicInvoke(args.Length > 1 ? args[1] : CancellationToken.None);
            }
            if (targetMethod?.Name == "LockProjectAsync")
                return Task.CompletedTask;
            if (targetMethod?.Name == "GetActorAsync" && args is { Length: >= 1 } && args[0] is long id)
                return Task.FromResult<EvaluationActor?>(new EvaluationActor(id, 10, false, false, true));
            if (targetMethod?.Name == "GetProjectAsync" && args is { Length: >= 1 } && args[0] is long pid)
                return Task.FromResult<EvaluationProject?>(new EvaluationProject(pid, 1, 1, "ACTIVE", true, [10], 10));
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
