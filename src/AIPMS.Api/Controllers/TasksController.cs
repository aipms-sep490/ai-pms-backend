using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.Projects.Queries;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.Tasks.DTOs;
using AIPMS.Application.Features.Tasks.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/tasks")]
public sealed class TasksController(ISender sender) : ControllerBase
{
    [HttpGet("~/api/v1/projects/{projectId:long}/task-board/summary")]
    [ProducesResponseType<IReadOnlyList<TaskBoardStatusCount>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<TaskBoardStatusCount>>> BoardSummary(
        long projectId, [FromQuery] long? milestoneId, [FromQuery] long? sprintId, CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetTaskBoardSummaryQuery(projectId, milestoneId, sprintId), cancellationToken));
    [HttpGet("{id}")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskDto>> GetById(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetTaskByIdQuery(id), cancellationToken));

    [HttpGet("project/{projectId}")]
    [ProducesResponseType<PagedResult<TaskDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<TaskDto>>> GetByProject(
        long projectId,
        [FromQuery] long? milestoneId,
        [FromQuery] string? status,
        [FromQuery] string? priority,
        [FromQuery] long? assigneeUserId,
        [FromQuery] string? search,
        [FromQuery] DateTime? dueFrom,
        [FromQuery] DateTime? dueTo,
        [FromQuery] bool? isOverdue,
        [FromQuery] bool? isBlocked,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] long? majorId = null,
        [FromQuery] string? disciplineRole = null,
        [FromQuery] long? sprintId = null,
        CancellationToken cancellationToken = default)
    {
        var query = new GetTasksQuery(
            projectId,
            milestoneId,
            status,
            priority,
            assigneeUserId,
            search,
            dueFrom,
            dueTo,
            isOverdue,
            isBlocked,
            page,
            pageSize,
            majorId, disciplineRole, sprintId);

        return Ok(await sender.Send(query, cancellationToken));
    }

    [HttpPost]
    [ProducesResponseType<TaskDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TaskDto>> Create(
        [FromBody] CreateTaskCommand command,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(command, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = result.Id }, result);
    }

    [HttpPut("{id}")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskDto>> Update(
        long id,
        [FromBody] UpdateTaskCommand request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateTaskCommand(
            id,
            request.MilestoneId,
            request.ParentTaskId,
            request.Title,
            request.Description,
            request.Priority,
            request.StartAt,
            request.DueAt, request.ConcurrencyToken);

        return Ok(await sender.Send(command, cancellationToken));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(
        long id,
        [FromQuery] string? concurrencyToken,
        CancellationToken cancellationToken)
    {
        await sender.Send(new DeleteTaskCommand(id, concurrencyToken), cancellationToken);
        return NoContent();
    }

    [HttpPost("{id:long}/restore")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TaskDto>> Restore(long id, CancellationToken cancellationToken) =>
        Ok(await sender.Send(new RestoreTaskCommand(id), cancellationToken));

    [HttpPost("{id}/assignees")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TaskDto>> SetAssignees(
        long id,
        [FromBody] IReadOnlyList<long> assigneeUserIds,
        [FromQuery] string? concurrencyToken,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new SetTaskAssigneesCommand(id, assigneeUserIds, concurrencyToken), cancellationToken));

    [HttpPost("dependency")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TaskDto>> AddDependency(
        [FromBody] AddTaskDependencyCommand command,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(command, cancellationToken));

    [HttpDelete("{id}/dependency/{dependsOnTaskId}")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskDto>> RemoveDependency(
        long id,
        long dependsOnTaskId,
        [FromQuery] string? concurrencyToken,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new RemoveTaskDependencyCommand(id, dependsOnTaskId, concurrencyToken), cancellationToken));

    [HttpPut("{id}/status")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TaskDto>> UpdateStatus(
        long id,
        [FromBody] UpdateTaskStatusRequest request,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new UpdateTaskStatusCommand(id, request.NewStatus, request.Reason, request.ConcurrencyToken), cancellationToken));

    [HttpGet("{id}/history")]
    [ProducesResponseType<IReadOnlyList<TaskStatusHistoryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<TaskStatusHistoryDto>>> GetHistory(
        long id,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetTaskStatusHistoryQuery(id), cancellationToken));

    [HttpGet("{id:long}/criteria")]
    [ProducesResponseType<TaskCriteriaListDto>(StatusCodes.Status200OK)]
    public Task<TaskCriteriaListDto> GetCriteria(long id, [FromServices] AIPMS.Application.Features.Tasks.Abstractions.ITaskCriteriaService criteria, CancellationToken ct) =>
        criteria.ListAsync(id, ct);

    [HttpPut("{id:long}/criteria")]
    [ProducesResponseType<TaskCriteriaListDto>(StatusCodes.Status200OK)]
    public Task<TaskCriteriaListDto> ReplaceCriteria(long id, [FromBody] ReplaceTaskCriteriaRequest request,
        [FromServices] AIPMS.Application.Features.Tasks.Abstractions.ITaskCriteriaService criteria, CancellationToken ct) =>
        criteria.ReplaceAsync(id, request, ct);

    [HttpPatch("{id:long}/criteria/{criterionId:long}")]
    [ProducesResponseType<TaskCriteriaListDto>(StatusCodes.Status200OK)]
    public Task<TaskCriteriaListDto> ToggleCriterion(long id, long criterionId, [FromBody] ToggleTaskCriterionRequest request,
        [FromServices] AIPMS.Application.Features.Tasks.Abstractions.ITaskCriteriaService criteria, CancellationToken ct) =>
        criteria.ToggleAsync(id, criterionId, request, ct);

    [HttpGet("{id:long}/dependency-impacts")]
    [ProducesResponseType<TaskDependencyImpactsDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TaskDependencyImpactsDto>> GetDependencyImpacts(long id, CancellationToken ct) =>
        Ok(await sender.Send(new GetTaskDependencyImpactsQuery(id), ct));

    [HttpPost("{id:long}/dependency-impacts/{impactId:long}/resolve")]
    [ProducesResponseType<TaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TaskDto>> ResolveDependencyImpact(long id, long impactId,
        [FromBody] ResolveTaskDependencyImpactRequest request, CancellationToken ct) =>
        Ok(await sender.Send(new ResolveTaskDependencyImpactCommand(id, impactId, request.Decision, request.Reason, request.ConcurrencyToken), ct));

    [HttpGet("project/{projectId}/overdue-blocked")]
    [ProducesResponseType<OverdueBlockedTasksDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<OverdueBlockedTasksDto>> GetOverdueBlocked(
        long projectId,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetOverdueBlockedTasksQuery(projectId), cancellationToken));

    [HttpGet("project/{projectId}/timeline")]
    [ProducesResponseType<ProjectTimelineDataDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectTimelineDataDto>> GetTimeline(
        long projectId,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetTimelineDataQuery(projectId), cancellationToken));

    [HttpGet("project/{projectId}/progress-summary")]
    [ProducesResponseType<ProjectProgressSummaryDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ProjectProgressSummaryDto>> GetProgressSummary(
        long projectId,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(new GetProjectProgressSummaryQuery(projectId), cancellationToken));
}

public sealed record UpdateTaskStatusRequest(string NewStatus, string? Reason, string? ConcurrencyToken = null);
public sealed record ResolveTaskDependencyImpactRequest(string Decision, string Reason, string? ConcurrencyToken = null);
