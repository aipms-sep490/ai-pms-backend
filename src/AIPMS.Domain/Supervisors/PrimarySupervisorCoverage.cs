using System.Collections.Generic;
using System.Linq;

namespace AIPMS.Domain.Supervisors;

public sealed record RequiredMajorRef(long MajorId, long DepartmentId, string Code, string Name);

public static class PrimarySupervisorCoverage
{
    /// <summary>
    /// Resolves which required project major(s) are already covered by the active PRIMARY supervisor
    /// so an interdisciplinary team does not need to invite a redundant DISCIPLINE_MENTOR for the
    /// primary supervisor's own discipline (for example: an IT primary supervisor + a Marketing mentor).
    /// </summary>
    public static IReadOnlySet<long> ResolveCoveredMajorIds(
        long? primaryUserMajorId,
        long? primaryUserDepartmentId,
        IReadOnlyCollection<string>? primaryExpertiseNames,
        IReadOnlyCollection<RequiredMajorRef> requiredMajors)
    {
        var covered = new HashSet<long>();
        if (requiredMajors.Count == 0)
            return covered;

        // 1. Direct major match on the primary supervisor's user profile.
        if (primaryUserMajorId.HasValue && requiredMajors.Any(m => m.MajorId == primaryUserMajorId.Value))
        {
            covered.Add(primaryUserMajorId.Value);
            return covered;
        }

        if (!primaryUserDepartmentId.HasValue)
            return covered;

        var sameDeptMajors = requiredMajors
            .Where(m => m.DepartmentId == primaryUserDepartmentId.Value)
            .ToList();

        // 2. Unique required major in the primary supervisor's department (standard IT x MKT case
        //    even when the lecturer's User.MajorId is not populated).
        if (sameDeptMajors.Count == 1)
        {
            covered.Add(sameDeptMajors[0].MajorId);
            return covered;
        }

        // 3. Multiple required majors within the same department: match explicitly via expertise tags.
        if (sameDeptMajors.Count > 1 && primaryExpertiseNames is { Count: > 0 })
        {
            foreach (var major in sameDeptMajors)
            {
                if (primaryExpertiseNames.Any(exp => MatchesMajor(exp, major.Code, major.Name)))
                    covered.Add(major.MajorId);
            }
        }

        return covered;
    }

    private static bool MatchesMajor(string expertise, string code, string name)
    {
        var norm = expertise.Trim().ToUpperInvariant();
        return norm == code.Trim().ToUpperInvariant() || norm == name.Trim().ToUpperInvariant();
    }
}
