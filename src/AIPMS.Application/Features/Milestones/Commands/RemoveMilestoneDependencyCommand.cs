using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Projects;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Milestones.Abstractions;
using AIPMS.Application.Features.Milestones.DTOs;
using MediatR;

namespace AIPMS.Application.Features.Milestones.Commands;

public sealed record RemoveMilestoneDependencyCommand(
    long MilestoneId,
    long DependsOnMilestoneId,
    string? ConcurrencyToken = null) : IRequest<MilestoneDto>, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.Milestone, MilestoneId, ConcurrencyToken)];
}

public sealed class RemoveMilestoneDependencyCommandHandler(
    IMilestoneRepository repository,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail auditTrail)
    : IRequestHandler<RemoveMilestoneDependencyCommand, MilestoneDto>
{
    public async Task<MilestoneDto> Handle(
        RemoveMilestoneDependencyCommand request,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
        {
            throw new UnauthorizedException();
        }

        var actorUserId = currentUser.UserId.Value;

        var milestone = await repository.GetByIdAsync(request.MilestoneId, cancellationToken)
            ?? throw new NotFoundException("Milestone", request.MilestoneId);

        // Verify project is ACTIVE
        await executionGuard.MustBeActiveForMilestoneAsync(request.MilestoneId, cancellationToken);

        var projectId = milestone.ProjectId;

        // Verify authorization: Primary Supervisor or Lead Department Staff (Student Leaders manage tasks only)
        if (!await repository.CanManageMilestonesAsync(projectId, actorUserId, cancellationToken))
        {
            throw new ForbiddenException("Các mốc đồ án đã được Bộ môn / Giảng viên hướng dẫn thiết lập. Trưởng nhóm sinh viên không có quyền thay đổi phụ thuộc mốc.");
        }

        await repository.RemoveDependencyAsync(
            request.MilestoneId,
            request.DependsOnMilestoneId,
            cancellationToken);

        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "MILESTONE_DEPENDENCY_REMOVED",
                "MILESTONE",
                milestone.Id,
                new Dictionary<string, object?>
                {
                    ["projectId"] = projectId,
                    ["milestoneId"] = request.MilestoneId,
                    ["dependsOnMilestoneId"] = request.DependsOnMilestoneId
                }),
            cancellationToken);

        return (await repository.GetByIdAsync(request.MilestoneId, cancellationToken))!;
    }
}
