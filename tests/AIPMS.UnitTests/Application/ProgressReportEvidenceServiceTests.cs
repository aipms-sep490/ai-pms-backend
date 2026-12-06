using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.ProgressReports.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Application;

public sealed class ProgressReportEvidenceServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task GetEvidence_FlagsWeeklyWindowCandidates_AndBundlesMultipleFilesIntoOnePreviewableZip_WithReplaceSupport()
    {
        await using var db = SeedDb(out var storage);
        var audit = new FakeAudit();
        var clock = new FixedClock();
        var scanner = new SafeScanner();

        var studentSvc = new ProgressReportEvidenceService(
            db, storage, scanner, new FakeUser(1, ["STUDENT"]), new AllowAccess(), new PassGuard(), audit, clock);

        // 1. Discover candidates for week 2026-12-05 .. 2026-12-11
        var evidence = await studentSvc.GetEvidenceAsync(100, Ct);
        Assert.Equal(3, evidence.Candidates.Count);
        Assert.Equal(2, evidence.Candidates.Count(c => c.InReportWindow));
        Assert.Contains(evidence.Candidates, c => c.FileId == 501 && c.SourceType == "TASK" && c.InReportWindow);
        Assert.Contains(evidence.Candidates, c => c.FileId == 502 && c.SourceType == "VERSION" && c.InReportWindow);
        Assert.Contains(evidence.Candidates, c => c.FileId == 503 && c.SourceType == "MEETING" && !c.InReportWindow);
        // Existing manually uploaded PDF on the report is shown in AttachedFiles
        Assert.Single(evidence.AttachedFiles, f => f.Id == 599 && f.FileName == "manual-extra.pdf");

        // 2. Bundle the 2 in-window files into 1 single ZIP attached to the report
        var bundled = await studentSvc.BundleEvidenceAsync(
            100,
            new BundleProgressReportEvidenceRequest([501, 502], IncludeReportSummary: true, ReplacePreviousBundles: true),
            Ct);

        Assert.Equal(2, bundled.IncludedFileCount);
        Assert.Equal(0, bundled.ReplacedPreviousCount);
        Assert.Empty(bundled.Warnings);
        Assert.Equal("MinhChung_BaoCao_20261205_20261211.zip", bundled.BundleFile.FileName);
        Assert.Equal("application/zip", bundled.BundleFile.ContentType);
        Assert.Equal("REPORT", bundled.BundleFile.ParentType);
        Assert.Equal(100, bundled.BundleFile.ParentId);
        Assert.True(bundled.BundleFile.CanDelete);
        Assert.Single(audit.Entries, e => e.Action == "PROGRESS_REPORT_EVIDENCE_BUNDLED");

        // Verify the stored ZIP contains manifest + categorized files and previews via OfficePreviewService
        var storedEntity = await db.Files.SingleAsync(f => f.Id == bundled.BundleFile.Id, Ct);
        await using (var zipStream = await storage.OpenReadAsync(storedEntity.StoragePath, Ct))
        {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var names = archive.Entries.Select(e => e.FullName).OrderBy(x => x).ToArray();
            Assert.Contains("00_MucLuc_BaoCao_Tuan.txt", names);
            Assert.Contains("01_CongViec/user-report.pdf", names);
            Assert.Contains("02_HangMucBanGiao/srs-g1.pdf", names);

            using var reader = new StreamReader(archive.GetEntry("00_MucLuc_BaoCao_Tuan.txt")!.Open(), Encoding.UTF8);
            var manifest = await reader.ReadToEndAsync(Ct);
            Assert.Contains("Hoàn thành 3 công việc tuần G1", manifest);
            Assert.Contains("user-report.pdf", manifest);
            Assert.Contains("srs-g1.pdf", manifest);

            zipStream.Position = 0;
            var preview = new OfficePreviewService().Preview(bundled.BundleFile.FileName, zipStream, storedEntity.FileSizeBytes);
            Assert.Equal("ZIP_TREE", preview.Kind);
        }

        // 3. Re-bundling replaces the old auto-generated ZIP while keeping the manually uploaded PDF intact
        var rebundled = await studentSvc.BundleEvidenceAsync(
            100,
            new BundleProgressReportEvidenceRequest([501, 502, 503], IncludeReportSummary: true, ReplacePreviousBundles: true),
            Ct);

        Assert.Equal(3, rebundled.IncludedFileCount);
        Assert.Equal(1, rebundled.ReplacedPreviousCount);
        var reportFiles = await db.Files.Where(f => f.ProgressReportId == 100).ToListAsync(Ct);
        Assert.Equal(2, reportFiles.Count);
        Assert.Contains(reportFiles, f => f.Id == 599 && f.OriginalFileName == "manual-extra.pdf");
        Assert.Contains(reportFiles, f => f.Id == rebundled.BundleFile.Id);
        Assert.DoesNotContain(reportFiles, f => f.Id == bundled.BundleFile.Id);
    }

    [Fact]
    public async Task BundleEvidence_BlocksSubmittedReport_AndAllowsSupervisorReadOnlyAccess()
    {
        await using var db = SeedDb(out var storage);
        var report = await db.ProgressReports.SingleAsync(r => r.Id == 100, Ct);
        report.Status = "SUBMITTED";
        await db.SaveChangesAsync(Ct);

        var studentSvc = new ProgressReportEvidenceService(
            db, storage, new SafeScanner(), new FakeUser(1, ["STUDENT"]), new AllowAccess(), new PassGuard(), new FakeAudit(), new FixedClock());
        var ex = await Assert.ThrowsAsync<ConflictException>(() =>
            studentSvc.BundleEvidenceAsync(100, new BundleProgressReportEvidenceRequest([501]), Ct));
        Assert.Equal(WorkflowErrorCodes.ReportNotEditable, ex.Code);

        var supervisorSvc = new ProgressReportEvidenceService(
            db, storage, new SafeScanner(), new FakeUser(99, ["LECTURER"]), new AllowAccess(), new PassGuard(), new FakeAudit(), new FixedClock());
        var supView = await supervisorSvc.GetEvidenceAsync(100, Ct);
        Assert.Empty(supView.Candidates);
        var attached = Assert.Single(supView.AttachedFiles);
        Assert.False(attached.CanDelete);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            supervisorSvc.BundleEvidenceAsync(100, new BundleProgressReportEvidenceRequest([501]), Ct));
    }

    [Fact]
    public async Task GetEvidence_And_Bundle_IncludesPostMeetingNotesAndAiMinutes_AndAutoAttachesOnSubmit()
    {
        await using var db = SeedDb(out var storage);
        var now = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

        // Meeting 51: SCHEDULED meeting in report window with saved MeetingNotes (0 uploaded dbo.files)
        db.Meetings.Add(new M.Meeting
        {
            Id = 51,
            ProjectId = 10,
            Title = "Họp nhóm đồ án TripMate AI",
            Agenda = "Kiểm tra tiến độ tuần G1",
            MeetingNotes = "BIÊN BẢN CUỘC HỌP\n1. Đã thống nhất phạm vi hệ thống.\n2. Chốt nộp G1 trước thứ 6.",
            Status = "SCHEDULED",
            StartAt = new DateTime(2026, 12, 6, 7, 47, 0, DateTimeKind.Utc),
            EndAt = new DateTime(2026, 12, 6, 9, 46, 0, DateTimeKind.Utc),
            CreatedBy = 1,
            CreatedAt = now,
            UpdatedAt = new DateTime(2026, 12, 6, 7, 56, 0, DateTimeKind.Utc),
            ConcurrencyToken = Guid.NewGuid()
        });

        // Meeting 52: COMPLETED meeting in report window with ONLY AI FULL_MINUTES (no MeetingNotes saved yet)
        db.Meetings.Add(new M.Meeting
        {
            Id = 52,
            ProjectId = 10,
            Title = "Họp kỹ thuật kiến trúc API",
            Status = "COMPLETED",
            StartAt = new DateTime(2026, 12, 7, 2, 0, 0, DateTimeKind.Utc),
            CreatedBy = 1,
            CreatedAt = now,
            UpdatedAt = new DateTime(2026, 12, 7, 3, 0, 0, DateTimeKind.Utc),
            ConcurrencyToken = Guid.NewGuid()
        });
        db.MeetingAiInsights.Add(new AIPMS.Infrastructure.Persistence.Models.MeetingAiInsight
        {
            Id = 701,
            MeetingId = 52,
            InsightType = "FULL_MINUTES",
            Status = "COMPLETED",
            SummaryText = "Thống nhất tách dịch vụ chấm điểm và API báo cáo.",
            PayloadJson = "{\"executiveSummary\":\"Thống nhất tách dịch vụ chấm điểm và API báo cáo.\",\"formattedMinutes\":\"1. Tóm tắt\\nThống nhất tách dịch vụ chấm điểm và API báo cáo.\"}",
            CreatedBy = 1,
            CreatedAt = new DateTime(2026, 12, 7, 3, 5, 0, DateTimeKind.Utc)
        });

        // Meeting 53: Future meeting AFTER report submission (must NOT leak into submitted report)
        db.Meetings.Add(new M.Meeting
        {
            Id = 53,
            ProjectId = 10,
            Title = "Họp sau khi đã nộp báo cáo",
            MeetingNotes = "Nội dung họp diễn ra sau khi báo cáo đã nộp.",
            Status = "COMPLETED",
            StartAt = new DateTime(2026, 12, 10, 7, 0, 0, DateTimeKind.Utc),
            CreatedBy = 1,
            CreatedAt = new DateTime(2026, 12, 10, 7, 0, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            ConcurrencyToken = Guid.NewGuid()
        });

        await db.SaveChangesAsync(Ct);

        var audit = new FakeAudit();
        var clock = new FixedClock(); // 2026-12-08 09:00 UTC
        var scanner = new SafeScanner();
        var studentSvc = new ProgressReportEvidenceService(
            db, storage, scanner, new FakeUser(1, ["STUDENT"]), new AllowAccess(), new PassGuard(), audit, clock);

        // 1. Draft student discovers BOTH saved MeetingNotes and AI-only meeting minutes
        var evidence = await studentSvc.GetEvidenceAsync(100, Ct);
        Assert.NotNull(evidence.MeetingMinutes);
        var mtg51 = Assert.Single(evidence.MeetingMinutes!, m => m.MeetingId == 51);
        Assert.True(mtg51.InReportWindow);
        Assert.Equal("Biên bản cuộc họp", mtg51.SourceLabel);
        Assert.Contains("Đã thống nhất phạm vi hệ thống", mtg51.FullMinutesText);
        Assert.EndsWith("_M51.txt", mtg51.SuggestedFileName);
        Assert.False(mtg51.IncludedInBundle);

        var mtg52 = Assert.Single(evidence.MeetingMinutes!, m => m.MeetingId == 52);
        Assert.True(mtg52.InReportWindow);
        Assert.Equal("Biên bản AI sau cuộc họp", mtg52.SourceLabel);
        Assert.Contains("Thống nhất tách dịch vụ chấm điểm", mtg52.FullMinutesText);

        // 2. Student bundles ONLY meeting 51 (with empty FileIds!) -> succeeds & puts file in 03_CuocHop/
        var onlyMinutesBundle = await studentSvc.BundleEvidenceAsync(
            100,
            new BundleProgressReportEvidenceRequest([], IncludeReportSummary: true, ReplacePreviousBundles: true, MeetingIds: [51]),
            Ct);
        Assert.Equal(1, onlyMinutesBundle.IncludedFileCount);

        var bundleEntity = await db.Files.SingleAsync(f => f.Id == onlyMinutesBundle.BundleFile.Id, Ct);
        await using (var zipStream = await storage.OpenReadAsync(bundleEntity.StoragePath, Ct))
        {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var minutesEntry = archive.Entries.Single(e => e.FullName.StartsWith("03_CuocHop/BienBan_") && e.FullName.EndsWith("_M51.txt"));
            using var reader = new StreamReader(minutesEntry.Open(), Encoding.UTF8);
            var text = await reader.ReadToEndAsync(Ct);
            Assert.Contains("Họp nhóm đồ án TripMate AI", text);
            Assert.Contains("Đã thống nhất phạm vi hệ thống", text);

            using var manifestReader = new StreamReader(archive.GetEntry("00_MucLuc_BaoCao_Tuan.txt")!.Open(), Encoding.UTF8);
            var manifest = await manifestReader.ReadToEndAsync(Ct);
            Assert.Contains("3. TÓM TẮT BIÊN BẢN CUỘC HỌP TRONG GÓI", manifest);
            Assert.Contains("Họp nhóm đồ án TripMate AI", manifest);
        }

        // 3. Re-reading evidence marks meeting 51 as IncludedInBundle = true and meeting 52 as false
        var afterBundle = await studentSvc.GetEvidenceAsync(100, Ct);
        Assert.True(afterBundle.MeetingMinutes!.Single(m => m.MeetingId == 51).IncludedInBundle);
        Assert.False(afterBundle.MeetingMinutes!.Single(m => m.MeetingId == 52).IncludedInBundle);

        // 4. Report is submitted at 2026-12-08 09:00 UTC -> AutoAttach attaches ONLY missing in-period meeting 52 (not 51, not future 53!)
        var report = await db.ProgressReports.SingleAsync(r => r.Id == 100, Ct);
        report.Status = "SUBMITTED";
        report.SubmittedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(Ct);

        var addedCount = await studentSvc.AutoAttachPeriodMeetingMinutesOnSubmitAsync(100, 1, Ct);
        Assert.Equal(1, addedCount);

        var autoZip = await db.Files.SingleAsync(f => f.ProgressReportId == 100 && f.OriginalFileName.StartsWith("BienBanCuocHop_BaoCao_"), Ct);
        await using (var autoStream = await storage.OpenReadAsync(autoZip.StoragePath, Ct))
        {
            using var autoArchive = new ZipArchive(autoStream, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Contains(autoArchive.Entries, e => e.FullName.EndsWith("_M52.txt"));
            Assert.DoesNotContain(autoArchive.Entries, e => e.FullName.EndsWith("_M51.txt"));
            Assert.DoesNotContain(autoArchive.Entries, e => e.FullName.EndsWith("_M53.txt"));
        }

        // Running auto-attach a second time is idempotent (0 new files)
        Assert.Equal(0, await studentSvc.AutoAttachPeriodMeetingMinutesOnSubmitAsync(100, 1, Ct));

        // 5. Primary supervisor viewing submitted report sees meetings 51 & 52 (both IncludedInBundle = true), NOT future meeting 53
        var supervisorSvc = new ProgressReportEvidenceService(
            db, storage, scanner, new FakeUser(99, ["LECTURER"]), new AllowAccess(), new PassGuard(), audit, clock);
        var supView = await supervisorSvc.GetEvidenceAsync(100, Ct);
        Assert.NotNull(supView.MeetingMinutes);
        Assert.Equal(2, supView.MeetingMinutes!.Count);
        Assert.Contains(supView.MeetingMinutes!, m => m.MeetingId == 51 && m.IncludedInBundle);
        Assert.Contains(supView.MeetingMinutes!, m => m.MeetingId == 52 && m.IncludedInBundle);
        Assert.DoesNotContain(supView.MeetingMinutes!, m => m.MeetingId == 53);
    }

    private static AipmsDbContext SeedDb(out MemoryStorage storage)
    {
        storage = new MemoryStorage();
        var db = new AipmsDbContext(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var now = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

        db.Users.AddRange(
            new M.User { Id = 1, Email = "sv@test.local", FullName = "Nguyễn Khải", PasswordHash = "x", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now },
            new M.User { Id = 99, Email = "gv@test.local", FullName = "ThS. Trần Mai", PasswordHash = "x", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now });
        db.Teams.Add(new M.Team { Id = 1, AcademicSemesterId = 1, Code = "SE27", Name = "SE27", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now });
        db.TeamMembers.Add(new M.TeamMember { Id = 1, TeamId = 1, AcademicSemesterId = 1, UserId = 1, IsLeader = false, JoinedAt = now, CreatedAt = now, UpdatedAt = now });
        db.Projects.Add(new M.Project { Id = 10, TeamId = 1, Code = "PRJ-SE27", Title = "AI Recommender ITxMKT", Status = "ACTIVE", CreatedBy = 1, CreatedAt = now, UpdatedAt = now, RegisteredAt = now, RowVersion = [1] });
        db.Milestones.Add(new M.Milestone { Id = 20, ProjectId = 10, Title = "Mốc G1", Status = "IN_PROGRESS", SortOrder = 1, CreatedBy = 1, CreatedAt = now, UpdatedAt = now, ConcurrencyToken = Guid.NewGuid() });
        db.Tasks.Add(new M.Task { Id = 30, MilestoneId = 20, Title = "Làm báo cáo người dùng (User Report)", Status = "DONE", CompletedAt = new DateTime(2026, 12, 6, 4, 0, 0, DateTimeKind.Utc), CreatedBy = 1, CreatedAt = now, UpdatedAt = now, ConcurrencyToken = Guid.NewGuid() });
        db.Deliverables.Add(new M.Deliverable { Id = 40, ProjectId = 10, MilestoneId = 20, Title = "Hồ sơ SRS G1", Status = "SUBMITTED", EvidenceScope = "COMMON", CreatedBy = 1, CreatedAt = now, UpdatedAt = now });
        db.DeliverableVersions.Add(new M.DeliverableVersion { Id = 41, DeliverableId = 40, VersionNumber = 1, SubmittedBy = 1, Status = "SUBMITTED", SubmittedAt = new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc), CreatedAt = now, UpdatedAt = now });
        db.Meetings.Add(new M.Meeting { Id = 50, ProjectId = 10, Title = "Họp khởi động kỳ trước", Status = "COMPLETED", StartAt = new DateTime(2026, 11, 20, 5, 0, 0, DateTimeKind.Utc), CreatedBy = 1, CreatedAt = now, UpdatedAt = now, ConcurrencyToken = Guid.NewGuid() });
        db.ProgressReports.Add(new M.ProgressReport
        {
            Id = 100, ProjectId = 10, SubmittedBy = 1, ReportType = "WEEKLY",
            PeriodStart = new DateOnly(2026, 12, 5), PeriodEnd = new DateOnly(2026, 12, 11),
            Summary = "Hoàn thành 3 công việc tuần G1",
            CompletedWork = "- Làm User Report\n- Nộp hồ sơ SRS G1",
            InProgressWork = "- Khảo sát người dùng",
            Status = "DRAFT", CreatedAt = now, UpdatedAt = now, ConcurrencyToken = Guid.NewGuid()
        });

        var samplePdf = "%PDF-1.4\n%Sample PDF content for unit testing\n%%EOF"u8.ToArray();
        storage.Put("key_task_501", samplePdf);
        storage.Put("key_del_502", samplePdf);
        storage.Put("key_mtg_503", samplePdf);
        storage.Put("key_manual_599", samplePdf);

        db.Files.AddRange(
            new M.File { Id = 501, UploadedBy = 1, TaskId = 30, OriginalFileName = "user-report.pdf", StoredFileName = "key_task_501", StoragePath = "key_task_501", MimeType = "application/pdf", FileSizeBytes = samplePdf.Length, ScanStatus = "READY", CreatedAt = new DateTime(2026, 12, 6, 4, 0, 0, DateTimeKind.Utc), UpdatedAt = now },
            new M.File { Id = 502, UploadedBy = 1, DeliverableVersionId = 41, OriginalFileName = "srs-g1.pdf", StoredFileName = "key_del_502", StoragePath = "key_del_502", MimeType = "application/pdf", FileSizeBytes = samplePdf.Length, ScanStatus = "READY", CreatedAt = new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc), UpdatedAt = now },
            new M.File { Id = 503, UploadedBy = 1, MeetingId = 50, OriginalFileName = "bien-ban-cu.pdf", StoredFileName = "key_mtg_503", StoragePath = "key_mtg_503", MimeType = "application/pdf", FileSizeBytes = samplePdf.Length, ScanStatus = "READY", CreatedAt = new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc), UpdatedAt = now },
            new M.File { Id = 599, UploadedBy = 1, ProgressReportId = 100, OriginalFileName = "manual-extra.pdf", StoredFileName = "key_manual_599", StoragePath = "key_manual_599", MimeType = "application/pdf", FileSizeBytes = samplePdf.Length, ScanStatus = "READY", CreatedAt = now, UpdatedAt = now });

        db.SaveChanges();
        return db;
    }

    private sealed class MemoryStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
        public void Put(string key, byte[] bytes) => _blobs[key] = bytes;
        public async Task WriteAsync(string key, Stream content, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            _blobs[key] = ms.ToArray();
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct)
        {
            if (!_blobs.TryGetValue(key, out var bytes)) throw new FileNotFoundException("Not found", key);
            return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }
        public Task DeleteAsync(string key, CancellationToken ct) { _blobs.Remove(key); return Task.CompletedTask; }
    }

    private sealed class SafeScanner : IFileSecurityScanner
    {
        public string ProviderName => "TEST";
        public Task<FileScanResult> ScanAsync(Stream content, string fileName, string contentType, CancellationToken ct = default) =>
            Task.FromResult(FileScanResult.Safe("TEST", "OK"));
    }

    private sealed class FakeUser(long id, string[] roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => null;
        public string? FullName => null;
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class AllowAccess : IProjectAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class PassGuard : IProjectExecutionGuard
    {
        public Task MustBeActiveAsync(long projectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MustBeActiveForMilestoneAsync(long milestoneId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MustBeActiveForTaskAsync(long taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    }
}
