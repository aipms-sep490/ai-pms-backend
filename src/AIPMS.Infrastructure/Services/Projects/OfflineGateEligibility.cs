using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal static class OfflineGateEligibility
{
    internal static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    public static async Task RequirePreviousGateAndWindow(AipmsDbContext db, long projectId,
        int sequence, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (sequence != 4)
        {
            var gates = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.ProjectId == projectId && (g.Sequence == sequence - 1 || g.Sequence == sequence))
                .Select(g => new { g.Sequence, g.Status, g.WindowStart, g.WindowEnd }).ToArrayAsync(ct);
            if (!gates.Any(g => g.Sequence == sequence - 1 && g.Status == "PASSED"))
                throw new ConflictException($"Review Gate {sequence - 1} must be passed before scheduling.",
                    $"REVIEW_GATE_{sequence - 1}_NOT_PASSED");
            var target = gates.SingleOrDefault(g => g.Sequence == sequence);
            if (target?.WindowStart is null || target.WindowEnd is null || target.WindowEnd <= target.WindowStart)
                throw new ConflictException($"Review Gate {sequence} needs a valid schedule window.",
                    "REVIEW_GATE_3_WINDOW_REQUIRED");
            if (start.UtcDateTime < AsUtc(target.WindowStart.Value) || end.UtcDateTime > AsUtc(target.WindowEnd.Value))
                throw new ConflictException("The session is outside the configured Gate window.",
                    "REVIEW_GATE_3_OUTSIDE_WINDOW");
            return;
        }

        var defenseGates = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.ProjectId == projectId && (g.Sequence == 3 || g.Sequence == 4 || (g.Sequence < 4 && g.BlocksDefense)))
            .Select(g => new { g.Sequence, g.Status, g.BlocksDefense, g.WindowStart, g.WindowEnd })
            .ToArrayAsync(ct);
        if (!defenseGates.Any(g => g.Sequence == 3 && g.Status == "PASSED")
            || defenseGates.Any(g => g.Sequence < 4 && g.BlocksDefense && g.Status != "PASSED"))
            throw new ConflictException("Review Gate 3 must be passed before scheduling.",
                "REVIEW_GATE_3_NOT_PASSED");

        var gate4 = defenseGates.SingleOrDefault(g => g.Sequence == 4);
        DateTime windowStartUtc;
        DateTime windowEndUtc;
        if (gate4 is not null)
        {
            if (gate4.WindowStart is null || gate4.WindowEnd is null || gate4.WindowEnd <= gate4.WindowStart)
                throw new ConflictException("Review Gate 4 needs a valid schedule window.",
                    "DEFENSE_GATE_WINDOW_REQUIRED");
            windowStartUtc = AsUtc(gate4.WindowStart.Value);
            windowEndUtc = AsUtc(gate4.WindowEnd.Value);
        }
        else
        {
            // V4 3-gate blueprints (G1-G3) have no Gate 4 instance; fall back to the EVALUATION period window.
            var fallback = await TryResolveFallbackDefenseWindowAsync(db, projectId, preferredPeriodId: null, ct);
            if (!fallback.HasValue)
                throw new ConflictException("Review Gate 4 or an EVALUATION period needs a valid schedule window.",
                    "DEFENSE_GATE_WINDOW_REQUIRED");
            (windowStartUtc, windowEndUtc) = fallback.Value;
        }

        if (start.UtcDateTime < windowStartUtc || end.UtcDateTime > windowEndUtc)
            throw new ConflictException("The session is outside the configured Gate window.",
                "DEFENSE_OUTSIDE_GATE_WINDOW");
    }

    internal static async Task<(DateTime StartUtc, DateTime EndUtc)?> TryResolveFallbackDefenseWindowAsync(
        AipmsDbContext db, long projectId, long? preferredPeriodId, CancellationToken ct)
    {
        if (preferredPeriodId.HasValue)
        {
            var preferredEval = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.Id == preferredPeriodId.Value
                    && p.PeriodType == "EVALUATION"
                    && p.Status != "CANCELLED"
                    && p.EndAt > p.StartAt)
                .Select(p => new { p.StartAt, p.EndAt })
                .SingleOrDefaultAsync(ct);
            if (preferredEval is not null)
                return (AsUtc(preferredEval.StartAt), AsUtc(preferredEval.EndAt));
        }

        var semesterId = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => (long?)p.Team.AcademicSemesterId)
            .SingleOrDefaultAsync(ct);
        if (semesterId.HasValue)
        {
            var evalPeriod = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.AcademicSemesterId == semesterId.Value
                    && p.PeriodType == "EVALUATION"
                    && p.Status != "CANCELLED"
                    && p.EndAt > p.StartAt)
                .OrderByDescending(p => p.EnableDefenseRoomScheduling)
                .ThenByDescending(p => p.Status == "ACTIVE")
                .ThenByDescending(p => p.Id)
                .Select(p => new { p.StartAt, p.EndAt })
                .FirstOrDefaultAsync(ct);
            if (evalPeriod is not null)
                return (AsUtc(evalPeriod.StartAt), AsUtc(evalPeriod.EndAt));
        }

        if (preferredPeriodId.HasValue)
        {
            var preferred = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.Id == preferredPeriodId.Value
                    && p.Status != "CANCELLED"
                    && p.EndAt > p.StartAt)
                .Select(p => new { p.StartAt, p.EndAt })
                .SingleOrDefaultAsync(ct);
            if (preferred is not null)
                return (AsUtc(preferred.StartAt), AsUtc(preferred.EndAt));
        }

        var snapshotPeriodId = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Id)
            .Select(s => (long?)s.ProjectPeriodId)
            .FirstOrDefaultAsync(ct);
        if (snapshotPeriodId.HasValue && snapshotPeriodId != preferredPeriodId)
        {
            var snapshotPeriod = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.Id == snapshotPeriodId.Value
                    && p.Status != "CANCELLED"
                    && p.EndAt > p.StartAt)
                .Select(p => new { p.StartAt, p.EndAt })
                .SingleOrDefaultAsync(ct);
            if (snapshotPeriod is not null)
                return (AsUtc(snapshotPeriod.StartAt), AsUtc(snapshotPeriod.EndAt));
        }

        return null;
    }
}
