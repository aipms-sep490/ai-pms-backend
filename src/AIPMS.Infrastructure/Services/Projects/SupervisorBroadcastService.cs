using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Broadcasts;
using AIPMS.Application.Features.Broadcasts.Abstractions;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.WeeklyFocus.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class SupervisorBroadcastService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    IWeeklyFocusService weeklyFocus,
    ISender sender,
    IAuditTrail audit,
    TimeProvider clock) : ISupervisorBroadcastService
{
    private const int MaxBroadcastProjects = 30;
    private static readonly TimeSpan RemindCooldown = TimeSpan.FromHours(12);

    private long ActorId => currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    public async Task<SupervisorBroadcastDto> CreateAsync(CreateSupervisorBroadcastRequest request, CancellationToken ct = default)
    {
        var actorId = ActorId;
        var projectIds = (request.ProjectIds ?? []).Where(id => id > 0).Distinct().ToArray();
        if (projectIds.Length is < 1 or > MaxBroadcastProjects)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["projectIds"] = [$"Cần chọn từ 1 đến {MaxBroadcastProjects} nhóm đồ án."]
            });

        var title = request.Title?.Trim() ?? "";
        var instructions = request.Instructions?.Trim() ?? "";
        if (title.Length is < 1 or > 250)
            throw new ValidationException(new Dictionary<string, string[]> { ["title"] = ["Tiêu đề mốc kiểm tra phải từ 1 đến 250 ký tự."] });
        if (instructions.Length is < 1 or > 3000)
            throw new ValidationException(new Dictionary<string, string[]> { ["instructions"] = ["Hướng dẫn phải từ 1 đến 3000 ký tự."] });

        var activeAssignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.SupervisorProfile.UserId == actorId
                && a.EndedAt == null
                && projectIds.Contains(a.ProjectId)
                && a.Project.Status == "ACTIVE")
            .Select(a => new { a.ProjectId, a.IsPrimary, a.AssignmentType })
            .ToListAsync(ct);

        var assignedProjectIds = activeAssignments.Select(a => a.ProjectId).Distinct().ToHashSet();
        if (assignedProjectIds.Count != projectIds.Length)
        {
            throw new ForbiddenException(
                "Một hoặc nhiều nhóm được chọn không thuộc phạm vi phân công đang hoạt động hoặc đồ án không ở trạng thái ACTIVE.",
                WorkflowErrorCodes.BroadcastProjectOutOfScope);
        }

        var hasPrimary = activeAssignments.Any(a => a.IsPrimary || a.AssignmentType == "PRIMARY");
        var senderRole = hasPrimary ? "PRIMARY" : "DISCIPLINE_MENTOR";
        var now = NowUtc;

        var ownsTx = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        var broadcast = new SupervisorBroadcast
        {
            LecturerUserId = actorId,
            SenderRole = senderRole,
            Title = title,
            Instructions = instructions,
            RequireAttachment = request.RequireAttachment,
            DueAt = request.DueAt,
            CreatedAt = now
        };
        db.SupervisorBroadcasts.Add(broadcast);
        await db.SaveChangesAsync(ct);

        var targets = projectIds.Select(pid => new SupervisorBroadcastTarget
        {
            BroadcastId = broadcast.Id,
            ProjectId = pid,
            Status = "UNREAD",
            ConcurrencyToken = Guid.NewGuid()
        }).ToList();
        db.SupervisorBroadcastTargets.AddRange(targets);
        await db.SaveChangesAsync(ct);

        var roleLabel = senderRole == "PRIMARY" ? "GVHD Chính" : "Cố vấn chuyên ngành";
        foreach (var target in targets)
        {
            var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, target.ProjectId, ct);
            await V4WorkflowNotificationHelper.EmitAsync(
                db,
                actorId,
                "SUPERVISOR_BROADCAST_SENT",
                $"{roleLabel} giao mốc kiểm tra chung: {title}",
                instructions.Length > 240 ? instructions[..240] + "…" : instructions,
                "SUPERVISOR_BROADCAST",
                broadcast.Id,
                studentIds,
                now,
                enqueueEmail: false,
                ct);
        }

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "SUPERVISOR_BROADCAST_CREATED",
            "SUPERVISOR_BROADCAST",
            broadcast.Id,
            new Dictionary<string, object?>
            {
                ["senderRole"] = senderRole,
                ["projectIds"] = projectIds,
                ["title"] = title,
                ["requireAttachment"] = request.RequireAttachment
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        var loaded = await HydrateBroadcastsAsync([broadcast], ct);
        return loaded[0];
    }

    public async Task<IReadOnlyList<SupervisorBroadcastDto>> ListForLecturerAsync(CancellationToken ct = default)
    {
        var actorId = ActorId;
        var broadcasts = await db.SupervisorBroadcasts.AsNoTracking()
            .Where(b => b.LecturerUserId == actorId)
            .OrderByDescending(b => b.CreatedAt)
            .ThenByDescending(b => b.Id)
            .Take(50)
            .ToListAsync(ct);

        return await HydrateBroadcastsAsync(broadcasts, ct);
    }

    public async Task<SupervisorBroadcastTargetDto> VerifyTargetAsync(
        long broadcastId,
        long targetId,
        VerifyBroadcastTargetRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var decision = (request.Decision ?? "").Trim().ToUpperInvariant();
        if (decision is not ("VERIFIED" or "NEEDS_REVISION"))
            throw new ValidationException(new Dictionary<string, string[]> { ["decision"] = ["Decision phải là VERIFIED hoặc NEEDS_REVISION."] });

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is not null && note.Length > 1000)
            throw new ValidationException(new Dictionary<string, string[]> { ["note"] = ["Ghi chú tối đa 1000 ký tự."] });

        var target = await db.SupervisorBroadcastTargets
            .Include(t => t.Broadcast)
            .FirstOrDefaultAsync(t => t.Id == targetId && t.BroadcastId == broadcastId, ct)
            ?? throw new NotFoundException("SupervisorBroadcastTarget", targetId);

        if (target.Broadcast.LecturerUserId != actorId)
            throw new ForbiddenException("Chỉ giảng viên tạo mốc kiểm tra này mới có quyền xác nhận kết quả.");

        VerifyToken(target.ConcurrencyToken, request.ConcurrencyToken);

        if (target.Status != "SUBMITTED")
            throw new ConflictException("Chỉ có thể xác nhận hoặc yêu cầu bổ sung khi nhóm đã gửi phản hồi (SUBMITTED).");

        var now = NowUtc;
        target.Status = decision;
        target.ReviewerNote = note;
        target.VerifiedBy = actorId;
        target.VerifiedAt = now;
        target.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, target.ProjectId, ct);
        var outcomeLabel = decision == "VERIFIED" ? "đã xác nhận đạt" : "yêu cầu bổ sung";
        await V4WorkflowNotificationHelper.EmitAsync(
            db,
            actorId,
            "SUPERVISOR_BROADCAST_VERIFIED",
            $"Giảng viên {outcomeLabel} mốc: {target.Broadcast.Title}",
            note ?? $"Trạng thái mốc kiểm tra chung đã chuyển sang {decision}.",
            "SUPERVISOR_BROADCAST",
            broadcastId,
            studentIds,
            now,
            enqueueEmail: false,
            ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "SUPERVISOR_BROADCAST_TARGET_VERIFIED",
            "SUPERVISOR_BROADCAST_TARGET",
            target.Id,
            new Dictionary<string, object?>
            {
                ["broadcastId"] = broadcastId,
                ["projectId"] = target.ProjectId,
                ["decision"] = decision
            }), ct);

        return (await HydrateTargetsAsync([target], ct))[0];
    }

    public async Task<SupervisorBroadcastTargetDto> RemindTargetAsync(
        long broadcastId,
        long targetId,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var target = await db.SupervisorBroadcastTargets
            .Include(t => t.Broadcast)
            .FirstOrDefaultAsync(t => t.Id == targetId && t.BroadcastId == broadcastId, ct)
            ?? throw new NotFoundException("SupervisorBroadcastTarget", targetId);

        if (target.Broadcast.LecturerUserId != actorId)
            throw new ForbiddenException("Chỉ giảng viên tạo mốc kiểm tra này mới có quyền gửi nhắc nhở.");

        if (target.Status is not ("UNREAD" or "ACKNOWLEDGED" or "NEEDS_REVISION"))
            throw new ConflictException("Chỉ gửi nhắc nhở cho các nhóm chưa hoàn thành phản hồi.");

        var now = NowUtc;
        if (target.LastRemindedAt.HasValue && now - target.LastRemindedAt.Value < RemindCooldown)
        {
            throw new DomainException(
                "Đã gửi nhắc nhở cho nhóm này trong vòng 12 giờ qua. Vui lòng thử lại sau.",
                WorkflowErrorCodes.RateLimited);
        }

        target.LastRemindedAt = now;
        target.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, target.ProjectId, ct);
        await V4WorkflowNotificationHelper.EmitAsync(
            db,
            actorId,
            "SUPERVISOR_BROADCAST_SENT",
            $"Nhắc nhở mốc kiểm tra: {target.Broadcast.Title}",
            $"Giảng viên nhắc nhóm sớm phản hồi mốc kiểm tra \"{target.Broadcast.Title}\".",
            "SUPERVISOR_BROADCAST",
            broadcastId,
            studentIds,
            now,
            enqueueEmail: false,
            ct);

        return (await HydrateTargetsAsync([target], ct))[0];
    }

    public async Task<IReadOnlyList<ProjectBroadcastItemDto>> ListForProjectAsync(long projectId, CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);
        if (!await projectAccess.CanAccessAsync(actorId, projectId, ct))
            throw new ForbiddenException("Bạn không có quyền xem các mốc kiểm tra chung của đồ án này.");

        var targets = await db.SupervisorBroadcastTargets.AsNoTracking()
            .Include(t => t.Broadcast)
            .Where(t => t.ProjectId == projectId)
            .OrderByDescending(t => t.Broadcast.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Take(50)
            .ToListAsync(ct);

        return await HydrateProjectItemsAsync(targets, ct);
    }

    public async Task<ProjectBroadcastItemDto> AcknowledgeAsync(
        long projectId,
        long targetId,
        AcknowledgeBroadcastRequest? request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        var isActiveMember = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);
        if (!isActiveMember)
            throw new ForbiddenException("Chỉ thành viên đang hoạt động của nhóm mới có quyền tiếp nhận mốc kiểm tra.");

        var target = await db.SupervisorBroadcastTargets
            .Include(t => t.Broadcast)
            .FirstOrDefaultAsync(t => t.Id == targetId, ct)
            ?? throw new NotFoundException("SupervisorBroadcastTarget", targetId);

        if (target.ProjectId != projectId)
            throw new ForbiddenException("Mốc kiểm tra không thuộc đồ án này.");

        await executionGuard.MustBeActiveAsync(projectId, ct);

        var now = NowUtc;
        if (target.Status == "UNREAD")
        {
            target.Status = "ACKNOWLEDGED";
            target.AcknowledgedBy = actorId;
            target.AcknowledgedAt = now;
            target.ConcurrencyToken = Guid.NewGuid();
        }

        var createTask = request?.CreateTask == true;
        var pinWeekly = request?.PinWeeklyFocus == true;
        long? createdTaskId = target.LinkedTaskId;

        if (createTask && !createdTaskId.HasValue)
        {
            long? milestoneId = request?.MilestoneId;
            if (!milestoneId.HasValue)
            {
                milestoneId = await db.Milestones.AsNoTracking()
                    .Where(m => m.ProjectId == projectId && m.Status != "COMPLETED" && m.Status != "CANCELLED")
                    .OrderBy(m => m.DueDate.HasValue ? 0 : 1)
                    .ThenBy(m => m.DueDate)
                    .ThenBy(m => m.Id)
                    .Select(m => (long?)m.Id)
                    .FirstOrDefaultAsync(ct);
            }
            if (!milestoneId.HasValue)
            {
                milestoneId = await db.Milestones.AsNoTracking()
                    .Where(m => m.ProjectId == projectId)
                    .OrderByDescending(m => m.Id)
                    .Select(m => (long?)m.Id)
                    .FirstOrDefaultAsync(ct);
            }

            if (milestoneId.HasValue)
            {
                var roleLabel = target.Broadcast.SenderRole == "PRIMARY" ? "GVHD Chính" : "Cố vấn chuyên ngành";
                var taskDesc = $"[Mốc kiểm tra chung từ {roleLabel}]\n{target.Broadcast.Instructions}";
                long? preferredMajorId = target.Broadcast.SenderRole == "DISCIPLINE_MENTOR"
                    ? await db.SupervisorAssignments.AsNoTracking()
                        .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == target.Broadcast.LecturerUserId && a.MajorId != null)
                        .Select(a => a.MajorId)
                        .FirstOrDefaultAsync(ct)
                    : null;
                var disciplines = await ProjectTaskDisciplineHelper.ResolveEffectiveDisciplinesAsync(
                    db, projectId, actorId, null, preferredMajorId, ct);
                var taskDto = await sender.Send(new CreateTaskCommand(
                    MilestoneId: milestoneId.Value,
                    ParentTaskId: null,
                    Title: target.Broadcast.Title,
                    Description: taskDesc,
                    Priority: "HIGH",
                    StartAt: null,
                    DueAt: target.Broadcast.DueAt,
                    AssigneeUserIds: [actorId],
                    Disciplines: disciplines), ct);

                createdTaskId = taskDto.Id;
                target.LinkedTaskId = taskDto.Id;
                target.ConcurrencyToken = Guid.NewGuid();

                var actionItemExists = await db.ProjectActionItems.AsNoTracking()
                    .AnyAsync(a => a.ProjectId == projectId && a.BroadcastTargetId == target.Id, ct);
                if (!actionItemExists)
                {
                    db.ProjectActionItems.Add(new ProjectActionItem
                    {
                        ProjectId = projectId,
                        SourceType = "SUPERVISOR_BROADCAST",
                        BroadcastTargetId = target.Id,
                        Title = target.Broadcast.Title,
                        Description = target.Broadcast.Instructions,
                        OwnerId = actorId,
                        TaskId = taskDto.Id,
                        MilestoneId = milestoneId.Value,
                        DueAt = target.Broadcast.DueAt,
                        Status = "TODO",
                        ConcurrencyToken = Guid.NewGuid(),
                        CreatedBy = actorId,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
            }
        }

        await db.SaveChangesAsync(ct);

        if (pinWeekly && createdTaskId.HasValue)
        {
            await weeklyFocus.TryPinInternalAsync(projectId, createdTaskId.Value, actorId, "STUDENT", null, $"Mốc chung: {target.Broadcast.Title}", ct);
        }

        return (await HydrateProjectItemsAsync([target], ct))[0];
    }

    public async Task<ProjectBroadcastItemDto> RespondAsync(
        long projectId,
        long targetId,
        RespondBroadcastRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        var isActiveMember = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);
        if (!isActiveMember)
            throw new ForbiddenException("Chỉ thành viên đang hoạt động của nhóm mới có quyền phản hồi mốc kiểm tra.");

        var target = await db.SupervisorBroadcastTargets
            .Include(t => t.Broadcast)
            .FirstOrDefaultAsync(t => t.Id == targetId, ct)
            ?? throw new NotFoundException("SupervisorBroadcastTarget", targetId);

        if (target.ProjectId != projectId)
            throw new ForbiddenException("Mốc kiểm tra không thuộc đồ án này.");

        await executionGuard.MustBeActiveAsync(projectId, ct);
        VerifyToken(target.ConcurrencyToken, request.ConcurrencyToken);

        if (target.Status is not ("UNREAD" or "ACKNOWLEDGED" or "NEEDS_REVISION"))
            throw new ConflictException("Mốc kiểm tra này đã được nộp hoặc đã hoàn tất xác nhận.");

        var note = request.ResponseNote?.Trim() ?? "";
        if (note.Length is < 1 or > 2000)
            throw new ValidationException(new Dictionary<string, string[]> { ["responseNote"] = ["Ghi chú phản hồi phải từ 1 đến 2000 ký tự."] });

        if (target.Broadcast.RequireAttachment && !request.EvidenceFileId.HasValue)
        {
            throw new DomainException(
                "Mốc kiểm tra này yêu cầu đính kèm tệp minh chứng trước khi báo hoàn thành.",
                WorkflowErrorCodes.EvidenceRequired);
        }

        if (request.EvidenceFileId.HasValue)
        {
            var fileBelongs = await db.Files.AsNoTracking()
                .Where(f => f.Id == request.EvidenceFileId.Value)
                .AnyAsync(f =>
                    (f.DeliverableVersion != null && f.DeliverableVersion.Deliverable.ProjectId == projectId)
                    || (f.ProgressReport != null && f.ProgressReport.ProjectId == projectId)
                    || (f.Meeting != null && f.Meeting.ProjectId == projectId)
                    || (f.SupervisorFeedback != null && f.SupervisorFeedback.ProjectId == projectId)
                    || (f.Task != null && f.Task.Milestone.ProjectId == projectId), ct);
            if (!fileBelongs)
                throw new NotFoundException("File", request.EvidenceFileId.Value);
        }

        var now = NowUtc;
        if (!target.AcknowledgedAt.HasValue)
        {
            target.AcknowledgedBy = actorId;
            target.AcknowledgedAt = now;
        }

        target.Status = "SUBMITTED";
        target.ResponseNote = note;
        target.EvidenceFileId = request.EvidenceFileId;
        target.RespondedBy = actorId;
        target.RespondedAt = now;
        target.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var projectCode = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.Code)
            .FirstOrDefaultAsync(ct) ?? $"#{projectId}";

        await V4WorkflowNotificationHelper.EmitAsync(
            db,
            actorId,
            "SUPERVISOR_BROADCAST_RESPONDED",
            $"Nhóm {projectCode} đã nộp phản hồi mốc: {target.Broadcast.Title}",
            note.Length > 240 ? note[..240] + "…" : note,
            "SUPERVISOR_BROADCAST",
            target.BroadcastId,
            [target.Broadcast.LecturerUserId],
            now,
            enqueueEmail: false,
            ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "SUPERVISOR_BROADCAST_RESPONDED",
            "SUPERVISOR_BROADCAST_TARGET",
            target.Id,
            new Dictionary<string, object?>
            {
                ["broadcastId"] = target.BroadcastId,
                ["projectId"] = projectId,
                ["evidenceFileId"] = request.EvidenceFileId
            }), ct);

        return (await HydrateProjectItemsAsync([target], ct))[0];
    }

    private static void VerifyToken(Guid current, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied) || !Guid.TryParse(supplied, out var parsed) || parsed != current)
            throw new ConflictException("Dữ liệu đã thay đổi. Vui lòng tải lại trước khi thao tác.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    private async Task<IReadOnlyList<SupervisorBroadcastDto>> HydrateBroadcastsAsync(
        IReadOnlyList<SupervisorBroadcast> broadcasts,
        CancellationToken ct)
    {
        if (broadcasts.Count == 0) return [];
        var ids = broadcasts.Select(b => b.Id).ToArray();
        var targets = await db.SupervisorBroadcastTargets.AsNoTracking()
            .Where(t => ids.Contains(t.BroadcastId))
            .OrderBy(t => t.Id)
            .ToListAsync(ct);
        var targetDtos = await HydrateTargetsAsync(targets, ct);
        var targetsByBroadcast = targetDtos.GroupBy(t => t.BroadcastId).ToDictionary(g => g.Key, g => (IReadOnlyList<SupervisorBroadcastTargetDto>)g.ToArray());

        var lecturerIds = broadcasts.Select(b => b.LecturerUserId).Distinct().ToArray();
        var lecturerNames = await db.Users.AsNoTracking()
            .Where(u => lecturerIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var now = NowUtc;
        return broadcasts.Select(b =>
        {
            var list = targetsByBroadcast.GetValueOrDefault(b.Id, []);
            var isOverdue = b.DueAt.HasValue && b.DueAt.Value < now;
            return new SupervisorBroadcastDto(
                b.Id,
                b.LecturerUserId,
                lecturerNames.GetValueOrDefault(b.LecturerUserId, "Giảng viên"),
                b.SenderRole,
                b.Title,
                b.Instructions,
                b.RequireAttachment,
                b.DueAt,
                b.CreatedAt,
                list.Count,
                list.Count(t => t.Status == "UNREAD"),
                list.Count(t => t.Status == "ACKNOWLEDGED"),
                list.Count(t => t.Status == "SUBMITTED"),
                list.Count(t => t.Status == "VERIFIED"),
                list.Count(t => t.Status == "NEEDS_REVISION"),
                isOverdue ? list.Count(t => t.Status is not ("SUBMITTED" or "VERIFIED")) : 0,
                list);
        }).ToArray();
    }

    private async Task<IReadOnlyList<SupervisorBroadcastTargetDto>> HydrateTargetsAsync(
        IReadOnlyList<SupervisorBroadcastTarget> targets,
        CancellationToken ct)
    {
        if (targets.Count == 0) return [];
        var projectIds = targets.Select(t => t.ProjectId).Distinct().ToArray();
        var projects = await db.Projects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Code, p.Title, TeamName = p.Team.Name })
            .ToDictionaryAsync(p => p.Id, ct);

        var fileIds = targets.Where(t => t.EvidenceFileId.HasValue).Select(t => t.EvidenceFileId!.Value).Distinct().ToArray();
        var fileNames = fileIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Files.AsNoTracking().Where(f => fileIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.OriginalFileName, ct);

        var userIds = targets.Where(t => t.RespondedBy.HasValue).Select(t => t.RespondedBy!.Value).Distinct().ToArray();
        var userNames = userIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return targets.Select(t =>
        {
            var proj = projects.GetValueOrDefault(t.ProjectId);
            return new SupervisorBroadcastTargetDto(
                t.Id,
                t.BroadcastId,
                t.ProjectId,
                proj?.Code ?? $"PRJ-{t.ProjectId}",
                proj?.Title ?? "",
                proj?.TeamName ?? "",
                t.Status,
                t.AcknowledgedBy,
                t.AcknowledgedAt,
                t.ResponseNote,
                t.EvidenceFileId,
                t.EvidenceFileId.HasValue ? fileNames.GetValueOrDefault(t.EvidenceFileId.Value) : null,
                t.LinkedTaskId,
                t.RespondedBy,
                t.RespondedBy.HasValue ? userNames.GetValueOrDefault(t.RespondedBy.Value) : null,
                t.RespondedAt,
                t.ReviewerNote,
                t.VerifiedBy,
                t.VerifiedAt,
                t.LastRemindedAt,
                t.ConcurrencyToken.ToString("N"));
        }).ToArray();
    }

    private async Task<IReadOnlyList<ProjectBroadcastItemDto>> HydrateProjectItemsAsync(
        IReadOnlyList<SupervisorBroadcastTarget> targets,
        CancellationToken ct)
    {
        if (targets.Count == 0) return [];
        var lecturerIds = targets.Select(t => t.Broadcast.LecturerUserId).Distinct().ToArray();
        var lecturerNames = await db.Users.AsNoTracking()
            .Where(u => lecturerIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var fileIds = targets.Where(t => t.EvidenceFileId.HasValue).Select(t => t.EvidenceFileId!.Value).Distinct().ToArray();
        var fileNames = fileIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Files.AsNoTracking().Where(f => fileIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.OriginalFileName, ct);

        return targets.Select(t => new ProjectBroadcastItemDto(
            t.Id,
            t.BroadcastId,
            t.ProjectId,
            t.Broadcast.LecturerUserId,
            lecturerNames.GetValueOrDefault(t.Broadcast.LecturerUserId, "Giảng viên"),
            t.Broadcast.SenderRole,
            t.Broadcast.Title,
            t.Broadcast.Instructions,
            t.Broadcast.RequireAttachment,
            t.Broadcast.DueAt,
            t.Broadcast.CreatedAt,
            t.Status,
            t.ResponseNote,
            t.EvidenceFileId,
            t.EvidenceFileId.HasValue ? fileNames.GetValueOrDefault(t.EvidenceFileId.Value) : null,
            t.LinkedTaskId,
            t.ReviewerNote,
            t.AcknowledgedAt,
            t.RespondedAt,
            t.VerifiedAt,
            t.ConcurrencyToken.ToString("N"))).ToArray();
    }
}
