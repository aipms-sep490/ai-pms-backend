using AIPMS.Application.Abstractions.Projects;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Milestones.Abstractions;
using MediatR;

namespace AIPMS.Application.Features.Milestones.Commands;

public sealed record MilestoneReorderItem(long MilestoneId, int SortOrder, string? ConcurrencyToken = null);

public sealed record ReorderMilestonesCommand(
    long ProjectId,
    IReadOnlyList<MilestoneReorderItem> Items) : IRequest, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => Items.Select(i => new ExecutionWrite(ExecutionResource.Milestone, i.MilestoneId, i.ConcurrencyToken)).ToArray();
}

public sealed class ReorderMilestonesCommandHandler(
    IMilestoneRepository repository,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail auditTrail)
    : IRequestHandler<ReorderMilestonesCommand>
{
    public async Task Handle(
        ReorderMilestonesCommand request,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
        {
            throw new UnauthorizedException();
        }

        var actorUserId = currentUser.UserId.Value;

        // Verify project is ACTIVE (strict guard)
        await executionGuard.MustBeActiveAsync(request.ProjectId, cancellationToken);

        // Verify user is authorized: Primary Supervisor or Lead Department Staff (Student Leaders manage tasks only)
        if (!await repository.CanManageMilestonesAsync(request.ProjectId, actorUserId, cancellationToken))
        {
            throw new ForbiddenException("Các mốc đồ án đã được Bộ môn / Giảng viên hướng dẫn thiết lập. Trưởng nhóm sinh viên không có quyền thay đổi thứ tự mốc.");
        }

        // Verify all milestones in request belong to the project
        var projectMilestones = await repository.GetProjectMilestonesAsync(request.ProjectId, cancellationToken);
        var projectMilestoneIds = projectMilestones.Select(static m => m.Id).ToHashSet();

        if (request.Items.Any(i => !projectMilestoneIds.Contains(i.MilestoneId)))
        {
            throw new ConflictException("One or more milestone IDs do not belong to this project.");
        }

        var reorderItems = request.Items.Select(static i => (i.MilestoneId, i.SortOrder)).ToArray();
        await repository.ReorderAsync(reorderItems, cancellationToken);

        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "MILESTONES_REORDERED",
                "PROJECT",
                request.ProjectId,
                new Dictionary<string, object?>
                {
                    ["projectId"] = request.ProjectId,
                    ["milestoneCount"] = request.Items.Count
                }),
            cancellationToken);
    }
}
