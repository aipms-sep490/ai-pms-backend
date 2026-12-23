using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Options;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.FinalSubmissions.Abstractions;
using AIPMS.Application.Features.FinalSubmissions.DTOs;
using AIPMS.Application.Features.FinalSubmissions.Models;
using AIPMS.Application.Features.Notifications.Events;
using AIPMS.Application.Features.Supervisors.Abstractions;
using MediatR;
using Microsoft.Extensions.Options;

namespace AIPMS.Application.Features.FinalSubmissions.Services;

public sealed class FinalSubmissionWorkflow(IFinalSubmissionRepository repository, IFinalSubmissionDraftRepository drafts,
    ISupervisorProfileRepository accounts, ICurrentUser currentUser, IFileStorage storage, IAuditTrail audit,
    IPublisher publisher, TimeProvider clock, IOptions<FinalSubmissionSettings>? finalSettings = null)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private long ActorId => currentUser.IsAuthenticated && currentUser.UserId is long id ? id : throw new UnauthorizedException();

    private async Task<FinalDraftProject> Project(long projectId, long actorId, bool teamOnly, CancellationToken ct)
    {
        var actor = await accounts.GetAccountAsync(actorId, ct);
        if (actor is null || !actor.IsActive || (!actor.HasActiveAcademicScope && !actor.Roles.Contains(AppRoles.Admin)))
            throw new ForbiddenException("An active academic account is required.");
        var project = await drafts.GetProjectAsync(projectId, actorId, ct) ?? throw new NotFoundException("Project", projectId);
        if (teamOnly ? !actor.HasActiveAcademicScope || !actor.Roles.Contains(AppRoles.Student) || !project.IsMember
            : !await repository.CanReadAsync(projectId, actorId, ct)) throw new ForbiddenException();
        return project;
    }

    private static void Current(string expected, string? supplied)
    {
        if (!Guid.TryParse(supplied, out var token) || token != Guid.Parse(expected))
            throw new ConflictException("The draft or required checklist changed. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    public Task<FinalRequirementsDto> Requirements(long projectId, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        var actor = ActorId;
        await Project(projectId, actor, false, ct);
        var requirements = await repository.RequirementsAsync(projectId, ct);
        var items = await repository.DeliverablesAsync(projectId, requirements?.DeliverableIds ?? [], ct);
        var canManage = await repository.CanManageAsync(projectId, actor, ct);
        return new FinalRequirementsDto(projectId, requirements?.ConcurrencyToken,
            items.Select(i => new FinalRequirementDefinitionDto(i.Id, i.Title)).ToArray(), canManage);
    }, ct);

    public Task<FinalRequirementsDto> Configure(long projectId, ConfigureFinalRequirementsRequest input, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        var actor = ActorId;
        await drafts.LockProjectAsync(projectId, ct);
        var project = await Project(projectId, actor, false, ct);
        if (!await repository.CanManageAsync(projectId, actor, ct))
            throw new ForbiddenException("Chỉ Cán bộ Khoa chủ trì mới được cấu hình hạng mục bàn giao cuối kỳ.", WorkflowErrorCodes.ScopeAccessDenied);
        if (project.Status != "ACTIVE" || !project.AcademicScopeActive || await repository.GetAsync(projectId, ct) is not null)
            throw new ConflictException("Requirements can only change before submission on an ACTIVE project.");
        var before = await repository.RequirementsAsync(projectId, ct);
        if (before is not null) Current(before.ConcurrencyToken, input.ConcurrencyToken);
        else if (input.ConcurrencyToken is not null) throw new ConflictException("The required checklist does not exist. Reload before creating it.");
        var items = await repository.DeliverablesAsync(projectId, input.DeliverableIds, ct);
        if (items.Count != input.DeliverableIds.Count) throw new ConflictException("Required deliverables must belong to this project.");
        var now = Now;
        var saved = await repository.ConfigureAsync(projectId, input.DeliverableIds, actor, now, ct);
        await audit.RecordAsync(new(actor, "FINAL_REQUIREMENTS_CONFIGURED", "PROJECT", projectId,
            new Dictionary<string, object?> { ["before"] = before, ["after"] = saved }), ct);
        await repository.NotifyRequirementsPublishedAsync(projectId, actor, null, saved.DeliverableIds.Count, now, ct);
        return new FinalRequirementsDto(projectId, saved.ConcurrencyToken,
            items.Select(i => new FinalRequirementDefinitionDto(i.Id, i.Title)).ToArray(), true);
    }, ct);

    public Task<CreatedRequiredDeliverableDto> CreateRequiredDeliverable(long projectId, CreateRequiredDeliverableRequest input, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        var actor = ActorId;
        await drafts.LockProjectAsync(projectId, ct);
        var project = await Project(projectId, actor, false, ct);
        if (!await repository.CanManageAsync(projectId, actor, ct))
            throw new ForbiddenException("Chỉ Cán bộ Khoa chủ trì mới được tạo hạng mục bàn giao cuối kỳ.", WorkflowErrorCodes.ScopeAccessDenied);
        if (project.Status != "ACTIVE" || !project.AcademicScopeActive || await repository.GetAsync(projectId, ct) is not null)
            throw new ConflictException("Required deliverables can only be created before submission on an ACTIVE project.");
        var title = input.Title?.Trim() ?? string.Empty;
        if (title.Length is < 1 or > 200)
            throw new ValidationException(new Dictionary<string, string[]> { ["title"] = ["Tiêu đề hạng mục cần nộp phải từ 1 đến 200 ký tự."] });
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (description is { Length: > 2000 })
            throw new ValidationException(new Dictionary<string, string[]> { ["description"] = ["Mô tả tối đa 2000 ký tự."] });
        var deliverableType = string.IsNullOrWhiteSpace(input.DeliverableType) ? "REPORT" : input.DeliverableType.Trim();
        if (deliverableType.Length > 50)
            throw new ValidationException(new Dictionary<string, string[]> { ["deliverableType"] = ["Loại hạng mục tối đa 50 ký tự."] });
        var now = Now;
        DateTime? dueAtUtc = input.DueAt.HasValue
            ? (input.DueAt.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(input.DueAt.Value, DateTimeKind.Utc) : input.DueAt.Value.ToUniversalTime())
            : null;
        if (dueAtUtc.HasValue && dueAtUtc.Value <= now)
            throw new ValidationException(new Dictionary<string, string[]> { ["dueAt"] = ["Hạn nộp phải ở thời điểm trong tương lai."] });

        var (created, savedReqs) = await repository.CreateRequiredDeliverableAsync(
            projectId, title, description, deliverableType, dueAtUtc, input.MarkAsRequired, actor, now, ct);
        await audit.RecordAsync(new(actor, "FINAL_REQUIREMENT_DELIVERABLE_CREATED", "DELIVERABLE", created.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["deliverable"] = created, ["markAsRequired"] = input.MarkAsRequired }), ct);
        if (input.MarkAsRequired)
            await repository.NotifyRequirementsPublishedAsync(projectId, actor, title, savedReqs.DeliverableIds.Count, now, ct);
        var reqItems = await repository.DeliverablesAsync(projectId, savedReqs.DeliverableIds, ct);
        return new CreatedRequiredDeliverableDto(
            created,
            new FinalRequirementsDto(projectId, savedReqs.ConcurrencyToken,
                reqItems.Select(i => new FinalRequirementDefinitionDto(i.Id, i.Title)).ToArray(), true));
    }, ct);

    public Task<FinalSubmissionChecklistDto> Checklist(long projectId, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        var project = await Project(projectId, ActorId, true, ct);
        return (await Check(project, ct)).Checklist;
    }, ct);

    private sealed record Checked(FinalSubmissionChecklistDto Checklist, FinalDraftRecord? Draft,
        IReadOnlyList<FinalDraftVersion> Versions, IReadOnlyList<FinalSnapshotFile> Files);

    private async Task<Checked> Check(FinalDraftProject project, CancellationToken ct)
    {
        var draft = await drafts.GetAsync(project.Id, ct);
        var requirements = await repository.RequirementsAsync(project.Id, ct);
        var period = draft is null ? null : await drafts.GetPeriodAsync(draft.ProjectPeriodId, Now, ct);
        var blockers = (await FinalSubmissionRules.Blockers(drafts, project, period, Now, ct)).ToList();
        if (await repository.GetAsync(project.Id, ct) is not null) blockers.Add("ALREADY_SUBMITTED");
        if (draft is null) blockers.Add("DRAFT_REQUIRED");
        if (requirements is null || requirements.DeliverableIds.Count == 0) blockers.Add("REQUIREMENTS_NOT_CONFIGURED");
        var versions = await drafts.GetVersionsAsync(project.Id, draft?.VersionIds ?? [], ct);
        if (versions.Count != (draft?.VersionIds.Count ?? 0)) blockers.Add("VERSION_NOT_IN_PROJECT");
        if (versions.Count == 0) blockers.Add("EMPTY_PACKAGE");
        if (versions.Select(v => v.DeliverableId).Distinct().Count() != versions.Count) blockers.Add("DUPLICATE_DELIVERABLE_VERSION");
        var files = await repository.FilesAsync(versions.Select(v => v.Id).ToArray(), ct);
        var invalid = new HashSet<long>();
        foreach (var version in versions)
        {
            if (!version.FilesValid || version.Status is not ("SUBMITTED" or "ACCEPTED"))
            {
                invalid.Add(version.Id);
                blockers.Add($"VERSION_INELIGIBLE:{version.Id}");
                continue;
            }
            foreach (var file in files.Where(f => f.Metadata.ParentId == version.Id))
                if (!await ValidContent(file, ct))
                {
                    invalid.Add(version.Id);
                    blockers.Add($"FILE_CONTENT_INVALID:{file.Metadata.Id}");
                }
        }
        var required = await repository.DeliverablesAsync(project.Id, requirements?.DeliverableIds ?? [], ct);
        var items = new List<FinalRequirementDto>();
        foreach (var id in requirements?.DeliverableIds ?? [])
        {
            var deliverable = required.SingleOrDefault(d => d.Id == id);
            var version = versions.FirstOrDefault(v => v.DeliverableId == id);
            var complete = deliverable is not null && version is not null && !invalid.Contains(version.Id);
            items.Add(new(id, deliverable?.Title ?? "Unavailable deliverable", version?.Id, complete, version?.VersionNumber));
            if (!complete) blockers.Add($"REQUIRED_DELIVERABLE_MISSING:{id}");
        }
        // Content verification can take time; readiness uses the time after storage reads.
        blockers.AddRange(await FinalSubmissionRules.Blockers(drafts, project, period, Now, ct));
        return new(new(project.Id, draft?.ProjectPeriodId, period?.EndAt, draft?.ConcurrencyToken,
            requirements?.ConcurrencyToken, blockers.Count == 0, blockers.Distinct().ToArray(), items), draft, versions, files);
    }

    private async Task<bool> ValidContent(FinalSnapshotFile file, CancellationToken ct)
    {
        try
        {
            await using var stream = await storage.OpenReadAsync(file.StorageKey, ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long size = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > file.Metadata.SizeBytes) return false;
                hash.AppendData(buffer, 0, read);
            }
            return size == file.Metadata.SizeBytes && string.Equals(Convert.ToHexString(hash.GetHashAndReset()),
                file.Metadata.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (ArgumentException) { return false; }
    }

    public Task<FinalSubmissionDto> Submit(long projectId, SubmitFinalSubmissionRequest input, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        if (!(finalSettings?.Value.AllowLegacyOneStepLock ?? false))
            throw new ConflictException(
                "Legacy one-step final submission lock is disabled. Use the 2-step Pre-Defense lock workflow (request-lock -> supervisor-lock).",
                WorkflowErrorCodes.LegacyOneStepFinalLockDisabled);
        var actor = ActorId;
        await drafts.LockProjectAsync(projectId, ct);
        var project = await Project(projectId, actor, true, ct);
        if (!project.IsLeader) throw new ForbiddenException("Only the current student leader can submit the final package.");
        var result = await Check(project, ct);
        if (!result.Checklist.CanSubmit)
        {
            var code = result.Checklist.Blockers.Contains(WorkflowErrorCodes.Gate3NotPassed)
                ? WorkflowErrorCodes.Gate3NotPassed
                : result.Checklist.Blockers.Contains(WorkflowErrorCodes.ProjectNotActive)
                    ? WorkflowErrorCodes.ProjectNotActive
                    : null;
            throw new ConflictException(string.Join(", ", result.Checklist.Blockers), code);
        }
        Current(result.Checklist.DraftConcurrencyToken!, input.DraftConcurrencyToken);
        Current(result.Checklist.RequirementsConcurrencyToken!, input.RequirementsConcurrencyToken);
        var required = result.Checklist.Items.Select(i => i.DeliverableId).ToHashSet();
        var now = Now;
        var submission = new FinalSubmissionRecord(0, projectId, result.Draft!.ProjectPeriodId, actor, now,
            result.Checklist.Deadline!.Value, result.Draft.Notes, result.Draft.ConcurrencyToken,
            result.Checklist.RequirementsConcurrencyToken!, result.Versions.Select(v => new FinalSnapshotItem(v.Id,
                v.DeliverableId, v.Title, v.VersionNumber, v.Status, required.Contains(v.DeliverableId),
                result.Files.Where(f => f.Metadata.ParentId == v.Id).ToArray())).ToArray());
        var saved = await repository.SubmitAsync(submission, ct);
        await audit.RecordAsync(new(actor, "FINAL_SUBMISSION_LOCKED", "FINAL_SUBMISSION", saved.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["beforeStatus"] = "ACTIVE",
                ["afterStatus"] = "FINAL_SUBMISSION", ["snapshot"] = saved.ToDto() }), ct);
        await publisher.Publish(new WorkflowNotificationEvent(WorkflowNotificationKind.FinalSubmissionLocked, saved.Id, actor, now), ct);
        var period = await drafts.GetPeriodAsync(saved.ProjectPeriodId, Now, ct);
        var blockers = await FinalSubmissionRules.Blockers(drafts, project, period, Now, ct);
        if (blockers.Count != 0) throw new ConflictException(string.Join(", ", blockers));
        return saved.ToDto();
    }, ct);

    private async Task<(FinalSubmissionRecord Snapshot, FinalReadScope Scope)> Read(long projectId, CancellationToken ct)
    {
        var actor = ActorId;
        await Project(projectId, actor, false, ct);
        var snapshot = await repository.GetAsync(projectId, ct) ?? throw new NotFoundException("FinalSubmission", projectId);
        var scope = await repository.GetReadScopeAsync(projectId, actor, ct);
        return (snapshot, scope);
    }

    private static bool FileVisibleInScope(FinalSnapshotFile file, FinalReadScope scope)
    {
        if (scope.FullAccess) return true;
        var evScope = file.EvidenceScope?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(evScope) || evScope is "COMMON" or "INTEGRATION" || (file.TargetMajorId is null && file.TargetStudentId is null))
            return scope.IncludeCommon;
        if (evScope == "MAJOR_SPECIFIC")
            return file.TargetMajorId.HasValue && scope.AllowedMajorIds.Contains(file.TargetMajorId.Value);
        if (evScope == "INDIVIDUAL")
        {
            if (file.TargetStudentId.HasValue && scope.AllowedStudentIds.Contains(file.TargetStudentId.Value))
                return !file.TargetMajorId.HasValue || scope.AllowedMajorIds.Count == 0 || scope.AllowedMajorIds.Contains(file.TargetMajorId.Value);
            // Discipline Mentor (no specific student filter, only major filter) sees students within their assigned major
            if (scope.AllowedStudentIds.Count == 0 && file.TargetMajorId.HasValue && scope.AllowedMajorIds.Contains(file.TargetMajorId.Value))
                return true;
            return false;
        }
        return false;
    }

    private static FinalSubmissionRecord ApplyReadScope(FinalSubmissionRecord snapshot, FinalReadScope scope)
    {
        if (scope.FullAccess) return snapshot;
        var filteredItems = snapshot.Items
            .Select(item => item with { Files = item.Files.Where(f => FileVisibleInScope(f, scope)).ToArray() })
            .Where(item => item.Files.Count > 0)
            .ToArray();
        return snapshot with { Items = filteredItems };
    }

    public Task<FinalSubmissionDto> Get(long projectId, CancellationToken ct) => drafts.InTransactionAsync(async () =>
    {
        var (snapshot, scope) = await Read(projectId, ct);
        return ApplyReadScope(snapshot, scope).ToDto();
    }, ct);

    public async Task<FileDownload> Download(long projectId, long fileId, CancellationToken ct)
    {
        var file = await drafts.InTransactionAsync(async () =>
        {
            var (snapshot, scope) = await Read(projectId, ct);
            var matched = snapshot.Items.SelectMany(i => i.Files).SingleOrDefault(f => f.Metadata.Id == fileId)
                ?? throw new NotFoundException("Final submission file", fileId);
            if (!FileVisibleInScope(matched, scope))
                throw new ForbiddenException("This final submission file is outside your assigned academic/evaluation scope.", WorkflowErrorCodes.ScopeAccessDenied);
            return matched;
        }, ct);
        try { return new(await storage.OpenReadAsync(file.StorageKey, ct), file.Metadata.ContentType, file.Metadata.FileName); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { throw new NotFoundException("File content", fileId); }
    }

    public async Task<FileDownload> DownloadBundle(long projectId, CancellationToken ct)
    {
        var scoped = await drafts.InTransactionAsync(async () =>
        {
            var (snapshot, scope) = await Read(projectId, ct);
            return ApplyReadScope(snapshot, scope);
        }, ct);

        var zipBuffer = new MemoryStream();
        using (var archive = new ZipArchive(zipBuffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = new StringBuilder();
            manifest.AppendLine("============================================================");
            manifest.AppendLine("PHIEU XAC NHAN PHIEN BAN BAN GIAO CUOI KY (AI-PMS -> EDUNEXT)");
            manifest.AppendLine("============================================================");
            manifest.AppendLine($"Ma do an (Project ID): {scoped.ProjectId}");
            manifest.AppendLine($"Thoi diem xac nhan (UTC+7): {scoped.SubmittedAt.AddHours(7):dd/MM/yyyy HH:mm:ss}");
            manifest.AppendLine($"Han nop (UTC+7): {scoped.Deadline.AddHours(7):dd/MM/yyyy HH:mm:ss}");
            manifest.AppendLine($"So hang muc: {scoped.Items.Count}");
            manifest.AppendLine();
            manifest.AppendLine("DANH SACH TEP TRONG GOI DA XAC NHAN:");

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idx = 0;
            foreach (var item in scoped.Items)
            {
                var safeFolder = SanitizeZipSegment($"{item.Title}_v{item.VersionNumber}", 60);
                foreach (var file in item.Files)
                {
                    idx++;
                    var safeFile = SanitizeZipSegment(file.Metadata.FileName, 100);
                    var entryPath = $"{safeFolder}/{safeFile}";
                    var suffix = 2;
                    while (!usedNames.Add(entryPath))
                    {
                        entryPath = $"{safeFolder}/{suffix}_{safeFile}";
                        suffix++;
                    }
                    manifest.AppendLine($"{idx}. [{item.Title} - v{item.VersionNumber}] {file.Metadata.FileName} ({file.Metadata.SizeBytes} bytes) | SHA-256: {file.Metadata.Sha256}");

                    try
                    {
                        await using var src = await storage.OpenReadAsync(file.StorageKey, ct);
                        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
                        await using var dest = entry.Open();
                        await src.CopyToAsync(dest, ct);
                    }
                    catch (IOException)
                    {
                        manifest.AppendLine($"   [CANH BAO: Khong doc duoc noi dung tep tu bo nho luu tru]");
                    }
                }
            }

            var manifestEntry = archive.CreateEntry("PHIEU_XAC_NHAN_BAN_CUOI.txt", CompressionLevel.Optimal);
            await using var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await writer.WriteAsync(manifest.ToString());
        }

        zipBuffer.Position = 0;
        return new FileDownload(zipBuffer, "application/zip", $"AI-PMS_Project_{projectId}_Final_Confirmed.zip");
    }

    private static string SanitizeZipSegment(string raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "item";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= maxLen) break;
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' ? '_' : ch);
        }
        var res = sb.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(res) ? "item" : res;
    }
}
