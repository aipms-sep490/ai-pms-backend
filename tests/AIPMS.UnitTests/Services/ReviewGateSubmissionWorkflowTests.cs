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
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class ReviewGateSubmissionWorkflowTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DraftUpload_RemainsPlanned_HidesDraftsFromReviewer_AndClearsMissingBlockers()
    {
        await using var db = SeedDb(out var g2Token);
        var audit = new RecordingAudit();
        var storage = new MemoryStorage();
        var studentSvc = CreateService(db, actorId: 31, audit, storage);
        var reviewerSvc = CreateService(db, actorId: 21, audit, storage);

        // Before uploading: PLANNED gate lists 2 missing mandatory items (NOT "chưa được chấp thuận")
        var before = await studentSvc.Timeline(500, Ct);
        var g2Before = before.Gates.Single(g => g.Code == "G2");
        Assert.Equal("PLANNED", g2Before.Status);
        Assert.Equal(2, g2Before.BlockingReasons.Count);
        Assert.All(g2Before.BlockingReasons, b => Assert.Equal("EVIDENCE_MISSING", b.Code));
        Assert.True(before.Capabilities.CanSubmitPackage);
        Assert.True(before.Capabilities.IsTeamLeader);

        // Upload draft v1 for both mandatory requirements
        var seV1 = "%PDF-1.7\nSE v1"u8.ToArray();
        var afterFirst = await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("701", "Draft SE v1", 0, g2Token),
            new UploadContent("se-v1.pdf", "application/pdf", seV1.Length, new MemoryStream(seV1)),
            Ct);
        var tok2 = afterFirst.Gates.Single(g => g.Code == "G2").ConcurrencyToken;
        Assert.Equal("PLANNED", afterFirst.Gates.Single(g => g.Code == "G2").Status);
        Assert.Single(afterFirst.Gates.Single(g => g.Code == "G2").BlockingReasons);

        var mktV1 = "%PDF-1.7\nMKT v1"u8.ToArray();
        var afterSecond = await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("702", "Draft MKT v1", 0, tok2),
            new UploadContent("mkt-v1.pdf", "application/pdf", mktV1.Length, new MemoryStream(mktV1)),
            Ct);
        var g2DraftReady = afterSecond.Gates.Single(g => g.Code == "G2");
        Assert.Equal("PLANNED", g2DraftReady.Status);
        Assert.Empty(g2DraftReady.BlockingReasons);
        Assert.True(afterSecond.Capabilities.CanSubmitPackage);

        // Reviewer CANNOT see draft files in queue, CANNOT download draft, and CANNOT verify before SubmitForReview
        var queue = await reviewerSvc.AssignedReviews(1, 20, Ct);
        var item = Assert.Single(queue.Items);
        Assert.Equal("PLANNED", item.GateStatus);
        Assert.All(item.Requirements, r =>
        {
            Assert.Null(r.LatestArtifact);
            Assert.Equal("PENDING", r.VerificationStatus);
        });

        await Assert.ThrowsAsync<ForbiddenException>(() => reviewerSvc.DownloadEvidence(500, "G2", 701, 1, Ct));

        var verifyEx = await Assert.ThrowsAsync<ConflictException>(() => reviewerSvc.VerifyEvidence(
            801,
            new VerifyReviewGateEvidenceRequest("701", "ACCEPTED", "Sớm", item.ConcurrencyToken),
            Ct));
        Assert.Equal(WorkflowErrorCodes.GateNotInReview, verifyEx.Code);
    }

    [Fact]
    public async Task SubmitForReview_FreezesPackage_BlocksDuplicateSubmit_AndPinsReviewerToSubmittedVersion()
    {
        await using var db = SeedDb(out var g2Token);
        var audit = new RecordingAudit();
        var storage = new MemoryStorage();
        var studentSvc = CreateService(db, actorId: 31, audit, storage);
        var reviewerSvc = CreateService(db, actorId: 21, audit, storage);

        // Upload both mandatory files
        var seV1 = "%PDF-1.7\nSE v1"u8.ToArray();
        var t1 = await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("701", "SE v1", 0, g2Token),
            new UploadContent("se-v1.pdf", "application/pdf", seV1.Length, new MemoryStream(seV1)),
            Ct);
        var mktV1 = "%PDF-1.7\nMKT v1"u8.ToArray();
        var t2 = await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("702", "MKT v1", 0, t1.Gates.Single(g => g.Code == "G2").ConcurrencyToken),
            new UploadContent("mkt-v1.pdf", "application/pdf", mktV1.Length, new MemoryStream(mktV1)),
            Ct);

        var preSubmitToken = t2.Gates.Single(g => g.Code == "G2").ConcurrencyToken;
        var submitted = await studentSvc.SubmitForReview(
            500, "G2",
            new SubmitReviewGateForReviewRequest("Nộp vòng 1", preSubmitToken, "idem-g2-round-1"),
            Ct);

        var g2Submitted = submitted.Gates.Single(g => g.Code == "G2");
        Assert.Equal("IN_REVIEW", g2Submitted.Status);
        Assert.Equal(1, g2Submitted.LatestRoundNumber);
        Assert.Empty(g2Submitted.BlockingReasons);
        Assert.False(submitted.Capabilities.CanSubmitPackage);
        Assert.True(submitted.Capabilities.IsTeamLeader);

        // Idempotent retry with SAME Idempotency-Key succeeds without creating Round 2
        var idempotentRetry = await studentSvc.SubmitForReview(
            500, "G2",
            new SubmitReviewGateForReviewRequest("Nộp vòng 1", g2Submitted.ConcurrencyToken, "idem-g2-round-1"),
            Ct);
        Assert.Equal(1, idempotentRetry.Gates.Single(g => g.Code == "G2").LatestRoundNumber);

        // Submitting again with a NEW Idempotency-Key while IN_REVIEW is rejected with 409 GATE_ALREADY_SUBMITTED
        var dupSubmitEx = await Assert.ThrowsAsync<ConflictException>(() => studentSvc.SubmitForReview(
            500, "G2",
            new SubmitReviewGateForReviewRequest("Bấm gửi nhầm lần 2", g2Submitted.ConcurrencyToken, "idem-g2-round-2"),
            Ct));
        Assert.Equal(WorkflowErrorCodes.GateAlreadySubmitted, dupSubmitEx.Code);

        // Reviewer NOW sees frozen v1 artifacts and can download v1
        var reviewerQueue = await reviewerSvc.AssignedReviews(1, 20, Ct);
        var assigned = Assert.Single(reviewerQueue.Items);
        Assert.Equal("IN_REVIEW", assigned.GateStatus);
        Assert.Equal(1, assigned.Requirements.Single(r => r.Code == "MAJOR_SE").LatestArtifact?.Version);
        var downloaded = await reviewerSvc.DownloadEvidence(500, "G2", 701, 1, Ct);
        Assert.Equal("se-v1.pdf", downloaded.FileName);

        // If a newer draft v2 is uploaded post-freeze, Reviewer stays pinned to frozen v1 and cannot download unpinned v2
        var seV2 = "%PDF-1.7\nSE v2"u8.ToArray();
        await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("701", "SE draft v2", 1, g2Submitted.ConcurrencyToken),
            new UploadContent("se-v2.pdf", "application/pdf", seV2.Length, new MemoryStream(seV2)),
            Ct);
        var reviewerQueueAfterV2 = await reviewerSvc.AssignedReviews(1, 20, Ct);
        Assert.Equal(1, Assert.Single(reviewerQueueAfterV2.Items).Requirements.Single(r => r.Code == "MAJOR_SE").LatestArtifact?.Version);
        await Assert.ThrowsAsync<ForbiddenException>(() => reviewerSvc.DownloadEvidence(500, "G2", 701, 2, Ct));

        // When gate moves to REVISION_REQUIRED, submitting Round 2 is allowed again
        var gateEntity = await db.ProjectGateInstances.SingleAsync(g => g.Id == 602, Ct);
        gateEntity.Status = "REVISION_REQUIRED";
        gateEntity.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(Ct);

        var round2 = await studentSvc.SubmitForReview(
            500, "G2",
            new SubmitReviewGateForReviewRequest("Nộp lại vòng 2 sau chỉnh sửa", gateEntity.ConcurrencyToken.ToString("N"), "idem-g2-round-2-rev"),
            Ct);
        var g2Round2 = round2.Gates.Single(g => g.Code == "G2");
        Assert.Equal("IN_REVIEW", g2Round2.Status);
        Assert.Equal(2, g2Round2.LatestRoundNumber);
        Assert.False(round2.Capabilities.CanSubmitPackage);
    }

    private static ReviewGateService CreateService(AipmsDbContext db, long actorId, IAuditTrail audit, IFileStorage storage) => new(
        db,
        new FixedUser(actorId),
        DirectTransactionProxy.Create(),
        audit,
        new FixedClock(),
        storage,
        null!,
        new SafeScanner(),
        null!,
        null!);

    private static AipmsDbContext SeedDb(out string g2Token)
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("ReviewGateSubmissionWorkflow_" + Guid.NewGuid().ToString("N"))
            .Options;
        var db = new AipmsDbContext(options);

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "Kỹ thuật phần mềm", IsActive = true, CreatedAt = Now, UpdatedAt = Now });

        db.Roles.AddRange(
            new M.Role { Id = 2, Code = "LECTURER", Name = "Lecturer", CreatedAt = Now },
            new M.Role { Id = 3, Code = "STUDENT", Name = "Student", CreatedAt = Now });

        db.Users.AddRange(
            new M.User { Id = 21, Email = "rev@fpt.edu.vn", FullName = "TS. Phản Biện", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "leader@fpt.edu.vn", FullName = "Trần Minh Quân", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = 21, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = Now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EX26", Name = "Thực thi", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = Now.AddDays(-10), EndAt = Now.AddDays(60), CreatedAt = Now, UpdatedAt = Now });

        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 401, TeamId = 400, UserId = 31, AcademicSemesterId = 1, IsLeader = true, JoinedAt = Now });

        db.Projects.Add(new M.Project
        {
            Id = 500, TeamId = 400, Code = "PRJ-G2", Title = "Đồ án kiểm thử quy trình nộp Gate",
            Description = "Desc", Status = "ACTIVE", CreatedBy = 31, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now
        });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });

        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 31, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });

        var g2Guid = Guid.NewGuid();
        g2Token = g2Guid.ToString("N");
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = 602, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G2", Sequence = 2,
            Title = "Review Gate 2", Objective = "MVP", Status = "PLANNED", ReviewEligibility = "READY",
            Required = true, WindowStart = Now.AddDays(-2), WindowEnd = Now.AddDays(5),
            SubmissionDueAt = Now.AddDays(3), ReviewWindowEndAt = Now.AddDays(4), RevisionDueAt = Now.AddDays(5),
            CreatedAt = Now, ConcurrencyToken = g2Guid,
            Requirements =
            [
                new ProjectGateRequirement { Id = 701, GateInstanceId = 602, Code = "MAJOR_SE", Title = "Báo cáo SE", Type = "FILE", Scope = "COMMON", Required = true, VerificationStatus = "PENDING" },
                new ProjectGateRequirement { Id = 702, GateInstanceId = 602, Code = "MAJOR_MKT", Title = "Báo cáo MKT", Type = "FILE", Scope = "COMMON", Required = true, VerificationStatus = "PENDING" },
            ]
        });

        db.GateReviewerAssignments.Add(new GateReviewerAssignment
        {
            Id = 801, GateInstanceId = 602, ReviewerId = 21, Scope = "COMMON",
            Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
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
        public IReadOnlyCollection<string> Roles => ["LECTURER", "STUDENT"];
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }

    private sealed class SafeScanner : IFileSecurityScanner
    {
        public string ProviderName => "TEST";
        public Task<FileScanResult> ScanAsync(Stream content, string fileName, string contentType, CancellationToken ct = default) =>
            Task.FromResult(FileScanResult.Safe("TEST"));
    }

    private sealed class MemoryStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> _blobs = new();
        public async Task WriteAsync(string key, Stream content, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            _blobs[key] = ms.ToArray();
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(_blobs[key], writable: false));
        public Task DeleteAsync(string key, CancellationToken ct = default) { _blobs.Remove(key); return Task.CompletedTask; }
    }

    private class DirectTransactionProxy : DispatchProxy
    {
        public static IProjectRepository Create() => DispatchProxy.Create<IProjectRepository, DirectTransactionProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IProjectRepository.InTransactionAsync) && args is [Delegate action, CancellationToken ct])
                return action.DynamicInvoke(ct);
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
