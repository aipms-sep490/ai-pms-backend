using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Cold;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.FinalSubmissions.Models;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.Evaluations;

public sealed class SafePreviewEndpointsTests(EvaluationDraftDatabaseFixture database)
    : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static DateTime Now => EvaluationDraftDatabaseFixture.Now;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, JsonOpts)!;
    }

    private static async Task<string?> ReadProblemCode(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) return c.GetString();
        if (doc.RootElement.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String) return ec.GetString();
        return null;
    }

    private static byte[] BuildZip(string entryPath, int uncompressedPayloadBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryPath, CompressionLevel.NoCompression);
            using var s = entry.Open();
            var chunk = new byte[Math.Min(1024 * 1024, Math.Max(1, uncompressedPayloadBytes))];
            var remaining = uncompressedPayloadBytes;
            while (remaining > 0)
            {
                var toWrite = Math.Min(chunk.Length, remaining);
                s.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }
        }
        return ms.ToArray();
    }

    private static byte[] BuildDocx(string paragraphText)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var ct = zip.CreateEntry("[Content_Types].xml").Open())
                ct.Write(Encoding.UTF8.GetBytes("<Types/>"));
            using (var doc = zip.CreateEntry("word/document.xml").Open())
                doc.Write(Encoding.UTF8.GetBytes($"""
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                      <w:body><w:p><w:r><w:t>{paragraphText}</w:t></w:r></w:p></w:body>
                    </w:document>
                    """));
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Files_safe_preview_streams_8mib_zip_and_blocks_quarantined_and_unauthorized()
    {
        using var app = new PreviewFactory(database);
        var s = await database.Seed(false);

        var zipBytes = BuildZip("src/README.md", 8 * 1024 * 1024);
        var sha = Convert.ToHexString(SHA256.HashData(zipBytes));
        var readyKey = "ready-zip-" + Guid.NewGuid().ToString("N");
        var quarantinedKey = "quar-zip-" + Guid.NewGuid().ToString("N");
        app.Storage.Objects[readyKey] = zipBytes;
        app.Storage.Objects[quarantinedKey] = zipBytes;

        long readyFileId, quarantinedFileId;
        await using (var db = database.CreateContext())
        {
            var deliverable = new M.Deliverable
            {
                ProjectId = s.ProjectId,
                Title = "Source Bundle",
                Status = "OPEN",
                CreatedBy = s.Scope.Users.Student
            };
            var version = new M.DeliverableVersion
            {
                Deliverable = deliverable,
                VersionNumber = 1,
                Status = "SUBMITTED",
                SubmittedBy = s.Scope.Users.Student,
                SubmittedAt = Now
            };
            db.DeliverableVersions.Add(version);
            await db.SaveChangesAsync();

            var readyFile = new M.File
            {
                UploadedBy = s.Scope.Users.Student,
                DeliverableVersionId = version.Id,
                OriginalFileName = "capstone-8mb.zip",
                MimeType = "application/zip",
                FileSizeBytes = zipBytes.Length,
                ChecksumSha256 = sha,
                StoragePath = readyKey,
                ScanStatus = FileScanStatuses.Ready,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            var quarantinedFile = new M.File
            {
                UploadedBy = s.Scope.Users.Student,
                DeliverableVersionId = version.Id,
                OriginalFileName = "infected-8mb.zip",
                MimeType = "application/zip",
                FileSizeBytes = zipBytes.Length,
                ChecksumSha256 = sha,
                StoragePath = quarantinedKey,
                ScanStatus = FileScanStatuses.Quarantined,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.Files.AddRange(readyFile, quarantinedFile);
            await db.SaveChangesAsync();

            readyFileId = readyFile.Id;
            quarantinedFileId = quarantinedFile.Id;
        }

        using var student = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: [AppRoles.Student]);
        using var outsider = app.CreateAuthenticatedClient(s.Scope.Users.OutsideStaff, roles: [AppRoles.DepartmentStaff]);

        // Positive: 8 MiB ZIP streams cleanly -> 200 ZIP_TREE
        var preview = await Body<OfficePreviewDto>(await student.GetAsync($"/api/v1/files/{readyFileId}/safe-preview"));
        Assert.Equal("ZIP_TREE", preview.Kind);
        var entry = Assert.Single(preview.ZipEntries!);
        Assert.Equal("src/README.md", entry.Path);
        Assert.Equal(8L * 1024 * 1024, entry.SizeBytes);

        // Negative: Quarantined file -> 409 FILE_QUARANTINED
        var quarResp = await student.GetAsync($"/api/v1/files/{quarantinedFileId}/safe-preview");
        Assert.Equal(HttpStatusCode.Conflict, quarResp.StatusCode);
        Assert.Equal(WorkflowErrorCodes.FileQuarantined, await ReadProblemCode(quarResp));

        // Negative: Unauthorized caller gets 403 (even on quarantined file, preventing IDOR probing!)
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/v1/files/{readyFileId}/safe-preview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/v1/files/{quarantinedFileId}/safe-preview")).StatusCode);
    }

    [Fact(Skip = "Decommissioned in AI-PMS V5.2 (HTTP 410 FEATURE_DECOMMISSIONED_V5)")]
    public async Task Evaluation_assignment_evidence_safe_preview_enforces_assignment_authz_and_quarantine()
    {
        using var app = new PreviewFactory(database);
        var s = await database.Seed(lockedSubmission: true, confirmedCommittee: true);

        var docxBytes = BuildDocx("Locked Final Architecture Report");
        var storageKey = "eval-docx-" + Guid.NewGuid().ToString("N");
        app.Storage.Objects[storageKey] = docxBytes;

        long fileId;
        await using (var db = database.CreateContext())
        {
            var finalSub = await db.Set<FinalSubmission>().Include(f => f.Items).SingleAsync(f => f.ProjectId == s.ProjectId);
            var item = finalSub.Items.Single();
            var dbFile = new M.File
            {
                UploadedBy = s.Scope.Users.Student,
                OriginalFileName = "final-report.docx",
                MimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                FileSizeBytes = docxBytes.Length,
                ChecksumSha256 = Convert.ToHexString(SHA256.HashData(docxBytes)),
                StoragePath = storageKey,
                ScanStatus = FileScanStatuses.Ready,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.Files.Add(dbFile);
            await db.SaveChangesAsync();
            fileId = dbFile.Id;

            item.FilesJson = JsonSerializer.Serialize(new[]
            {
                new FinalSnapshotFile(
                    new(fileId, "DELIVERABLE_VERSION", item.DeliverableVersionId, dbFile.OriginalFileName, dbFile.MimeType,
                        dbFile.FileSizeBytes, dbFile.ChecksumSha256, s.Scope.Users.Student, Now),
                    storageKey)
            });
            await db.SaveChangesAsync();
        }

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: [AppRoles.DepartmentStaff]);
        var draftScheme = await Body<EvaluationSchemeDto>(await staff.PostAsJsonAsync("/api/v1/evaluation-schemes",
            new SaveEvaluationSchemeRequest(
                s.ProjectId, s.PeriodId, "SafePreview scheme", 5m,
                [new("Defense Common", "COMMON", null, s.RubricId, 100m, 100m, 1, Stage: "ON_GOING")],
                Policy: new(false, "APPROVED", "SAFE-PREVIEW-TEST", CalculationVersion: "LEGACY_V1"))));
        var publishedScheme = await Body<EvaluationSchemeDto>(await staff.PostAsJsonAsync(
            $"/api/v1/evaluation-schemes/{draftScheme.Id}/publish",
            new SchemeTokenRequest(draftScheme.ConcurrencyToken)));
        var componentId = Assert.Single(publishedScheme.Components).Id;

        var assignment = await Body<EvaluationAssignmentDto>(await staff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/evaluation-assignments",
            new AssignEvaluatorRequest(s.Scope.Users.Lecturer, s.PeriodId, "LECTURER", "COMMON", null, null, componentId)));
        var assignmentId = assignment.Id;

        using var assignedEvaluator = app.CreateAuthenticatedClient(s.Scope.Users.Lecturer, roles: [AppRoles.Lecturer]);
        using var unassignedLecturer = app.CreateAuthenticatedClient(s.Scope.Users.NewLecturer, roles: [AppRoles.Lecturer]);
        using var student = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: [AppRoles.Student]);

        var url = $"/api/v1/evaluation-assignments/{assignmentId}/evidence/files/{fileId}/safe-preview";

        // Positive: Assigned evaluator -> 200 DOCX_TEXT
        var preview = await Body<OfficePreviewDto>(await assignedEvaluator.GetAsync(url));
        Assert.Equal("DOCX_TEXT", preview.Kind);
        Assert.Equal("Locked Final Architecture Report", Assert.Single(preview.Paragraphs));

        // Negative: Unassigned lecturer and student -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await unassignedLecturer.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(url)).StatusCode);

        // Negative: Quarantined file -> 409 FILE_QUARANTINED
        await using (var db = database.CreateContext())
        {
            var row = await db.Files.SingleAsync(f => f.Id == fileId);
            row.ScanStatus = FileScanStatuses.Quarantined;
            await db.SaveChangesAsync();
        }
        var quarResp = await assignedEvaluator.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, quarResp.StatusCode);
        Assert.Equal(WorkflowErrorCodes.FileQuarantined, await ReadProblemCode(quarResp));
    }

    [Fact(Skip = "Decommissioned in AI-PMS V5.2 (HTTP 410 FEATURE_DECOMMISSIONED_V5)")]
    public async Task Cold_submission_file_safe_preview_streams_8mib_zip_and_enforces_scope_and_quarantine()
    {
        using var app = new PreviewFactory(database);
        var s = await database.Seed(false);

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: [AppRoles.DepartmentStaff]);
        using var student = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: [AppRoles.Student]);
        using var outsiderLecturer = app.CreateAuthenticatedClient(s.Scope.Users.Lecturer, roles: [AppRoles.Lecturer]);

        long majorId;
        await using (var db = database.CreateContext())
            majorId = await db.ProjectMajors.Where(m => m.ProjectId == s.ProjectId).Select(m => m.MajorId).SingleAsync();

        var template = await Body<ColdTemplateDto>(await staff.PostAsJsonAsync("/api/v1/cold-report-templates",
            new CreateColdTemplateRequest(majorId, s.PeriodId, "Cold Archive Template", [new("ARCHIVE", "Code Archive")])));
        var checklist = await Body<ColdChecklistDto>(await staff.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/cold/checklist",
            new ApplyColdChecklistRequest(s.PeriodId, new(Now.AddHours(4)), [new(template.Id, "MAJOR_SPECIFIC")])));
        var item = Assert.Single(checklist.Items);

        var draft = await Body<ColdSubmissionDto>(await student.PostAsJsonAsync($"/api/v1/cold-checklist-items/{item.Id}/draft",
            new SaveColdDraftRequest(0, "8 MiB cold bundle")));

        var zipBytes = BuildZip("cold/source.cs", 8 * 1024 * 1024);
        using (var form = new MultipartFormDataContent())
        {
            var content = new ByteArrayContent(zipBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            form.Add(content, "file", "cold-8mb.zip");
            form.Add(new StringContent(draft.ConcurrencyToken), "concurrencyToken");
            draft = await Body<ColdSubmissionDto>(await student.PostAsync($"/api/v1/cold-submissions/{draft.Id}/files", form));
        }

        var uploadedFile = Assert.Single(draft.Files);
        var previewUrl = $"/api/v1/cold-submissions/{draft.Id}/files/{uploadedFile.Id}/safe-preview";

        // Positive: Authorized student and lead staff preview 8 MiB ZIP -> 200 ZIP_TREE
        var studentPreview = await Body<OfficePreviewDto>(await student.GetAsync(previewUrl));
        Assert.Equal("ZIP_TREE", studentPreview.Kind);
        Assert.Equal("cold/source.cs", Assert.Single(studentPreview.ZipEntries!).Path);

        var staffPreview = await Body<OfficePreviewDto>(await staff.GetAsync(previewUrl));
        Assert.Equal("ZIP_TREE", staffPreview.Kind);

        // Negative: Unauthorized lecturer -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await outsiderLecturer.GetAsync(previewUrl)).StatusCode);

        // Negative: Quarantined cold file -> 409 FILE_QUARANTINED
        await using (var db = database.CreateContext())
        {
            var dbFile = await db.Files.SingleAsync(f => f.Id == uploadedFile.Id);
            dbFile.ScanStatus = FileScanStatuses.Quarantined;
            await db.SaveChangesAsync();
        }
        var quarResp = await student.GetAsync(previewUrl);
        Assert.Equal(HttpStatusCode.Conflict, quarResp.StatusCode);
        Assert.Equal(WorkflowErrorCodes.FileQuarantined, await ReadProblemCode(quarResp));
    }

    private sealed class PreviewFactory(EvaluationDraftDatabaseFixture database) : EvaluationFactory(database)
    {
        public MemoryStorage Storage { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFileStorage>();
                services.AddSingleton<IFileStorage>(Storage);
            });
        }
    }

    private sealed class MemoryStorage : IFileStorage
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new();
        public async Task WriteAsync(string key, Stream content, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            if (!Objects.TryAdd(key, buffer.ToArray())) throw new IOException("Duplicate key");
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) =>
            Objects.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException("Not found", key);
        public Task DeleteAsync(string key, CancellationToken ct)
        {
            Objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }
}
