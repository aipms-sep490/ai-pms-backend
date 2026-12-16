using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Disciplines.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

/// <summary>
/// Resolves effective task disciplines for V5.3 one-click task bridges
/// (Document Annotations, Chat Promotion, Supervisor Broadcasts) so interdisciplinary
/// projects never fail DisciplineValidation when callers omit explicit disciplines.
/// </summary>
internal static class ProjectTaskDisciplineHelper
{
    public static async Task<IReadOnlyList<TaskDisciplineInput>?> ResolveEffectiveDisciplinesAsync(
        AipmsDbContext db,
        long projectId,
        long actorId,
        IReadOnlyList<TaskDisciplineInput>? requested,
        long? preferredMajorId,
        CancellationToken ct)
    {
        if (requested is { Count: > 0 })
            return requested;

        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.TeamId, p.Status })
            .SingleOrDefaultAsync(ct);
        if (project is null)
            return null;

        IReadOnlyList<long> scopeMajors;
        bool interdisciplinary;
        long? frozenActorMajor = null;

        var snapJson = project.Status is not ("DRAFT" or "REVISION_REQUIRED")
            ? await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => s.ProjectId == projectId)
                .OrderByDescending(s => s.Id)
                .Select(s => s.SnapshotJson)
                .FirstOrDefaultAsync(ct)
            : null;

        var evidence = snapJson is null ? null : ProjectAcademicScopeReader.ReadHistoricalEvidence(snapJson);
        if (evidence is not null)
        {
            scopeMajors = evidence.ProjectRequirements is { Count: > 0 }
                ? evidence.ProjectRequirements.Select(x => x.MajorId).Distinct().ToArray()
                : evidence.Scope.Requirements.Select(x => x.MajorId).Distinct().ToArray();
            interdisciplinary = string.Equals(evidence.Scope.ProjectMode, "INTERDISCIPLINARY", StringComparison.OrdinalIgnoreCase);
            frozenActorMajor = evidence.Members?.FirstOrDefault(m => m.UserId == actorId)?.MajorId;
        }
        else
        {
            var explicitMajors = await db.ProjectMajorRequirements.AsNoTracking()
                .Where(x => x.ProjectId == projectId)
                .Select(x => x.MajorId)
                .ToArrayAsync(ct);
            var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
            scopeMajors = explicitMajors.Length > 0 ? explicitMajors : scope.MajorIds;
            interdisciplinary = scope.MajorIds.Count > 1;
        }

        if (!interdisciplinary || scopeMajors.Count == 0)
            return null;

        var actorMajor = frozenActorMajor
            ?? await db.Users.AsNoTracking()
                .Where(u => u.Id == actorId)
                .Select(u => u.MajorId)
                .FirstOrDefaultAsync(ct);

        var isLeader = await db.TeamMembers.AsNoTracking()
            .AnyAsync(m => m.TeamId == project.TeamId && m.UserId == actorId && m.LeftAt == null && m.IsLeader, ct);

        long primaryMajorId;
        if (!isLeader && actorMajor.HasValue && scopeMajors.Contains(actorMajor.Value))
        {
            // Non-leader active team members can only create tasks within their own major scope.
            primaryMajorId = actorMajor.Value;
        }
        else if (preferredMajorId.HasValue && scopeMajors.Contains(preferredMajorId.Value))
        {
            primaryMajorId = preferredMajorId.Value;
        }
        else if (actorMajor.HasValue && scopeMajors.Contains(actorMajor.Value))
        {
            primaryMajorId = actorMajor.Value;
        }
        else
        {
            primaryMajorId = scopeMajors[0];
        }

        return [new TaskDisciplineInput(primaryMajorId, "PRIMARY")];
    }
}
