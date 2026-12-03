using AIPMS.Application.Abstractions.Projects;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Milestones.Abstractions;
using AIPMS.Application.Features.Milestones.DTOs;
using AIPMS.Application.Features.Projects.Abstractions;
using MediatR;

namespace AIPMS.Application.Features.Milestones.Commands;

public sealed record UpdateMilestoneCommand(
    long Id,
    string Title,
    string? Description,
    DateOnly? StartDate,
    DateOnly? DueDate,
    string Status,
    int SortOrder, string? ConcurrencyToken = null) : IRequest<MilestoneDto>, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.Milestone, Id, ConcurrencyToken)];
}

public sealed class UpdateMilestoneCommandHandler(
    IMilestoneRepository repository,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail auditTrail,
    IExecutionWindowService? executionWindowService = null)
    : IRequestHandler<UpdateMilestoneCommand, MilestoneDto>
{
    public async Task<MilestoneDto> Handle(
        UpdateMilestoneCommand request,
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
            throw new ForbiddenException("Các mốc đồ án đã được Bộ môn / Giảng viên hướng dẫn thiết lập. Trưởng nhóm sinh viên không có quyền chỉnh sửa thời gian hoặc trạng thái mốc.");
        }

        if (executionWindowService is not null)
        {
            // Validate milestone dates against execution window
            await executionWindowService.ValidateMilestoneDatesAsync(
                milestone.ProjectId,
                request.StartDate,
                request.DueDate,
                request.Id,
                cancellationToken);

            // Validate impact on child tasks and revalidate dependencies (BUG A4)
            await executionWindowService.ValidateMilestoneDateUpdateImpactAsync(
                request.Id,
                request.StartDate,
                request.DueDate,
                cancellationToken);
        }

        var updatedMilestone = await repository.UpdateAsync(
            request.Id,
            request.Title,
            request.Description,
            request.StartDate,
            request.DueDate,
            request.Status,
            request.SortOrder,
            cancellationToken);

        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "MILESTONE_UPDATED",
                "MILESTONE",
                milestone.Id,
                new Dictionary<string, object?>
                {
                    ["projectId"] = milestone.ProjectId,
                    ["title"] = request.Title,
                    ["status"] = request.Status
                }),
            cancellationToken);

        return updatedMilestone;
    }
}
