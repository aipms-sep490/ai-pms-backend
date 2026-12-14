using System;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.ActionItems.DTOs;

namespace AIPMS.Application.Features.ActionItems.Abstractions;

public interface IProjectActionItemRepository
{
    Task<ProjectActionItemDto?> GetByIdAsync(long id, CancellationToken cancellationToken = default);

    Task<PagedResult<ProjectActionItemDto>> ListAsync(
        long projectId,
        string? sourceType,
        long? meetingId,
        long? progressReportId,
        string? status,
        long? ownerId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    Task<ProjectActionItemDto> CreateAsync(
        long projectId,
        string sourceType,
        long? meetingId,
        long? progressReportId,
        string title,
        string? description,
        long? ownerId,
        long? taskId,
        long? milestoneId,
        DateTime? dueAt,
        long createdBy,
        DateTime now,
        Func<ProjectActionItemDto, Task>? onCreated = null,
        CancellationToken cancellationToken = default);

    Task<ProjectActionItemDto> UpdateDetailsAsync(
        long id,
        string title,
        string? description,
        long? ownerId,
        long? taskId,
        long? milestoneId,
        DateTime? dueAt,
        Guid? expectedToken,
        DateTime now,
        Func<ProjectActionItemDto, Task>? onUpdated = null,
        CancellationToken cancellationToken = default);

    Task<ProjectActionItemDto> UpdateStatusAsync(
        long id,
        string newStatus,
        Guid? expectedToken,
        DateTime now,
        Func<ProjectActionItemDto, Task>? onUpdated = null,
        CancellationToken cancellationToken = default);

    Task<bool> IsMeetingInProjectAsync(long meetingId, long projectId, CancellationToken cancellationToken = default);

    Task<bool> IsMeetingCancelledAsync(long meetingId, CancellationToken cancellationToken = default);

    Task<bool> IsProgressReportInProjectAsync(long reportId, long projectId, CancellationToken cancellationToken = default);

    Task<bool> IsTaskInProjectAsync(long taskId, long projectId, CancellationToken cancellationToken = default);

    Task<bool> IsMilestoneInProjectAsync(long milestoneId, long projectId, CancellationToken cancellationToken = default);

    Task<bool> IsEligibleOwnerAsync(long projectId, long userId, CancellationToken cancellationToken = default);

    Task<bool> IsMeetingParticipantAsync(long meetingId, long userId, CancellationToken cancellationToken = default);

    Task<bool> IsMeetingCreatorAsync(long meetingId, long userId, CancellationToken cancellationToken = default);

    Task<bool> IsProjectLeaderAsync(long projectId, long userId, CancellationToken cancellationToken = default);

    Task<bool> IsAssignedSupervisorAsync(long projectId, long userId, CancellationToken cancellationToken = default);

    Task<bool> IsTaskBelongsToMilestoneAsync(long taskId, long milestoneId, CancellationToken cancellationToken = default);

    Task<bool> IsActiveTeamMemberAsync(long projectId, long userId, CancellationToken cancellationToken = default);

    Task<bool> HasAdminRoleInDbAsync(long userId, CancellationToken cancellationToken = default);

    Task<bool> IsLeadDepartmentStaffAsync(long projectId, long userId, CancellationToken cancellationToken = default);

    Task<ProjectActionItemDto> CreateWithV53SourceAsync(
        long projectId,
        string sourceType,
        long? meetingId,
        long? progressReportId,
        long? documentAnnotationId,
        long? broadcastTargetId,
        string title,
        string? description,
        long? ownerId,
        long? taskId,
        long? milestoneId,
        DateTime? dueAt,
        long createdBy,
        DateTime now,
        Func<ProjectActionItemDto, Task>? onCreated = null,
        CancellationToken cancellationToken = default) =>
        CreateAsync(projectId, sourceType, meetingId, progressReportId, title, description, ownerId, taskId, milestoneId, dueAt, createdBy, now, onCreated, cancellationToken);

    Task<bool> IsDocumentAnnotationInProjectAsync(long annotationId, long projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<bool> IsBroadcastTargetInProjectAsync(long targetId, long projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
