using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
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
    private const int MaxFilesPerBundle = 50;
    private const long MaxBundleUncompressedBytes = 100L * 1024 * 1024;
    private const string BundlePrefix = "MinhChung_BaoCao_";
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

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

        if (!string.Equals(report.Status, "DRAFT", StringComparison.OrdinalIgnoreCase) || !isActiveStudent)
        {
            return new ProgressReportEvidenceCandidatesResponse(
                report.Id,
                report.ProjectId,
                report.PeriodStart,
                report.PeriodEnd,
                Array.Empty<ProgressReportEvidenceCandidateDto>(),
                attachedFiles);
        }

        var studentMajorId = await ResolveStudentMajorIdAsync(report.ProjectId, actorId, ct);
        var (windowStartUtc, windowEndUtc) = GetReportWindowUtc(report.PeriodStart, report.PeriodEnd);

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

        return new ProgressReportEvidenceCandidatesResponse(
            report.Id,
            report.ProjectId,
            report.PeriodStart,
            report.PeriodEnd,
            candidateDtos,
            attachedFiles);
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
        if (requestedIds.Length == 0)
            throw new ArgumentException("Vui lòng chọn ít nhất 1 tệp minh chứng để gom thành gói.");
        if (requestedIds.Length > MaxFilesPerBundle)
            throw new ArgumentException($"Mỗi gói minh chứng chỉ hỗ trợ tối đa {MaxFilesPerBundle} tệp.");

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

        var orderedSources = requestedIds
            .Select(id => eligible.Single(e => e.FileId == id))
            .ToArray();

        var now = clock.GetUtcNow().UtcDateTime;
        var actorName = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct) ?? "Sinh viên";

        var bundleFileName = BuildBundleFileName(report.PeriodStart, report.PeriodEnd, request.BundleFileName);
        var warnings = new List<string>();
        var includedSources = new List<(CandidateRecord Source, string ArchivePath)>();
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

                    if (includedSources.Count == 0)
                        throw new ConflictException("Không đọc được nội dung của các tệp minh chứng đã chọn trên kho lưu trữ.");

                    if (request.IncludeReportSummary)
                    {
                        var manifestEntry = archive.CreateEntry("00_MucLuc_BaoCao_Tuan.txt", CompressionLevel.Fastest);
                        await using var manifestStream = manifestEntry.Open();
                        var manifestText = BuildManifestText(report, actorName, now, includedSources, warnings);
                        var manifestBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(manifestText);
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
                            .Where(f => string.Equals(f.MimeType, "application/zip", StringComparison.OrdinalIgnoreCase)
                                && f.OriginalFileName.StartsWith(BundlePrefix, StringComparison.OrdinalIgnoreCase))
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

                return new BundleProgressReportEvidenceResultDto(dto, includedSources.Count, replacedCount, warnings);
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
        List<string> warnings)
    {
        var vnTime = new DateTimeOffset(DateTime.SpecifyKind(bundledAtUtc, DateTimeKind.Utc)).ToOffset(VietnamOffset);
        var sb = new StringBuilder();
        sb.AppendLine("======================================================================");
        sb.AppendLine("HỒ SƠ MINH CHỨNG ĐÍNH KÈM BÁO CÁO TIẾN ĐỘ — HỆ THỐNG AI-PMS");
        sb.AppendLine("======================================================================");
        sb.AppendLine($"Đồ án          : {report.Project?.Code} — {report.Project?.Title}");
        sb.AppendLine($"Loại báo cáo   : {(string.Equals(report.ReportType, "MONTHLY", StringComparison.OrdinalIgnoreCase) ? "Báo cáo tháng" : "Báo cáo tuần")}");
        sb.AppendLine($"Kỳ báo cáo     : {report.PeriodStart:dd/MM/yyyy} – {report.PeriodEnd:dd/MM/yyyy}");
        sb.AppendLine($"Người gom gói  : {bundledByName}");
        sb.AppendLine($"Thời điểm gom  : {vnTime.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)} (UTC+7)");
        sb.AppendLine($"Tổng số tệp    : {included.Count} tệp minh chứng");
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
        for (var i = 0; i < included.Count; i++)
        {
            var (src, path) = included[i];
            var srcLabel = src.SourceType switch
            {
                "TASK" => "Công việc",
                "VERSION" => "Hạng mục nộp",
                "MEETING" => "Cuộc họp",
                _ => "Khác"
            };
            var createdVn = new DateTimeOffset(DateTime.SpecifyKind(src.CreatedAt, DateTimeKind.Utc)).ToOffset(VietnamOffset);
            sb.AppendLine($"{i + 1:00}. {path}");
            sb.AppendLine($"    • Nguồn     : [{srcLabel}] {src.SourceTitle}");
            sb.AppendLine($"    • Tệp gốc   : {src.FileName} ({FormatBytes(src.SizeBytes)})");
            sb.AppendLine($"    • Người tải : {src.UploadedByName} · {createdVn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}");
        }

        if (warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Lưu ý khi đóng gói:");
            foreach (var w in warnings) sb.AppendLine($"- {w}");
        }

        return sb.ToString();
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
