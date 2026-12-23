using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.FinalSubmissions.Abstractions;
using AIPMS.Application.Features.FinalSubmissions.Models;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Mappers;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal sealed class FinalSubmissionRepository(AipmsDbContext db) : IFinalSubmissionRepository
{
    public async Task<bool> CanManageAsync(long projectId, long actorId, CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.DepartmentId,
                DeptActive = u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive,
                DeptOrgId = u.Department == null ? (long?)null : u.Department.OrganizationId,
                IsStaff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")
            })
            .SingleOrDefaultAsync(ct);

        if (actor is null || !actor.IsStaff || !actor.DeptActive || !actor.DepartmentId.HasValue)
            return false;

        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (scope.LeadDepartmentId is long leadDeptId)
            return actor.DepartmentId.Value == leadDeptId;

        return await db.ProjectMajors.AsNoTracking().AnyAsync(m =>
            m.ProjectId == projectId && m.Major.IsActive
            && m.Major.DepartmentId == actor.DepartmentId.Value
            && m.Major.Department.OrganizationId == m.Project.Team.AcademicSemester.OrganizationId, ct);
    }

    public async Task<bool> CanReadAsync(long projectId, long actorId, CancellationToken ct)
    {
        if (await CanManageAsync(projectId, actorId, ct)) return true;
        return await db.Users.AnyAsync(u => u.Id == actorId && u.Status == "ACTIVE" &&
            (u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN") ||
             (u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive &&
              ((u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")
                && db.ProjectMajors.Any(m => m.ProjectId == projectId && m.Major.IsActive
                    && m.Major.DepartmentId == u.DepartmentId
                    && m.Major.Department.OrganizationId == m.Project.Team.AcademicSemester.OrganizationId))
              || db.Projects.Any(p => p.Id == projectId && p.Team.AcademicSemester.OrganizationId == u.Department.OrganizationId
                && ((u.UserRoleUsers.Any(r => r.Role.Code == "STUDENT") && p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null))
                    || (u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER")
                        && p.ProjectMajors.Any(m => m.Major.DepartmentId == u.DepartmentId && m.Major.IsActive)
                        && (db.SupervisorAssignments.Any(a => a.ProjectId == projectId && (a.EndedAt == null || p.Status == "ARCHIVED")
                                && a.SupervisorProfile.UserId == actorId
                                && (a.IsPrimary || a.AssignmentType == "DISCIPLINE_MENTOR"))
                            || db.Set<EvaluationAssignment>().Any(a => a.ProjectId == projectId && a.EvaluatorId == actorId
                                && a.DepartmentId == u.DepartmentId && a.Status == "ACTIVE"
                                && a.Scope != "UNKNOWN"
                                && (a.EvaluationType != "SUPERVISOR" || db.SupervisorAssignments.Any(s => s.ProjectId == projectId
                                    && s.IsPrimary && (s.EndedAt == null || p.Status == "ARCHIVED") && s.SupervisorProfile.UserId == actorId)))))))))), ct);
    }

    public async Task<FinalReadScope> GetReadScopeAsync(long projectId, long actorId, CancellationToken ct)
    {
        if (await CanManageAsync(projectId, actorId, ct))
            return new FinalReadScope(true, new HashSet<long>(), new HashSet<long>(), true);

        var isStudentMember = await db.TeamMembers.AsNoTracking()
            .AnyAsync(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.UserId == actorId && m.LeftAt == null, ct);
        if (isStudentMember)
            return new FinalReadScope(true, new HashSet<long>(), new HashSet<long>(), true);

        var isArchived = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.Status == "ARCHIVED", ct);
        var supAssignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && (a.EndedAt == null || isArchived) && a.SupervisorProfile.UserId == actorId)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToListAsync(ct);
        if (supAssignments.Any(a => a.IsPrimary))
            return new FinalReadScope(true, new HashSet<long>(), new HashSet<long>(), true);

        var evalAssignments = await db.Set<EvaluationAssignment>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EvaluatorId == actorId && a.Status == "ACTIVE" && a.Scope != "UNKNOWN")
            .Select(a => new { a.Scope, a.MajorId, a.StudentId })
            .ToListAsync(ct);
        if (evalAssignments.Any(a => a.Scope == "COMMON"))
            return new FinalReadScope(true, new HashSet<long>(), new HashSet<long>(), true);

        var allowedMajors = new HashSet<long>();
        var allowedStudents = new HashSet<long>();
        var hasMentorOrMajorEval = false;

        foreach (var m in supAssignments.Where(a => a.AssignmentType == "DISCIPLINE_MENTOR" && a.MajorId.HasValue))
        {
            allowedMajors.Add(m.MajorId!.Value);
            hasMentorOrMajorEval = true;
        }
        foreach (var e in evalAssignments)
        {
            if (e.Scope == "MAJOR_SPECIFIC" && e.MajorId.HasValue)
            {
                allowedMajors.Add(e.MajorId.Value);
                hasMentorOrMajorEval = true;
            }
            else if (e.Scope == "INDIVIDUAL" && e.StudentId.HasValue)
            {
                allowedStudents.Add(e.StudentId.Value);
                if (e.MajorId.HasValue) allowedMajors.Add(e.MajorId.Value);
            }
        }

        // If actor has both mentor/major-eval and individual-eval, clear student restriction so major scope works cleanly
        if (hasMentorOrMajorEval && allowedStudents.Count > 0)
            allowedStudents.Clear();

        return new FinalReadScope(false, allowedMajors, allowedStudents, IncludeCommon: allowedMajors.Count > 0 || allowedStudents.Count > 0);
    }

    public async Task<FinalRequirementsRecord?> RequirementsAsync(long projectId, CancellationToken ct)
    {
        var row = await db.Set<FinalSubmissionRequirements>().AsNoTracking().Include(r => r.Items)
            .SingleOrDefaultAsync(r => r.ProjectId == projectId, ct);
        return row is null ? null : new(row.ConcurrencyToken.ToString("N"), row.Items.OrderBy(i => i.DeliverableId).Select(i => i.DeliverableId).ToArray());
    }

    public async Task<IReadOnlyList<FinalRequiredDeliverable>> DeliverablesAsync(long projectId, IReadOnlyList<long> ids, CancellationToken ct) =>
        await db.Deliverables.AsNoTracking().Where(d => d.ProjectId == projectId && ids.Contains(d.Id)).OrderBy(d => d.Id)
            .Select(d => new FinalRequiredDeliverable(d.Id, d.Title)).ToListAsync(ct);

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Final submission writes require a project transaction.");
    }

    public async Task<FinalRequirementsRecord> ConfigureAsync(long projectId, IReadOnlyList<long> ids, long actorId, DateTime now, CancellationToken ct)
    {
        RequireTransaction();
        var row = await db.Set<FinalSubmissionRequirements>().Include(r => r.Items).SingleOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (row is null)
        {
            row = new() { ProjectId = projectId };
            db.Set<FinalSubmissionRequirements>().Add(row);
        }
        foreach (var item in row.Items.Where(i => !ids.Contains(i.DeliverableId)).ToArray())
        {
            db.Set<FinalSubmissionRequirement>().Remove(item);
            row.Items.Remove(item);
        }
        foreach (var id in ids.Where(id => row.Items.All(i => i.DeliverableId != id))) row.Items.Add(new() { DeliverableId = id });
        row.ConcurrencyToken = Guid.NewGuid();
        row.UpdatedAt = now;
        row.UpdatedBy = actorId;
        await db.SaveChangesAsync(ct);
        return new(row.ConcurrencyToken.ToString("N"), ids.Order().ToArray());
    }

    public async Task<(AIPMS.Application.Features.Deliverables.DTOs.DeliverableDto Deliverable, FinalRequirementsRecord Requirements)> CreateRequiredDeliverableAsync(
        long projectId,
        string title,
        string? description,
        string? deliverableType,
        DateTime? dueAt,
        bool markAsRequired,
        long actorId,
        DateTime now,
        CancellationToken ct)
    {
        RequireTransaction();
        var item = new AIPMS.Infrastructure.Persistence.Generated.Models.Deliverable
        {
            ProjectId = projectId,
            Title = title,
            Description = description,
            DeliverableType = string.IsNullOrWhiteSpace(deliverableType) ? "REPORT" : deliverableType,
            DueAt = dueAt,
            Status = "OPEN",
            CreatedBy = actorId,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Deliverables.Add(item);
        await db.SaveChangesAsync(ct);

        FinalRequirementsRecord reqRecord;
        if (markAsRequired)
        {
            var existing = await db.Set<FinalSubmissionRequirements>().Include(r => r.Items)
                .SingleOrDefaultAsync(r => r.ProjectId == projectId, ct);
            var ids = existing?.Items.Select(i => i.DeliverableId).Append(item.Id).Distinct().Order().ToArray()
                ?? [item.Id];
            reqRecord = await ConfigureAsync(projectId, ids, actorId, now, ct);
        }
        else
        {
            var existing = await RequirementsAsync(projectId, ct);
            reqRecord = existing ?? new FinalRequirementsRecord(string.Empty, []);
        }

        // Notify active team students & primary supervisor about the newly created mandatory deliverable
        var studentIds = await Services.Projects.V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var supIds = await Services.Projects.V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: true, ct);
        var projectInfo = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title })
            .FirstOrDefaultAsync(ct);
        var actorName = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct);
        var projectFull = Services.Projects.NotificationDetailFormatter.FormatProject(projectInfo?.Code, projectInfo?.Title);
        var notifTitle = Services.Projects.NotificationDetailFormatter.Truncate(
            $"Hạng mục bàn giao mới{(string.IsNullOrWhiteSpace(projectInfo?.Code) ? "" : $" ({projectInfo.Code})")}: {title}");
        var notifBody = Services.Projects.NotificationDetailFormatter.BuildBody(
            $"Khoa/Bộ môn đã tạo hạng mục cần nộp \"{title}\" cho đồ án {projectFull}. Nhóm vui lòng tải tệp lên tại mục Bàn giao cuối kỳ trước khi gửi GVHD Chính ký khóa.",
            [
                ("Đồ án", projectFull),
                ("Hạng mục cần nộp", title),
                ("Phân loại", markAsRequired ? "Bắt buộc bàn giao cuối kỳ" : "Tùy chọn"),
                ("Hạn nộp", dueAt.HasValue ? $"{Services.Projects.NotificationDetailFormatter.FormatVnDateTime(dueAt.Value)} (Việt Nam, UTC+7)" : null),
                ("Người tạo", actorName)
            ]);
        await Services.Projects.V4WorkflowNotificationHelper.EmitAsync(
            db, actorId, "PROJECT_UPDATED", notifTitle, notifBody,
            "PROJECT", projectId, studentIds.Concat(supIds), now, enqueueEmail: false, ct);

        var dto = await db.Deliverables.AsNoTracking()
            .Where(d => d.Id == item.Id)
            .Select(DeliverableMapper.Projection)
            .SingleAsync(ct);
        return (dto, reqRecord);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static FinalSubmissionRecord Map(FinalSubmission row) => new(row.Id, row.ProjectId, row.ProjectPeriodId,
        row.SubmittedBy, Utc(row.SubmittedAt), Utc(row.Deadline), row.Notes, row.DraftConcurrencyToken.ToString("N"),
        row.RequirementsConcurrencyToken.ToString("N"), row.Items.OrderBy(i => i.DeliverableVersionId).Select(i =>
            new FinalSnapshotItem(i.DeliverableVersionId, i.DeliverableId, i.Title, i.VersionNumber,
                i.StatusAtSubmission, i.WasRequired, JsonSerializer.Deserialize<FinalSnapshotFile[]>(i.FilesJson)!)).ToArray());

    public async Task<FinalSubmissionRecord?> GetAsync(long projectId, CancellationToken ct)
    {
        var row = await db.Set<FinalSubmission>().AsNoTracking().Include(s => s.Items).SingleOrDefaultAsync(s => s.ProjectId == projectId, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<FinalSnapshotFile>> FilesAsync(IReadOnlyList<long> versionIds, CancellationToken ct)
    {
        var files = await db.Files.AsNoTracking().Include(f => f.DeliverableVersion!).ThenInclude(v => v.Deliverable).Where(f => f.DeliverableVersionId.HasValue
            && versionIds.Contains(f.DeliverableVersionId.Value)).OrderBy(f => f.Id).ToListAsync(ct);
        var uploaderIds = files.Select(f => f.UploadedBy).Distinct().ToArray();
        var uploaderNames = uploaderIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => uploaderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return files.Select(f => new FinalSnapshotFile(f.ToDto(uploaderNames.GetValueOrDefault(f.UploadedBy)) with { CreatedAt = Utc(f.CreatedAt) }, f.StoragePath,
            f.DeliverableVersion!.Deliverable.EvidenceScope, f.DeliverableVersion.Deliverable.TargetMajorId,
            f.DeliverableVersion.Deliverable.TargetStudentId)).ToArray();
    }

    public async Task<FinalSubmissionRecord> SubmitAsync(FinalSubmissionRecord input, CancellationToken ct)
    {
        RequireTransaction();
        var changed = await db.Projects.Where(p => p.Id == input.ProjectId && p.Status == "ACTIVE")
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "FINAL_SUBMISSION").SetProperty(p => p.UpdatedAt, input.SubmittedAt), ct);
        if (changed != 1) throw new ConflictException("PROJECT_NOT_ACTIVE");
        db.ProjectStatusHistories.Add(new() { ProjectId = input.ProjectId, OldStatus = "ACTIVE", NewStatus = "FINAL_SUBMISSION",
            ChangedBy = input.SubmittedBy, ChangedAt = input.SubmittedAt, Reason = "Final package submitted" });
        var row = new FinalSubmission { ProjectId = input.ProjectId, ProjectPeriodId = input.ProjectPeriodId,
            SubmittedBy = input.SubmittedBy, SubmittedAt = input.SubmittedAt, Deadline = input.Deadline, Notes = input.Notes,
            DraftConcurrencyToken = Guid.Parse(input.DraftConcurrencyToken), RequirementsConcurrencyToken = Guid.Parse(input.RequirementsConcurrencyToken),
            Items = input.Items.Select(i => new FinalSubmissionItem { DeliverableVersionId = i.DeliverableVersionId,
                DeliverableId = i.DeliverableId, Title = i.Title, VersionNumber = i.VersionNumber, StatusAtSubmission = i.StatusAtSubmission,
                WasRequired = i.WasRequired, FilesJson = JsonSerializer.Serialize(i.Files) }).ToArray() };
        db.Set<FinalSubmission>().Add(row);
        await db.SaveChangesAsync(ct);
        await AIPMS.Infrastructure.Services.Projects.PolicyVersions.CaptureAsync(db, input.ProjectPeriodId,
            "FINAL_SUBMISSION", row.Id, input.SubmittedAt, ct);
        return Map(row);
    }

    public async Task NotifyRequirementsPublishedAsync(
        long projectId,
        long actorId,
        string? createdTitle,
        int requiredCount,
        DateTime now,
        CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title, p.TeamId })
            .SingleOrDefaultAsync(ct);
        if (project is null) return;

        var studentIds = await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
            .Select(m => m.UserId)
            .Distinct()
            .ToArrayAsync(ct);
        if (studentIds.Length == 0) return;

        var title = string.IsNullOrWhiteSpace(createdTitle)
            ? $"Khoa chủ trì đã cập nhật hạng mục bàn giao cuối kỳ - {project.Code}"
            : $"Khoa chủ trì thêm hạng mục cuối kỳ \"{createdTitle}\" - {project.Code}";
        var content = string.IsNullOrWhiteSpace(createdTitle)
            ? $"Khoa chủ trì vừa cập nhật danh sách {requiredCount} hạng mục bắt buộc bàn giao cuối kỳ cho đồ án {project.Code} - {project.Title}. Sinh viên vào mục Bàn giao cuối EduNext để tải tệp và gửi GVHD chính / Mentor xác nhận."
            : $"Khoa chủ trì vừa tạo hạng mục bắt buộc \"{createdTitle}\" (tổng {requiredCount} hạng mục cuối kỳ) cho đồ án {project.Code} - {project.Title}. Sinh viên vào mục Bàn giao cuối EduNext để nộp bài.";

        await V4WorkflowNotificationHelper.EmitAsync(
            db,
            actorId,
            "FINAL_REQUIREMENTS_PUBLISHED",
            title.Length > 200 ? title[..200] : title,
            content,
            "PROJECT",
            projectId,
            studentIds,
            now,
            true,
            ct);
    }
}
