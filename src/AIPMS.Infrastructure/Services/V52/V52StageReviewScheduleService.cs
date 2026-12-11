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
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can schedule Stage 1-3 review sessions.", WorkflowErrorCodes.ScopeAccessDenied);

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

        if (gate.Status is "PASSED" or "FAILED")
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

        // 3-way conflict check: Room, Reviewers (+ availability blocks), Students
        if (mode == "OFFLINE" && request.RoomId.HasValue)
        {
            var roomConflict = await db.ProjectGateReviewSessions.AsNoTracking()
                .AnyAsync(s => s.Status != "CANCELLED" && s.GateInstanceId != gate.Id
                    && s.RoomId == request.RoomId.Value
                    && s.ScheduledStartAt < endUtc && s.ScheduledEndAt > startUtc, ct);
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
        }

        var session = await db.ProjectGateReviewSessions
            .SingleOrDefaultAsync(s => s.GateInstanceId == gate.Id && s.Status != "CANCELLED", ct);

        if (session is null)
        {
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

    public async Task<StageReviewSessionDto> PublishAsync(long sessionId, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can publish stage review sessions.", WorkflowErrorCodes.ScopeAccessDenied);

        var session = await db.ProjectGateReviewSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException("ProjectGateReviewSession", sessionId);
        var gate = await db.ProjectGateInstances.AsNoTracking().SingleAsync(g => g.Id == session.GateInstanceId, ct);

        var actorDeptId = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct);
        var leadDeptId = await projects.GetLeadDepartmentIdAsync(gate.ProjectId, ct);
        if (!actorDeptId.HasValue || actorDeptId != leadDeptId)
            throw new ForbiddenException("Only lead department staff can publish stage review sessions.", WorkflowErrorCodes.ScopeAccessDenied);

        session.Status = "PUBLISHED";
        session.PublishedAt = Now;
        session.PublishedBy = ActorId;
        session.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "STAGE_REVIEW_SESSION_PUBLISHED", "PROJECT_GATE_REVIEW_SESSION", session.Id,
            new Dictionary<string, object?> { ["projectId"] = gate.ProjectId, ["gateCode"] = gate.Code }), ct);

        return new StageReviewSessionDto(session.Id, session.GateInstanceId, gate.ProjectId, gate.Code, gate.Sequence,
            session.Mode, session.ScheduledStartAt, session.ScheduledEndAt, session.RoomId, session.RoomCode, session.MeetingUrl,
            session.Status, session.PublishedAt, session.ConcurrencyToken.ToString("N"));
    }
}
