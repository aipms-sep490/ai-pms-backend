using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicBlueprints;
using AIPMS.Application.Features.AcademicBlueprints.Abstractions;
using AIPMS.Application.Features.Semesters;
using AIPMS.Application.Features.Semesters.Abstractions;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class AcademicBlueprintService
{
    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime? UtcNullable(DateTime? value) => value.HasValue ? Utc(value.Value) : null;

    private async Task<IReadOnlyList<GateDeadlineChangeRequestDto>> HydrateDeadlineChangeDtosAsync(
        IReadOnlyList<(GateDeadlineChangeRequest Request, ProjectGateInstance Gate, string ProjectCode, string ProjectTitle)> rows,
        (bool IsAdmin, bool IsStaff, long? DepartmentId, long? OrganizationId) actor,
        CancellationToken ct)
    {
        if (rows.Count == 0) return [];

        var userIds = rows
            .SelectMany(x => x.Request.ReviewedBy.HasValue
                ? new[] { x.Request.RequestedBy, x.Request.ReviewedBy.Value }
                : new[] { x.Request.RequestedBy })
            .Distinct()
            .ToArray();

        var userNames = userIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var projectCanReview = new Dictionary<long, bool>();
        if (actor.IsStaff && actor.DepartmentId.HasValue)
        {
            foreach (var pid in rows.Select(x => x.Request.ProjectId).Distinct())
            {
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, pid, ct);
                projectCanReview[pid] = scope.LeadDepartmentId.HasValue && scope.LeadDepartmentId.Value == actor.DepartmentId.Value;
            }
        }

        return rows.Select(x =>
        {
            var r = x.Request;
            var g = x.Gate;
            var curSub = g.SubmissionDueAt ?? g.WindowEnd;
            var curRev = g.ReviewWindowEndAt ?? g.WindowEnd;
            var curFix = g.RevisionDueAt ?? g.WindowEnd;
            return new GateDeadlineChangeRequestDto(
                r.Id,
                r.ProjectId,
                r.GateInstanceId,
                g.Code,
                Utc(r.RequestedSubmissionDueAt),
                Utc(r.RequestedReviewEndAt),
                Utc(r.RequestedRevisionDueAt),
                r.Reason,
                r.Status,
                r.RequestedBy,
                r.ReviewedBy,
                r.ReviewNotes,
                Utc(r.CreatedAt),
                UtcNullable(r.ReviewedAt),
                r.ConcurrencyToken.ToString("N"),
                CurrentSubmissionDueAt: UtcNullable(curSub),
                CurrentReviewEndAt: UtcNullable(curRev),
                CurrentRevisionDueAt: UtcNullable(curFix),
                GateStatus: g.Status,
                ProjectCode: x.ProjectCode,
                ProjectTitle: x.ProjectTitle,
                RequestedByName: userNames.GetValueOrDefault(r.RequestedBy),
                ReviewedByName: r.ReviewedBy.HasValue ? userNames.GetValueOrDefault(r.ReviewedBy.Value) : null,
                CanReview: projectCanReview.GetValueOrDefault(r.ProjectId, false));
        }).ToArray();
    }

    public async Task<IReadOnlyList<GateDeadlineChangeRequestDto>> ListDeadlineChangeRequestsAsync(long projectId, string? gateCode = null, CancellationToken ct = default)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.Code, p.Title })
            .SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Project", projectId);

        var actor = await GetActorScopeAsync(ct);
        if (!actor.IsAdmin)
        {
            var canAccess = false;
            if (actor.IsStaff && actor.DepartmentId.HasValue)
            {
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
                canAccess = scope.DepartmentIds.Contains(actor.DepartmentId.Value);
            }
            if (!canAccess && projectAccess is not null)
            {
                canAccess = await projectAccess.CanAccessAsync(ActorId, projectId, ct);
            }
            if (!canAccess && projectAccess is null)
            {
                canAccess = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId
                    && (p.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null)
                        || p.SupervisorAssignments.Any(sa => sa.EndedAt == null && sa.SupervisorProfile.UserId == ActorId)), ct);
            }
            if (!canAccess)
                throw new ForbiddenException("You do not have access to view gate deadline change requests for this project.");
        }

        var normalizedCode = string.IsNullOrWhiteSpace(gateCode) ? null : gateCode.Trim().ToUpperInvariant();
        var raw = await (from r in db.GateDeadlineChangeRequests.AsNoTracking()
                         join g in db.ProjectGateInstances.AsNoTracking() on r.GateInstanceId equals g.Id
                         where r.ProjectId == projectId && (normalizedCode == null || g.Code == normalizedCode)
                         orderby r.CreatedAt descending, r.Id descending
                         select new { Request = r, Gate = g })
            .ToListAsync(ct);

        return await HydrateDeadlineChangeDtosAsync(
            raw.Select(x => (x.Request, x.Gate, project.Code, project.Title)).ToArray(),
            actor,
            ct);
    }

    public async Task<IReadOnlyList<GateDeadlineChangeRequestDto>> ListDepartmentDeadlineChangeRequestsAsync(string? status = null, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        if (!actor.IsStaff && !actor.IsAdmin)
            throw new ForbiddenException("Only department staff can view the department gate deadline change queue.");
        if (!actor.IsAdmin && !actor.DepartmentId.HasValue)
            throw new ForbiddenException("Department staff account is not assigned to an active department.");

        var normalizedStatus = string.IsNullOrWhiteSpace(status) || status.Equals("ALL", StringComparison.OrdinalIgnoreCase)
            ? null
            : status.Trim().ToUpperInvariant();

        var query = from r in db.GateDeadlineChangeRequests.AsNoTracking()
                    join g in db.ProjectGateInstances.AsNoTracking() on r.GateInstanceId equals g.Id
                    join p in db.Projects.AsNoTracking() on r.ProjectId equals p.Id
                    where (normalizedStatus == null || r.Status == normalizedStatus)
                          && (actor.IsAdmin || p.ProjectMajors.Any(pm => pm.Major.DepartmentId == actor.DepartmentId!.Value))
                    orderby r.Status == "PENDING" ? 0 : 1, r.CreatedAt descending, r.Id descending
                    select new { Request = r, Gate = g, ProjectCode = p.Code, ProjectTitle = p.Title };

        var raw = await query.ToListAsync(ct);
        return await HydrateDeadlineChangeDtosAsync(
            raw.Select(x => (x.Request, x.Gate, x.ProjectCode, x.ProjectTitle)).ToArray(),
            actor,
            ct);
    }

    public async Task<GateDeadlineChangeRequestDto> CreateDeadlineChangeRequestAsync(long projectId, string gateCode, CreateGateDeadlineChangeRequest request, CancellationToken ct = default)
    {
        var trimmedReason = request.Reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedReason) || trimmedReason.Length > 2000)
            throw new ValidationException(new Dictionary<string, string[]> { ["reason"] = ["Lý do đề nghị dời hạn phải từ 1 đến 2000 ký tự."] });
        var reqSubUtc = Utc(request.RequestedSubmissionDueAt);
        var reqRevUtc = Utc(request.RequestedReviewEndAt);
        var reqFixUtc = Utc(request.RequestedRevisionDueAt);
        if (reqSubUtc >= reqRevUtc || reqRevUtc >= reqFixUtc)
            throw new DomainException(
                "Thứ tự mốc hạn không hợp lệ: bắt buộc Hạn nộp < Hạn chấm < Hạn sửa (INVALID_GATE_DEADLINE_ORDER).",
                "INVALID_GATE_DEADLINE_ORDER");

        var project = await db.Projects.AsNoTracking().Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .SingleOrDefaultAsync(p => p.Id == projectId, ct) ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Chỉ có thể gửi đề nghị dời hạn cổng khi đồ án đang thực hiện (ACTIVE).", WorkflowErrorCodes.ProjectNotActive);

        var isLeader = project.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null && m.IsLeader);
        var isSupervisor = await db.SupervisorAssignments.AsNoTracking()
            .AnyAsync(sa => sa.ProjectId == projectId && sa.SupervisorProfile.UserId == ActorId && sa.EndedAt == null, ct);
        var actor = await GetActorScopeAsync(ct);
        var reqScope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var isInScopeStaff = actor.IsStaff && actor.DepartmentId.HasValue && reqScope.DepartmentIds.Contains(actor.DepartmentId.Value);
        if (!isLeader && !isSupervisor && !isInScopeStaff)
        {
            throw new ForbiddenException(
                actor.IsAdmin && !actor.IsStaff
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot request gate deadline changes."
                    : "Only the team leader, assigned supervisor, or in-scope department staff can request a gate deadline change.",
                actor.IsAdmin && !actor.IsStaff ? WorkflowErrorCodes.AdminNotAcademicAuthority : null);
        }

        var normalizedCode = gateCode.Trim().ToUpperInvariant();
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == normalizedCode, ct)
            ?? throw new NotFoundException("ProjectGateInstance", normalizedCode);

        if (gate.Status is "PASSED" or "FAILED")
        {
            throw new ConflictException(
                gate.Status == "PASSED"
                    ? $"Cổng {gate.Code} đã đạt (PASSED) và đã khóa, không thể gửi đề nghị dời hạn."
                    : $"Cổng {gate.Code} đã kết thúc ({gate.Status}), không thể gửi đề nghị dời hạn.",
                WorkflowErrorCodes.GateDeadlineChangeClosed);
        }
        if (gate.WindowStart.HasValue && reqSubUtc <= Utc(gate.WindowStart.Value))
        {
            throw new DomainException(
                "Hạn nộp mới phải sau thời điểm mở cửa sổ cổng (INVALID_GATE_DEADLINE_ORDER).",
                "INVALID_GATE_DEADLINE_ORDER");
        }

        var hasPendingForGate = await db.GateDeadlineChangeRequests.AsNoTracking()
            .AnyAsync(r => r.ProjectId == projectId && r.GateInstanceId == gate.Id && r.Status == "PENDING", ct);
        if (hasPendingForGate)
        {
            throw new ConflictException(
                $"Cổng {gate.Code} đã có một đề nghị dời hạn đang chờ Khoa duyệt (PENDING). Vui lòng chờ xử lý hoặc hủy đề nghị hiện có trước khi gửi đề nghị mới.",
                WorkflowErrorCodes.DuplicatePendingDeadlineRequest);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var entity = new GateDeadlineChangeRequest
        {
            ProjectId = projectId,
            GateInstanceId = gate.Id,
            RequestedSubmissionDueAt = reqSubUtc,
            RequestedReviewEndAt = reqRevUtc,
            RequestedRevisionDueAt = reqFixUtc,
            Reason = trimmedReason,
            Status = "PENDING",
            RequestedBy = ActorId,
            CreatedAt = now,
            ConcurrencyToken = Guid.NewGuid()
        };
        db.GateDeadlineChangeRequests.Add(entity);
        await db.SaveChangesAsync(ct);

        await auditTrail.RecordAsync(new AuditEntry(ActorId, "GATE_DEADLINE_CHANGE_REQUESTED", "PROJECT_GATE_INSTANCE", gate.Id,
            new Dictionary<string, object?> { ["requestId"] = entity.Id, ["projectId"] = projectId, ["gateCode"] = gate.Code }), ct);

        if (reqScope.LeadDepartmentId.HasValue)
        {
            var staffIds = await V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(db, reqScope.LeadDepartmentId.Value, ct);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, ActorId, "GATE_DEADLINE_CHANGE_REQUESTED",
                $"Có đề nghị dời hạn cổng {gate.Code} ({project.Code})",
                $"Đồ án {project.Code} - {project.Title}: {entity.Reason}",
                "PROJECT_GATE", gate.Id, staffIds, now, enqueueEmail: false, ct);
        }

        var requesterName = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId)
            .Select(u => u.FullName)
            .SingleOrDefaultAsync(ct);

        return new GateDeadlineChangeRequestDto(
            entity.Id, entity.ProjectId, entity.GateInstanceId, gate.Code,
            Utc(entity.RequestedSubmissionDueAt), Utc(entity.RequestedReviewEndAt), Utc(entity.RequestedRevisionDueAt),
            entity.Reason, entity.Status, entity.RequestedBy, entity.ReviewedBy, entity.ReviewNotes,
            Utc(entity.CreatedAt), UtcNullable(entity.ReviewedAt), entity.ConcurrencyToken.ToString("N"),
            CurrentSubmissionDueAt: UtcNullable(gate.SubmissionDueAt ?? gate.WindowEnd),
            CurrentReviewEndAt: UtcNullable(gate.ReviewWindowEndAt ?? gate.WindowEnd),
            CurrentRevisionDueAt: UtcNullable(gate.RevisionDueAt ?? gate.WindowEnd),
            GateStatus: gate.Status,
            ProjectCode: project.Code,
            ProjectTitle: project.Title,
            RequestedByName: requesterName,
            CanReview: actor.IsStaff && reqScope.LeadDepartmentId.HasValue && reqScope.LeadDepartmentId == actor.DepartmentId);
    }

    public async Task<GateDeadlineChangeRequestDto> ReviewDeadlineChangeRequestAsync(long projectId, long requestId, ReviewGateDeadlineChangeRequest request, CancellationToken ct = default)
    {
        var staffDeptId = await RequireDepartmentStaffWriteScopeAsync(ct, "Only lead department staff can approve or reject gate deadline change requests.");

        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title, p.Status })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Chỉ có thể phê duyệt dời hạn cổng khi đồ án đang thực hiện (ACTIVE).", WorkflowErrorCodes.ProjectNotActive);

        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        if (!scope.LeadDepartmentId.HasValue || staffDeptId != scope.LeadDepartmentId.Value)
            throw new ForbiddenException("Only LeadScope department staff can approve gate deadline changes.", WorkflowErrorCodes.ScopeAccessDenied);

        var decision = (request.Decision ?? "").Trim().ToUpperInvariant();
        if (decision is not ("APPROVED" or "REJECTED"))
            throw new ValidationException(new Dictionary<string, string[]> { ["decision"] = ["Decision must be APPROVED or REJECTED."] });
        var trimmedReviewNotes = request.ReviewNotes?.Trim();
        if (trimmedReviewNotes is { Length: > 2000 })
            throw new ValidationException(new Dictionary<string, string[]> { ["reviewNotes"] = ["Ghi chú phê duyệt không được vượt quá 2000 ký tự."] });

        var entity = await db.GateDeadlineChangeRequests
            .SingleOrDefaultAsync(r => r.Id == requestId && r.ProjectId == projectId, ct)
            ?? throw new NotFoundException("GateDeadlineChangeRequest", requestId);

        if (entity.Status != "PENDING")
            throw new ConflictException($"Deadline change request is already {entity.Status}.", WorkflowErrorCodes.ImmutableVersion);

        if (!Guid.TryParse(request.ConcurrencyToken, out var token) || token != entity.ConcurrencyToken)
            throw new ConflictException("Deadline change request was modified concurrently.", WorkflowErrorCodes.StaleConcurrencyToken);

        var gate = await db.ProjectGateInstances.SingleAsync(g => g.Id == entity.GateInstanceId, ct);
        if (decision == "APPROVED" && gate.Status is "PASSED" or "FAILED")
        {
            throw new ConflictException(
                $"Cổng {gate.Code} hiện đã ở trạng thái {gate.Status}, không thể chấp thuận dời hạn.",
                WorkflowErrorCodes.GateDeadlineChangeClosed);
        }
        if (decision == "APPROVED" && gate.WindowStart.HasValue && Utc(entity.RequestedSubmissionDueAt) <= Utc(gate.WindowStart.Value))
        {
            throw new DomainException(
                "Hạn nộp đề xuất phải sau thời điểm mở cửa sổ cổng (INVALID_GATE_DEADLINE_ORDER).",
                "INVALID_GATE_DEADLINE_ORDER");
        }

        var previousSubmissionDue = gate.SubmissionDueAt ?? gate.WindowEnd;
        var previousReviewEnd = gate.ReviewWindowEndAt ?? gate.WindowEnd;
        var previousRevisionDue = gate.RevisionDueAt ?? gate.WindowEnd;

        var now = clock.GetUtcNow().UtcDateTime;
        entity.Status = decision;
        entity.ReviewedBy = ActorId;
        entity.ReviewedAt = now;
        entity.ReviewNotes = string.IsNullOrWhiteSpace(trimmedReviewNotes) ? null : trimmedReviewNotes;
        entity.ConcurrencyToken = Guid.NewGuid();

        if (decision == "APPROVED")
        {
            gate.SubmissionDueAt = entity.RequestedSubmissionDueAt;
            gate.ReviewWindowEndAt = entity.RequestedReviewEndAt;
            gate.RevisionDueAt = entity.RequestedRevisionDueAt;
            gate.WindowEnd = entity.RequestedRevisionDueAt;
            gate.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);
        await auditTrail.RecordAsync(new AuditEntry(ActorId, "GATE_DEADLINE_CHANGE_REVIEWED", "PROJECT_GATE_INSTANCE", gate.Id,
            new Dictionary<string, object?> { ["requestId"] = entity.Id, ["decision"] = decision, ["gateCode"] = gate.Code }), ct);

        var names = await db.Users.AsNoTracking()
            .Where(u => u.Id == entity.RequestedBy || u.Id == ActorId)
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var supervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var recipients = studentIds.Concat(supervisorAndMentorIds).Append(entity.RequestedBy).Distinct();
        var deadlineProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var decisionLabel = decision == "APPROVED" ? "Đã chấp thuận" : "Đã từ chối";
        var deadlineDetails = new List<(string Label, string? Value)>
        {
            ("Đồ án", deadlineProjectFull),
            ("Cổng kiểm duyệt", string.IsNullOrWhiteSpace(gate.Title) ? gate.Code : $"{gate.Code} – {gate.Title}"),
            ("Quyết định của Khoa", decisionLabel),
            ("Người đề nghị", names.GetValueOrDefault(entity.RequestedBy)),
            ("Người phê duyệt", names.GetValueOrDefault(ActorId))
        };
        if (decision == "APPROVED")
        {
            deadlineDetails.Add(("Hạn nộp hồ sơ mới", $"{NotificationDetailFormatter.FormatVnDateTime(entity.RequestedSubmissionDueAt)} (Việt Nam, UTC+7)"));
            deadlineDetails.Add(("Hạn kết thúc thẩm định mới", $"{NotificationDetailFormatter.FormatVnDateTime(entity.RequestedReviewEndAt)} (Việt Nam, UTC+7)"));
            deadlineDetails.Add(("Hạn chỉnh sửa mới", $"{NotificationDetailFormatter.FormatVnDateTime(entity.RequestedRevisionDueAt)} (Việt Nam, UTC+7)"));
        }
        if (!string.IsNullOrWhiteSpace(entity.ReviewNotes))
            deadlineDetails.Add(("Ghi chú của Khoa", entity.ReviewNotes));
        var deadlineBody = NotificationDetailFormatter.BuildBody(
            $"Khoa chủ trì đã {(decision == "APPROVED" ? "chấp thuận" : "từ chối")} đề nghị dời hạn cổng kiểm duyệt {gate.Code} của đồ án {deadlineProjectFull}.",
            deadlineDetails);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, ActorId, "GATE_DEADLINE_CHANGE_DECIDED",
            NotificationDetailFormatter.Truncate($"Khoa đã {(decision == "APPROVED" ? "chấp thuận" : "từ chối")} đề nghị dời hạn cổng {gate.Code} ({project.Code})"),
            deadlineBody,
            "PROJECT_GATE", gate.Id, recipients, now, enqueueEmail: true, ct);

        return new GateDeadlineChangeRequestDto(
            entity.Id, entity.ProjectId, entity.GateInstanceId, gate.Code,
            Utc(entity.RequestedSubmissionDueAt), Utc(entity.RequestedReviewEndAt), Utc(entity.RequestedRevisionDueAt),
            entity.Reason, entity.Status, entity.RequestedBy, entity.ReviewedBy, entity.ReviewNotes,
            Utc(entity.CreatedAt), UtcNullable(entity.ReviewedAt), entity.ConcurrencyToken.ToString("N"),
            CurrentSubmissionDueAt: UtcNullable(previousSubmissionDue),
            CurrentReviewEndAt: UtcNullable(previousReviewEnd),
            CurrentRevisionDueAt: UtcNullable(previousRevisionDue),
            GateStatus: gate.Status,
            ProjectCode: project.Code,
            ProjectTitle: project.Title,
            RequestedByName: names.GetValueOrDefault(entity.RequestedBy),
            ReviewedByName: names.GetValueOrDefault(ActorId),
            CanReview: true);
    }

    public async Task CancelDeadlineChangeRequestAsync(long projectId, long requestId, CancellationToken ct = default)
    {
        var entity = await db.GateDeadlineChangeRequests
            .SingleOrDefaultAsync(r => r.Id == requestId && r.ProjectId == projectId, ct)
            ?? throw new NotFoundException("GateDeadlineChangeRequest", requestId);

        var project = await db.Projects.AsNoTracking().Include(p => p.Team).ThenInclude(t => t.TeamMembers)
            .SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Chỉ có thể hủy đề nghị dời hạn cổng khi đồ án đang thực hiện (ACTIVE).", WorkflowErrorCodes.ProjectNotActive);

        var isLeader = project.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null && m.IsLeader);
        var isSupervisor = await db.SupervisorAssignments.AsNoTracking()
            .AnyAsync(sa => sa.ProjectId == projectId && sa.SupervisorProfile.UserId == ActorId && sa.EndedAt == null, ct);
        var actor = await GetActorScopeAsync(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var isLeadStaff = actor.IsStaff && actor.DepartmentId.HasValue && scope.LeadDepartmentId.HasValue && actor.DepartmentId.Value == scope.LeadDepartmentId.Value;
        var isActiveMemberRequester = entity.RequestedBy == ActorId && (
            project.Team.TeamMembers.Any(m => m.UserId == ActorId && m.LeftAt == null)
            || isSupervisor
            || isLeadStaff);

        if (!isActiveMemberRequester && !isLeader && !isSupervisor && !isLeadStaff)
        {
            throw new ForbiddenException(
                actor.IsAdmin && !actor.IsStaff
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot cancel gate deadline change requests."
                    : "Chỉ người gửi hiện còn hiệu lực, trưởng nhóm, giảng viên hướng dẫn hoặc Khoa chủ trì mới có thể hủy đề nghị dời hạn.",
                actor.IsAdmin && !actor.IsStaff ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        }

        if (!string.Equals(entity.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                $"Chỉ có thể hủy đề nghị dời hạn khi đang ở trạng thái Chờ Khoa duyệt (PENDING). Trạng thái hiện tại: {entity.Status}.",
                WorkflowErrorCodes.ImmutableVersion);
        }

        var gateCode = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.Id == entity.GateInstanceId)
            .Select(g => g.Code)
            .SingleOrDefaultAsync(ct) ?? entity.GateInstanceId.ToString();

        var gateId = entity.GateInstanceId;
        var reason = entity.Reason;
        var requestedBy = entity.RequestedBy;

        db.GateDeadlineChangeRequests.Remove(entity);
        await db.SaveChangesAsync(ct);

        var now = clock.GetUtcNow().UtcDateTime;
        if (scope.LeadDepartmentId.HasValue)
        {
            var staffIds = await V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(db, scope.LeadDepartmentId.Value, ct);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, ActorId, "GATE_DEADLINE_CHANGE_DECIDED",
                $"Đề nghị dời hạn cổng {gateCode} ({project.Code}) đã được hủy",
                $"Đề nghị dời hạn cổng {gateCode} của đồ án {project.Code} đã bị hủy trước khi xét duyệt.",
                "PROJECT_GATE", gateId, staffIds.Append(requestedBy).Distinct(), now, enqueueEmail: false, ct);
        }

        await auditTrail.RecordAsync(new AuditEntry(ActorId, "GATE_DEADLINE_CHANGE_CANCELLED", "PROJECT_GATE_INSTANCE", gateId,
            new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["projectId"] = projectId,
                ["gateCode"] = gateCode,
                ["requestedBy"] = requestedBy,
                ["reason"] = reason
            }), ct);
    }
}
