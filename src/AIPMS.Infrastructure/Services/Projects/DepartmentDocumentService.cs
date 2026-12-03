using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Deliverables.Services;
using AIPMS.Application.Features.DepartmentDocuments;
using AIPMS.Application.Features.DepartmentDocuments.Abstractions;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class DepartmentDocumentService(AipmsDbContext db, ICurrentUser current, IFileStorage storage,
    IAuditTrail audit, TimeProvider clock, IFileSecurityScanner scanner, ILogger<DepartmentDocumentService> logger,
    IOfficePreviewService? officePreview = null) : IDepartmentDocumentService
{
    private long Actor => current.IsAuthenticated && current.UserId is long id ? id : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static ValidationException Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
    private static DepartmentDocumentDto Dto(DepartmentDocumentTemplate row) => new(row.Id, row.DepartmentId, row.MajorId,
        row.ProjectPeriodId, row.Code, row.Title, row.Version, row.Status, row.FileName, row.ContentType,
        row.SizeBytes, row.Sha256, row.ConcurrencyToken.ToString("N"), DateTime.SpecifyKind(row.UploadedAt, DateTimeKind.Utc),
        row.PublishedAt.HasValue ? DateTime.SpecifyKind(row.PublishedAt.Value, DateTimeKind.Utc) : null);

    private async Task<(long? DepartmentId, long OrganizationId, long? MajorId, bool Staff)> Identity(CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == Actor && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, u.MajorId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId
                : u.Major != null ? (long?)u.Major.Department.OrganizationId : null,
                Staff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF") }).SingleOrDefaultAsync(ct);
        if (user is null || user.OrganizationId is null) throw new ForbiddenException("An active academic account is required.");
        return (user.DepartmentId, user.OrganizationId.Value, user.MajorId, user.Staff);
    }

    private async Task RequireManagement(long majorId, long? periodId, CancellationToken ct)
    {
        var user = await Identity(ct);
        if (!user.Staff || !await db.Majors.AnyAsync(m => m.Id == majorId && m.IsActive && m.DepartmentId == user.DepartmentId
            && m.Department.IsActive && m.Department.Organization.IsActive, ct))
            throw new ForbiddenException("Only staff of this major's department may manage its templates.");
        if (periodId.HasValue && !await db.ProjectPeriods.AnyAsync(p => p.Id == periodId.Value
            && p.AcademicSemester.OrganizationId == user.OrganizationId, ct))
            throw new ForbiddenException("Project period is outside the department organization.");
    }

    private async Task<long[]> ActorProjectSemesterIds(long majorId, CancellationToken ct)
    {
        var studentSemesters = await db.TeamMembers.AsNoTracking()
            .Where(m => m.UserId == Actor && m.LeftAt == null
                && m.Team.Project != null && m.Team.Project.ProjectMajors.Any(p => p.MajorId == majorId))
            .Select(m => m.Team.AcademicSemesterId)
            .Distinct()
            .ToArrayAsync(ct);

        var supervisorSemesters = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.EndedAt == null && a.SupervisorProfile.UserId == Actor
                && a.Project.ProjectMajors.Any(p => p.MajorId == majorId))
            .Select(a => a.Project.Team.AcademicSemesterId)
            .Distinct()
            .ToArrayAsync(ct);

        var reviewerSemesters = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.ReviewerId == Actor && a.Status != "REVOKED"
                && a.GateInstance.Project.ProjectMajors.Any(p => p.MajorId == majorId))
            .Select(a => a.GateInstance.Project.Team.AcademicSemesterId)
            .Distinct()
            .ToArrayAsync(ct);

        return studentSemesters.Concat(supervisorSemesters).Concat(reviewerSemesters).Distinct().ToArray();
    }

    private async Task<bool> CanRead(DepartmentDocumentTemplate row, CancellationToken ct)
    {
        var user = await Identity(ct);
        if (!await db.Majors.AnyAsync(m => m.Id == row.MajorId && m.Department.OrganizationId == user.OrganizationId, ct)) return false;
        if (user.Staff && user.DepartmentId == row.DepartmentId) return true;
        if (row.Status != "PUBLISHED") return false;
        if (user.Staff) return true;
        // Active Gate Reviewers whose assigned gate references this department template document may download it.
        var isAssignedGateReviewerForDoc = await db.GateReviewerAssignments.AsNoTracking()
            .AnyAsync(a => a.ReviewerId == Actor && a.Status != "REVOKED"
                && a.GateInstance.Requirements.Any(req => req.TemplateDocumentId == row.Id), ct);
        if (isAssignedGateReviewerForDoc) return true;

        // CL-05: Active Team Members and active Supervisors/Mentors on ANY project whose gate requirement references
        // this PUBLISHED template document may download it (even across majors/periods within the same organization).
        var linkedProjectIds = await db.ProjectGateRequirements.AsNoTracking()
            .Where(req => req.TemplateDocumentId == row.Id)
            .Select(req => req.GateInstance.ProjectId)
            .Distinct()
            .ToArrayAsync(ct);
        if (linkedProjectIds.Length > 0)
        {
            var isProjectTeamMemberForDoc = await db.TeamMembers.AsNoTracking()
                .AnyAsync(m => m.UserId == Actor && m.LeftAt == null
                    && m.Team.Project != null && linkedProjectIds.Contains(m.Team.Project.Id), ct);
            if (isProjectTeamMemberForDoc) return true;

            var isProjectSupervisorForDoc = await db.SupervisorAssignments.AsNoTracking()
                .AnyAsync(a => a.EndedAt == null && a.SupervisorProfile.UserId == Actor
                    && linkedProjectIds.Contains(a.ProjectId), ct);
            if (isProjectSupervisorForDoc) return true;
        }
        if (row.ProjectPeriodId is null && user.MajorId == row.MajorId) return true;
        var semesterIds = await ActorProjectSemesterIds(row.MajorId, ct);
        if (semesterIds.Length == 0)
            return user.MajorId == row.MajorId && row.ProjectPeriodId is null;
        if (!row.ProjectPeriodId.HasValue) return true;
        return await db.ProjectPeriods.AsNoTracking()
            .AnyAsync(p => p.Id == row.ProjectPeriodId.Value && semesterIds.Contains(p.AcademicSemesterId), ct);
    }

    public async Task<IReadOnlyList<DepartmentDocumentDto>> List(long majorId, long? projectPeriodId, CancellationToken ct)
    {
        var user = await Identity(ct);
        var major = await db.Majors.AsNoTracking().Where(m => m.Id == majorId && m.IsActive)
            .Select(m => new { m.DepartmentId, m.Department.OrganizationId }).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Major", majorId);
        if (major.OrganizationId != user.OrganizationId) throw new ForbiddenException();
        var manage = user.Staff && user.DepartmentId == major.DepartmentId;
        var semesterIds = manage ? [] : await ActorProjectSemesterIds(majorId, ct);
        var participates = user.Staff || user.MajorId == majorId || semesterIds.Length > 0;
        if (!participates) throw new ForbiddenException();
        var query = db.Set<DepartmentDocumentTemplate>().AsNoTracking().Where(x => x.MajorId == majorId);
        if (projectPeriodId.HasValue) query = query.Where(x => x.ProjectPeriodId == null || x.ProjectPeriodId == projectPeriodId.Value);
        if (!manage)
        {
            query = query.Where(x => x.Status == "PUBLISHED");
            if (!user.Staff)
            {
                query = query.Where(x => x.ProjectPeriodId == null
                    || db.ProjectPeriods.Any(p => p.Id == x.ProjectPeriodId && semesterIds.Contains(p.AcademicSemesterId)));
            }
        }
        return (await query.OrderBy(x => x.Code).ThenByDescending(x => x.Version).ToArrayAsync(ct)).Select(Dto).ToArray();
    }

    public async Task<DepartmentDocumentDto> Upload(long majorId, long? projectPeriodId, string code, string title, UploadContent file, CancellationToken ct)
    {
        await RequireManagement(majorId, projectPeriodId, ct);
        code = code.Trim().ToUpperInvariant(); title = title.Trim();
        if (code.Length is < 2 or > 60 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw Invalid("code", "Code must contain 2–60 ASCII letters, digits, underscores or hyphens.");
        if (title.Length is < 2 or > 200) throw Invalid("title", "Title must contain 2–200 characters.");
        if (Path.GetExtension(file.FileName).ToLowerInvariant() is not (".pdf" or ".docx" or ".xlsx"))
            throw Invalid("file", "Department templates accept PDF, DOCX or XLSX.");
        var validated = await UploadValidator.ReadAsync(file, ct, allowArchiveVideoTier: false, allowQuarantineFallback: true);
        using (var scanStream = new MemoryStream(validated.Bytes, writable: false))
        {
            var scan = await scanner.ScanAsync(scanStream, validated.FileName, validated.ContentType, ct);
            if (!scan.IsSafe)
            {
                await audit.RecordAsync(new(Actor, "FILE_SCAN_QUARANTINED", "DEPARTMENT_DOCUMENT_TEMPLATE", null,
                    new Dictionary<string, object?> { ["flow"] = "DEPARTMENT_DOCUMENT", ["provider"] = scan.Provider, ["reason"] = scan.Details, ["fileName"] = validated.FileName, ["verdict"] = "QUARANTINED" },
                    Outcome: "DENIED"), ct);
                throw new AIPMS.Domain.Exceptions.DomainException(scan.Details ?? "File failed security scan and was quarantined.", WorkflowErrorCodes.FileQuarantined);
            }
        }
        var key = Guid.NewGuid().ToString("N");
        await using (var stream = new MemoryStream(validated.Bytes, writable: false))
            await storage.WriteAsync(key, stream, ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await RequireManagement(majorId, projectPeriodId, ct);
            var deptId = (await Identity(ct)).DepartmentId!.Value;
            var version = (await db.Set<DepartmentDocumentTemplate>().Where(x => x.DepartmentId == deptId
                && x.MajorId == majorId && x.ProjectPeriodId == projectPeriodId && x.Code == code)
                .MaxAsync(x => (int?)x.Version, ct) ?? 0) + 1;
            var row = new DepartmentDocumentTemplate { DepartmentId = deptId, MajorId = majorId,
                ProjectPeriodId = projectPeriodId, Code = code, Title = title, Version = version,
                FileName = validated.FileName, ContentType = validated.ContentType, SizeBytes = validated.Bytes.Length,
                Sha256 = validated.Sha256, StorageKey = key, UploadedBy = Actor, UploadedAt = Now };
            db.Set<DepartmentDocumentTemplate>().Add(row);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(Actor, "DEPARTMENT_DOCUMENT_UPLOADED", "DEPARTMENT_DOCUMENT_TEMPLATE", row.Id,
                new Dictionary<string, object?> { ["majorId"] = majorId, ["version"] = version, ["sha256"] = row.Sha256 }), ct);
            await tx.CommitAsync(ct);
            return Dto(row);
        }
        catch
        {
            try { await storage.DeleteAsync(key, CancellationToken.None); }
            catch (Exception ex) { logger.LogError(ex, "Department document cleanup failed; storage reconciliation required"); }
            throw;
        }
    }

    private async Task<DepartmentDocumentDto> ChangeStatus(long id, string token, string target, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var row = await db.Set<DepartmentDocumentTemplate>().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new NotFoundException("DepartmentDocumentTemplate", id);
        await RequireManagement(row.MajorId, row.ProjectPeriodId, ct);
        if (!Guid.TryParse(token, out var parsed) || parsed != row.ConcurrencyToken)
            throw new ConflictException("Template changed; reload before retrying.");
        if (target == "PUBLISHED")
        {
            if (row.Status != "DRAFT") throw new ConflictException("Only a draft template can be published.");
            var newer = await db.Set<DepartmentDocumentTemplate>().AnyAsync(x => x.DepartmentId == row.DepartmentId
                && x.MajorId == row.MajorId && x.ProjectPeriodId == row.ProjectPeriodId && x.Code == row.Code && x.Version > row.Version, ct);
            if (newer) throw new ConflictException("Publish the latest version of this template.");
            var old = await db.Set<DepartmentDocumentTemplate>().Where(x => x.DepartmentId == row.DepartmentId
                && x.MajorId == row.MajorId && x.ProjectPeriodId == row.ProjectPeriodId && x.Code == row.Code && x.Status == "PUBLISHED").ToArrayAsync(ct);
            foreach (var prior in old) { prior.Status = "RETIRED"; prior.ConcurrencyToken = Guid.NewGuid(); }
            row.PublishedAt = Now;
        }
        else if (row.Status != "PUBLISHED") throw new ConflictException("Only a published template can be retired.");
        row.Status = target; row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, $"DEPARTMENT_DOCUMENT_{target}", "DEPARTMENT_DOCUMENT_TEMPLATE", id,
            new Dictionary<string, object?> { ["majorId"] = row.MajorId, ["version"] = row.Version }), ct);
        await tx.CommitAsync(ct);
        return Dto(row);
    }
    public Task<DepartmentDocumentDto> Publish(long id, string token, CancellationToken ct) => ChangeStatus(id, token, "PUBLISHED", ct);
    public Task<DepartmentDocumentDto> Retire(long id, string token, CancellationToken ct) => ChangeStatus(id, token, "RETIRED", ct);

    public async Task<FileDownload> Download(long id, CancellationToken ct)
    {
        var row = await db.Set<DepartmentDocumentTemplate>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new NotFoundException("DepartmentDocumentTemplate", id);
        if (!await CanRead(row, ct)) throw new ForbiddenException();
        return new(await storage.OpenReadAsync(row.StorageKey, ct), row.ContentType, row.FileName, row.SizeBytes);
    }

    public async Task<OfficePreviewDto> SafePreview(long id, CancellationToken ct)
    {
        var row = await db.Set<DepartmentDocumentTemplate>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new NotFoundException("DepartmentDocumentTemplate", id);
        if (!await CanRead(row, ct)) throw new ForbiddenException();
        try
        {
            await using var stream = await storage.OpenReadAsync(row.StorageKey, ct);
            var previewService = officePreview ?? new OfficePreviewService();
            return previewService.Preview(row.FileName, stream, row.SizeBytes > 0 ? row.SizeBytes : null);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NotFoundException("DepartmentDocumentTemplateContent", id);
        }
    }
}
