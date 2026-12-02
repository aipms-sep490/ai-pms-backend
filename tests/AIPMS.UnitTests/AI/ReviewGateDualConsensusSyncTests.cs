using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.AI;

public sealed class ReviewGateDualConsensusSyncTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Decide_AutoSyncsInterdisciplinaryReviewerVerdictsIntoPol02Consensus_AndDepartmentVetoStillOverrides()
    {
        await using var db = SeedInterdisciplinaryGateDb(out var g1Id, out var seAssignId, out var mktAssignId, out var seToken, out var mktToken);
        var audit = new RecordingAudit();

        var seReviewerSvc = CreateService(db, actorId: 21, audit);
        var mktReviewerSvc = CreateService(db, actorId: 22, audit);
        var seStaffSvc = CreateService(db, actorId: 11, audit);
        var mktStaffSvc = CreateService(db, actorId: 12, audit);

        // 1. SE reviewer passes -> auto-syncs SE scope (1/2)
        await seReviewerSvc.Decide(seAssignId, new SubmitReviewGateDecisionRequest("PASSED", "SE đạt yêu cầu kỹ thuật", seToken), Ct);
        var afterSe = await seStaffSvc.GetRoundScopeConsensus(500, "G1", 1, Ct);
        Assert.False(afterSe.AllRequiredScopesPassed);
        Assert.Contains(afterSe.Decisions, d => d.Scope == "101" && d.Decision == "PASSED" && d.Notes!.Contains("TS. Vũ Đức Minh"));

        // 2. MKT reviewer passes -> auto-syncs MKT scope (2/2), gate passes & opens G2 without requiring duplicate staff sign-off
        await mktReviewerSvc.Decide(mktAssignId, new SubmitReviewGateDecisionRequest("PASSED", "MKT đạt kế hoạch chiến dịch", mktToken), Ct);
        var afterBoth = await seStaffSvc.GetRoundScopeConsensus(500, "G1", 1, Ct);
        Assert.True(afterBoth.AllRequiredScopesPassed);
        Assert.Equal("PASSED", afterBoth.GateStatus);
        Assert.Equal(2, afterBoth.Decisions.Count(d => d.Decision == "PASSED"));

        var g2 = await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.ProjectId == 500 && x.Code == "G2", Ct);
        Assert.Equal("PLANNED", g2.Status);
        Assert.Equal("READY", g2.ReviewEligibility);

        // 3. MKT Department Staff can still veto with REVISION_REQUIRED -> overrides synced PASSED and sets gate REVISION_REQUIRED
        var vetoed = await mktStaffSvc.RecordRoundScopeDecision(
            500,
            "G1",
            new RecordRoundScopeDecisionRequest("102", 1, "REVISION_REQUIRED", "Cần bổ sung KPI đo lường chuyển đổi"),
            Ct);
        Assert.False(vetoed.AllRequiredScopesPassed);
        Assert.Equal("REVISION_REQUIRED", vetoed.GateStatus);
        Assert.Contains("KPI đo lường chuyển đổi", vetoed.ConsolidatedRevisionFeedback);
        Assert.Equal("REVISION_REQUIRED", (await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.Id == g1Id, Ct)).Status);
    }

    [Fact]
    public async Task RecordRoundScopeDecision_DoesNotDowngradeGateToInReviewWhenOtherMajorReviewerAlreadyPassed()
    {
        await using var db = SeedInterdisciplinaryGateDb(out var g1Id, out var seAssignId, out var mktAssignId, out _, out _);
        // Simulate pre-existing gate where both major-specific reviewers already passed before auto-sync existed
        var seAssign = await db.GateReviewerAssignments.SingleAsync(x => x.Id == seAssignId, Ct);
        var mktAssign = await db.GateReviewerAssignments.SingleAsync(x => x.Id == mktAssignId, Ct);
        seAssign.LatestDecision = "PASSED";
        seAssign.ReviewerNotes = "Đạt SE";
        seAssign.Status = "DECIDED";
        mktAssign.LatestDecision = "PASSED";
        mktAssign.ReviewerNotes = "Đạt MKT";
        mktAssign.Status = "DECIDED";
        var g1 = await db.ProjectGateInstances.SingleAsync(x => x.Id == g1Id, Ct);
        g1.Status = "PASSED";
        await db.SaveChangesAsync(Ct);

        var mktStaffSvc = CreateService(db, actorId: 12, new RecordingAudit());

        // Read-time consensus already sees 2/2 passed from reviewers
        var beforeClick = await mktStaffSvc.GetRoundScopeConsensus(500, "G1", 1, Ct);
        Assert.True(beforeClick.AllRequiredScopesPassed);
        Assert.Equal(2, beforeClick.Decisions.Count(d => d.Decision == "PASSED"));

        // Clicking MKT PASSED does NOT downgrade gate from PASSED to IN_REVIEW
        var afterMktClick = await mktStaffSvc.RecordRoundScopeDecision(
            500,
            "G1",
            new RecordRoundScopeDecisionRequest("102", 1, "PASSED", "đạt"),
            Ct);
        Assert.True(afterMktClick.AllRequiredScopesPassed);
        Assert.Equal("PASSED", afterMktClick.GateStatus);
    }

    [Fact]
    public async Task Decide_AllowsSecondReviewerAfterFirstTriggersRevisionRequired_AndBlocksAfterGatePassed()
    {
        await using var db = SeedInterdisciplinaryGateDb(out var g1Id, out var seAssignId, out var mktAssignId, out var seToken, out var mktToken);
        var audit = new RecordingAudit();
        var seReviewerSvc = CreateService(db, actorId: 21, audit);
        var mktReviewerSvc = CreateService(db, actorId: 22, audit);

        // STG-02: Reviewer #1 sets REVISION_REQUIRED -> gate transitions to REVISION_REQUIRED
        await seReviewerSvc.Decide(seAssignId, new SubmitReviewGateDecisionRequest("REVISION_REQUIRED", "Cần bổ sung ERD", seToken), Ct);
        var gateAfterRev1 = await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.Id == g1Id, Ct);
        Assert.Equal("REVISION_REQUIRED", gateAfterRev1.Status);

        // Reviewer #2 MUST still be able to review & submit decision on the same round (no 409 GATE_NOT_IN_REVIEW deadlock)
        var rev2Result = await mktReviewerSvc.Decide(mktAssignId, new SubmitReviewGateDecisionRequest("PASSED", "Phần MKT đã đạt", mktToken), Ct);
        Assert.Equal("DECIDED", rev2Result.Status);
        Assert.Equal("REVISION_REQUIRED", (await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.Id == g1Id, Ct)).Status);

        // Negative: once gate is PASSED, further Decide must be blocked with ConflictException (GATE_IMMUTABLE_LOCKED)
        var gateRow = await db.ProjectGateInstances.SingleAsync(x => x.Id == g1Id, Ct);
        gateRow.Status = "PASSED";
        var seRow = await db.GateReviewerAssignments.SingleAsync(x => x.Id == seAssignId, Ct);
        seRow.Status = "IN_REVIEW";
        seRow.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(Ct);

        var ex = await Assert.ThrowsAsync<AIPMS.Application.Common.Exceptions.ConflictException>(() =>
            seReviewerSvc.Decide(seAssignId, new SubmitReviewGateDecisionRequest("PASSED", "Thử ghi đè", seRow.ConcurrencyToken.ToString("N")), Ct));
        Assert.Equal(WorkflowErrorCodes.GateImmutableLocked, ex.Code);
    }

    [Fact]
    public async Task Decide_Round2UnchangedAcceptedEvidence_DoesNotDeadlockWith422_STG01()
    {
        await using var db = SeedInterdisciplinaryGateDb(out var g1Id, out var seAssignId, out _, out _, out _);
        var now = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        // Seed 2 mandatory requirements: REQ-A (unchanged v1 from Round 1) & REQ-B (re-uploaded v2 in Round 2)
        db.ProjectGateRequirements.AddRange(
            new ProjectGateRequirement
            {
                Id = 9501, GateInstanceId = g1Id, Code = "REQ-A", Title = "Tài liệu SRS",
                Type = "DOCUMENT", Scope = "MAJOR_SPECIFIC", MajorId = 101,
                Required = true, VerificationStatus = "ACCEPTED", LatestEvidenceId = 9601
            },
            new ProjectGateRequirement
            {
                Id = 9502, GateInstanceId = g1Id, Code = "REQ-B", Title = "Biểu đồ ERD",
                Type = "DOCUMENT", Scope = "MAJOR_SPECIFIC", MajorId = 101,
                Required = true, VerificationStatus = "SUBMITTED", LatestEvidenceId = 9603
            });
        db.Set<GateEvidence>().AddRange(
            new GateEvidence
            {
                Id = 9601, ProjectId = 500, RequirementId = 9501, Version = 1, ArtifactName = "srs.pdf",
                ContentType = "application/pdf", StorageKey = "k/srs", SizeBytes = 100,
                SubmittedBy = 31, SubmittedAt = now.AddHours(-2)
            },
            new GateEvidence
            {
                Id = 9602, ProjectId = 500, RequirementId = 9502, Version = 1, ArtifactName = "erd_v1.pdf",
                ContentType = "application/pdf", StorageKey = "k/erd1", SizeBytes = 100,
                SubmittedBy = 31, SubmittedAt = now.AddHours(-2)
            },
            new GateEvidence
            {
                Id = 9603, ProjectId = 500, RequirementId = 9502, Version = 2, ArtifactName = "erd_v2.pdf",
                ContentType = "application/pdf", StorageKey = "k/erd2", SizeBytes = 120,
                SubmittedBy = 31, SubmittedAt = now
            });
        // Round 2 package pins REQ-A@v1 (9601) and REQ-B@v2 (9603)
        db.Set<ReviewGatePackage>().Add(new ReviewGatePackage
        {
            Id = 802, ProjectId = 500, GateInstanceId = g1Id, RoundNumber = 2,
            SubmittedBy = 31, SubmittedAt = now
        });
        db.Set<ReviewGatePackageItem>().AddRange(
            new ReviewGatePackageItem { Id = 811, PackageId = 802, RequirementId = 9501, EvidenceId = 9601, EvidenceVersion = 1 },
            new ReviewGatePackageItem { Id = 812, PackageId = 802, RequirementId = 9502, EvidenceId = 9603, EvidenceVersion = 2 });

        // Round 1 verifications: REQ-A@v1 ACCEPTED, REQ-B@v1 REJECTED
        db.GateEvidenceVerifications.AddRange(
            new GateEvidenceVerification
            {
                Id = 9701, RequirementId = 9501, EvidenceId = 9601, AssignmentId = seAssignId,
                ReviewerId = 21, Decision = "ACCEPTED", CreatedAt = now.AddHours(-1)
            },
            new GateEvidenceVerification
            {
                Id = 9702, RequirementId = 9502, EvidenceId = 9602, AssignmentId = seAssignId,
                ReviewerId = 21, Decision = "REJECTED", Feedback = "Thiếu khóa ngoại", CreatedAt = now.AddHours(-1)
            });

        var seRow = await db.GateReviewerAssignments.SingleAsync(x => x.Id == seAssignId, Ct);
        seRow.Status = "IN_REVIEW";
        seRow.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(Ct);

        var seReviewerSvc = CreateService(db, actorId: 21, new RecordingAudit());

        // Verify REQ-B@v2 as ACCEPTED (do NOT re-verify unchanged REQ-A@v1)
        await seReviewerSvc.VerifyEvidence(
            seAssignId,
            new VerifyReviewGateEvidenceRequest("9502", "ACCEPTED", null, seRow.ConcurrencyToken.ToString("N")),
            Ct);

        var refreshedToken = (await db.GateReviewerAssignments.AsNoTracking().SingleAsync(x => x.Id == seAssignId, Ct)).ConcurrencyToken.ToString("N");

        // Decide PASSED must succeed because REQ-A@v1 already has ACCEPTED verification matching EvidenceId=9601!
        var decided = await seReviewerSvc.Decide(
            seAssignId,
            new SubmitReviewGateDecisionRequest("PASSED", "Vòng 2 đạt yêu cầu", refreshedToken),
            Ct);
        Assert.Equal("DECIDED", decided.Status);
        Assert.Equal("PASSED", decided.LatestDecision);
    }

    [Fact]
    public async Task Decide_InterdisciplinaryGate_DoesNotAutoPassWithTwoSameDepartmentReviewers_NEW03()
    {
        await using var db = SeedInterdisciplinaryGateDb(out var g1Id, out var seAssignId, out var mktAssignId, out var seToken, out _);
        var now = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        // Replace second reviewer with another SE reviewer (same department 10, major 101)
        db.Users.Add(new M.User { Id = 23, Email = "se2@fpt.edu.vn", FullName = "TS. SE 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now });
        db.UserRoles.Add(new M.UserRole { UserId = 23, RoleId = 2, AssignedAt = now });
        var secondAssign = await db.GateReviewerAssignments.SingleAsync(x => x.Id == mktAssignId, Ct);
        secondAssign.ReviewerId = 23;
        secondAssign.MajorId = 101;
        secondAssign.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(Ct);

        var audit = new RecordingAudit();
        await CreateService(db, actorId: 21, audit).Decide(seAssignId, new SubmitReviewGateDecisionRequest("PASSED", "SE1 đạt", seToken), Ct);
        await CreateService(db, actorId: 23, audit).Decide(mktAssignId, new SubmitReviewGateDecisionRequest("PASSED", "SE2 đạt", secondAssign.ConcurrencyToken.ToString("N")), Ct);

        // Gate must NOT auto-PASS because MKT (dept 20 / major 102) has not passed!
        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(x => x.Id == g1Id, Ct);
        Assert.NotEqual("PASSED", gate.Status);
    }

    private static ReviewGateService CreateService(AipmsDbContext db, long actorId, IAuditTrail audit) => new(
        db,
        new FixedUser(actorId),
        DirectTransactionProxy.Create(),
        audit,
        new FixedClock(),
        new NoopStorage(),
        null!,
        null!,
        null!,
        null!);

    private static AipmsDbContext SeedInterdisciplinaryGateDb(
        out long g1Id,
        out long seAssignId,
        out long mktAssignId,
        out string seToken,
        out string mktToken)
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("ReviewGateDualConsensus_" + Guid.NewGuid().ToString("N"))
            .Options;
        var db = new AipmsDbContext(options);
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Departments.AddRange(
            new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Department { Id = 20, OrganizationId = 1, Code = "BA", Name = "Khoa QTKD", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Majors.AddRange(
            new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "Kỹ thuật phần mềm", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new M.Major { Id = 102, DepartmentId = 20, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = now, UpdatedAt = now });

        db.Roles.AddRange(
            new M.Role { Id = 1, Code = "DEPARTMENT_STAFF", Name = "Department Staff", CreatedAt = now },
            new M.Role { Id = 2, Code = "LECTURER", Name = "Lecturer", CreatedAt = now },
            new M.Role { Id = 3, Code = "STUDENT", Name = "Student", CreatedAt = now });

        db.Users.AddRange(
            new M.User { Id = 11, Email = "staff.it@fpt.edu.vn", FullName = "Staff IT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 12, Email = "staff.mkt@fpt.edu.vn", FullName = "Staff MKT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 21, Email = "minh.se@fpt.edu.vn", FullName = "TS. Vũ Đức Minh", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 22, Email = "trang.mkt@fpt.edu.vn", FullName = "TS. Nguyễn Thu Trang", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 31, Email = "student@fpt.edu.vn", FullName = "SV A", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = now, UpdatedAt = now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = 11, RoleId = 1, AssignedAt = now },
            new M.UserRole { UserId = 12, RoleId = 1, AssignedAt = now },
            new M.UserRole { UserId = 21, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 22, RoleId = 2, AssignedAt = now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = now, UpdatedAt = now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EX26", Name = "Thực thi", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = now.AddDays(-10), EndAt = now.AddDays(60), CreatedAt = now, UpdatedAt = now });

        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = now, UpdatedAt = now });
        db.TeamMembers.Add(new M.TeamMember { Id = 401, TeamId = 400, UserId = 31, AcademicSemesterId = 1, IsLeader = true, JoinedAt = now });
        db.Projects.Add(new M.Project
        {
            Id = 500,
            Code = "PRJ-500",
            Title = "Chatbot CRM Liên ngành",
            Status = "ACTIVE",
            TeamId = 400,
            CreatedBy = 31,
            RowVersion = [1],
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 },
            new M.ProjectMajor { Id = 502, ProjectId = 500, MajorId = 102 });

        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 601,
            ProjectId = 500,
            ProjectPeriodId = 50,
            LeadDepartmentId = 10,
            SubmittedBy = 31,
            SubmittedAt = now,
            SnapshotJson = """{"Scope":{"ProjectMode":"INTERDISCIPLINARY","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":4,"Responsibility":"SE"},{"MajorId":102,"MinMembers":1,"MaxMembers":4,"Responsibility":"MKT"}]},"DepartmentIds":[10,20],"MajorDepartmentIds":{"101":10,"102":20}}"""
        });

        g1Id = 701;
        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance
            {
                Id = g1Id,
                ProjectId = 500,
                TemplateId = 1,
                TemplateVersion = 1,
                Code = "G1",
                Sequence = 1,
                Title = "Cổng 1",
                Objective = "Kiểm tra G1",
                Status = "IN_REVIEW",
                ReviewEligibility = "READY",
                Required = true,
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = now
            },
            new ProjectGateInstance
            {
                Id = 702,
                ProjectId = 500,
                TemplateId = 1,
                TemplateVersion = 1,
                Code = "G2",
                Sequence = 2,
                Title = "Cổng 2",
                Objective = "Kiểm tra G2",
                Status = "LOCKED",
                ReviewEligibility = "BLOCKED",
                Required = true,
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = now
            });

        db.Set<ReviewGatePackage>().Add(new ReviewGatePackage
        {
            Id = 801,
            ProjectId = 500,
            GateInstanceId = g1Id,
            RoundNumber = 1,
            SubmittedBy = 31,
            SubmittedAt = now
        });

        var seGuid = Guid.NewGuid();
        var mktGuid = Guid.NewGuid();
        seAssignId = 901;
        mktAssignId = 902;
        seToken = seGuid.ToString("N");
        mktToken = mktGuid.ToString("N");

        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment
            {
                Id = seAssignId,
                GateInstanceId = g1Id,
                ReviewerId = 21,
                Scope = "MAJOR_SPECIFIC",
                MajorId = 101,
                Status = "PENDING_REVIEW",
                SessionRole = "MEMBER",
                ConcurrencyToken = seGuid,
                CreatedAt = now
            },
            new GateReviewerAssignment
            {
                Id = mktAssignId,
                GateInstanceId = g1Id,
                ReviewerId = 22,
                Scope = "MAJOR_SPECIFIC",
                MajorId = 102,
                Status = "PENDING_REVIEW",
                SessionRole = "MEMBER",
                ConcurrencyToken = mktGuid,
                CreatedAt = now
            });

        db.SaveChanges();
        return db;
    }

    private sealed class FixedUser(long id) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"user{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => ["DEPARTMENT_STAFF", "LECTURER"];
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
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
            if (targetMethod?.Name == nameof(IProjectRepository.InTransactionAsync) && args is [Delegate action, CancellationToken ct])
            {
                return action.DynamicInvoke(ct);
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
