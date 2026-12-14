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
using AIPMS.Application.Features.Tasks.Abstractions;
using AIPMS.Application.Features.Tasks.DTOs;
using AIPMS.Application.Features.Tasks.Events;
using AIPMS.Domain.Tasks;
using MediatR;

namespace AIPMS.Application.Features.Tasks.Commands;

public sealed record UpdateTaskStatusCommand(
    long TaskId,
    string NewStatus,
    string? Reason, string? ConcurrencyToken = null) : IRequest<TaskDto>, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.Task, TaskId, ConcurrencyToken)];
}

public sealed class UpdateTaskStatusCommandHandler(
    ITaskRepository repository,
    IMilestoneRepository milestoneRepository,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail auditTrail,
    IPublisher? publisher = null)
    : IRequestHandler<UpdateTaskStatusCommand, TaskDto>
{
    public async Task<TaskDto> Handle(
        UpdateTaskStatusCommand request,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
        {
            throw new UnauthorizedException();
        }

        var actorUserId = currentUser.UserId.Value;

        // Retrieve existing task
        var task = await repository.GetByIdAsync(request.TaskId, cancellationToken)
            ?? throw new NotFoundException("Task", request.TaskId);

        // Verify project is ACTIVE (strict guard)
        await executionGuard.MustBeActiveForTaskAsync(request.TaskId, cancellationToken);

        // Retrieve milestone to get projectId
        var milestone = await milestoneRepository.GetByIdAsync(task.MilestoneId, cancellationToken)
            ?? throw new NotFoundException("Milestone", task.MilestoneId);

        var projectId = milestone.ProjectId;

        // Verify authorization: Student Leader or Assigned Supervisor always allowed;
        // Task Assignee only if they are still an active team member
        var isLeaderOrSupervisor = await repository.IsProjectLeaderOrSupervisorAsync(projectId, actorUserId, cancellationToken);

        if (!isLeaderOrSupervisor)
        {
            var isAssignee = await repository.IsTaskAssigneeAsync(request.TaskId, actorUserId, cancellationToken);
            var isActiveMember = await repository.IsUserActiveTeamMemberAsync(projectId, actorUserId, cancellationToken);

            if (!isAssignee || !isActiveMember)
            {
                throw new ForbiddenException("You are not authorized to update this task's status.");
            }

            if (string.Equals(request.NewStatus, "DONE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.NewStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                throw new ForbiddenException(
                    "Chỉ Trưởng nhóm hoặc Giảng viên hướng dẫn chính mới có quyền xác nhận hoàn thành (DONE) công việc. Vui lòng chuyển sang Chờ nghiệm thu (IN_REVIEW).",
                    WorkflowErrorCodes.TaskApprovalManagerRequired);
            }
        }

        var restoringCompletedTask = task.Status == "CANCELLED" && request.NewStatus != "CANCELLED"
            && (await repository.GetStatusHistoryAsync(request.TaskId, cancellationToken))
                .Any(h => h.OldStatus == "DONE" || h.NewStatus == "DONE");
        if (task.Status == "DONE" && request.NewStatus != "DONE" || restoringCompletedTask)
        {
            if (!isLeaderOrSupervisor)
                throw new ForbiddenException("Chỉ trưởng nhóm hoặc giảng viên hướng dẫn chính có quyền mở lại công việc đã hoàn thành.");
            if (string.IsNullOrWhiteSpace(request.Reason))
                throw new ConflictException("Cần ghi lý do khi mở lại, khôi phục hoặc hủy công việc đã hoàn thành.", WorkflowErrorCodes.TaskReopenReasonRequired);
        }

        if (task.IsCoreGateTask && string.Equals(request.NewStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                "Core gate tasks cannot be cancelled.",
                WorkflowErrorCodes.RestrictedDelete);
        }

        // Validate state machine transition
        if (!TaskStateMachine.CanTransition(task.Status, request.NewStatus))
        {
            throw new ConflictException($"Cannot transition task from status {task.Status} to {request.NewStatus}.");
        }

        if (string.Equals(request.NewStatus, "BLOCKED", StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 15))
        {
            throw new AIPMS.Domain.Exceptions.DomainException(
                "Moving a task to BLOCKED requires a blocker reason of at least 15 characters.",
                "BLOCKER_REASON_TOO_SHORT");
        }

        // FINISH_TO_START is an execution guard, not only an AI advisory edge.
        // Keep the check server-side so direct API calls cannot bypass it.
        if (request.NewStatus is "IN_PROGRESS" or "DONE" or "COMPLETED")
        {
            var blockers = await repository.GetBlockingDependenciesAsync(request.TaskId, cancellationToken);
            if (blockers.Count > 0)
            {
                var details = string.Join(", ", blockers.Select(x => $"#{x.TaskId} {x.Title} ({x.Status})"));
                throw new ConflictException(
                    $"Task is blocked by unfinished predecessor task(s): {details}.",
                    WorkflowErrorCodes.TaskDependencyBlocked);
            }
        }

        await repository.UpdateStatusAsync(
            request.TaskId,
            request.NewStatus,
            request.Reason,
            actorUserId,
            cancellationToken);

        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "TASK_STATUS_UPDATED",
                "TASK",
                request.TaskId,
                new Dictionary<string, object?>
                {
                    ["projectId"] = projectId,
                    ["oldStatus"] = task.Status,
                    ["newStatus"] = request.NewStatus,
                    ["reason"] = request.Reason,
                    ["assigneeUserIds"] = task.Assignees.Select(x => x.UserId).Order().ToArray()
                }),
            cancellationToken);

        if (publisher is not null)
        {
            await publisher.Publish(
                new TaskStatusChangedNotification(request.TaskId, projectId, task.Status, request.NewStatus),
                cancellationToken);
        }

        return (await repository.GetByIdAsync(request.TaskId, cancellationToken))!;
    }
}
