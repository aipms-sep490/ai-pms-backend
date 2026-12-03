using AIPMS.Application.Abstractions.Projects;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Milestones.Abstractions;
using MediatR;

namespace AIPMS.Application.Features.Milestones.Commands;

public sealed record DeleteMilestoneCommand(long Id, string? ConcurrencyToken = null) : IRequest, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.Milestone, Id, ConcurrencyToken)];
}

public sealed class DeleteMilestoneCommandHandler(
    IMilestoneRepository repository,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail auditTrail)
    : IRequestHandler<DeleteMilestoneCommand>
{
    public async Task Handle(
        DeleteMilestoneCommand request,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
        {
            throw new UnauthorizedException();
        }

        var actorUserId = currentUser.UserId.Value;

        // Retrieve existing milestone
        var milestone = await repository.GetByIdAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException("Milestone", request.Id);

        // Verify project is ACTIVE (strict guard)
        await executionGuard.MustBeActiveForMilestoneAsync(request.Id, cancellationToken);

        // Verify user is authorized: Primary Supervisor or Lead Department Staff (Student Leaders manage tasks only)
        if (!await repository.CanManageMilestonesAsync(milestone.ProjectId, actorUserId, cancellationToken))
        {
            throw new ForbiddenException("Các mốc đồ án đã được Bộ môn / Giảng viên hướng dẫn thiết lập. Trưởng nhóm sinh viên không có quyền xóa mốc.");
        }

        // Safe Deletion Policy: Reject if tasks exist
        if (await repository.HasTasksAsync(request.Id, cancellationToken))
        {
            throw new ConflictException("Milestone cannot be deleted because it contains tasks. Cancel the milestone instead.");
        }

        await repository.DeleteAsync(request.Id, cancellationToken);

        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "MILESTONE_DELETED",
                "MILESTONE",
                request.Id,
                new Dictionary<string, object?>
                {
                    ["projectId"] = milestone.ProjectId,
                    ["title"] = milestone.Title
                }),
            cancellationToken);
    }
}
