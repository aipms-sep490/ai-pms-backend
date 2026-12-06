using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Services.Projects;

/// <summary>
/// Least-privilege access helper for meetings linked to Review Gate sessions or inviting active Gate Reviewers.
/// Grants access ONLY to the specific meeting/video room without opening the whole project workspace.
/// </summary>
internal static class MeetingAccessHelper
{
    public static async Task<bool> CanReadMeetingAsGateReviewerAsync(
        AipmsDbContext db,
        long meetingId,
        long projectId,
        long actorId,
        CancellationToken ct)
    {
        var isParticipant = await db.MeetingParticipants.AsNoTracking()
            .AnyAsync(p => p.MeetingId == meetingId && p.UserId == actorId, ct);
        if (!isParticipant) return false;

        return await db.GateReviewerAssignments.AsNoTracking()
            .AnyAsync(a => a.GateInstance.ProjectId == projectId
                && a.ReviewerId == actorId
                && a.Status != "REVOKED", ct);
    }

    public static async Task<bool> IsActiveGateReviewerForMeetingAsync(
        AipmsDbContext db,
        long meetingId,
        long actorId,
        CancellationToken ct)
    {
        var gateId = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => s.MeetingId == meetingId && s.Mode == "ONLINE")
            .Select(s => (long?)s.ProjectGateInstanceId)
            .SingleOrDefaultAsync(ct);
        if (!gateId.HasValue) return false;

        return await db.GateReviewerAssignments.AsNoTracking()
            .AnyAsync(a => a.GateInstanceId == gateId.Value
                && a.ReviewerId == actorId
                && a.Status != "REVOKED", ct);
    }

    /// <summary>
    /// Keeps MeetingParticipants on upcoming SCHEDULED Online Review Gate meetings synchronized
    /// whenever a reviewer is assigned, replaced, or revoked on those gates.
    /// </summary>
    public static async Task SyncGateMeetingParticipantsAsync(
        AipmsDbContext db,
        long[] gateIds,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (gateIds.Length == 0) return;

        var scripts = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => gateIds.Contains(s.ProjectGateInstanceId) && s.Mode == "ONLINE" && s.MeetingId != null)
            .Select(s => new { s.ProjectGateInstanceId, MeetingId = s.MeetingId!.Value })
            .ToArrayAsync(ct);
        if (scripts.Length == 0) return;

        var meetingIds = scripts.Select(s => s.MeetingId).Distinct().ToArray();
        var meetings = await db.Meetings
            .Include(m => m.MeetingParticipants)
            .Where(m => meetingIds.Contains(m.Id) && m.Status == "SCHEDULED")
            .ToDictionaryAsync(m => m.Id, ct);
        if (meetings.Count == 0) return;

        var projectIds = meetings.Values.Select(m => m.ProjectId).Distinct().ToArray();
        var activeMembersByProject = (await db.TeamMembers.AsNoTracking()
            .Where(tm => tm.Team.Project != null && projectIds.Contains(tm.Team.Project.Id) && tm.LeftAt == null)
            .Select(tm => new { ProjectId = tm.Team.Project!.Id, tm.UserId })
            .ToArrayAsync(ct))
            .GroupBy(x => x.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).ToHashSet());

        var activeSupervisorsByProject = (await db.SupervisorAssignments.AsNoTracking()
            .Where(a => projectIds.Contains(a.ProjectId) && a.EndedAt == null)
            .Select(a => new { a.ProjectId, a.SupervisorProfile.UserId })
            .ToArrayAsync(ct))
            .GroupBy(x => x.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).ToHashSet());

        var activeReviewersByGate = (await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => gateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
            .Select(a => new { a.GateInstanceId, a.ReviewerId })
            .ToArrayAsync(ct))
            .GroupBy(x => x.GateInstanceId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ReviewerId).ToHashSet());

        var changed = false;
        foreach (var script in scripts)
        {
            if (!meetings.TryGetValue(script.MeetingId, out var meeting)) continue;
            var activeReviewers = activeReviewersByGate.GetValueOrDefault(script.ProjectGateInstanceId) ?? [];
            var members = activeMembersByProject.GetValueOrDefault(meeting.ProjectId) ?? [];
            var supervisors = activeSupervisorsByProject.GetValueOrDefault(meeting.ProjectId) ?? [];

            // Remove former reviewers who are neither active reviewers, team members, nor supervisors.
            var toRemove = meeting.MeetingParticipants
                .Where(p => !activeReviewers.Contains(p.UserId)
                    && !members.Contains(p.UserId)
                    && !supervisors.Contains(p.UserId))
                .ToArray();
            foreach (var old in toRemove)
            {
                db.MeetingParticipants.Remove(old);
                changed = true;
            }

            // Add newly assigned active reviewers not yet on the meeting.
            var currentUserIds = meeting.MeetingParticipants.Select(p => p.UserId).ToHashSet();
            foreach (var reviewerId in activeReviewers)
            {
                if (currentUserIds.Contains(reviewerId)) continue;
                db.MeetingParticipants.Add(new M.MeetingParticipant
                {
                    MeetingId = meeting.Id,
                    UserId = reviewerId,
                    AttendanceStatus = "INVITED",
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                });
                changed = true;
            }

            if (changed)
            {
                meeting.UpdatedAt = nowUtc;
                meeting.ConcurrencyToken = Guid.NewGuid();
            }
        }

        if (changed)
            await db.SaveChangesAsync(ct);
    }
}
