using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Meetings.Abstractions;
using AIPMS.Application.Features.Meetings.DTOs;
using AIPMS.Domain.Meetings;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class MeetingGovernanceService(AipmsDbContext db, ICurrentUser user,
    IProjectAccessService access, IAuditTrail audit, TimeProvider clock) : IMeetingGovernanceService
{
    private long Actor => user.UserId ?? throw new UnauthorizedException();

    private static void Page(int page, int size)
    {
        if (page < 1 || size is < 1 or > 100 || (long)(page - 1) * size > int.MaxValue)
            throw Invalid("Invalid pagination: page >= 1, pageSize 1..100.");
    }

    private async Task<M.Meeting> Read(long id, CancellationToken ct)
    {
        var actor = Actor;
        var meeting = await db.Meetings.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct)
            ?? throw new NotFoundException("Meeting", id);
        if (!await access.CanAccessAsync(actor, meeting.ProjectId, ct)
            && !await MeetingAccessHelper.CanReadMeetingAsGateReviewerAsync(db, meeting.Id, meeting.ProjectId, actor, ct))
            throw new ForbiddenException();
        return meeting;
    }

    public async Task<PagedResult<MeetingDecisionDto>> Decisions(long meetingId, int page, int pageSize, CancellationToken ct)
    {
        Page(page, pageSize);
        await Read(meetingId, ct);
        var q = db.MeetingDecisions.AsNoTracking().Where(x => x.MeetingId == meetingId);
        var count = await q.LongCountAsync(ct);
        var rows = await q.OrderByDescending(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        var userIds = rows.Select(x => x.DecidedBy).Distinct().ToArray();
        var userNames = userIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return new(rows.Select(x => DecisionDto(x, userNames.GetValueOrDefault(x.DecidedBy))).ToArray(), page, pageSize, count);
    }

    public async Task<PagedResult<MeetingActionItemDto>> Actions(long meetingId, int page, int pageSize, CancellationToken ct)
    {
        Page(page, pageSize);
        await Read(meetingId, ct);
        var q = db.MeetingActionItems.AsNoTracking().Where(x => x.MeetingId == meetingId);
        var count = await q.LongCountAsync(ct);
        var rows = await q.OrderByDescending(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        var userIds = rows.Select(x => x.CreatedBy)
            .Concat(rows.Where(x => x.AssigneeUserId.HasValue).Select(x => x.AssigneeUserId!.Value))
            .Distinct().ToArray();
        var userNames = userIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return new(rows.Select(x => ActionDto(x,
            x.AssigneeUserId.HasValue ? userNames.GetValueOrDefault(x.AssigneeUserId.Value) : null,
            userNames.GetValueOrDefault(x.CreatedBy))).ToArray(), page, pageSize, count);
    }

    private async Task<M.Meeting> Lock(long id, CancellationToken ct)
    {
        var initial = await Read(id, ct);
        var teamId = await db.Projects.Where(x => x.Id == initial.ProjectId).Select(x => x.TeamId).SingleAsync(ct);
        await db.Teams.FromSqlInterpolated($"SELECT * FROM dbo.teams WITH (UPDLOCK,HOLDLOCK) WHERE id={teamId}").SingleAsync(ct);
        var project = await db.Projects.FromSqlInterpolated($"SELECT * FROM dbo.projects WITH (UPDLOCK,HOLDLOCK) WHERE id={initial.ProjectId}").SingleAsync(ct);
        var meeting = await db.Meetings.FromSqlInterpolated($"SELECT * FROM dbo.meetings WITH (UPDLOCK,HOLDLOCK) WHERE id={id}").SingleAsync(ct);
        if (!await MeetingGovernanceAuthority.CanManage(db, meeting, Actor, ct)) throw new ForbiddenException();
        if (project.Status != "ACTIVE")
            throw new ConflictException("The project is not ACTIVE.", WorkflowErrorCodes.ProjectNotActive);
        if (!MeetingGovernanceRules.CanManageActions(meeting.Status))
            throw new ConflictException("The meeting is read-only.");
        return meeting;
    }

    private static void Current(Guid current, string supplied)
    {
        if (!Guid.TryParse(supplied, out var token) || token != current)
            throw new ConflictException("The resource changed. Reload before saving.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    public async Task<MeetingDecisionDto> Decide(long meetingId, CreateMeetingDecisionRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Content) || input.Content.Length > 4000)
            throw Invalid("Decision content must contain 1..4000 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var meeting = await Lock(meetingId, ct);
        if (!MeetingGovernanceRules.CanRecordDecision(meeting.Status)) throw new ConflictException("Complete the meeting before recording decisions.");
        if (meeting.NotesLockedAt.HasValue) throw new ConflictException("Meeting notes are locked.", WorkflowErrorCodes.MeetingNotesLocked);
        Current(meeting.ConcurrencyToken, input.ConcurrencyToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var row = new MeetingDecision { MeetingId = meetingId, Content = input.Content.Trim(), DecidedBy = Actor, DecidedAt = now, CreatedAt = now };
        db.MeetingDecisions.Add(row);
        meeting.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, "MEETING_DECISION_CREATED", "MEETING_DECISION", row.Id,
            new Dictionary<string, object?> { ["meetingId"] = meetingId, ["projectId"] = meeting.ProjectId }), ct);
        await MeetingNotesHistory.Capture(db, meeting, Actor, now, ct);
        await tx.CommitAsync(ct);
        var deciderName = await db.Users.AsNoTracking().Where(u => u.Id == row.DecidedBy).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        return DecisionDto(row, deciderName);
    }

    public async Task<MeetingDecisionDto> SupersedeDecision(long meetingId, long decisionId, CreateMeetingDecisionRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Content) || input.Content.Length > 4000)
            throw Invalid("Superseding decision content must contain 1..4000 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var meeting = await Lock(meetingId, ct);
        if (!MeetingGovernanceRules.CanRecordDecision(meeting.Status)) throw new ConflictException("Complete the meeting before recording decisions.");
        if (meeting.NotesLockedAt.HasValue) throw new ConflictException("Meeting notes are locked.", WorkflowErrorCodes.MeetingNotesLocked);
        Current(meeting.ConcurrencyToken, input.ConcurrencyToken);

        var original = await db.MeetingDecisions.SingleOrDefaultAsync(d => d.Id == decisionId && d.MeetingId == meetingId, ct)
            ?? throw new NotFoundException("MeetingDecision", decisionId);
        if (original.SupersededByDecisionId.HasValue)
            throw new ConflictException("This meeting decision has already been superseded.");

        var now = clock.GetUtcNow().UtcDateTime;
        var replacement = new MeetingDecision { MeetingId = meetingId, Content = input.Content.Trim(), DecidedBy = Actor, DecidedAt = now, CreatedAt = now };
        db.MeetingDecisions.Add(replacement);
        await db.SaveChangesAsync(ct);

        original.SupersededByDecisionId = replacement.Id;
        meeting.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, "MEETING_DECISION_SUPERSEDED", "MEETING_DECISION", original.Id,
            new Dictionary<string, object?> { ["meetingId"] = meetingId, ["projectId"] = meeting.ProjectId, ["supersededByDecisionId"] = replacement.Id }), ct);
        await MeetingNotesHistory.Capture(db, meeting, Actor, now, ct);
        await tx.CommitAsync(ct);
        var deciderName = await db.Users.AsNoTracking().Where(u => u.Id == replacement.DecidedBy).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        return DecisionDto(replacement, deciderName);
    }

    public async Task<MeetingActionItemDto> SaveAction(long meetingId, long? actionId, SaveMeetingActionItemRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 500 || input.Description?.Length > 4000
            || !MeetingGovernanceRules.IsActionStatus(input.Status)) throw Invalid("Invalid action item input.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var meeting = await Lock(meetingId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        MeetingActionItem row;
        if (actionId.HasValue)
        {
            row = await db.MeetingActionItems.SingleOrDefaultAsync(x => x.Id == actionId && x.MeetingId == meetingId, ct)
                ?? throw new NotFoundException("Meeting action item", actionId.Value);
            Current(row.ConcurrencyToken, input.ConcurrencyToken);
            if (!MeetingGovernanceRules.CanTransitionAction(row.Status, input.Status)) throw new ConflictException("Completed or cancelled actions cannot be reopened.");
        }
        else
        {
            if (meeting.NotesLockedAt.HasValue) throw new ConflictException("Meeting notes are locked.", WorkflowErrorCodes.MeetingNotesLocked);
            Current(meeting.ConcurrencyToken, input.ConcurrencyToken);
            if (input.Status != "OPEN") throw new ConflictException("New actions must be OPEN.");
            row = new() { MeetingId = meetingId, CreatedBy = Actor, CreatedAt = now };
            db.MeetingActionItems.Add(row);
        }
        if (!actionId.HasValue && !MeetingGovernanceRules.IsDueAtValidForNewAction(input.DueAt, now))
            throw Invalid("Due date must be in the future.");
        if (actionId.HasValue && input.DueAt != row.DueAt && !MeetingGovernanceRules.IsDueAtValidForNewAction(input.DueAt, now))
            throw Invalid("Due date must be in the future.");
        var definitionChanged = !actionId.HasValue || row.Title != input.Title.Trim() || row.Description != input.Description?.Trim()
            || row.AssigneeUserId != input.AssigneeUserId || row.DueAt != input.DueAt;
        if (meeting.NotesLockedAt.HasValue && definitionChanged) throw new ConflictException("Locked action definitions cannot be changed; progress updates remain available.", WorkflowErrorCodes.MeetingNotesLocked);
        if (definitionChanged && input.AssigneeUserId.HasValue)
        {
            var assignee = input.AssigneeUserId.Value;
            var team = await db.Projects.Where(p => p.Id == meeting.ProjectId).Select(p => p.TeamId).SingleAsync(ct);
            if (!await db.Users.AnyAsync(u => u.Id == assignee && u.Status == "ACTIVE", ct)
                || !(await db.TeamMembers.AnyAsync(m => m.TeamId == team && m.UserId == assignee && m.LeftAt == null, ct)
                    || await db.SupervisorAssignments.AnyAsync(a => a.ProjectId == meeting.ProjectId && a.EndedAt == null && a.SupervisorProfile.UserId == assignee, ct)))
                throw new ForbiddenException("The assignee must be an active member or supervisor of this project.");
        }
        row.Title = input.Title.Trim(); row.Description = input.Description?.Trim(); row.AssigneeUserId = input.AssigneeUserId;
        row.DueAt = input.DueAt; row.Status = input.Status; row.UpdatedAt = now; row.ConcurrencyToken = Guid.NewGuid();
        meeting.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        // AI-PMS V5.2 (Phase 5.1): Sync meeting action item into canonical dbo.project_action_items by canonical meeting_action_item_id
        var unifiedStatus = row.Status switch
        {
            "IN_PROGRESS" => "IN_PROGRESS",
            "COMPLETED" => "DONE",
            "CANCELLED" => "CANCELLED",
            _ => "TODO"
        };
        var unifiedItem = await db.ProjectActionItems
            .FirstOrDefaultAsync(x => x.MeetingActionItemId == row.Id, ct)
            ?? await db.ProjectActionItems
                .FirstOrDefaultAsync(x => x.ProjectId == meeting.ProjectId && x.SourceType == "MEETING"
                    && x.MeetingId == meetingId && x.MeetingActionItemId == null && x.Title == row.Title, ct);
        if (unifiedItem is null)
        {
            db.ProjectActionItems.Add(new ProjectActionItem
            {
                ProjectId = meeting.ProjectId,
                SourceType = "MEETING",
                MeetingId = meetingId,
                MeetingActionItemId = row.Id,
                Title = row.Title,
                Description = row.Description,
                OwnerId = row.AssigneeUserId,
                DueAt = row.DueAt,
                Status = unifiedStatus,
                ConcurrencyToken = Guid.NewGuid(),
                CreatedBy = row.CreatedBy,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            unifiedItem.MeetingActionItemId = row.Id;
            unifiedItem.Title = row.Title;
            unifiedItem.Description = row.Description;
            unifiedItem.OwnerId = row.AssigneeUserId;
            unifiedItem.DueAt = row.DueAt;
            unifiedItem.Status = unifiedStatus;
            unifiedItem.UpdatedAt = now;
            unifiedItem.ConcurrencyToken = Guid.NewGuid();
        }
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, actionId.HasValue ? "MEETING_ACTION_UPDATED" : "MEETING_ACTION_CREATED", "MEETING_ACTION_ITEM", row.Id,
            new Dictionary<string, object?> { ["meetingId"] = meetingId, ["projectId"] = meeting.ProjectId, ["status"] = row.Status, ["assigneeUserId"] = row.AssigneeUserId }), ct);
        if (definitionChanged) await MeetingNotesHistory.Capture(db, meeting, Actor, now, ct);
        if (row.AssigneeUserId is { } recipientId && recipientId != Actor)
        {
            var projectCode = await db.Projects.AsNoTracking().Where(p => p.Id == meeting.ProjectId).Select(p => p.Code).FirstOrDefaultAsync(ct);
            var actorName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(ct);
            var rawTitle = actionId.HasValue
                ? $"Cập nhật đầu việc cuộc họp: {meeting.Title}"
                : $"Bạn được giao đầu việc mới từ cuộc họp: {meeting.Title}";
            var safeTitle = rawTitle.Length <= 255 ? rawTitle : rawTitle[..255];
            var projectClause = string.IsNullOrWhiteSpace(projectCode) ? "" : $" (đồ án {projectCode})";
            var actorClause = string.IsNullOrWhiteSpace(actorName) ? "" : $" bởi {actorName}";
            var content = actionId.HasValue
                ? $"Đầu việc \"{row.Title}\" từ cuộc họp \"{meeting.Title}\"{projectClause} đã được cập nhật{actorClause}."
                : $"Đầu việc \"{row.Title}\" từ cuộc họp \"{meeting.Title}\"{projectClause} đã được giao cho bạn{actorClause}.";
            var notification = new M.Notification { CreatedBy = Actor, NotificationType = "MEETING_ACTION_ASSIGNED",
                Title = safeTitle, Content = content, RelatedEntityType = "MEETING_ACTION_ITEM",
                RelatedEntityId = row.Id, CreatedAt = now, UpdatedAt = now };
            notification.NotificationRecipients.Add(new() { UserId = recipientId, CreatedAt = now, UpdatedAt = now });
            db.Notifications.Add(notification);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        var ids = row.AssigneeUserId.HasValue ? new[] { row.CreatedBy, row.AssigneeUserId.Value }.Distinct().ToArray() : new[] { row.CreatedBy };
        var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return ActionDto(row,
            row.AssigneeUserId.HasValue ? names.GetValueOrDefault(row.AssigneeUserId.Value) : null,
            names.GetValueOrDefault(row.CreatedBy));
    }

    private static MeetingDecisionDto DecisionDto(MeetingDecision x, string? decidedByName = null) =>
        new(x.Id, x.MeetingId, x.Content, x.DecidedBy, x.DecidedAt, x.SupersededByDecisionId, decidedByName);
    private static ValidationException Invalid(string message) => new(new Dictionary<string, string[]> { ["input"] = [message] });
    private static MeetingActionItemDto ActionDto(MeetingActionItem x, string? assigneeName = null, string? createdByName = null) =>
        new(x.Id, x.MeetingId, x.Title, x.Description,
            x.AssigneeUserId, x.DueAt, x.Status, x.ConcurrencyToken.ToString("N"), x.CreatedBy, x.CreatedAt, x.UpdatedAt,
            assigneeName, createdByName);
}
