using System.Data;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Deliverables.Abstractions;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Mappers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using AIPMS.Infrastructure.Services.Projects;
using AIPMS.Infrastructure.Persistence.Models;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class DeliverableRepository(AipmsDbContext db, IConfiguration configuration,
    ILogger<DeliverableRepository> logger) : IDeliverableRepository
{
    public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct, Func<Task>? onRollback = null)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("File workflows must own the transaction and its storage cleanup boundary.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var commitAttempted = false;
        try
        {
            var result = await action(ct);
            commitAttempted = true;
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex)
        {
            var rolledBack = false;
            try { await tx.RollbackAsync(CancellationToken.None); rolledBack = true; }
            catch (Exception rollbackError) { logger.LogError(rollbackError, "Could not confirm rollback of file transaction"); }
            db.ChangeTracker.Clear();
            // A lost commit acknowledgement may mean SQL committed. Never delete its object on uncertainty.
            if (!commitAttempted && rolledBack && onRollback is not null) await onRollback();
            if (commitAttempted) logger.LogError(ex, "File transaction commit outcome requires reconciliation; storage retained");
            for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
                if (cause is DbUpdateConcurrencyException || cause is SqlException { Number: 1205 or 1222 or 2601 or 2627 or 547 })
                    throw new ConflictException("The deliverable, version or related record changed. Reload and retry.");
            throw;
        }
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Deliverable writes require a transaction.");
    }

    public async Task LockProjectAsync(long projectId, CancellationToken ct)
    {
        RequireTransaction();
        var rows = await db.Database.SqlQuery<long>($"SELECT id AS Value FROM dbo.projects WITH (UPDLOCK, HOLDLOCK) WHERE id = {projectId}").ToListAsync(ct);
        if (rows.Count == 0) throw new NotFoundException("Project", projectId);
    }

    public async Task<DeliverableProject?> GetProjectAsync(long id, long actorId, CancellationToken ct)
    {
        var baseRow = await db.Projects.AsNoTracking().Where(p => p.Id == id).Select(p => new
        {
            p.Id,
            SemesterId = p.Team.AcademicSemesterId,
            p.Status,
            IsMember = p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null),
            IsLeader = p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null && m.IsLeader)
        }).SingleOrDefaultAsync(ct);
        if (baseRow is null) return null;

        var assignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == id && (a.EndedAt == null || baseRow.Status == "ARCHIVED") && a.SupervisorProfile.UserId == actorId)
            .Select(a => new { a.Id, a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToArrayAsync(ct);
        var primaryAssignment = assignments.FirstOrDefault(a => a.IsPrimary && a.AssignmentType == "PRIMARY");
        var assignmentId = primaryAssignment?.Id ?? assignments.FirstOrDefault()?.Id;
        var isPrimarySupervisor = primaryAssignment is not null;
        var mentorMajorIds = assignments
            .Where(a => a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId.HasValue)
            .Select(a => a.MajorId!.Value)
            .Distinct()
            .ToArray();

        long? studentMajorId = null;
        if (baseRow.IsMember)
        {
            var snapshotJson = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => s.ProjectId == id).OrderByDescending(s => s.Id)
                .Select(s => s.SnapshotJson).FirstOrDefaultAsync(ct);
            studentMajorId = snapshotJson is null
                ? null
                : ProjectAcademicScopeReader.ParseEvidence(snapshotJson)?.Members?.SingleOrDefault(m => m.UserId == actorId)?.MajorId;
            studentMajorId ??= await db.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => u.MajorId).SingleOrDefaultAsync(ct);
        }

        var isLeadStaff = false;
        long[]? staffMajorIds = null;
        var actorDepartment = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId && u.UserRoleUsers.Any(r => r.Role.Code == AppRoles.DepartmentStaff))
            .Select(u => u.DepartmentId)
            .SingleOrDefaultAsync(ct);
        if (actorDepartment.HasValue)
        {
            var scope = await ProjectAcademicScopeReader.ReadAsync(db, id, ct);
            isLeadStaff = scope.LeadDepartmentId == actorDepartment.Value;
            if (scope.MajorDepartmentIds is not null)
            {
                staffMajorIds = scope.MajorDepartmentIds
                    .Where(kv => kv.Value == actorDepartment.Value)
                    .Select(kv => kv.Key)
                    .Distinct()
                    .ToArray();
            }
            else if (scope.MajorIds.Count > 0)
            {
                staffMajorIds = await db.Majors.AsNoTracking()
                    .Where(m => scope.MajorIds.Contains(m.Id) && m.DepartmentId == actorDepartment.Value)
                    .Select(m => m.Id)
                    .ToArrayAsync(ct);
            }
        }

        return new DeliverableProject(
            baseRow.Id,
            baseRow.SemesterId,
            baseRow.Status,
            baseRow.IsMember,
            baseRow.IsLeader,
            assignmentId,
            isPrimarySupervisor,
            mentorMajorIds,
            studentMajorId,
            isLeadStaff,
            staffMajorIds);
    }

    public async Task<bool> HasExecutionWindowAsync(long semesterId, DateTime now, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(now);
        var executionCount = await db.ProjectPeriods.CountAsync(p => p.AcademicSemesterId == semesterId
            && p.PeriodType == "EXECUTION" && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt
            && p.AcademicSemester.Status == "ACTIVE" && p.AcademicSemester.StartDate <= day && day <= p.AcademicSemester.EndDate
            && p.AcademicSemester.Organization.IsActive, ct);
        if (executionCount == 1) return true;
        if (executionCount > 1) return false;

        var finalCount = await db.ProjectPeriods.CountAsync(p => p.AcademicSemesterId == semesterId
            && p.PeriodType == "FINAL_SUBMISSION" && p.Status == "ACTIVE" && p.StartAt <= now && now < p.EndAt
            && p.AcademicSemester.Status == "ACTIVE" && p.AcademicSemester.StartDate <= day && day <= p.AcademicSemester.EndDate
            && p.AcademicSemester.Organization.IsActive, ct);
        return finalCount == 1;
    }

    public Task<bool> MilestoneBelongsAsync(long id, long projectId, CancellationToken ct) =>
        db.Milestones.AsNoTracking().AnyAsync(m => m.Id == id && m.ProjectId == projectId, ct);
    public Task<DeliverableDto?> GetAsync(long id, CancellationToken ct) =>
        db.Deliverables.AsNoTracking().Where(d => d.Id == id).Select(DeliverableMapper.Projection).SingleOrDefaultAsync(ct);

    public async Task<PagedResult<DeliverableDto>> SearchAsync(DeliverableSearch search, CancellationToken ct)
    {
        var query = db.Deliverables.AsNoTracking().Where(d => d.ProjectId == search.ProjectId);
        if (search.Status is not null) query = query.Where(d => d.Status == search.Status);
        if (search.MilestoneId.HasValue) query = query.Where(d => d.MilestoneId == search.MilestoneId);
        if (!string.IsNullOrWhiteSpace(search.DeliverableType)) query = query.Where(d => d.DeliverableType == search.DeliverableType.Trim());
        if (!string.IsNullOrWhiteSpace(search.Search)) query = query.Where(d => d.Title.Contains(search.Search.Trim()));
        if (search.AllowedMajorIds is not null)
        {
            var allowed = search.AllowedMajorIds.ToArray();
            query = query.Where(d => d.EvidenceScope == null || d.EvidenceScope == "COMMON" || d.EvidenceScope == "INTEGRATION"
                || (d.TargetMajorId.HasValue && allowed.Contains(d.TargetMajorId.Value)));
        }
        if (search.RestrictedStudentId.HasValue)
        {
            var studentId = search.RestrictedStudentId.Value;
            var studentMajor = search.StudentMajorId;
            query = query.Where(d => d.EvidenceScope == null || d.EvidenceScope == "COMMON" || d.EvidenceScope == "INTEGRATION"
                || (d.EvidenceScope == "INDIVIDUAL" && d.TargetStudentId == studentId)
                || (d.EvidenceScope == "MAJOR_SPECIFIC" && (!studentMajor.HasValue || d.TargetMajorId == studentMajor.Value)));
        }
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(d => d.Id).Skip((search.Page - 1) * search.PageSize)
            .Take(search.PageSize).Select(DeliverableMapper.Projection).ToListAsync(ct);
        return new(items, search.Page, search.PageSize, count);
    }

    public async Task<DeliverableDto> SaveAsync(long? id, long projectId, SaveDeliverableRequest data, long actorId, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var item = id.HasValue ? await db.Deliverables.SingleAsync(d => d.Id == id, ct)
            : new M.Deliverable { ProjectId = projectId, CreatedBy = actorId, CreatedAt = now, Status = "OPEN" };
        if (data.EvidenceScope is not null)
        {
            if (id.HasValue && (item.EvidenceScope != data.EvidenceScope || item.TargetMajorId != data.TargetMajorId
                || item.TargetStudentId != data.TargetStudentId) && await db.DeliverableVersions.AnyAsync(v => v.DeliverableId == item.Id, ct))
                throw new ConflictException("Evidence targets are immutable after the first submitted version.");
            await ValidateTargetAsync(projectId, actorId, data.EvidenceScope, data.TargetMajorId, data.TargetStudentId, false, ct);
            item.EvidenceScope = data.EvidenceScope;
            item.TargetMajorId = data.TargetMajorId;
            item.TargetStudentId = data.TargetStudentId;
        }
        item.MilestoneId = data.MilestoneId;
        item.Title = data.Title.Trim();
        item.Description = data.Description?.Trim();
        item.DeliverableType = data.DeliverableType?.Trim();
        item.DueAt = data.DueAt;
        item.UpdatedAt = now;
        if (!id.HasValue) db.Deliverables.Add(item);
        await db.SaveChangesAsync(ct);
        return (await GetAsync(item.Id, ct))!;
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        RequireTransaction();
        var deliverable = await db.Deliverables.SingleAsync(d => d.Id == id, ct);
        var linkedRequirements = await db.Set<FinalSubmissionRequirement>()
            .Where(r => r.DeliverableId == id)
            .ToListAsync(ct);
        if (linkedRequirements.Count > 0)
        {
            var projectIds = linkedRequirements.Select(r => r.ProjectId).Distinct().ToArray();
            db.Set<FinalSubmissionRequirement>().RemoveRange(linkedRequirements);
            var parents = await db.Set<FinalSubmissionRequirements>()
                .Where(p => projectIds.Contains(p.ProjectId))
                .ToListAsync(ct);
            var now = DateTime.UtcNow;
            foreach (var parent in parents)
            {
                parent.ConcurrencyToken = Guid.NewGuid();
                parent.UpdatedAt = now;
            }
        }
        db.Deliverables.Remove(deliverable);
        await db.SaveChangesAsync(ct);
    }

    public async Task<DeliverableVersionDto?> GetVersionAsync(long id, CancellationToken ct)
    {
        var version = await db.DeliverableVersions.AsNoTracking().Include(v => v.Files).SingleOrDefaultAsync(v => v.Id == id, ct);
        if (version is null) return null;
        var userIds = version.Files.Select(f => f.UploadedBy).Append(version.SubmittedBy).Distinct().ToArray();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return version.ToDto(names);
    }

    public async Task<PagedResult<DeliverableVersionDto>> VersionsAsync(long id, int page, int pageSize, CancellationToken ct)
    {
        var query = db.DeliverableVersions.AsNoTracking().Where(v => v.DeliverableId == id);
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(v => v.VersionNumber).Skip((page - 1) * pageSize).Take(pageSize).Include(v => v.Files).ToListAsync(ct);
        var userIds = items.Select(v => v.SubmittedBy)
            .Concat(items.SelectMany(v => v.Files).Select(f => f.UploadedBy))
            .Distinct().ToArray();
        var names = userIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return new(items.Select(v => v.ToDto(names)).ToArray(), page, pageSize, count);
    }

    public async Task<DeliverableVersionDto> SubmitAsync(long id, int number, long actorId, string? note,
        string storageKey, ValidatedUpload file, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var item = await db.Deliverables.SingleAsync(d => d.Id == id, ct);
        if (item.EvidenceScope is not null)
            await ValidateTargetAsync(item.ProjectId, actorId, item.EvidenceScope, item.TargetMajorId, item.TargetStudentId, true, ct);
        var version = new M.DeliverableVersion { DeliverableId = id, VersionNumber = number, SubmittedBy = actorId,
            SubmissionNote = note, SubmittedAt = now, CreatedAt = now, UpdatedAt = now, Status = "SUBMITTED" };
        var metadata = NewFile(storageKey, file, actorId, now);
        version.Files.Add(metadata);
        db.DeliverableVersions.Add(version);
        item.Status = "SUBMITTED";
        item.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        // TK-W2-03: Auto-record submitted deliverable into read-only project evidence ledger.
        await ProjectEvidenceAutoRecorder.TryRecordAsync(
            db,
            item.ProjectId,
            item.TargetMajorId,
            "DELIVERABLE",
            item.Id,
            $"Tự động ghi nhận khi nộp phiên bản v{number} sản phẩm bàn giao: {item.Title}",
            actorId,
            now,
            ct);

        if (!bool.TryParse(configuration["Deliverables:NotifyReviewer"], out var notify) || notify)
        {
            var reviewers = await db.SupervisorAssignments.Where(a => a.ProjectId == item.ProjectId && a.EndedAt == null
                && a.SupervisorProfile.User.Status == "ACTIVE"
                && a.SupervisorProfile.User.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Lecturer))
                .Select(a => a.SupervisorProfile.UserId).Distinct().ToListAsync(ct);
            if (reviewers.Count > 0)
            {
                var project = await db.Projects.AsNoTracking().Where(p => p.Id == item.ProjectId)
                    .Select(p => new { p.Code, p.Title }).FirstOrDefaultAsync(ct);
                var actorName = await db.Users.AsNoTracking().Where(u => u.Id == actorId)
                    .Select(u => u.FullName).FirstOrDefaultAsync(ct);
                var rawTitle = project is null
                    ? $"Nộp phiên bản mới sản phẩm bàn giao: {item.Title}"
                    : $"Nộp phiên bản mới sản phẩm bàn giao ({project.Code}): {item.Title}";
                var safeTitle = rawTitle.Length <= 255 ? rawTitle : rawTitle[..255];
                var projectLabel = project is null ? "" : string.IsNullOrWhiteSpace(project.Title) ? $" của đồ án {project.Code}" : $" của đồ án {project.Code} - {project.Title}";
                var content = $"{(string.IsNullOrWhiteSpace(actorName) ? "Sinh viên" : actorName)} đã nộp phiên bản v{number} cho sản phẩm bàn giao \"{item.Title}\"{projectLabel} và sẵn sàng để xem xét.";
                db.Notifications.Add(new() { CreatedBy = actorId, NotificationType = "DELIVERABLE_SUBMITTED",
                    Title = safeTitle, Content = content,
                    RelatedEntityType = "DELIVERABLE_VERSION", RelatedEntityId = version.Id, CreatedAt = now, UpdatedAt = now,
                    NotificationRecipients = reviewers.Select(user => new M.NotificationRecipient { UserId = user, CreatedAt = now, UpdatedAt = now }).ToArray() });
                await db.SaveChangesAsync(ct);
            }
        }
        return (await GetVersionAsync(version.Id, ct))!;
    }

    public async Task<DeliverableFeedbackDto> ReviewAsync(long versionId, long assignmentId, long actorId,
        string decision, string feedback, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var version = await db.DeliverableVersions.Include(v => v.Deliverable).SingleAsync(v => v.Id == versionId, ct);
        version.Status = decision;
        version.UpdatedAt = now;
        version.Deliverable.Status = decision;
        version.Deliverable.UpdatedAt = now;
        var result = new M.SupervisorFeedback { ProjectId = version.Deliverable.ProjectId, SupervisorAssignmentId = assignmentId,
            DeliverableVersionId = versionId, FeedbackText = feedback, CreatedAt = now, UpdatedAt = now };
        db.SupervisorFeedbacks.Add(result);
        await db.SaveChangesAsync(ct);
        return new(result.Id, result.ProjectId, versionId, assignmentId, actorId, result.FeedbackText, now);
    }

    public async Task<PagedResult<DeliverableFeedbackDto>> FeedbackAsync(long id, int page, int pageSize, CancellationToken ct)
    {
        var query = db.SupervisorFeedbacks.AsNoTracking().Where(f => f.DeliverableVersionId == id);
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(f => f.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(DeliverableMapper.FeedbackProjection).ToListAsync(ct);
        return new(items, page, pageSize, count);
    }

    public async Task<FileParent?> GetParentAsync(string type, long id, CancellationToken ct) => type switch
    {
        "VERSION" => await db.DeliverableVersions.AsNoTracking().Where(v => v.Id == id)
            .Select(v => new FileParent(type, id, v.Deliverable.ProjectId, v.Status, v.SubmittedBy,
                v.Deliverable.EvidenceScope, v.Deliverable.TargetMajorId, v.Deliverable.TargetStudentId, null))
            .SingleOrDefaultAsync(ct),
        "REPORT" => await db.ProgressReports.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new FileParent(type, id, r.ProjectId, r.Status, r.SubmittedBy, "COMMON", null, null, null))
            .SingleOrDefaultAsync(ct),
        "MEETING" => await db.Meetings.AsNoTracking().Where(m => m.Id == id)
            .Select(m => new FileParent(type, id, m.ProjectId, m.Status, m.CreatedBy, "COMMON", null, null, null))
            .SingleOrDefaultAsync(ct),
        "FEEDBACK" => await db.SupervisorFeedbacks.AsNoTracking().Where(f => f.Id == id)
            .Select(f => new FileParent(type, id, f.ProjectId, "LOCKED", f.SupervisorAssignment.SupervisorProfile.UserId,
                f.SupervisorAssignment.AssignmentType == "DISCIPLINE_MENTOR" && f.SupervisorAssignment.MajorId.HasValue ? "MAJOR_SPECIFIC" : "COMMON",
                f.SupervisorAssignment.AssignmentType == "DISCIPLINE_MENTOR" ? f.SupervisorAssignment.MajorId : null,
                null, null))
            .SingleOrDefaultAsync(ct),
        "TASK" => await GetTaskParentAsync(id, ct),
        _ => null
    };

    private async Task<FileParent?> GetTaskParentAsync(long taskId, CancellationToken ct)
    {
        var task = await db.Tasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new { t.Id, t.Milestone.ProjectId, t.Status, t.CreatedBy })
            .SingleOrDefaultAsync(ct);
        if (task is null) return null;
        var majorIds = await db.Set<M.TaskDiscipline>().AsNoTracking()
            .Where(td => td.TaskId == taskId)
            .Select(td => td.MajorId)
            .Distinct()
            .ToArrayAsync(ct);
        return new FileParent("TASK", task.Id, task.ProjectId, task.Status, task.CreatedBy,
            majorIds.Length > 0 ? "MAJOR_SPECIFIC" : "COMMON", null, null, majorIds);
    }

    public async Task<StoredProjectFile?> GetFileAsync(long id, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking().Include(f => f.DeliverableVersion).ThenInclude(v => v!.Deliverable)
            .Include(f => f.ProgressReport).Include(f => f.Meeting).Include(f => f.SupervisorFeedback).Include(f => f.Task).ThenInclude(t => t!.Milestone).SingleOrDefaultAsync(f => f.Id == id, ct);
        if (file is null) return null;
        var uploaderName = await db.Users.AsNoTracking().Where(u => u.Id == file.UploadedBy).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        return new(file.ToDto(uploaderName), file.StoragePath,
            file.Task?.Milestone.ProjectId ?? file.DeliverableVersion?.Deliverable.ProjectId ?? file.ProgressReport?.ProjectId ?? file.Meeting?.ProjectId ?? file.SupervisorFeedback?.ProjectId ?? 0,
            new[] { file.TaskId, file.DeliverableVersionId, file.ProgressReportId, file.MeetingId, file.SupervisorFeedbackId }.Count(x => x.HasValue));
    }

    public async Task<StoredProjectFile?> FindFileByStorageKeyAsync(string storageKey, CancellationToken ct)
    {
        var id = await db.Files.AsNoTracking().Where(f => f.StoragePath == storageKey)
            .Select(f => (long?)f.Id).SingleOrDefaultAsync(ct);
        return id.HasValue ? await GetFileAsync(id.Value, ct) : null;
    }

    public async Task<PagedResult<ProjectFileDto>> FilesAsync(FileSearch search, CancellationToken ct)
    {
        var query = db.Files.AsNoTracking().Where(f =>
            (f.DeliverableVersion != null && f.DeliverableVersion.Deliverable.ProjectId == search.ProjectId)
            || (f.ProgressReport != null && f.ProgressReport.ProjectId == search.ProjectId)
            || (f.Meeting != null && f.Meeting.ProjectId == search.ProjectId)
            || (f.SupervisorFeedback != null && f.SupervisorFeedback.ProjectId == search.ProjectId)
            || (f.Task != null && f.Task.Milestone.ProjectId == search.ProjectId));
        if (!string.IsNullOrWhiteSpace(search.Search)) query = query.Where(f => f.OriginalFileName.Contains(search.Search.Trim()));
        if (!string.IsNullOrWhiteSpace(search.ContentType)) query = query.Where(f => f.MimeType == search.ContentType.Trim());
        if (search.UploadedBy.HasValue) query = query.Where(f => f.UploadedBy == search.UploadedBy);
        if (search.From.HasValue) query = query.Where(f => f.CreatedAt >= search.From);
        if (search.To.HasValue) query = query.Where(f => f.CreatedAt < search.To);
        query = search.ParentType switch
        {
            "VERSION" => query.Where(f => f.DeliverableVersionId != null && (!search.ParentId.HasValue || f.DeliverableVersionId == search.ParentId)),
            "REPORT" => query.Where(f => f.ProgressReportId != null && (!search.ParentId.HasValue || f.ProgressReportId == search.ParentId)),
            "MEETING" => query.Where(f => f.MeetingId != null && (!search.ParentId.HasValue || f.MeetingId == search.ParentId)),
            "FEEDBACK" => query.Where(f => f.SupervisorFeedbackId != null && (!search.ParentId.HasValue || f.SupervisorFeedbackId == search.ParentId)),
            "TASK" => query.Where(f => f.TaskId != null && (!search.ParentId.HasValue || f.TaskId == search.ParentId)),
            _ => query
        };
        if (search.AllowedMajorIds is not null)
        {
            var allowed = search.AllowedMajorIds.ToArray();
            query = query.Where(f =>
                (f.DeliverableVersion != null && (f.DeliverableVersion.Deliverable.EvidenceScope == null
                    || f.DeliverableVersion.Deliverable.EvidenceScope == "COMMON"
                    || f.DeliverableVersion.Deliverable.EvidenceScope == "INTEGRATION"
                    || (f.DeliverableVersion.Deliverable.TargetMajorId.HasValue && allowed.Contains(f.DeliverableVersion.Deliverable.TargetMajorId.Value))))
                || (f.TaskId != null && (!db.Set<M.TaskDiscipline>().Any(td => td.TaskId == f.TaskId.Value)
                    || db.Set<M.TaskDiscipline>().Any(td => td.TaskId == f.TaskId.Value && allowed.Contains(td.MajorId))))
                || (f.SupervisorFeedback != null && (f.SupervisorFeedback.SupervisorAssignment.AssignmentType != "DISCIPLINE_MENTOR"
                    || f.SupervisorFeedback.SupervisorAssignment.MajorId == null
                    || allowed.Contains(f.SupervisorFeedback.SupervisorAssignment.MajorId.Value)))
                || f.ProgressReportId != null
                || f.MeetingId != null);
        }
        if (search.RestrictedStudentId.HasValue)
        {
            var studentId = search.RestrictedStudentId.Value;
            var studentMajor = search.StudentMajorId;
            query = query.Where(f => f.DeliverableVersion == null
                || f.DeliverableVersion.Deliverable.EvidenceScope == null
                || f.DeliverableVersion.Deliverable.EvidenceScope == "COMMON"
                || f.DeliverableVersion.Deliverable.EvidenceScope == "INTEGRATION"
                || (f.DeliverableVersion.Deliverable.EvidenceScope == "INDIVIDUAL" && f.DeliverableVersion.Deliverable.TargetStudentId == studentId)
                || (f.DeliverableVersion.Deliverable.EvidenceScope == "MAJOR_SPECIFIC" && (!studentMajor.HasValue || f.DeliverableVersion.Deliverable.TargetMajorId == studentMajor.Value)));
        }
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(f => f.Id).Skip((search.Page - 1) * search.PageSize).Take(search.PageSize).Select(DeliverableMapper.FileProjection).ToListAsync(ct);
        return new(items, search.Page, search.PageSize, count);
    }

    public async Task<ProjectFileDto> AttachAsync(FileParent parent, string key, UploadMetadata file, long actorId, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var result = NewFile(key, file, actorId, now);
        if (parent.Type == "REPORT") result.ProgressReportId = parent.Id;
        else if (parent.Type == "MEETING") result.MeetingId = parent.Id;
        else if (parent.Type == "TASK") result.TaskId = parent.Id;
        else throw new InvalidOperationException("Standalone uploads require an editable report, meeting or task parent.");
        db.Files.Add(result);
        await db.SaveChangesAsync(ct);
        var uploaderName = await db.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        return result.ToDto(uploaderName);
    }

    public async Task DeleteFileAsync(long id, CancellationToken ct)
    {
        RequireTransaction();
        var file = await db.Files.SingleAsync(f => f.Id == id, ct);
        var referencedInLedger = await db.Set<M.ProjectEvidence>().AnyAsync(e => e.FileId == id, ct);
        var referencedInCold = await db.Set<ColdSubmissionFile>().AnyAsync(c => c.FileId == id, ct);
        var referencedInFinal = file.DeliverableVersionId.HasValue
            && await db.Set<FinalSubmissionItem>().AnyAsync(i => i.DeliverableVersionId == file.DeliverableVersionId.Value, ct);
        if (referencedInLedger || referencedInCold || referencedInFinal)
            throw new ConflictException(
                "This file is referenced by locked evidence, a gate snapshot, or a final submission and cannot be deleted.",
                WorkflowErrorCodes.RestrictedDelete);
        try
        {
            db.Files.Remove(file);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 547 })
        {
            throw new ConflictException(
                "This file is referenced by another locked record and cannot be deleted.",
                WorkflowErrorCodes.RestrictedDelete);
        }
    }

    private async Task ValidateTargetAsync(long projectId, long actorId, string scope, long? majorId, long? studentId,
        bool submitting, CancellationToken ct)
    {
        if (!(scope == "COMMON" && majorId is null && studentId is null
            || scope == "MAJOR_SPECIFIC" && majorId is > 0 && studentId is null
            || scope == "INDIVIDUAL" && majorId is > 0 && studentId is > 0))
            throw new ConflictException("Invalid evidence target.");
        var json = await db.Set<ProjectRegistrationSnapshot>().Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Id).Select(s => s.SnapshotJson).FirstOrDefaultAsync(ct);
        var evidence = json is null ? null : ProjectAcademicScopeReader.ParseEvidence(json);
        if (evidence is null || majorId.HasValue && !evidence.Scope.Requirements.Any(m => m.MajorId == majorId)
            || studentId.HasValue && !evidence.Members.Any(m => m.UserId == studentId && m.MajorId == majorId))
            throw new ConflictException("Evidence target requires a proven frozen project roster and major scope.");
        if (submitting && (scope == "INDIVIDUAL" && studentId != actorId
            || majorId.HasValue && !evidence.Members.Any(m => m.UserId == actorId && m.MajorId == majorId)))
            throw new ForbiddenException("Students may submit only within their frozen evidence target.");
        if (!submitting && !await ProjectExecutionAuthority.IsManagerAsync(db, projectId, actorId, ct)
            && !(scope == "MAJOR_SPECIFIC" && await db.SupervisorAssignments.AnyAsync(a => a.ProjectId == projectId
                && a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId == majorId && a.EndedAt == null
                && a.SupervisorProfile.UserId == actorId, ct)))
            throw new ForbiddenException("Only the project leader, Primary or responsible major Mentor may declare this evidence target.");
    }

    private static M.File NewFile(string key, UploadMetadata file, long actor, DateTime now) => new()
    {
        UploadedBy = actor, OriginalFileName = file.FileName, StoredFileName = key, StoragePath = key,
        MimeType = file.ContentType, FileSizeBytes = file.Length, ChecksumSha256 = file.Sha256, CreatedAt = now, UpdatedAt = now
    };
}
