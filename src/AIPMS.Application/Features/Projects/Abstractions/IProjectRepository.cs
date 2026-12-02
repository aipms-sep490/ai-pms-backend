using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Projects.DTOs;

namespace AIPMS.Application.Features.Projects.Abstractions;

public interface IProjectRepository
{
    Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct);
    Task<ProjectAcademicReviewDto> GetAcademicReviewAsync(long projectId, CancellationToken ct);
    Task<ProjectAcademicReviewDto> RecordDepartmentDecisionAsync(long projectId, long actorId,
        DepartmentDecisionRequest request, CancellationToken ct);
    Task<PagedResult<ProjectSummaryDto>> GetVisibleProjectsAsync(long userId, string? status, long? teamId,
        long? semesterId, long? majorId, string? tag, string? search, int page, int pageSize, CancellationToken ct);

    Task<ProjectDto?> GetByIdAsync(long id, CancellationToken cancellationToken);
    
    Task<PagedResult<ProjectSummaryDto>> GetProjectsAsync(
        string? status,
        long? teamId,
        long? semesterId,
        long? majorId,
        string? tag,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<PagedResult<ProjectSummaryDto>> GetReviewQueueAsync(
        long? departmentId,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<bool> HasActiveProjectAsync(long teamId, CancellationToken cancellationToken);

    Task<long?> GetActiveRegistrationSemesterIdAsync(long userId, DateTime currentUtc, CancellationToken cancellationToken);

    Task<long?> GetUserActiveTeamIdAsync(long userId, long semesterId, CancellationToken cancellationToken);

    Task<bool> IsTeamLeaderAsync(long teamId, long userId, CancellationToken cancellationToken);

    Task<ProjectDto> CreateDraftAsync(
        long teamId,
        long userId,
        string title,
        string? description,
        string? objectives,
        string? problemStatement,
        string? expectedOutput,
        IReadOnlyList<long> majorIds,
        string domain,
        IReadOnlyList<string> technologies,
        IReadOnlyList<string> keywords,
        CancellationToken cancellationToken,
        long? topicId = null,
        string? integrationDeliverableSummary = null,
        string? mktAttributionLimits = null);

    Task<ProjectDto> UpdateDraftAsync(
        long projectId,
        string concurrencyToken,
        string title,
        string? description,
        string? objectives,
        string? problemStatement,
        string? expectedOutput,
        IReadOnlyList<long> majorIds,
        string domain,
        IReadOnlyList<string> technologies,
        IReadOnlyList<string> keywords,
        CancellationToken cancellationToken,
        string? integrationDeliverableSummary = null,
        string? mktAttributionLimits = null);

    Task LockProjectAndTopicAsync(
        long projectId,
        long topicId,
        CancellationToken cancellationToken);

    Task<ProjectDto> SelectTopicAsync(
        long projectId,
        long topicId,
        string concurrencyToken,
        CancellationToken cancellationToken);

    Task<ProjectDto> DeselectTopicAsync(
        long projectId,
        CancellationToken cancellationToken) => throw new NotImplementedException();

    Task<int> CountNonRejectedTopicSelectionsAsync(
        long topicId,
        long? excludeProjectId,
        CancellationToken cancellationToken) => Task.FromResult(0);

    Task LockTopicAsync(
        long topicId,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task<ProjectDto> UpdateStatusAsync(
        long projectId,
        string concurrencyToken,
        string oldStatus,
        string newStatus,
        long actorUserId,
        string? reason,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProjectStatusHistoryDto>> GetStatusHistoryAsync(
        long projectId,
        CancellationToken cancellationToken);

    Task<bool> IsSemesterRegistrationOpenAsync(
        long semesterId,
        DateTime currentUtc,
        CancellationToken cancellationToken);

    Task<bool> IsSemesterResubmissionAllowedAsync(
        long projectId,
        long semesterId,
        DateTime currentUtc,
        CancellationToken cancellationToken) =>
        IsSemesterRegistrationOpenAsync(semesterId, currentUtc, cancellationToken);

    Task<long?> GetSemesterIdByTeamIdAsync(
        long teamId,
        CancellationToken cancellationToken);

    Task<bool> ValidateMajorsExistAsync(
        IEnumerable<long> majorIds,
        CancellationToken cancellationToken);

    Task<bool> ProjectBelongsToTeamAsync(
        long projectId,
        long teamId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<long>> GetProjectMajorDepartmentIdsAsync(
        long projectId,
        CancellationToken cancellationToken);

    Task<bool> CanUserViewProjectAsync(
        long projectId,
        long userId,
        bool isAdmin,
        long? staffScopeDepartmentId,
        CancellationToken cancellationToken);

    Task<ProjectProgressSummaryDto> GetProjectProgressSummaryAsync(
        long projectId,
        CancellationToken cancellationToken);

    Task<ProjectTimelineDataDto> GetTimelineDataAsync(
        long projectId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<(long ProjectId, string Status)>> GetTeamProjectStatusesAsync(
        long teamId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<long>?> GetAuthoritativeDepartmentIdsForTeamAsync(
        long teamId,
        CancellationToken cancellationToken);

    Task<ProjectSupervisorConfirmation> GetSupervisorConfirmationAsync(
        long projectId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ProjectSupervisorConfirmation(true, false, Array.Empty<long>()));

    Task<AIPMS.Application.Features.Topics.DTOs.TopicSimilarityResultDto> CheckProposalSimilarityAsync(
        long teamId,
        string title,
        IReadOnlyList<string> keywords,
        string domain,
        long? excludeProjectId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new AIPMS.Application.Features.Topics.DTOs.TopicSimilarityResultDto(
            null, Array.Empty<AIPMS.Application.Features.Topics.DTOs.SimilarTopicMatchDto>()));

    Task<bool> HasOpenAppealsAsync(long projectId, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<long?> GetLeadDepartmentIdAsync(long projectId, CancellationToken cancellationToken) =>
        Task.FromResult<long?>(null);

    Task<IReadOnlyList<AIPMS.Domain.Exceptions.BlockingRequirement>> GetArchiveBlockersAsync(
        long projectId,
        DateTime utcNow,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AIPMS.Domain.Exceptions.BlockingRequirement>>([]);

    Task<ProjectArchiveDossierDto?> GetArchiveDossierAsync(
        long projectId,
        long actorUserId,
        bool isAdmin,
        long? staffDepartmentId,
        bool isLeadStaff,
        CancellationToken cancellationToken) =>
        Task.FromResult<ProjectArchiveDossierDto?>(null);

    Task<bool> IsWorkingAgreementReadyForActivationAsync(long projectId, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    Task<string> ConsolidateRevisionNotesAsync(long projectId, string leadReason, CancellationToken cancellationToken) =>
        Task.FromResult(leadReason);

    Task<ProjectDto> LeadOverrideApproveAsync(
        long projectId,
        long actorUserId,
        string concurrencyToken,
        string reason,
        CancellationToken cancellationToken) =>
        throw new NotImplementedException();

    Task NotifyProposalSubmittedAsync(long projectId, long actorUserId, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed record ProjectSupervisorConfirmation(
    bool HasConfirmedPrimarySupervisor,
    bool IsInterdisciplinary,
    IReadOnlyList<long> MissingMentorMajorIds);

