using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed class V52StageReviewScheduleService(
    AipmsDbContext db,
    ICurrentUser current,
    IProjectRepository projects,
    IAuditTrail audit,
    TimeProvider clock) : IV52StageReviewScheduleService
{
    private long ActorId => current.IsAuthenticated && current.UserId is long id ? id : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<StageReviewSessionDto>> ListByProjectAsync(long projectId, CancellationToken ct = default)
    {
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.Id, u.DepartmentId })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var staffScopeDeptId = current.Roles.Contains(AppRoles.DepartmentStaff) ? actor.DepartmentId : null;
        var canView = await projects.CanUserViewProjectAsync(projectId, ActorId, isAdmin, staffScopeDeptId, ct);
        if (!canView)
        {
            var isAssignedReviewer = await db.GateReviewerAssignments.AsNoTracking()
                .AnyAsync(a => a.GateInstance.ProjectId == projectId && a.ReviewerId == ActorId && a.RevokedAt == null && a.Status != "REVOKED", ct);
            if (!isAssignedReviewer)
                throw new ForbiddenException("You do not have access to this project's stage review schedule.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        var gates = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.ProjectId == projectId && g.Sequence >= 1 && g.Sequence <= 3)
            .ToDictionaryAsync(g => g.Id, ct);

        if (gates.Count == 0) return [];

        var gateIds = gates.Keys.ToArray();
        var sessions = await db.ProjectGateReviewSessions.AsNoTracking()
            .Where(s => gateIds.Contains(s.GateInstanceId) && s.Status != "CANCELLED")
            .OrderBy(s => s.ScheduledStartAt)
            .ToListAsync(ct);

        return sessions.Select(s =>
        {
            var g = gates[s.GateInstanceId];
            return new StageReviewSessionDto(s.Id, s.GateInstanceId, g.ProjectId, g.Code, g.Sequence,
                s.Mode, s.ScheduledStartAt, s.ScheduledEndAt, s.RoomId, s.RoomCode, s.MeetingUrl,
                s.Status, s.PublishedAt, s.ConcurrencyToken.ToString("N"));
        }).ToArray();
    }

    public async Task<StageReviewSessionDto> ScheduleAsync(long projectId, SaveStageReviewSessionRequest request, CancellationToken ct = default)
    {
        await EnsureLeadDepartmentStaffAsync(projectId, ct);

        var mode = request.Mode?.Trim().ToUpperInvariant() ?? "";
        if (mode is not ("ONLINE" or "OFFLINE"))
            throw new ValidationException(new Dictionary<string, string[]> { ["mode"] = ["Mode must be ONLINE or OFFLINE."] });

        var startUtc = request.ScheduledStartAt.UtcDateTime;
        var endUtc = request.ScheduledEndAt.UtcDateTime;
        if (startUtc >= endUtc)
            throw new ValidationException(new Dictionary<string, string[]> { ["scheduledEndAt"] = ["End time must be after start time."] });

        if (mode == "ONLINE" && (string.IsNullOrWhiteSpace(request.MeetingUrl) || !Uri.TryCreate(request.MeetingUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new ValidationException(new Dictionary<string, string[]> { ["meetingUrl"] = ["A valid https:// meeting URL is required for ONLINE sessions."] });

        if (mode == "OFFLINE" && !request.RoomId.HasValue && string.IsNullOrWhiteSpace(request.RoomCode))
            throw new ValidationException(new Dictionary<string, string[]> { ["roomId"] = ["Room is required for OFFLINE sessions."] });

        var gate = await db.ProjectGateInstances
            .Include(g => g.Assignments)
            .SingleOrDefaultAsync(g => g.Id == request.GateInstanceId && g.ProjectId == projectId, ct)
            ?? throw new NotFoundException("ProjectGateInstance", request.GateInstanceId);

        if (gate.Sequence is < 1 or > 3)
            throw new ConflictException("Unified stage review scheduling only applies to Chặng 1, Chặng 2, and Chặng 3.");

        if (gate.Status == "PASSED")
            throw new ConflictException("Completed stage gate (PASSED) is locked and cannot be modified.", WorkflowErrorCodes.StageAlreadyPassed);
        if (gate.Status == "FAILED")
            throw new ConflictException("Completed stage gate is locked.", WorkflowErrorCodes.GateImmutableLocked);

        // D17 COI check: active reviewers on this gate cannot be current/former supervisor or mentor of this project
        var activeReviewerIds = gate.Assignments
            .Where(a => a.RevokedAt == null && a.Status != "REVOKED")
            .Select(a => a.ReviewerId)
            .Distinct()
            .ToArray();

        if (activeReviewerIds.Length > 0)
        {
            var supervisorUserIds = await db.SupervisorAssignments.AsNoTracking()
                .Where(sa => sa.ProjectId == projectId)
                .Select(sa => sa.SupervisorProfile.UserId)
                .Distinct()
                .ToArrayAsync(ct);

            if (activeReviewerIds.Any(id => supervisorUserIds.Contains(id)))
                throw new ConflictException("Reviewer conflicts with project supervisor/mentor (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        }

        // 3-way conflict check: (1) Room, (2) Reviewers (+ availability blocks & meetings), (3) Students (+ meetings & other sessions)
        var normalizedRoomCode = mode == "OFFLINE" && !string.IsNullOrWhiteSpace(request.RoomCode)
            ? request.RoomCode.Trim().ToUpperInvariant()
            : null;

        if (mode == "OFFLINE" && (request.RoomId.HasValue || normalizedRoomCode is not null))
        {
            var overlappingOffline = await db.ProjectGateReviewSessions.AsNoTracking()
                .Where(s => s.Status != "CANCELLED" && s.GateInstanceId != gate.Id && s.Mode == "OFFLINE"
                    && s.ScheduledStartAt < endUtc && s.ScheduledEndAt > startUtc)
                .Select(s => new { s.RoomId, s.RoomCode })
                .ToListAsync(ct);

            var roomConflict = overlappingOffline.Any(s =>
                (request.RoomId.HasValue && s.RoomId == request.RoomId.Value)
                || (normalizedRoomCode is not null && !string.IsNullOrWhiteSpace(s.RoomCode)
                    && string.Equals(s.RoomCode.Trim(), normalizedRoomCode, StringComparison.OrdinalIgnoreCase)));

            if (roomConflict)
                throw new ConflictException("The selected room is already booked during this time slot.", WorkflowErrorCodes.ScheduleConflict);
        }

        if (activeReviewerIds.Length > 0)
        {
            var busyBlock = await db.LecturerAvailabilityBlocks.AsNoTracking()
                .AnyAsync(b => activeReviewerIds.Contains(b.LecturerUserId)
                    && b.StartAt < endUtc && b.EndAt > startUtc, ct);
            if (busyBlock)
                throw new ConflictException("One or more reviewers have a blocked availability slot during this time.", WorkflowErrorCodes.ScheduleConflict);

            var reviewerGateIds = await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => activeReviewerIds.Contains(a.ReviewerId) && a.RevokedAt == null && a.Status != "REVOKED" && a.GateInstanceId != gate.Id)
                .Select(a => a.GateInstanceId)
                .Distinct()
                .ToArrayAsync(ct);

            if (reviewerGateIds.Length > 0)
            {
                var reviewerConflict = await db.ProjectGateReviewSessions.AsNoTracking()
                    .AnyAsync(s => s.Status != "CANCELLED" && reviewerGateIds.Contains(s.GateInstanceId)
                        && s.ScheduledStartAt < endUtc && s.ScheduledEndAt > startUtc, ct);
                if (reviewerConflict)
                    throw new ConflictException("A reviewer is already scheduled for another review session during this time.", WorkflowErrorCodes.ScheduleConflict);
            }

            var reviewerMeetingConflict = await db.Meetings.AsNoTracking()
                .AnyAsync(m => m.Status != "CANCELLED" && m.StartAt < endUtc && m.EndAt > startUtc
                    && m.MeetingParticipants.Any(mp => activeReviewerIds.Contains(mp.UserId)), ct);
            if (reviewerMeetingConflict)
                throw new ConflictException("A reviewer has another scheduled meeting during this time slot.", WorkflowErrorCodes.ScheduleConflict);
        }

        // Student/Team 3rd-way conflict check
        var studentIds = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .SelectMany(p => p.Team.TeamMembers.Where(tm => tm.LeftAt == null).Select(tm => tm.UserId))
            .Distinct()
            .ToArrayAsync(ct);

        if (studentIds.Length > 0)
        {
            var studentProjectIds = await db.TeamMembers.AsNoTracking()
                .Where(tm => studentIds.Contains(tm.UserId) && tm.LeftAt == null && tm.Team.Project != null)
                .Select(tm => tm.Team.Project!.Id)
                .Distinct()
                .ToArrayAsync(ct);

            var studentOtherGateIds = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => studentProjectIds.Contains(g.ProjectId) && g.Id != gate.Id)
                .Select(g => g.Id)
                .ToArrayAsync(ct);

            if (studentOtherGateIds.Length > 0)
            {
                var studentSessionConflict = await db.ProjectGateReviewSessions.AsNoTracking()
                    .AnyAsync(s => s.Status != "CANCELLED" && studentOtherGateIds.Contains(s.GateInstanceId)
                        && s.ScheduledStartAt < endUtc && s.ScheduledEndAt > startUtc, ct);
                if (studentSessionConflict)
                    throw new ConflictException("One or more students in this team already have a review session scheduled during this time.", WorkflowErrorCodes.ScheduleConflict);
            }

            var studentMeetingConflict = await db.Meetings.AsNoTracking()
                .AnyAsync(m => m.Status != "CANCELLED" && m.StartAt < endUtc && m.EndAt > startUtc
                    && m.MeetingParticipants.Any(mp => studentIds.Contains(mp.UserId)), ct);
            if (studentMeetingConflict)
                throw new ConflictException("One or more students in this team have a scheduled meeting during this time slot.", WorkflowErrorCodes.ScheduleConflict);
        }

        var session = await db.ProjectGateReviewSessions
            .SingleOrDefaultAsync(s => s.GateInstanceId == gate.Id && s.Status != "CANCELLED", ct);

        if (session is null)
        {
            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken))
                throw new ConflictException("No stage review session exists for the supplied concurrency token.", WorkflowErrorCodes.StaleConcurrencyToken);

            session = new ProjectGateReviewSession
            {
                GateInstanceId = gate.Id,
                Mode = mode,
                ScheduledStartAt = startUtc,
                ScheduledEndAt = endUtc,
                RoomId = mode == "OFFLINE" ? request.RoomId : null,
                RoomCode = mode == "OFFLINE" ? request.RoomCode?.Trim() : null,
                MeetingUrl = mode == "ONLINE" ? request.MeetingUrl?.Trim() : null,
                Status = "DRAFT",
                ConcurrencyToken = Guid.NewGuid()
            };
            db.ProjectGateReviewSessions.Add(session);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken)
                && (!Guid.TryParse(request.ConcurrencyToken, out var parsed) || parsed != session.ConcurrencyToken))
                throw new ConflictException("Stage review session changed concurrently. Reload and retry.", WorkflowErrorCodes.StaleConcurrencyToken);

            session.Mode = mode;
            session.ScheduledStartAt = startUtc;
            session.ScheduledEndAt = endUtc;
            session.RoomId = mode == "OFFLINE" ? request.RoomId : null;
            session.RoomCode = mode == "OFFLINE" ? request.RoomCode?.Trim() : null;
            session.MeetingUrl = mode == "ONLINE" ? request.MeetingUrl?.Trim() : null;
            session.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry(ActorId, "STAGE_REVIEW_SESSION_SAVED", "PROJECT_GATE_REVIEW_SESSION", session.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["gateCode"] = gate.Code, ["mode"] = mode }), ct);

        return new StageReviewSessionDto(session.Id, session.GateInstanceId, projectId, gate.Code, gate.Sequence,
            session.Mode, session.ScheduledStartAt, session.ScheduledEndAt, session.RoomId, session.RoomCode, session.MeetingUrl,
            session.Status, session.PublishedAt, session.ConcurrencyToken.ToString("N"));
    }

    public async Task<StageReviewSessionDto> PublishAsync(long sessionId, string? concurrencyToken = null, CancellationToken ct = default)
    {
        var session = await db.ProjectGateReviewSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException("ProjectGateReviewSession", sessionId);
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .Include(g => g.Assignments)
            .SingleAsync(g => g.Id == session.GateInstanceId, ct);

        await EnsureLeadDepartmentStaffAsync(gate.ProjectId, ct);

        if (!string.IsNullOrWhiteSpace(concurrencyToken)
            && (!Guid.TryParse(concurrencyToken, out var parsed) || parsed != session.ConcurrencyToken))
            throw new ConflictException("Stage review session changed concurrently. Reload and retry.", WorkflowErrorCodes.StaleConcurrencyToken);

        var now = Now;
        session.Status = "PUBLISHED";
        session.PublishedAt = now;
        session.PublishedBy = ActorId;
        session.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "STAGE_REVIEW_SESSION_PUBLISHED", "PROJECT_GATE_REVIEW_SESSION", session.Id,
            new Dictionary<string, object?> { ["projectId"] = gate.ProjectId, ["gateCode"] = gate.Code }), ct);

        // Spec 3.2.B: Notify Students + Reviewers + Supervisors/Mentors (In-App + Email)
        var project = await db.Projects.AsNoTracking()
            .Include(p => p.Team)
            .SingleOrDefaultAsync(p => p.Id == gate.ProjectId, ct);
        if (project is not null)
        {
            var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, gate.ProjectId, ct);
            var supervisorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, gate.ProjectId, primaryOnly: false, ct);
            var reviewerIds = gate.Assignments
                .Where(a => a.RevokedAt == null && a.Status != "REVOKED")
                .Select(a => a.ReviewerId)
                .Distinct()
                .ToArray();

            var recipients = studentIds.Concat(supervisorIds).Concat(reviewerIds).Distinct().ToArray();
            if (recipients.Length > 0)
            {
                var locationLine = session.Mode == "ONLINE"
                    ? $"Trực tuyến — {session.MeetingUrl}"
                    : $"Trực tiếp — Phòng {session.RoomCode ?? $"#{session.RoomId}"}";
                var projFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
                var title = NotificationDetailFormatter.Truncate($"Lịch Review Chặng {gate.Sequence} ({gate.Code}) - Đồ án {project.Code}");
                var content = NotificationDetailFormatter.BuildBody(
                    $"Bộ môn đã công bố lịch Review Chặng {gate.Sequence} ({gate.Code}) cho đồ án {projFull}. Lịch đã được đồng bộ lên trang Lịch (/calendar).",
                    [
                        ("Đồ án", projFull),
                        ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project.Team?.Code, project.Team?.Name)),
                        ("Chặng", $"{gate.Code} — {gate.Title}"),
                        ("Hình thức & Địa điểm", locationLine),
                        ("Thời gian bắt đầu", $"{NotificationDetailFormatter.FormatVnDateTime(session.ScheduledStartAt)} (Việt Nam, UTC+7)"),
                        ("Thời gian kết thúc", $"{NotificationDetailFormatter.FormatVnDateTime(session.ScheduledEndAt)} (Việt Nam, UTC+7)")
                    ]);

                await V4WorkflowNotificationHelper.EmitAsync(
                    db, ActorId, "STAGE_REVIEW_SESSION_PUBLISHED",
                    title, content, "PROJECT", gate.ProjectId, recipients, now, enqueueEmail: true, ct);
            }
        }

        return new StageReviewSessionDto(session.Id, session.GateInstanceId, gate.ProjectId, gate.Code, gate.Sequence,
            session.Mode, session.ScheduledStartAt, session.ScheduledEndAt, session.RoomId, session.RoomCode, session.MeetingUrl,
            session.Status, session.PublishedAt, session.ConcurrencyToken.ToString("N"));
    }

    public async Task<AutoSlotStageReviewsResultDto> AutoSlotAsync(long periodId, AutoSlotStageReviewsRequest request, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can auto-slot stage review sessions.", WorkflowErrorCodes.ScopeAccessDenied);

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct);

        if (actor?.DepartmentId is null || !actor.OrganizationId.HasValue)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);

        var stageSeq = request.StageSequence;
        if (stageSeq is < 1 or > 3)
            throw new ValidationException(new Dictionary<string, string[]> { ["stageSequence"] = ["StageSequence must be 1, 2, or 3."] });

        var mode = request.Mode?.Trim().ToUpperInvariant() ?? "ONLINE";
        if (mode is not ("ONLINE" or "OFFLINE"))
            throw new ValidationException(new Dictionary<string, string[]> { ["mode"] = ["Mode must be ONLINE or OFFLINE."] });

        var slotMinutes = Math.Clamp(request.SlotMinutes, 15, 180);
        if (mode == "ONLINE" && (string.IsNullOrWhiteSpace(request.DefaultMeetingUrl)
            || !Uri.TryCreate(request.DefaultMeetingUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps))
            throw new ValidationException(new Dictionary<string, string[]> { ["defaultMeetingUrl"] = ["A valid https:// defaultMeetingUrl is required for ONLINE auto-slot."] });

        if (mode == "OFFLINE" && !request.DefaultRoomId.HasValue && string.IsNullOrWhiteSpace(request.DefaultRoomCode))
            throw new ValidationException(new Dictionary<string, string[]> { ["defaultRoomId"] = ["DefaultRoomId or DefaultRoomCode is required for OFFLINE auto-slot."] });

        var period = await db.ProjectPeriods.AsNoTracking()
            .Include(p => p.AcademicSemester)
            .SingleOrDefaultAsync(p => p.Id == periodId, ct)
            ?? throw new NotFoundException("ProjectPeriod", periodId);

        if (period.AcademicSemester.OrganizationId != actor.OrganizationId.Value)
            throw new ForbiddenException("Project period does not belong to your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        var gates = await db.ProjectGateInstances
            .Include(g => g.Assignments)
            .Where(g => g.Sequence == stageSeq && g.Status != "PASSED" && g.Status != "FAILED"
                && g.Project.Status == "ACTIVE"
                && g.Project.Team.AcademicSemesterId == period.AcademicSemesterId)
            .OrderBy(g => g.ProjectId)
            .ToListAsync(ct);

        var scheduled = new List<StageReviewSessionDto>();
        var warnings = new List<string>();
        var skipped = 0;
        var cursor = (request.WindowStartAt?.UtcDateTime) ?? Now.Date.AddDays(1).AddHours(1);

        foreach (var gate in gates)
        {
            var leadDeptId = await projects.GetLeadDepartmentIdAsync(gate.ProjectId, ct);
            if (leadDeptId != actor.DepartmentId.Value)
            {
                skipped++;
                continue;
            }

            var hasExisting = await db.ProjectGateReviewSessions.AsNoTracking()
                .AnyAsync(s => s.GateInstanceId == gate.Id && s.Status != "CANCELLED", ct);
            if (hasExisting)
            {
                skipped++;
                continue;
            }

            StageReviewSessionDto? placed = null;
            var candidateStart = cursor;
            for (var attempt = 0; attempt < 48; attempt++)
            {
                var candidateEnd = candidateStart.AddMinutes(slotMinutes);
                try
                {
                    placed = await ScheduleAsync(gate.ProjectId, new SaveStageReviewSessionRequest(
                        gate.Id, mode,
                        new DateTimeOffset(DateTime.SpecifyKind(candidateStart, DateTimeKind.Utc)),
                        new DateTimeOffset(DateTime.SpecifyKind(candidateEnd, DateTimeKind.Utc)),
                        request.DefaultRoomId, request.DefaultRoomCode, request.DefaultMeetingUrl), ct);
                    cursor = candidateEnd;
                    break;
                }
                catch (ConflictException ex) when (ex.Code == WorkflowErrorCodes.ScheduleConflict)
                {
                    candidateStart = candidateStart.AddMinutes(slotMinutes);
                }
                catch (ConflictException ex)
                {
                    warnings.Add($"Đồ án #{gate.ProjectId} ({gate.Code}): {ex.Message}");
                    break;
                }
            }

            if (placed is not null)
                scheduled.Add(placed);
            else
                skipped++;
        }

        return new AutoSlotStageReviewsResultDto(periodId, stageSeq, scheduled.Count, skipped, scheduled, warnings);
    }

    private async Task EnsureLeadDepartmentStaffAsync(long projectId, CancellationToken ct)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only lead department staff can manage stage review sessions.", WorkflowErrorCodes.ScopeAccessDenied);

        var actorDeptId = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct);
        var leadDeptId = await projects.GetLeadDepartmentIdAsync(projectId, ct);
        if (!actorDeptId.HasValue || actorDeptId != leadDeptId)
            throw new ForbiddenException("Only lead department staff can manage stage review sessions.", WorkflowErrorCodes.ScopeAccessDenied);
    }
}
