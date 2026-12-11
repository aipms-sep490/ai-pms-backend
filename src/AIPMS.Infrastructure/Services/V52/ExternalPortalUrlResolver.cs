using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AIPMS.Infrastructure.Services.V52;

/// <summary>
/// Resolves FLM / EduNext / FAP URLs strictly within a project's Organization, AcademicSemester,
/// Major, Lead Department, and Participating Department scope (preventing cross-department leaks).
/// </summary>
internal static class ExternalPortalUrlResolver
{
    internal const string DefaultFlmUrl = "https://flm.fpt.edu.vn";
    internal const string DefaultEduNextUrl = "https://fu-edunext.fpt.edu.vn";
    internal const string DefaultFapUrl = "https://fap.fpt.edu.vn";

    internal static async Task<ExternalPortalsDto> ResolveForProjectAsync(
        AipmsDbContext db,
        IConfiguration? config,
        long projectId,
        long? knownLeadDeptId = null,
        CancellationToken ct = default)
    {
        var proj = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                SemesterId = p.Team.AcademicSemesterId,
                OrganizationId = p.Team.AcademicSemester.OrganizationId,
                MajorIds = p.ProjectMajors.Select(pm => pm.MajorId).ToArray(),
                DepartmentIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).ToArray()
            })
            .SingleOrDefaultAsync(ct);

        string Fallback(string key, string hardcoded) =>
            config?[$"ExternalPortals:{key}"] is { Length: > 0 } configured ? configured : hardcoded;

        if (proj is null)
        {
            return new ExternalPortalsDto(
                Fallback("FlmUrl", DefaultFlmUrl),
                Fallback("EduNextUrl", DefaultEduNextUrl),
                Fallback("FapUrl", DefaultFapUrl));
        }

        var leadDeptId = knownLeadDeptId;
        if (!leadDeptId.HasValue)
        {
            try
            {
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
                leadDeptId = scope.LeadDepartmentId;
            }
            catch
            {
                leadDeptId = proj.DepartmentIds.FirstOrDefault();
            }
        }

        var configs = await db.ExternalPortalConfigs.AsNoTracking()
            .Where(c => c.OrganizationId == proj.OrganizationId
                && c.AcademicSemesterId == proj.SemesterId
                && (c.DepartmentId == null || c.DepartmentId == leadDeptId || proj.DepartmentIds.Contains(c.DepartmentId.Value)))
            .OrderByDescending(c => c.UpdatedAt)
            .ToListAsync(ct);

        (string Url, string? Label) Pick(string portalType, string key, string fallback)
        {
            var ofType = configs.Where(c => c.PortalType == portalType).ToArray();
            var match = ofType.FirstOrDefault(c => c.MajorId.HasValue && proj.MajorIds.Contains(c.MajorId.Value))
                ?? ofType.FirstOrDefault(c => c.MajorId == null && leadDeptId.HasValue && c.DepartmentId == leadDeptId)
                ?? ofType.FirstOrDefault(c => c.MajorId == null && c.DepartmentId.HasValue && proj.DepartmentIds.Contains(c.DepartmentId.Value))
                ?? ofType.FirstOrDefault(c => c.MajorId == null && c.DepartmentId == null);
            return match is not null ? (match.Url, match.Label) : (Fallback(key, fallback), null);
        }

        var flm = Pick("FLM", "FlmUrl", DefaultFlmUrl);
        var edunext = Pick("EDUNEXT", "EduNextUrl", DefaultEduNextUrl);
        var fap = Pick("FAP", "FapUrl", DefaultFapUrl);

        return new ExternalPortalsDto(flm.Url, edunext.Url, fap.Url, flm.Label, edunext.Label, fap.Label);
    }
}
