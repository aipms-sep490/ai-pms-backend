using System;
using System.Collections.Generic;
using System.Linq;

namespace AIPMS.Application.Features.AcademicTracking;

/// <summary>
/// Pure deterministic scheduling engine for Online Review Gate (G1-G3) sessions.
/// Clusters projects sharing the same reviewer pair into contiguous half-day blocks,
/// runs disjoint groups in parallel across virtual LiveKit rooms, inserts transition buffers,
/// enforces cross-source person conflict checks, and balances daily reviewer workload.
/// </summary>
public static class OnlineGateSlotGenerator
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public sealed record OnlineSlot(
        DateOnly Date,
        int SlotNumber,
        string SessionPeriod,
        DateTimeOffset Start,
        DateTimeOffset End,
        int DurationMinutes);

    public sealed record BusyBlock(
        DateTimeOffset Start,
        DateTimeOffset End,
        IReadOnlyCollection<long> UserIds,
        long? ProjectId = null,
        long? GateId = null,
        bool CountsTowardConcurrency = false);

    public sealed record SchedulableCandidate(
        long ProjectId,
        string ProjectCode,
        string ProjectTitle,
        string? TeamName,
        long GateInstanceId,
        string GateCode,
        int GateSequence,
        bool IsInterdisciplinary,
        DateTimeOffset? WindowStart,
        DateTimeOffset? WindowEnd,
        IReadOnlyList<ReviewGateOnlineReviewerDto> Reviewers,
        IReadOnlyList<long> ParticipantUserIds);

    public sealed record ScheduleRunResult(
        IReadOnlyList<ReviewGateOnlineAllocationDto> Allocations,
        IReadOnlyList<ReviewerWorkloadSummaryDto> ReviewerWorkloads,
        IReadOnlyList<DefenseScheduleConflict> Unscheduled);

    private static readonly (string Period, TimeOnly Start, TimeOnly End)[] BaseSessions =
    [
        ("MORNING", new TimeOnly(8, 0), new TimeOnly(11, 30)),
        ("AFTERNOON", new TimeOnly(13, 30), new TimeOnly(17, 0))
    ];

    private static readonly (string Period, TimeOnly Start, TimeOnly End) EveningSession =
        ("EVENING", new TimeOnly(18, 30), new TimeOnly(21, 0));

    public static IReadOnlyList<OnlineSlot> GenerateDaySlots(
        DateOnly date,
        int durationMinutes,
        int bufferMinutes,
        bool includeEveningSlots)
    {
        if (durationMinutes is < 15 or > 120)
            throw new ArgumentOutOfRangeException(nameof(durationMinutes), "Duration must be between 15 and 120 minutes.");
        if (bufferMinutes is < 0 or > 30)
            throw new ArgumentOutOfRangeException(nameof(bufferMinutes), "Buffer must be between 0 and 30 minutes.");

        var sessions = includeEveningSlots
            ? [.. BaseSessions, EveningSession]
            : BaseSessions;

        var slots = new List<OnlineSlot>();
        var slotNumber = 1;
        foreach (var (period, windowStart, windowEnd) in sessions)
        {
            var cursor = new DateTimeOffset(date.ToDateTime(windowStart), VietnamOffset);
            var limit = new DateTimeOffset(date.ToDateTime(windowEnd), VietnamOffset);
            while (cursor.AddMinutes(durationMinutes) <= limit)
            {
                var end = cursor.AddMinutes(durationMinutes);
                slots.Add(new OnlineSlot(date, slotNumber++, period, cursor, end, durationMinutes));
                cursor = end.AddMinutes(bufferMinutes);
            }
        }
        return slots;
    }

    public static string? ResolveSessionPeriod(DateTimeOffset start, DateTimeOffset end, bool includeEveningSlots)
    {
        if (end <= start) return null;
        var duration = (end - start).TotalMinutes;
        if (duration is < 15 or > 120) return null;

        var vnStart = start.ToOffset(VietnamOffset);
        var vnEnd = end.ToOffset(VietnamOffset);
        if (vnStart.Date != vnEnd.Date) return null;

        var startTime = TimeOnly.FromDateTime(vnStart.DateTime);
        var endTime = TimeOnly.FromDateTime(vnEnd.DateTime);

        if (startTime >= new TimeOnly(8, 0) && endTime <= new TimeOnly(11, 30)) return "MORNING";
        if (startTime >= new TimeOnly(13, 30) && endTime <= new TimeOnly(17, 0)) return "AFTERNOON";
        if (includeEveningSlots && startTime >= new TimeOnly(18, 30) && endTime <= new TimeOnly(21, 0)) return "EVENING";
        return null;
    }

    public static bool IsExcluded(DateOnly date, string sessionPeriod, IReadOnlyList<OnlineScheduleExclusion>? exclusions)
    {
        if (exclusions is null || exclusions.Count == 0) return false;
        foreach (var ex in exclusions)
        {
            if (ex.Date != date) continue;
            if (string.IsNullOrWhiteSpace(ex.SessionPeriod)
                || string.Equals(ex.SessionPeriod.Trim(), sessionPeriod, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static ScheduleRunResult Schedule(
        IReadOnlyList<SchedulableCandidate> candidates,
        IReadOnlyList<DateOnly> eligibleDates,
        IReadOnlyList<BusyBlock> existingBusy,
        DateTimeOffset earliestAllowedStart,
        int singleMajorDurationMinutes,
        int interdisciplinaryDurationMinutes,
        int bufferMinutes,
        int maxSessionsPerReviewerPerDay,
        int maxConcurrentSessions,
        bool includeEveningSlots,
        bool respectGateWindow,
        IReadOnlyList<OnlineScheduleExclusion>? exclusions = null)
    {
        if (candidates.Count == 0 || eligibleDates.Count == 0)
        {
            var missed = candidates.Select(c => new DefenseScheduleConflict(c.ProjectId, "NO_CONFLICT_FREE_SLOT", c.ProjectCode, c.ProjectTitle)).ToArray();
            return new ScheduleRunResult([], [], missed);
        }

        // Pre-generate candidate slots per duration and date.
        var singleSlotsByDate = eligibleDates.ToDictionary(
            d => d,
            d => GenerateDaySlots(d, singleMajorDurationMinutes, bufferMinutes, includeEveningSlots)
                .Where(s => s.Start >= earliestAllowedStart && !IsExcluded(d, s.SessionPeriod, exclusions))
                .ToArray());

        var interSlotsByDate = interdisciplinaryDurationMinutes == singleMajorDurationMinutes
            ? singleSlotsByDate
            : eligibleDates.ToDictionary(
                d => d,
                d => GenerateDaySlots(d, interdisciplinaryDurationMinutes, bufferMinutes, includeEveningSlots)
                    .Where(s => s.Start >= earliestAllowedStart && !IsExcluded(d, s.SessionPeriod, exclusions))
                    .ToArray());

        // Track busy blocks (cloned so we can append as we allocate).
        var busy = new List<BusyBlock>(existingBusy.Count + candidates.Count);
        busy.AddRange(existingBusy);

        // Track reviewer daily load and pair allocations for contiguous clustering.
        var reviewerDailyCount = new Dictionary<(long ReviewerId, DateOnly Date), int>();
        var reviewerSessionCount = new Dictionary<(long ReviewerId, DateOnly Date, string SessionPeriod), int>();
        var pairAllocations = new Dictionary<(long R1, long R2, DateOnly Date, string SessionPeriod), List<(DateTimeOffset Start, DateTimeOffset End)>>();
        var reviewerNames = new Dictionary<long, string>();

        // Seed initial daily reviewer counts from already-scheduled Gate sessions on eligible dates.
        var eligibleDateSet = eligibleDates.ToHashSet();
        foreach (var c in candidates)
        {
            foreach (var r in c.Reviewers)
                reviewerNames.TryAdd(r.UserId, r.FullName);
        }

        foreach (var b in existingBusy.Where(x => x.CountsTowardConcurrency))
        {
            var day = DateOnly.FromDateTime(b.Start.ToOffset(VietnamOffset).Date);
            if (!eligibleDateSet.Contains(day)) continue;
            var sessionPeriod = ResolveSessionPeriod(b.Start, b.End, includeEveningSlots: true) ?? "MORNING";
            foreach (var uid in b.UserIds)
            {
                if (!reviewerNames.ContainsKey(uid)) continue;
                var dk = (uid, day);
                reviewerDailyCount[dk] = reviewerDailyCount.GetValueOrDefault(dk) + 1;
                var sk = (uid, day, sessionPeriod);
                reviewerSessionCount[sk] = reviewerSessionCount.GetValueOrDefault(sk) + 1;
            }
        }

        // Order candidates by Reviewer-Pair clusters (largest cluster first), then earliest WindowEnd, then interdisciplinary, then ProjectId.
        var ordered = candidates
            .GroupBy(PairKeyOf)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(c => c.WindowEnd ?? DateTimeOffset.MaxValue))
            .ThenByDescending(g => g.Count(c => c.IsInterdisciplinary))
            .ThenBy(g => g.Key.R1)
            .ThenBy(g => g.Key.R2)
            .SelectMany(g => g
                .OrderBy(c => c.WindowEnd ?? DateTimeOffset.MaxValue)
                .ThenByDescending(c => c.IsInterdisciplinary)
                .ThenBy(c => c.ProjectId))
            .ToArray();

        var allocations = new List<ReviewGateOnlineAllocationDto>(ordered.Length);
        var unscheduled = new List<DefenseScheduleConflict>();

        foreach (var candidate in ordered)
        {
            var pair = PairKeyOf(candidate);
            var reviewerIds = candidate.Reviewers.Select(r => r.UserId).Distinct().ToArray();
            var participantSet = candidate.ParticipantUserIds.ToHashSet();
            var slotsByDate = candidate.IsInterdisciplinary ? interSlotsByDate : singleSlotsByDate;

            OnlineSlot? bestSlot = null;
            var bestScore = int.MinValue;
            var hasSlotWithinGateWindow = false;

            for (var dayIdx = 0; dayIdx < eligibleDates.Count; dayIdx++)
            {
                var day = eligibleDates[dayIdx];
                if (!slotsByDate.TryGetValue(day, out var daySlots) || daySlots.Length == 0)
                    continue;

                // Enforce daily reviewer workload cap early.
                var maxReviewerLoad = reviewerIds.Max(id => reviewerDailyCount.GetValueOrDefault((id, day)));
                if (maxReviewerLoad >= maxSessionsPerReviewerPerDay)
                    continue;

                foreach (var slot in daySlots)
                {
                    if (respectGateWindow && candidate.WindowStart.HasValue && candidate.WindowEnd.HasValue)
                    {
                        if (slot.Start < candidate.WindowStart.Value || slot.End > candidate.WindowEnd.Value)
                            continue;
                    }
                    hasSlotWithinGateWindow = true;

                    // Check hard conflicts (person overlap, same project overlap, concurrency limit).
                    var concurrentOnline = 0;
                    var hasConflict = false;
                    foreach (var block in busy)
                    {
                        if (block.Start >= slot.End || block.End <= slot.Start)
                            continue;

                        if (block.CountsTowardConcurrency)
                        {
                            concurrentOnline++;
                            if (concurrentOnline >= maxConcurrentSessions)
                            {
                                hasConflict = true;
                                break;
                            }
                        }

                        if (block.ProjectId == candidate.ProjectId)
                        {
                            hasConflict = true;
                            break;
                        }

                        foreach (var uid in block.UserIds)
                        {
                            if (participantSet.Contains(uid))
                            {
                                hasConflict = true;
                                break;
                            }
                        }

                        if (hasConflict) break;
                    }

                    if (hasConflict) continue;

                    // Compute soft score to create contiguous, balanced, human-friendly blocks.
                    var score = 0;
                    var pairKey = (pair.R1, pair.R2, day, slot.SessionPeriod);
                    if (pairAllocations.TryGetValue(pairKey, out var existingPairSlots))
                    {
                        var isContiguous = existingPairSlots.Any(x =>
                            x.End.AddMinutes(bufferMinutes) == slot.Start
                            || slot.End.AddMinutes(bufferMinutes) == x.Start);
                        score += isContiguous ? 120 : 65;
                    }

                    var anySameSession = reviewerIds.Any(id => reviewerSessionCount.GetValueOrDefault((id, day, slot.SessionPeriod)) > 0);
                    if (anySameSession) score += 50;

                    var anySameDay = reviewerIds.Any(id => reviewerDailyCount.GetValueOrDefault((id, day)) > 0);
                    if (anySameDay) score += 20;

                    score -= 25 * maxReviewerLoad;
                    score -= 6 * dayIdx;
                    score -= slot.SlotNumber;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSlot = slot;
                    }
                }
            }

            if (bestSlot is null)
            {
                var reason = respectGateWindow && candidate.WindowStart.HasValue && candidate.WindowEnd.HasValue && !hasSlotWithinGateWindow
                    ? $"REVIEW_GATE_{candidate.GateSequence}_OUTSIDE_WINDOW"
                    : "NO_CONFLICT_FREE_SLOT";
                unscheduled.Add(new DefenseScheduleConflict(candidate.ProjectId, reason, candidate.ProjectCode, candidate.ProjectTitle));
                continue;
            }

            allocations.Add(new ReviewGateOnlineAllocationDto(
                candidate.ProjectId,
                candidate.ProjectCode,
                candidate.ProjectTitle,
                candidate.TeamName,
                candidate.GateInstanceId,
                candidate.GateCode,
                candidate.GateSequence,
                candidate.IsInterdisciplinary,
                bestSlot.Date,
                bestSlot.SlotNumber,
                bestSlot.SessionPeriod,
                bestSlot.Start,
                bestSlot.End,
                bestSlot.DurationMinutes,
                candidate.Reviewers));

            busy.Add(new BusyBlock(bestSlot.Start, bestSlot.End, candidate.ParticipantUserIds, candidate.ProjectId, candidate.GateInstanceId, CountsTowardConcurrency: true));

            foreach (var uid in reviewerIds)
            {
                var dk = (uid, bestSlot.Date);
                reviewerDailyCount[dk] = reviewerDailyCount.GetValueOrDefault(dk) + 1;
                var sk = (uid, bestSlot.Date, bestSlot.SessionPeriod);
                reviewerSessionCount[sk] = reviewerSessionCount.GetValueOrDefault(sk) + 1;
            }

            var allocPairKey = (pair.R1, pair.R2, bestSlot.Date, bestSlot.SessionPeriod);
            if (!pairAllocations.TryGetValue(allocPairKey, out var list))
            {
                list = [];
                pairAllocations[allocPairKey] = list;
            }
            list.Add((bestSlot.Start, bestSlot.End));
        }

        // Sort output chronologically for readable timetable display.
        var sortedAllocations = allocations
            .OrderBy(a => a.StartAt)
            .ThenBy(a => a.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ProjectId)
            .ToArray();

        var workloads = BuildWorkloadSummaries(sortedAllocations);
        return new ScheduleRunResult(sortedAllocations, workloads, unscheduled.ToArray());
    }

    public static IReadOnlyList<ReviewerWorkloadSummaryDto> BuildWorkloadSummaries(
        IReadOnlyList<ReviewGateOnlineAllocationDto> allocations)
    {
        var byReviewer = new Dictionary<long, (string Name, List<ReviewGateOnlineAllocationDto> Items)>();
        foreach (var alloc in allocations)
        {
            foreach (var r in alloc.Reviewers)
            {
                if (!byReviewer.TryGetValue(r.UserId, out var entry))
                {
                    entry = (r.FullName, []);
                    byReviewer[r.UserId] = entry;
                }
                entry.Items.Add(alloc);
            }
        }

        return byReviewer
            .Select(kvp =>
            {
                var byDate = kvp.Value.Items
                    .GroupBy(i => i.Date)
                    .OrderBy(g => g.Key)
                    .Select(g => new ReviewerDailyLoadDto(
                        g.Key,
                        g.Count(),
                        g.Count(x => x.SessionPeriod == "MORNING"),
                        g.Count(x => x.SessionPeriod == "AFTERNOON"),
                        g.Count(x => x.SessionPeriod == "EVENING")))
                    .ToArray();
                return new ReviewerWorkloadSummaryDto(kvp.Key, kvp.Value.Name, kvp.Value.Items.Count, byDate);
            })
            .OrderByDescending(w => w.TotalSessions)
            .ThenBy(w => w.FullName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static (long R1, long R2) PairKeyOf(SchedulableCandidate candidate)
    {
        var ordered = candidate.Reviewers.Select(r => r.UserId).Distinct().OrderBy(id => id).ToArray();
        return ordered.Length switch
        {
            0 => (0, 0),
            1 => (ordered[0], ordered[0]),
            _ => (ordered[0], ordered[1])
        };
    }
}
