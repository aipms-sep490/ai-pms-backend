using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Services;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.ProgressReports.Abstractions;
using AIPMS.Application.Features.ProgressReports.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class ProgressReportEvidenceService(
    AipmsDbContext db,
    IFileStorage storage,
    IFileSecurityScanner scanner,
    ICurrentUser currentUser,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    IAuditTrail audit,
    TimeProvider clock,
    ILogger<ProgressReportEvidenceService>? logger = null) : IProgressReportEvidenceService
{
    private const int MaxCandidateCount = 100;
    private const int MaxMeetingMinutesCount = 50;
    private const int MaxFilesPerBundle = 50;
    private const long MaxBundleUncompressedBytes = 100L * 1024 * 1024;
    private const string BundlePrefix = "MinhChung_BaoCao_";
    private const string MeetingMinutesBundlePrefix = "BienBanCuocHop_BaoCao_";
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private static readonly Regex BundledMeetingMarkerRegex = new(
        @"(?:^|/)03_CuocHop/[^/]*_M(?<id>\d+)\.txt$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<ProgressReportEvidenceCandidatesResponse> GetEvidenceAsync(long reportId, CancellationToken ct = default)
    {
        var actorId = RequireActorId();
        var report = await db.ProgressReports.AsNoTracking()
            .Include(r => r.Project)
            .SingleOrDefaultAsync(r => r.Id == reportId, ct)
            ?? throw new NotFoundException("ProgressReport", reportId);

        if (!await projectAccess.CanAccessAsync(actorId, report.ProjectId, ct))
            throw new ForbiddenException("You cannot access this project's progress reports.");

        var member = await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == report.Project.TeamId && m.UserId == actorId && m.LeftAt == null)
            .Select(m => new { m.UserId, m.IsLeader })
            .FirstOrDefaultAsync(ct);

        var isActiveStudent = member is not null && currentUser.Roles.Contains(AppRoles.Student);
        var isLeader = member?.IsLeader == true;
        var projectIsActive = string.Equals(report.Project.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase);

        var attachedRows = await db.Files.AsNoTracking()
            .Where(f => f.ProgressReportId == report.Id)
            .OrderByDescending(f => f.CreatedAt)
            .ThenByDescending(f => f.Id)
            .Select(f => new
            {
                f.Id,
                f.OriginalFileName,
                f.MimeType,
                f.FileSizeBytes,
                f.StoragePath,
                f.ChecksumSha256,
                f.UploadedBy,
                UploadedByName = f.UploadedByNavigation.FullName,
                f.CreatedAt,
                f.ScanStatus,
                f.ScanDetails
            })
            .ToListAsync(ct);

        var attachedFiles = attachedRows.Select(f => new ProjectFileDto(
            f.Id,
            "REPORT",
            report.Id,
            f.OriginalFileName,
            f.MimeType ?? "application/octet-stream",
            f.FileSizeBytes,
            f.ChecksumSha256 ?? string.Empty,
            f.UploadedBy,
            DateTime.SpecifyKind(f.CreatedAt, DateTimeKind.Utc),
            f.UploadedByName,
            f.ScanStatus ?? FileScanStatuses.Ready,
            f.ScanDetails)
        {
            CanDelete = projectIsActive
                && string.Equals(report.Status, "DRAFT", StringComparison.OrdinalIgnoreCase)
                && isActiveStudent
                && (f.UploadedBy == actorId || isLeader)
        }).ToArray();

        var (windowStartUtc, windowEndUtc) = GetReportWindowUtc(report.PeriodStart, report.PeriodEnd);
        var bundledMeetingIds = await DetectBundledMeetingIdsAsync(
            attachedRows.Select(f => (f.OriginalFileName, f.MimeType, f.StoragePath)),
            ct);

        var allMinutes = await LoadEligibleMeetingMinutesAsync(
            report.ProjectId,
            windowStartUtc,
            windowEndUtc,
            meetingIdsFilter: null,
            ct);

        var isDraftEditableByStudent = string.Equals(report.Status, "DRAFT", StringComparison.OrdinalIgnoreCase) && isActiveStudent;

        if (!isDraftEditableByStudent)
        {
            var visibleMinutes = allMinutes
                .Where(m => IsVisibleForReadOnlyReport(m, report, bundledMeetingIds))
                .OrderByDescending(m => bundledMeetingIds.Contains(m.MeetingId))
                .ThenByDescending(m => m.StartAt)
                .ThenByDescending(m => m.MeetingId)
                .Take(MaxMeetingMinutesCount)
                .Select(m => ToMeetingMinutesDto(m, bundledMeetingIds.Contains(m.MeetingId)))
                .ToArray();

            return new ProgressReportEvidenceCandidatesResponse(
                report.Id,
                report.ProjectId,
                report.PeriodStart,
                report.PeriodEnd,
                Array.Empty<ProgressReportEvidenceCandidateDto>(),
                attachedFiles,
                visibleMinutes);
        }

        var studentMajorId = await ResolveStudentMajorIdAsync(report.ProjectId, actorId, ct);

        var candidates = await LoadEligibleCandidatesAsync(
            report.ProjectId,
            actorId,
            studentMajorId,
            currentUser.Roles.Contains(AppRoles.Admin),
            windowStartUtc,
            windowEndUtc,
            fileIdsFilter: null,
            ct);

        var candidateDtos = candidates
            .OrderByDescending(c => c.InReportWindow)
            .ThenByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.FileId)
            .Take(MaxCandidateCount)
            .Select(c => new ProgressReportEvidenceCandidateDto(
                c.FileId,
                c.FileName,
                c.ContentType,
                c.SizeBytes,
                c.SourceType,
                c.SourceId,
                c.SourceTitle,
                c.SourceStatus,
                c.UploadedByName,
                DateTime.SpecifyKind(c.CreatedAt, DateTimeKind.Utc),
                c.InReportWindow))
            .ToArray();

        var meetingMinutesDtos = allMinutes
            .OrderByDescending(m => m.InReportWindow)
            .ThenByDescending(m => m.StartAt)
            .ThenByDescending(m => m.MeetingId)
            .Take(MaxMeetingMinutesCount)
            .Select(m => ToMeetingMinutesDto(m, bundledMeetingIds.Contains(m.MeetingId)))
            .ToArray();

        return new ProgressReportEvidenceCandidatesResponse(
            report.Id,
            report.ProjectId,
            report.PeriodStart,
            report.PeriodEnd,
            candidateDtos,
            attachedFiles,
            meetingMinutesDtos);
    }

    public async Task<BundleProgressReportEvidenceResultDto> BundleEvidenceAsync(
        long reportId,
        BundleProgressReportEvidenceRequest request,
        CancellationToken ct = default)
    {
        var actorId = RequireActorId();
        if (request is null)
            throw new ArgumentException("Thiếu yêu cầu gom minh chứng.");

        var requestedIds = (request.FileIds ?? [])
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        var requestedMeetingIds = (request.MeetingIds ?? [])
            .Where(id => id > 0)
            .Distinct()
            .ToArray();

        if (requestedIds.Length == 0 && requestedMeetingIds.Length == 0)
            throw new ArgumentException("Vui lòng chọn ít nhất 1 tệp minh chứng hoặc biên bản cuộc họp để gom thành gói.");
        if (requestedIds.Length + requestedMeetingIds.Length > MaxFilesPerBundle)
            throw new ArgumentException($"Mỗi gói minh chứng chỉ hỗ trợ tối đa {MaxFilesPerBundle} mục.");

        var report = await db.ProgressReports.AsNoTracking()
            .Include(r => r.Project)
            .Include(r => r.SubmittedByNavigation)
            .SingleOrDefaultAsync(r => r.Id == reportId, ct)
            ?? throw new NotFoundException("ProgressReport", reportId);

        await executionGuard.MustBeActiveAsync(report.ProjectId, ct);

        if (!await projectAccess.CanAccessAsync(actorId, report.ProjectId, ct))
            throw new ForbiddenException("You cannot access this project's progress reports.");

        var member = await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == report.Project.TeamId && m.UserId == actorId && m.LeftAt == null)
            .Select(m => new { m.UserId, m.IsLeader })
            .FirstOrDefaultAsync(ct);

        if (member is null || !currentUser.Roles.Contains(AppRoles.Student))
            throw new ForbiddenException("Chỉ thành viên sinh viên đang tham gia đồ án được gom minh chứng cho bản nháp báo cáo.");

        if (!string.Equals(report.Status, "DRAFT", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException(
                "Báo cáo đã được nộp hoặc nhận xét nên không thể thay đổi tệp minh chứng đính kèm.",
                WorkflowErrorCodes.ReportNotEditable);

        var studentMajorId = await ResolveStudentMajorIdAsync(report.ProjectId, actorId, ct);
        var (windowStartUtc, windowEndUtc) = GetReportWindowUtc(report.PeriodStart, report.PeriodEnd);

        CandidateRecord[] orderedSources = [];
        if (requestedIds.Length > 0)
        {
            var eligible = await LoadEligibleCandidatesAsync(
                report.ProjectId,
                actorId,
                studentMajorId,
                currentUser.Roles.Contains(AppRoles.Admin),
                windowStartUtc,
                windowEndUtc,
                requestedIds,
                ct);

            if (eligible.Count != requestedIds.Length)
                throw new ConflictException("Một hoặc nhiều tệp minh chứng không thuộc đồ án, chưa sẵn sàng hoặc nằm ngoài phạm vi truy cập của bạn.");

            orderedSources = requestedIds
                .Select(id => eligible.Single(e => e.FileId == id))
                .ToArray();
        }

        MeetingMinutesRecord[] orderedMeetings = [];
        if (requestedMeetingIds.Length > 0)
        {
            var eligibleMeetings = await LoadEligibleMeetingMinutesAsync(
                report.ProjectId,
                windowStartUtc,
                windowEndUtc,
                requestedMeetingIds,
                ct);

            if (eligibleMeetings.Count != requestedMeetingIds.Length)
                throw new ConflictException("Một hoặc nhiều biên bản cuộc họp không thuộc đồ án hoặc chưa có nội dung biên bản.");

            orderedMeetings = requestedMeetingIds
                .Select(id => eligibleMeetings.Single(m => m.MeetingId == id))
                .ToArray();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var actorName = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct) ?? "Sinh viên";

        var bundleFileName = BuildBundleFileName(report.PeriodStart, report.PeriodEnd, request.BundleFileName);
        var warnings = new List<string>();
        var includedSources = new List<(CandidateRecord Source, string ArchivePath)>();
        var includedMeetings = new List<(MeetingMinutesRecord Minutes, string ArchivePath)>();
        var tempZipPath = Path.Combine(Path.GetTempPath(), $"aipms-report-bundle-{Guid.NewGuid():N}.zip");
        string? newStorageKey = null;

        try
        {
            long totalSourceBytes = 0;
            var usedEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await using (var fs = new FileStream(tempZipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
                {
                    foreach (var src in orderedSources)
                    {
                        Stream? sourceStream = null;
                        try
                        {
                            sourceStream = await storage.OpenReadAsync(src.StoragePath, ct);
                        }
                        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            warnings.Add($"Đã bỏ qua \"{src.FileName}\" vì tệp gốc không còn trên kho lưu trữ.");
                            continue;
                        }

                        await using (sourceStream)
                        {
                            var folder = src.SourceType switch
                            {
                                "TASK" => "01_CongViec",
                                "VERSION" => "02_HangMucBanGiao",
                                "MEETING" => "03_CuocHop",
                                _ => "04_Khac"
                            };
                            var entryPath = DeduplicateEntryPath(folder, SanitizeArchiveFileName(src.FileName), usedEntryPaths);
                            var entry = archive.CreateEntry(entryPath, CompressionLevel.Fastest);
                            await using var entryStream = entry.Open();

                            var buffer = new byte[81920];
                            int read;
                            while ((read = await sourceStream.ReadAsync(buffer, ct)) > 0)
                            {
                                totalSourceBytes += read;
                                if (totalSourceBytes > MaxBundleUncompressedBytes)
                                    throw new PayloadTooLargeException(MaxBundleUncompressedBytes, "Tổng dung lượng các minh chứng được chọn vượt giới hạn 100 MiB.");
                                await entryStream.WriteAsync(buffer.AsMemory(0, read), ct);
                            }

                            includedSources.Add((src, entryPath));
                        }
                    }

                    foreach (var meeting in orderedMeetings)
                    {
                        var bytes = Utf8Bom.GetBytes(meeting.FullMinutesText);
                        totalSourceBytes += bytes.Length;
                        if (totalSourceBytes > MaxBundleUncompressedBytes)
                            throw new PayloadTooLargeException(MaxBundleUncompressedBytes, "Tổng dung lượng các minh chứng được chọn vượt giới hạn 100 MiB.");

                        var entryPath = DeduplicateEntryPath("03_CuocHop", SanitizeArchiveFileName(meeting.SuggestedFileName), usedEntryPaths);
                        var entry = archive.CreateEntry(entryPath, CompressionLevel.Fastest);
                        await using var entryStream = entry.Open();
                        await entryStream.WriteAsync(bytes, ct);
                        includedMeetings.Add((meeting, entryPath));
                    }

                    if (includedSources.Count == 0 && includedMeetings.Count == 0)
                        throw new ConflictException("Không đọc được nội dung của các tệp minh chứng đã chọn trên kho lưu trữ.");

                    if (request.IncludeReportSummary)
                    {
                        var manifestEntry = archive.CreateEntry("00_MucLuc_BaoCao_Tuan.txt", CompressionLevel.Fastest);
                        await using var manifestStream = manifestEntry.Open();
                        var manifestText = BuildManifestText(report, actorName, now, includedSources, includedMeetings, warnings);
                        var manifestBytes = Utf8Bom.GetBytes(manifestText);
                        await manifestStream.WriteAsync(manifestBytes, ct);
                    }
                }

                fs.Position = 0;
                var validated = await ProjectFileUploadValidator.ValidateAsync(fs, bundleFileName, "application/zip", fs.Length, ct);

                fs.Position = 0;
                var scan = await scanner.ScanAsync(fs, validated.FileName, validated.ContentType, ct);
                if (!scan.IsSafe)
                {
                    await audit.RecordAsync(new AuditEntry(actorId, "FILE_SCAN_QUARANTINED", "FILE", null,
                        new Dictionary<string, object?>
                        {
                            ["flow"] = "PROGRESS_REPORT_BUNDLE",
                            ["provider"] = scan.Provider,
                            ["reason"] = scan.Details,
                            ["fileName"] = validated.FileName,
                            ["verdict"] = "QUARANTINED"
                        }, Outcome: "DENIED"), ct);
                    throw new AIPMS.Domain.Exceptions.DomainException(
                        scan.Details ?? "Gói tệp không vượt qua kiểm tra bảo mật.",
                        WorkflowErrorCodes.FileQuarantined);
                }

                newStorageKey = Guid.NewGuid().ToString("N");
                fs.Position = 0;
                await storage.WriteAsync(newStorageKey, fs, ct);

                var replacedKeys = new List<string>();
                var replacedCount = 0;
                M.File createdRow;

                var useTx = db.Database.IsRelational();
                await using var tx = useTx ? await db.Database.BeginTransactionAsync(ct) : null;
                try
                {
                    var latestReport = await db.ProgressReports
                        .Where(r => r.Id == report.Id)
                        .Select(r => new { r.Id, r.Status, ProjectStatus = r.Project.Status })
                        .SingleOrDefaultAsync(ct)
                        ?? throw new NotFoundException("ProgressReport", report.Id);

                    if (!string.Equals(latestReport.ProjectStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                        throw new ConflictException("Project mutations require ACTIVE status.", WorkflowErrorCodes.ProjectNotActive);
                    if (!string.Equals(latestReport.Status, "DRAFT", StringComparison.OrdinalIgnoreCase))
                        throw new ConflictException("Báo cáo đã được nộp nên không thể đính kèm thêm gói minh chứng.", WorkflowErrorCodes.ReportNotEditable);

                    createdRow = new M.File
                    {
                        UploadedBy = actorId,
                        ProgressReportId = report.Id,
                        OriginalFileName = validated.FileName,
                        StoredFileName = newStorageKey,
                        StoragePath = newStorageKey,
                        MimeType = validated.ContentType,
                        FileSizeBytes = validated.Length,
                        ChecksumSha256 = validated.Sha256,
                        ScanStatus = FileScanStatuses.Ready,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    db.Files.Add(createdRow);
                    await db.SaveChangesAsync(ct);

                    if (request.ReplacePreviousBundles)
                    {
                        var existingReportFiles = await db.Files
                            .Where(f => f.ProgressReportId == report.Id && f.Id != createdRow.Id)
                            .ToListAsync(ct);

                        var previousBundles = existingReportFiles
                            .Where(f => IsGeneratedBundleFile(f.OriginalFileName, f.MimeType))
                            .ToList();

                        foreach (var oldBundle in previousBundles)
                        {
                            var lockedInLedger = await db.Set<M.ProjectEvidence>().AnyAsync(e => e.FileId == oldBundle.Id, ct);
                            var lockedInCold = await db.Set<ColdSubmissionFile>().AnyAsync(c => c.FileId == oldBundle.Id, ct);
                            if (lockedInLedger || lockedInCold) continue;
                            replacedKeys.Add(oldBundle.StoragePath);
                            db.Files.Remove(oldBundle);
                            replacedCount++;
                        }

                        if (replacedCount > 0)
                            await db.SaveChangesAsync(ct);
                    }

                    await audit.RecordAsync(new AuditEntry(
                        actorId,
                        "PROGRESS_REPORT_EVIDENCE_BUNDLED",
                        "PROGRESS_REPORT",
                        report.Id,
                        new Dictionary<string, object?>
                        {
                            ["projectId"] = report.ProjectId,
                            ["bundleFileId"] = createdRow.Id,
                            ["bundleFileName"] = createdRow.OriginalFileName,
                            ["includedFileIds"] = includedSources.Select(x => x.Source.FileId).ToArray(),
                            ["includedMeetingIds"] = includedMeetings.Select(x => x.Minutes.MeetingId).ToArray(),
                            ["replacedPreviousCount"] = replacedCount
                        }), ct);

                    if (tx is not null) await tx.CommitAsync(ct);
                }
                catch
                {
                    if (tx is not null) await tx.RollbackAsync(ct);
                    await CleanupStorageBestEffortAsync(newStorageKey);
                    throw;
                }

                foreach (var oldKey in replacedKeys)
                    await CleanupStorageBestEffortAsync(oldKey);

                var dto = new ProjectFileDto(
                    createdRow.Id,
                    "REPORT",
                    report.Id,
                    createdRow.OriginalFileName,
                    createdRow.MimeType ?? "application/zip",
                    createdRow.FileSizeBytes,
                    createdRow.ChecksumSha256 ?? string.Empty,
                    createdRow.UploadedBy,
                    DateTime.SpecifyKind(createdRow.CreatedAt, DateTimeKind.Utc),
                    actorName,
                    createdRow.ScanStatus ?? FileScanStatuses.Ready,
                    createdRow.ScanDetails)
                {
                    CanDelete = true
                };

                return new BundleProgressReportEvidenceResultDto(
                    dto,
                    includedSources.Count + includedMeetings.Count,
                    replacedCount,
                    warnings);
            }
        }
        finally
        {
            try
            {
                if (System.IO.File.Exists(tempZipPath))
                    System.IO.File.Delete(tempZipPath);
            }
            catch { /* Ignore temp cleanup failure */ }
        }
    }

    public async Task<int> AutoAttachPeriodMeetingMinutesOnSubmitAsync(long reportId, long actorId, CancellationToken ct = default)
    {
        var report = await db.ProgressReports.AsNoTracking()
            .Include(r => r.Project)
            .SingleOrDefaultAsync(r => r.Id == reportId, ct);
        if (report is null) return 0;

        var (windowStartUtc, windowEndUtc) = GetReportWindowUtc(report.PeriodStart, report.PeriodEnd);
        var allMinutes = await LoadEligibleMeetingMinutesAsync(
            report.ProjectId,
            windowStartUtc,
            windowEndUtc,
            meetingIdsFilter: null,
            ct);

        var cutoffUtc = report.SubmittedAt ?? clock.GetUtcNow().UtcDateTime;
        var inPeriodMinutes = allMinutes
            .Where(m => m.InReportWindow && (m.StartAt <= cutoffUtc || m.UpdatedAt <= cutoffUtc))
            .OrderBy(m => m.StartAt)
            .ThenBy(m => m.MeetingId)
            .Take(MaxFilesPerBundle)
            .ToList();

        if (inPeriodMinutes.Count == 0) return 0;

        var existingAttached = await db.Files.AsNoTracking()
            .Where(f => f.ProgressReportId == report.Id)
            .Select(f => new { f.OriginalFileName, f.MimeType, f.StoragePath })
            .ToListAsync(ct);

        var alreadyBundledIds = await DetectBundledMeetingIdsAsync(
            existingAttached.Select(f => (f.OriginalFileName, f.MimeType, f.StoragePath)),
            ct);

        var missingMinutes = inPeriodMinutes
            .Where(m => !alreadyBundledIds.Contains(m.MeetingId))
            .ToList();

        if (missingMinutes.Count == 0) return 0;

        var hasMainBundle = existingAttached.Any(f =>
            string.Equals(f.MimeType, "application/zip", StringComparison.OrdinalIgnoreCase)
            && f.OriginalFileName.StartsWith(BundlePrefix, StringComparison.OrdinalIgnoreCase));

        var fileName = hasMainBundle
            ? $"{MeetingMinutesBundlePrefix}{report.PeriodStart:yyyyMMdd}_{report.PeriodEnd:yyyyMMdd}.zip"
            : $"{BundlePrefix}{report.PeriodStart:yyyyMMdd}_{report.PeriodEnd:yyyyMMdd}.zip";

        var now = clock.GetUtcNow().UtcDateTime;
        var actorName = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct) ?? "Sinh viên";

        var tempZipPath = Path.Combine(Path.GetTempPath(), $"aipms-report-minutes-{Guid.NewGuid():N}.zip");
        string? newStorageKey = null;

        try
        {
            var includedMeetings = new List<(MeetingMinutesRecord Minutes, string ArchivePath)>();
            var usedEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await using (var fs = new FileStream(tempZipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
                {
                    long totalBytes = 0;
                    foreach (var meeting in missingMinutes)
                    {
                        var bytes = Utf8Bom.GetBytes(meeting.FullMinutesText);
                        totalBytes += bytes.Length;
                        if (totalBytes > MaxBundleUncompressedBytes) break;

                        var entryPath = DeduplicateEntryPath("03_CuocHop", SanitizeArchiveFileName(meeting.SuggestedFileName), usedEntryPaths);
                        var entry = archive.CreateEntry(entryPath, CompressionLevel.Fastest);
                        await using var entryStream = entry.Open();
                        await entryStream.WriteAsync(bytes, ct);
                        includedMeetings.Add((meeting, entryPath));
                    }

                    if (includedMeetings.Count == 0) return 0;

                    var manifestName = hasMainBundle ? "00_MucLuc_BienBan_CuocHop.txt" : "00_MucLuc_BaoCao_Tuan.txt";
                    var manifestEntry = archive.CreateEntry(manifestName, CompressionLevel.Fastest);
                    await using var manifestStream = manifestEntry.Open();
                    var manifestText = BuildManifestText(report, actorName, now, [], includedMeetings, []);
                    await manifestStream.WriteAsync(Utf8Bom.GetBytes(manifestText), ct);
                }

                fs.Position = 0;
                var validated = await ProjectFileUploadValidator.ValidateAsync(fs, fileName, "application/zip", fs.Length, ct);

                fs.Position = 0;
                var scan = await scanner.ScanAsync(fs, validated.FileName, validated.ContentType, ct);
                if (!scan.IsSafe)
                {
                    logger?.LogWarning(
                        "Skipped auto-attaching meeting minutes ZIP for report {ReportId} due to security scan verdict: {Reason}",
                        reportId,
                        scan.Details);
                    return 0;
                }

                newStorageKey = Guid.NewGuid().ToString("N");
                fs.Position = 0;
                await storage.WriteAsync(newStorageKey, fs, ct);

                try
                {
                    var createdRow = new M.File
                    {
                        UploadedBy = actorId,
                        ProgressReportId = report.Id,
                        OriginalFileName = validated.FileName,
                        StoredFileName = newStorageKey,
                        StoragePath = newStorageKey,
                        MimeType = validated.ContentType,
                        FileSizeBytes = validated.Length,
                        ChecksumSha256 = validated.Sha256,
                        ScanStatus = FileScanStatuses.Ready,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    db.Files.Add(createdRow);
                    await db.SaveChangesAsync(ct);

                    await audit.RecordAsync(new AuditEntry(
                        actorId,
                        "PROGRESS_REPORT_MEETING_MINUTES_AUTO_ATTACHED",
                        "PROGRESS_REPORT",
                        report.Id,
                        new Dictionary<string, object?>
                        {
                            ["projectId"] = report.ProjectId,
                            ["bundleFileId"] = createdRow.Id,
                            ["bundleFileName"] = createdRow.OriginalFileName,
                            ["includedMeetingIds"] = includedMeetings.Select(x => x.Minutes.MeetingId).ToArray()
                        }), ct);

                    return 1;
                }
                catch (Exception ex)
                {
                    await CleanupStorageBestEffortAsync(newStorageKey);
                    logger?.LogWarning(ex, "Could not persist auto-attached meeting minutes ZIP for report {ReportId}.", reportId);
                    return 0;
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await CleanupStorageBestEffortAsync(newStorageKey);
            logger?.LogWarning(ex, "Could not auto-attach meeting minutes on submit for report {ReportId}.", reportId);
            return 0;
        }
        finally
        {
            try
            {
                if (System.IO.File.Exists(tempZipPath))
                    System.IO.File.Delete(tempZipPath);
            }
            catch { /* Ignore temp cleanup failure */ }
        }
    }

    private long RequireActorId() =>
        currentUser.IsAuthenticated && currentUser.UserId is long actorId
            ? actorId
            : throw new UnauthorizedException("User is not authenticated.");

    private static (DateTime WindowStartUtc, DateTime WindowEndUtc) GetReportWindowUtc(DateOnly periodStart, DateOnly periodEnd)
    {
        var startLocal = new DateTimeOffset(periodStart.Year, periodStart.Month, periodStart.Day, 0, 0, 0, VietnamOffset);
        var endLocal = new DateTimeOffset(periodEnd.Year, periodEnd.Month, periodEnd.Day, 23, 59, 59, VietnamOffset);
        return (startLocal.UtcDateTime, endLocal.UtcDateTime);
    }

    private async Task<long?> ResolveStudentMajorIdAsync(long projectId, long userId, CancellationToken ct)
    {
        var snapJson = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Id)
            .Select(s => s.SnapshotJson)
            .FirstOrDefaultAsync(ct);

        var frozen = snapJson is null
            ? null
            : ProjectAcademicScopeReader.ParseEvidence(snapJson)?.Members?.SingleOrDefault(m => m.UserId == userId)?.MajorId;
        if (frozen.HasValue) return frozen;

        return await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.MajorId)
            .FirstOrDefaultAsync(ct);
    }

    private sealed record CandidateRecord(
        long FileId,
        string FileName,
        string ContentType,
        long SizeBytes,
        string StoragePath,
        string SourceType,
        long SourceId,
        string SourceTitle,
        string? SourceStatus,
        string UploadedByName,
        DateTime CreatedAt,
        bool InReportWindow);

    private async Task<List<CandidateRecord>> LoadEligibleCandidatesAsync(
        long projectId,
        long actorId,
        long? studentMajorId,
        bool isAdmin,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        long[]? fileIdsFilter,
        CancellationToken ct)
    {
        var query = db.Files.AsNoTracking()
            .Where(f => (f.ScanStatus == null || f.ScanStatus == FileScanStatuses.Ready)
                && ((f.Task != null && f.Task.Milestone.ProjectId == projectId && f.Task.DeletedAt == null)
                    || (f.DeliverableVersion != null && f.DeliverableVersion.Deliverable.ProjectId == projectId)
                    || (f.Meeting != null && f.Meeting.ProjectId == projectId)));

        if (fileIdsFilter is { Length: > 0 })
        {
            query = query.Where(f => fileIdsFilter.Contains(f.Id));
        }

        if (!isAdmin)
        {
            query = query.Where(f => f.DeliverableVersion == null
                || f.DeliverableVersion.Deliverable.EvidenceScope == null
                || f.DeliverableVersion.Deliverable.EvidenceScope == "COMMON"
                || f.DeliverableVersion.Deliverable.EvidenceScope == "INTEGRATION"
                || (f.DeliverableVersion.Deliverable.EvidenceScope == "INDIVIDUAL" && f.DeliverableVersion.Deliverable.TargetStudentId == actorId)
                || (f.DeliverableVersion.Deliverable.EvidenceScope == "MAJOR_SPECIFIC"
                    && (!studentMajorId.HasValue || f.DeliverableVersion.Deliverable.TargetMajorId == studentMajorId.Value)));
        }

        var rows = await query
            .Select(f => new
            {
                f.Id,
                f.OriginalFileName,
                f.MimeType,
                f.FileSizeBytes,
                f.StoragePath,
                f.CreatedAt,
                UploadedByName = f.UploadedByNavigation.FullName,
                f.TaskId,
                TaskTitle = f.Task != null ? f.Task.Title : null,
                TaskStatus = f.Task != null ? f.Task.Status : null,
                TaskCompletedAt = f.Task != null ? f.Task.CompletedAt : null,
                TaskUpdatedAt = f.Task != null ? (DateTime?)f.Task.UpdatedAt : null,
                f.DeliverableVersionId,
                DeliverableTitle = f.DeliverableVersion != null ? f.DeliverableVersion.Deliverable.Title : null,
                DeliverableVersionNumber = f.DeliverableVersion != null ? (int?)f.DeliverableVersion.VersionNumber : null,
                DeliverableStatus = f.DeliverableVersion != null ? f.DeliverableVersion.Status : null,
                DeliverableSubmittedAt = f.DeliverableVersion != null ? (DateTime?)f.DeliverableVersion.SubmittedAt : null,
                f.MeetingId,
                MeetingTitle = f.Meeting != null ? f.Meeting.Title : null,
                MeetingStatus = f.Meeting != null ? f.Meeting.Status : null,
                MeetingStartAt = f.Meeting != null ? (DateTime?)f.Meeting.StartAt : null
            })
            .ToListAsync(ct);

        bool InWindow(DateTime? dt) => dt.HasValue && dt.Value >= windowStartUtc && dt.Value <= windowEndUtc;

        var result = new List<CandidateRecord>(rows.Count);
        foreach (var r in rows)
        {
            if (r.TaskId.HasValue)
            {
                var inWin = InWindow(r.CreatedAt) || InWindow(r.TaskCompletedAt) || InWindow(r.TaskUpdatedAt);
                result.Add(new(
                    r.Id, r.OriginalFileName, r.MimeType ?? "application/octet-stream", r.FileSizeBytes, r.StoragePath,
                    "TASK", r.TaskId.Value, r.TaskTitle ?? $"Công việc #{r.TaskId.Value}", r.TaskStatus,
                    r.UploadedByName ?? string.Empty, r.CreatedAt, inWin));
            }
            else if (r.DeliverableVersionId.HasValue)
            {
                var inWin = InWindow(r.CreatedAt) || InWindow(r.DeliverableSubmittedAt);
                var title = string.IsNullOrWhiteSpace(r.DeliverableTitle)
                    ? $"Hạng mục nộp v{r.DeliverableVersionNumber ?? 1}"
                    : $"{r.DeliverableTitle} (v{r.DeliverableVersionNumber ?? 1})";
                result.Add(new(
                    r.Id, r.OriginalFileName, r.MimeType ?? "application/octet-stream", r.FileSizeBytes, r.StoragePath,
                    "VERSION", r.DeliverableVersionId.Value, title, r.DeliverableStatus,
                    r.UploadedByName ?? string.Empty, r.CreatedAt, inWin));
            }
            else if (r.MeetingId.HasValue)
            {
                var inWin = InWindow(r.CreatedAt) || InWindow(r.MeetingStartAt);
                result.Add(new(
                    r.Id, r.OriginalFileName, r.MimeType ?? "application/octet-stream", r.FileSizeBytes, r.StoragePath,
                    "MEETING", r.MeetingId.Value, r.MeetingTitle ?? $"Cuộc họp #{r.MeetingId.Value}", r.MeetingStatus,
                    r.UploadedByName ?? string.Empty, r.CreatedAt, inWin));
            }
        }

        return result;
    }

    private static string BuildBundleFileName(DateOnly periodStart, DateOnly periodEnd, string? requestedName)
    {
        var defaultName = $"{BundlePrefix}{periodStart:yyyyMMdd}_{periodEnd:yyyyMMdd}.zip";
        if (string.IsNullOrWhiteSpace(requestedName)) return defaultName;

        var cleaned = Regex.Replace(requestedName.Trim(), @"[<>:""/\\|?*\x00-\x1F]+", "_").Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned)) return defaultName;
        if (!cleaned.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            cleaned += ".zip";
        if (!cleaned.StartsWith(BundlePrefix, StringComparison.OrdinalIgnoreCase))
            cleaned = $"{BundlePrefix}{cleaned}";
        return cleaned.Length <= 120 ? cleaned : $"{cleaned[..116]}.zip";
    }

    private static string SanitizeArchiveFileName(string original)
    {
        var name = Path.GetFileName(original ?? string.Empty).Trim();
        name = Regex.Replace(name, @"[<>:""/\\|?*\x00-\x1F]+", "_").Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name)) return "minh_chung.bin";
        return name.Length <= 140 ? name : name[..140];
    }

    private static string DeduplicateEntryPath(string folder, string fileName, HashSet<string> used)
    {
        var candidate = $"{folder}/{fileName}";
        if (used.Add(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i <= 999; i++)
        {
            var next = $"{folder}/{stem} ({i}){ext}";
            if (used.Add(next)) return next;
        }
        return $"{folder}/{Guid.NewGuid():N}{ext}";
    }

    private static string BuildManifestText(
        M.ProgressReport report,
        string bundledByName,
        DateTime bundledAtUtc,
        List<(CandidateRecord Source, string ArchivePath)> included,
        List<(MeetingMinutesRecord Minutes, string ArchivePath)> includedMeetings,
        List<string> warnings)
    {
        var vnTime = new DateTimeOffset(DateTime.SpecifyKind(bundledAtUtc, DateTimeKind.Utc)).ToOffset(VietnamOffset);
        var totalItems = included.Count + includedMeetings.Count;
        var sb = new StringBuilder();
        sb.AppendLine("======================================================================");
        sb.AppendLine("HỒ SƠ MINH CHỨNG ĐÍNH KÈM BÁO CÁO TIẾN ĐỘ — HỆ THỐNG AI-PMS");
        sb.AppendLine("======================================================================");
        sb.AppendLine($"Đồ án          : {report.Project?.Code} — {report.Project?.Title}");
        sb.AppendLine($"Loại báo cáo   : {(string.Equals(report.ReportType, "MONTHLY", StringComparison.OrdinalIgnoreCase) ? "Báo cáo tháng" : "Báo cáo tuần")}");
        sb.AppendLine($"Kỳ báo cáo     : {report.PeriodStart:dd/MM/yyyy} – {report.PeriodEnd:dd/MM/yyyy}");
        sb.AppendLine($"Người gom gói  : {bundledByName}");
        sb.AppendLine($"Thời điểm gom  : {vnTime.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (UTC+7)");
        sb.AppendLine($"Tổng số mục    : {totalItems} mục ({included.Count} tệp minh chứng, {includedMeetings.Count} biên bản cuộc họp)");
        sb.AppendLine();

        sb.AppendLine("----------------------------------------------------------------------");
        sb.AppendLine("1. TÓM TẮT NỘI DUNG BÁO CÁO");
        sb.AppendLine("----------------------------------------------------------------------");
        AppendSection(sb, "Tóm tắt tiến độ", report.Summary);
        AppendSection(sb, "Công việc đã hoàn thành", report.CompletedWork);
        AppendSection(sb, "Công việc đang thực hiện", report.InProgressWork);
        AppendSection(sb, "Vướng mắc cần hỗ trợ", report.Blockers);
        AppendSection(sb, "Rủi ro tiềm ẩn", report.Risks);
        AppendSection(sb, "Hành động tiếp theo", report.NextActions ?? report.PlannedWork);

        sb.AppendLine("----------------------------------------------------------------------");
        sb.AppendLine("2. MỤC LỤC TỆP MINH CHỨNG TRONG GÓI");
        sb.AppendLine("----------------------------------------------------------------------");
        var index = 0;
        foreach (var (src, path) in included)
        {
            index++;
            var srcLabel = src.SourceType switch
            {
                "TASK" => "Công việc",
                "VERSION" => "Hạng mục nộp",
                "MEETING" => "Cuộc họp",
                _ => "Khác"
            };
            var createdVn = new DateTimeOffset(DateTime.SpecifyKind(src.CreatedAt, DateTimeKind.Utc)).ToOffset(VietnamOffset);
            sb.AppendLine($"{index:00}. {path}");
            sb.AppendLine($"    • Nguồn     : [{srcLabel}] {src.SourceTitle}");
            sb.AppendLine($"    • Tệp gốc   : {src.FileName} ({FormatBytes(src.SizeBytes)})");
            sb.AppendLine($"    • Người tải : {src.UploadedByName} · {createdVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}");
        }

        foreach (var (mtg, path) in includedMeetings)
        {
            index++;
            var startVn = new DateTimeOffset(DateTime.SpecifyKind(mtg.StartAt, DateTimeKind.Utc)).ToOffset(VietnamOffset);
            sb.AppendLine($"{index:00}. {path}");
            sb.AppendLine($"    • Nguồn     : [{mtg.SourceLabel}] {mtg.Title}");
            sb.AppendLine($"    • Tệp xuất  : {mtg.SuggestedFileName} ({FormatBytes(mtg.EstimatedSizeBytes)})");
            sb.AppendLine($"    • Thời gian : {startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (UTC+7)");
        }

        if (includedMeetings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("----------------------------------------------------------------------");
            sb.AppendLine("3. TÓM TẮT BIÊN BẢN CUỘC HỌP TRONG GÓI");
            sb.AppendLine("----------------------------------------------------------------------");
            for (var i = 0; i < includedMeetings.Count; i++)
            {
                var (mtg, path) = includedMeetings[i];
                var startVn = new DateTimeOffset(DateTime.SpecifyKind(mtg.StartAt, DateTimeKind.Utc)).ToOffset(VietnamOffset);
                sb.AppendLine($"{i + 1}. {mtg.Title} ({startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}) — {mtg.SourceLabel}");
                sb.AppendLine($"   Tệp chi tiết: {path}");
                if (!string.IsNullOrWhiteSpace(mtg.SummaryPreview))
                    sb.AppendLine($"   Tóm lược    : {mtg.SummaryPreview}");
                sb.AppendLine();
            }
        }

        if (warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Lưu ý khi đóng gói:");
            foreach (var w in warnings) sb.AppendLine($"- {w}");
        }

        return sb.ToString();
    }

    private sealed record MeetingMinutesRecord(
        long MeetingId,
        string Title,
        string Status,
        DateTime StartAt,
        DateTime? EndAt,
        bool InReportWindow,
        bool IsLocked,
        string SourceLabel,
        string SuggestedFileName,
        string SummaryPreview,
        string FullMinutesText,
        long EstimatedSizeBytes,
        DateTime UpdatedAt);

    private static ProgressReportMeetingMinutesDto ToMeetingMinutesDto(MeetingMinutesRecord m, bool includedInBundle) =>
        new(
            m.MeetingId,
            m.Title,
            m.Status,
            DateTime.SpecifyKind(m.StartAt, DateTimeKind.Utc),
            m.EndAt.HasValue ? DateTime.SpecifyKind(m.EndAt.Value, DateTimeKind.Utc) : null,
            m.InReportWindow,
            m.IsLocked,
            m.SourceLabel,
            m.SuggestedFileName,
            m.SummaryPreview,
            m.FullMinutesText,
            m.EstimatedSizeBytes,
            DateTime.SpecifyKind(m.UpdatedAt, DateTimeKind.Utc),
            includedInBundle);

    private static bool IsGeneratedBundleFile(string fileName, string? mimeType) =>
        string.Equals(mimeType, "application/zip", StringComparison.OrdinalIgnoreCase)
        && (fileName.StartsWith(BundlePrefix, StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(MeetingMinutesBundlePrefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsVisibleForReadOnlyReport(
        MeetingMinutesRecord minutes,
        M.ProgressReport report,
        HashSet<long> bundledMeetingIds)
    {
        if (bundledMeetingIds.Contains(minutes.MeetingId)) return true;
        if (!minutes.InReportWindow) return false;
        if (!report.SubmittedAt.HasValue) return true;
        var cutoff = DateTime.SpecifyKind(report.SubmittedAt.Value, DateTimeKind.Utc);
        var startUtc = DateTime.SpecifyKind(minutes.StartAt, DateTimeKind.Utc);
        var updatedUtc = DateTime.SpecifyKind(minutes.UpdatedAt, DateTimeKind.Utc);
        return startUtc <= cutoff || updatedUtc <= cutoff;
    }

    private async Task<HashSet<long>> DetectBundledMeetingIdsAsync(
        IEnumerable<(string FileName, string? MimeType, string StoragePath)> attachedFiles,
        CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var file in attachedFiles)
        {
            if (!IsGeneratedBundleFile(file.FileName, file.MimeType) || string.IsNullOrWhiteSpace(file.StoragePath))
                continue;

            try
            {
                await using var stream = await storage.OpenReadAsync(file.StoragePath, ct);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                foreach (var entry in archive.Entries)
                {
                    var match = BundledMeetingMarkerRegex.Match(entry.FullName);
                    if (match.Success && long.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var meetingId))
                        ids.Add(meetingId);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogDebug(ex, "Could not inspect attached bundle {FileName} for meeting minutes markers.", file.FileName);
            }
        }
        return ids;
    }

    private async Task<List<MeetingMinutesRecord>> LoadEligibleMeetingMinutesAsync(
        long projectId,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        long[]? meetingIdsFilter,
        CancellationToken ct)
    {
        var query = db.Meetings.AsNoTracking()
            .Where(m => m.ProjectId == projectId && m.Status != "CANCELLED");

        if (meetingIdsFilter is { Length: > 0 })
            query = query.Where(m => meetingIdsFilter.Contains(m.Id));

        var meetings = await query
            .Select(m => new
            {
                m.Id,
                m.Title,
                m.Status,
                m.StartAt,
                m.EndAt,
                m.Agenda,
                m.MeetingNotes,
                m.Minutes,
                m.Decisions,
                m.Blockers,
                m.Location,
                m.OnlineUrl,
                m.MeetingDeliveryMode,
                m.VideoChannel,
                m.NotesLockedAt,
                m.CreatedBy,
                m.UpdatedAt
            })
            .ToListAsync(ct);

        if (meetings.Count == 0) return [];

        var meetingIds = meetings.Select(m => m.Id).ToArray();

        var participants = await db.MeetingParticipants.AsNoTracking()
            .Where(p => meetingIds.Contains(p.MeetingId))
            .Select(p => new { p.MeetingId, p.UserId, p.AttendanceStatus, p.RsvpStatus })
            .ToListAsync(ct);

        var insights = await db.MeetingAiInsights.AsNoTracking()
            .Where(i => meetingIds.Contains(i.MeetingId) && i.Status == "COMPLETED")
            .OrderByDescending(i => i.InsightType == "FULL_MINUTES")
            .ThenByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Select(i => new { i.Id, i.MeetingId, i.InsightType, i.SummaryText, i.PayloadJson, i.CreatedAt })
            .ToListAsync(ct);

        var decisions = await db.MeetingDecisions.AsNoTracking()
            .Where(d => meetingIds.Contains(d.MeetingId) && d.SupersededByDecisionId == null)
            .OrderBy(d => d.Id)
            .Select(d => new { d.MeetingId, d.Content, d.DecidedBy, d.DecidedAt })
            .ToListAsync(ct);

        var projectActions = await db.ProjectActionItems.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.MeetingId.HasValue && meetingIds.Contains(a.MeetingId.Value))
            .OrderBy(a => a.Id)
            .Select(a => new { MeetingId = a.MeetingId!.Value, a.Title, a.Description, OwnerUserId = a.OwnerId, a.DueAt, a.Status })
            .ToListAsync(ct);

        var legacyActions = await db.MeetingActionItems.AsNoTracking()
            .Where(a => meetingIds.Contains(a.MeetingId))
            .OrderBy(a => a.Id)
            .Select(a => new { a.MeetingId, a.Title, a.Description, OwnerUserId = a.AssigneeUserId, a.DueAt, a.Status })
            .ToListAsync(ct);

        var userIds = meetings.Select(m => m.CreatedBy)
            .Concat(participants.Select(p => p.UserId))
            .Concat(decisions.Select(d => d.DecidedBy))
            .Concat(projectActions.Where(a => a.OwnerUserId.HasValue).Select(a => a.OwnerUserId!.Value))
            .Concat(legacyActions.Where(a => a.OwnerUserId.HasValue).Select(a => a.OwnerUserId!.Value))
            .Where(id => id > 0)
            .Distinct()
            .ToArray();

        var userNames = userIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var participantsByMeeting = participants.GroupBy(p => p.MeetingId).ToDictionary(g => g.Key, g => g.ToList());
        var insightByMeeting = insights.GroupBy(i => i.MeetingId).ToDictionary(g => g.Key, g => g.First());
        var decisionsByMeeting = decisions.GroupBy(d => d.MeetingId).ToDictionary(g => g.Key, g => g.ToList());
        var projectActionsByMeeting = projectActions.GroupBy(a => a.MeetingId).ToDictionary(g => g.Key, g => g.ToList());
        var legacyActionsByMeeting = legacyActions.GroupBy(a => a.MeetingId).ToDictionary(g => g.Key, g => g.ToList());

        bool InWindow(DateTime? dt) => dt.HasValue && dt.Value >= windowStartUtc && dt.Value <= windowEndUtc;

        var results = new List<MeetingMinutesRecord>(meetings.Count);
        foreach (var m in meetings)
        {
            var hasMeetingNotes = !string.IsNullOrWhiteSpace(m.MeetingNotes);
            var hasMinutesCol = !string.IsNullOrWhiteSpace(m.Minutes);
            var hasDecisionsCol = !string.IsNullOrWhiteSpace(m.Decisions);
            var hasBlockersCol = !string.IsNullOrWhiteSpace(m.Blockers);
            var meetingDecisions = decisionsByMeeting.GetValueOrDefault(m.Id);
            var meetingActions = projectActionsByMeeting.TryGetValue(m.Id, out var pa) && pa.Count > 0
                ? pa.Select(a => (a.Title, a.Description, a.OwnerUserId, a.DueAt, a.Status)).ToList()
                : (legacyActionsByMeeting.GetValueOrDefault(m.Id) ?? [])
                    .Select(a => (a.Title, a.Description, a.OwnerUserId, a.DueAt, a.Status)).ToList();
            insightByMeeting.TryGetValue(m.Id, out var insight);

            var hasOfficialText = hasMeetingNotes || hasMinutesCol || hasDecisionsCol || hasBlockersCol
                || (meetingDecisions?.Count > 0) || meetingActions.Count > 0;
            var aiExtracted = insight is null ? null : ExtractAiInsightMinutes(insight.SummaryText, insight.PayloadJson);
            var hasAiMinutes = aiExtracted is not null && !string.IsNullOrWhiteSpace(aiExtracted.FormattedBody);

            if (!hasOfficialText && !hasAiMinutes) continue;

            var sourceLabel = hasOfficialText ? "Biên bản cuộc họp" : "Biên bản AI sau cuộc họp";
            var latestUpdated = m.UpdatedAt;
            if (insight is not null && insight.CreatedAt > latestUpdated)
                latestUpdated = insight.CreatedAt;

            var inWin = InWindow(m.StartAt)
                || InWindow(m.EndAt)
                || InWindow(m.NotesLockedAt)
                || (hasOfficialText && InWindow(m.UpdatedAt))
                || InWindow(insight?.CreatedAt);

            var sb = new StringBuilder();
            var startVn = new DateTimeOffset(DateTime.SpecifyKind(m.StartAt, DateTimeKind.Utc)).ToOffset(VietnamOffset);
            var endVn = m.EndAt.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(m.EndAt.Value, DateTimeKind.Utc)).ToOffset(VietnamOffset)
                : (DateTimeOffset?)null;
            var statusLabel = m.Status switch
            {
                "COMPLETED" => "Đã hoàn tất",
                "SCHEDULED" => "Đã lên lịch",
                _ => m.Status
            };
            var timeRange = endVn.HasValue
                ? $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} – {endVn.Value.ToString("HH:mm", CultureInfo.InvariantCulture)} (UTC+7)"
                : $"{startVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (UTC+7)";

            sb.AppendLine("======================================================================");
            sb.AppendLine("BIÊN BẢN CUỘC HỌP — HỆ THỐNG AI-PMS");
            sb.AppendLine("======================================================================");
            sb.AppendLine($"Cuộc họp        : {m.Title} (#{m.Id})");
            sb.AppendLine($"Thời gian       : {timeRange}");
            sb.AppendLine($"Trạng thái      : {statusLabel}{(m.NotesLockedAt.HasValue ? " · Đã khóa biên bản" : string.Empty)}");
            sb.AppendLine($"Nguồn biên bản  : {sourceLabel}");
            if (userNames.TryGetValue(m.CreatedBy, out var creatorName) && !string.IsNullOrWhiteSpace(creatorName))
                sb.AppendLine($"Người tổ chức   : {creatorName}");
            if (!string.IsNullOrWhiteSpace(m.Location))
                sb.AppendLine($"Địa điểm        : {m.Location.Trim()}");
            sb.AppendLine();

            if (participantsByMeeting.TryGetValue(m.Id, out var plist) && plist.Count > 0)
            {
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("THÀNH PHẦN THAM GIA & ĐIỂM DANH");
                sb.AppendLine("----------------------------------------------------------------------");
                foreach (var p in plist)
                {
                    var name = userNames.GetValueOrDefault(p.UserId, $"Thành viên #{p.UserId}");
                    var attLabel = FormatAttendanceLabel(p.AttendanceStatus, p.RsvpStatus);
                    sb.AppendLine($"- {name}: {attLabel}");
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(m.Agenda))
            {
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("NỘI DUNG DỰ KIẾN (AGENDA)");
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine(m.Agenda.Trim());
                sb.AppendLine();
            }

            sb.AppendLine("----------------------------------------------------------------------");
            sb.AppendLine("NỘI DUNG BIÊN BẢN");
            sb.AppendLine("----------------------------------------------------------------------");
            if (hasMeetingNotes)
            {
                sb.AppendLine(m.MeetingNotes!.Trim());
                sb.AppendLine();
            }
            if (hasMinutesCol && !string.Equals(m.Minutes?.Trim(), m.MeetingNotes?.Trim(), StringComparison.Ordinal))
            {
                sb.AppendLine(m.Minutes!.Trim());
                sb.AppendLine();
            }
            if (!hasMeetingNotes && !hasMinutesCol && hasAiMinutes)
            {
                sb.AppendLine(aiExtracted!.FormattedBody.Trim());
                sb.AppendLine();
            }

            var hasAnyDecision = hasDecisionsCol || (meetingDecisions?.Count > 0);
            if (hasAnyDecision)
            {
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("QUYẾT ĐỊNH ĐÃ THỐNG NHẤT");
                sb.AppendLine("----------------------------------------------------------------------");
                if (hasDecisionsCol) sb.AppendLine(m.Decisions!.Trim());
                if (meetingDecisions is not null)
                {
                    foreach (var d in meetingDecisions)
                        sb.AppendLine($"- {d.Content.Trim()}");
                }
                sb.AppendLine();
            }

            if (meetingActions.Count > 0)
            {
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("ĐẦU VIỆC PHÂN CÔNG SAU CUỘC HỌP");
                sb.AppendLine("----------------------------------------------------------------------");
                foreach (var a in meetingActions)
                {
                    var owner = a.OwnerUserId.HasValue ? userNames.GetValueOrDefault(a.OwnerUserId.Value) : null;
                    var dueText = a.DueAt.HasValue
                        ? $" · Hạn: {new DateTimeOffset(DateTime.SpecifyKind(a.DueAt.Value, DateTimeKind.Utc)).ToOffset(VietnamOffset):dd/MM/yyyy}"
                        : string.Empty;
                    var ownerText = !string.IsNullOrWhiteSpace(owner) ? $" · Phụ trách: {owner}" : string.Empty;
                    sb.AppendLine($"- [{a.Status}] {a.Title.Trim()}{ownerText}{dueText}");
                    if (!string.IsNullOrWhiteSpace(a.Description))
                        sb.AppendLine($"  {a.Description.Trim()}");
                }
                sb.AppendLine();
            }

            if (hasBlockersCol)
            {
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("VƯỚNG MẮC & RỦI RO GHI NHẬN");
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine(m.Blockers!.Trim());
                sb.AppendLine();
            }

            var fullText = sb.ToString().TrimEnd() + "\n";
            var estimatedBytes = Utf8Bom.GetByteCount(fullText);
            var suggestedFileName = BuildMeetingMinutesFileName(m.Id, m.Title, startVn.DateTime);
            var previewSource = aiExtracted?.SummaryPreview
                ?? (hasMeetingNotes ? m.MeetingNotes : null)
                ?? (hasMinutesCol ? m.Minutes : null)
                ?? (hasDecisionsCol ? m.Decisions : null)
                ?? (meetingDecisions?.FirstOrDefault()?.Content)
                ?? (meetingActions.Count > 0 ? meetingActions[0].Title : null)
                ?? m.Blockers
                ?? string.Empty;

            results.Add(new MeetingMinutesRecord(
                m.Id,
                m.Title,
                m.Status,
                m.StartAt,
                m.EndAt,
                inWin,
                m.NotesLockedAt.HasValue,
                sourceLabel,
                suggestedFileName,
                BuildSummaryPreview(previewSource),
                fullText,
                estimatedBytes,
                latestUpdated));
        }

        return results;
    }

    private sealed record ExtractedAiMinutes(string FormattedBody, string? SummaryPreview);

    private static ExtractedAiMinutes? ExtractAiInsightMinutes(string? summaryText, string? payloadJson)
    {
        var summary = string.IsNullOrWhiteSpace(summaryText) ? null : summaryText.Trim();
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(payloadJson);
                var root = doc.RootElement;
                var execSummary = root.TryGetProperty("executiveSummary", out var ex) && ex.ValueKind == JsonValueKind.String
                    ? ex.GetString()?.Trim()
                    : null;
                if (!string.IsNullOrWhiteSpace(execSummary)) summary = execSummary;

                if (root.TryGetProperty("formattedMinutes", out var fm) && fm.ValueKind == JsonValueKind.String)
                {
                    var formatted = fm.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(formatted))
                        return new ExtractedAiMinutes(formatted, summary ?? formatted);
                }

                var sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    sb.AppendLine("1. Tóm tắt:");
                    sb.AppendLine(summary);
                    sb.AppendLine();
                }

                if (root.TryGetProperty("keyTopics", out var kt) && kt.ValueKind == JsonValueKind.Array)
                {
                    var topicLines = new List<string>();
                    foreach (var item in kt.EnumerateArray())
                    {
                        var title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
                        var tSum = item.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(tSum))
                            topicLines.Add($"- {(string.IsNullOrWhiteSpace(title) ? tSum : $"{title}: {tSum}")}");
                    }
                    if (topicLines.Count > 0)
                    {
                        sb.AppendLine("2. Nội dung thảo luận chính:");
                        foreach (var l in topicLines) sb.AppendLine(l);
                        sb.AppendLine();
                    }
                }

                AppendJsonStringArraySection(sb, root, "decisions", "3. Kết luận & Quyết định:");
                if (root.TryGetProperty("actionItems", out var aiProp) && aiProp.ValueKind == JsonValueKind.Array)
                {
                    var actionLines = new List<string>();
                    foreach (var item in aiProp.EnumerateArray())
                    {
                        var title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
                        var owner = item.TryGetProperty("ownerName", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(title))
                            actionLines.Add($"- {title}{(string.IsNullOrWhiteSpace(owner) ? string.Empty : $" (Phụ trách: {owner})")}");
                    }
                    if (actionLines.Count > 0)
                    {
                        sb.AppendLine("4. Đầu việc đề xuất:");
                        foreach (var l in actionLines) sb.AppendLine(l);
                        sb.AppendLine();
                    }
                }
                AppendJsonStringArraySection(sb, root, "blockersAndRisks", "5. Vướng mắc & Rủi ro:");

                var built = sb.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(built))
                    return new ExtractedAiMinutes(built, summary ?? built);
            }
            catch (JsonException)
            {
                // Fall back to SummaryText below.
            }
        }

        return string.IsNullOrWhiteSpace(summary) ? null : new ExtractedAiMinutes(summary, summary);
    }

    private static void AppendJsonStringArraySection(StringBuilder sb, JsonElement root, string propName, string heading)
    {
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        var items = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var v = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(v)) items.Add($"- {v}");
            }
        }
        if (items.Count == 0) return;
        sb.AppendLine(heading);
        foreach (var line in items) sb.AppendLine(line);
        sb.AppendLine();
    }

    private static string FormatAttendanceLabel(string? attendanceStatus, string? rsvpStatus) =>
        (attendanceStatus?.Trim().ToUpperInvariant()) switch
        {
            "PRESENT" or "ATTENDED" => "Có mặt",
            "ABSENT" => "Vắng mặt",
            "LATE" => "Đi trễ",
            "EXCUSED" => "Vắng có phép",
            _ => (rsvpStatus?.Trim().ToUpperInvariant()) switch
            {
                "ACCEPTED" => "Đã xác nhận tham gia",
                "TENTATIVE" => "Dự kiến tham gia",
                "DECLINED" => "Từ chối tham gia",
                _ => "Chưa điểm danh"
            }
        };

    private static string BuildMeetingMinutesFileName(long meetingId, string? title, DateTime vnStartAt)
    {
        var slug = SlugifyVietnamese(title);
        if (string.IsNullOrWhiteSpace(slug)) slug = "CuocHop";
        return $"BienBan_{vnStartAt:yyyyMMdd}_{slug}_M{meetingId}.txt";
    }

    private static string SlugifyVietnamese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var replaced = text.Trim().Replace('đ', 'd').Replace('Đ', 'D');
        var decomposed = replaced.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        var ascii = Regex.Replace(sb.ToString(), @"[^A-Za-z0-9]+", "_").Trim('_');
        return ascii.Length <= 48 ? ascii : ascii[..48].TrimEnd('_');
    }

    private static string BuildSummaryPreview(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var compact = Regex.Replace(raw.Trim(), @"\s+", " ");
        return compact.Length <= 240 ? compact : compact[..237].TrimEnd() + "…";
    }

    private static void AppendSection(StringBuilder sb, string heading, string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        sb.AppendLine($"[{heading}]");
        sb.AppendLine(body.Trim());
        sb.AppendLine();
    }

    private static string FormatBytes(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? $"{Math.Ceiling(bytes / 1024.0)} KB"
        : $"{bytes / (1024.0 * 1024.0):0.1} MB";

    private async Task CleanupStorageBestEffortAsync(string? storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey)) return;
        try { await storage.DeleteAsync(storageKey, CancellationToken.None); }
        catch (Exception ex) { logger?.LogWarning(ex, "Could not clean up report evidence bundle object {StorageKey}", storageKey); }
    }
}
