using System;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.ProgressReports.DTOs;

namespace AIPMS.Application.Features.ProgressReports.Abstractions;

public interface IProgressReportRepository
{
    Task<ProgressReportDto?> GetByIdAsync(long id, CancellationToken cancellationToken);

    Task<ProgressReportDetailDto?> GetDetailByIdAsync(long id, CancellationToken cancellationToken);

    Task<PagedResult<ProgressReportDto>> GetReportsAsync(
        long projectId,
        string? reportType,
        string? status,
        DateOnly? from,
        DateOnly? to,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<PagedResult<ProgressReportDto>> GetReportsAsync(
        long projectId,
        string? reportType,
        string? status,
        DateOnly? from,
        DateOnly? to,
        int page,
        int pageSize,
        bool includeDrafts,
        CancellationToken cancellationToken) =>
        GetReportsAsync(projectId, reportType, status, from, to, page, pageSize, cancellationToken);

    Task<bool> ExistsForPeriodAsync(
        long projectId,
        string reportType,
        DateOnly periodStart,
        DateOnly periodEnd,
        long? excludeId,
        CancellationToken cancellationToken);

    Task<bool> ExistsForPeriodIdAsync(
        long periodId,
        long? excludeId = null,
        CancellationToken cancellationToken = default);

    Task<ProgressReportDto> CreateAsync(
        long projectId,
        long submittedBy,
        string reportType,
        DateOnly periodStart,
        DateOnly periodEnd,
        string summary,
        string? completedWork,
        string? plannedWork,
        string? issuesAndRisks,
        DateTime now,
        CancellationToken cancellationToken);

    Task<ProgressReportDto> CreateAsync(
        long projectId,
        long submittedBy,
        string reportType,
        DateOnly periodStart,
        DateOnly periodEnd,
        string summary,
        string? completedWork,
        string? plannedWork,
        string? issuesAndRisks,
        DateTime now,
        long? progressReportPeriodId,
        string? inProgressWork,
        string? blockers,
        string? risks,
        string? nextActions,
        Func<ProgressReportDto, Task>? onCreated,
        CancellationToken cancellationToken = default);

    Task<ProgressReportDto> UpdateAsync(
        long id,
        string summary,
        string? completedWork,
        string? plannedWork,
        string? issuesAndRisks,
        DateTime now,
        CancellationToken cancellationToken);

    Task<ProgressReportDto> UpdateAsync(
        long id,
        string summary,
        string? completedWork,
        string? plannedWork,
        string? issuesAndRisks,
        DateTime now,
        long? progressReportPeriodId,
        string? inProgressWork,
        string? blockers,
        string? risks,
        string? nextActions,
        Func<ProgressReportDto, Task>? onUpdated,
        CancellationToken cancellationToken = default);

    Task<ProgressReportDto> SubmitAsync(
        long id,
        long actorId,
        DateTime now,
        CancellationToken cancellationToken);

    Task<ProgressReportDto> SubmitAsync(
        long id,
        long actorId,
        DateTime now,
        Func<ProgressReportDto, Task>? onSubmitted,
        CancellationToken cancellationToken = default);

    Task<ProgressReportFeedbackDto> AddFeedbackAsync(
        long reportId,
        long supervisorAssignmentId,
        string feedbackText,
        DateTime now,
        CancellationToken cancellationToken);

    Task<ProgressReportFeedbackDto> AddFeedbackAsync(
        long reportId,
        long supervisorAssignmentId,
        string feedbackText,
        DateTime now,
        Func<ProgressReportFeedbackDto, Task>? onAdded,
        CancellationToken cancellationToken = default);

    Task<long?> GetProjectIdAsync(long reportId, CancellationToken cancellationToken);

    Task<string?> GetStatusAsync(long reportId, CancellationToken cancellationToken);

    Task<bool> ProjectExistsAsync(long projectId, CancellationToken cancellationToken);

    Task<bool> IsTeamLeaderAsync(long projectId, long userId, CancellationToken cancellationToken);

    Task<bool> IsActiveTeamMemberAsync(long projectId, long userId, CancellationToken cancellationToken);

    Task<long?> GetActiveSupervisorAssignmentIdAsync(long projectId, long supervisorUserId, CancellationToken cancellationToken);

    Task<ProgressReportPrefillDto> GetPrefillDataAsync(
        long projectId,
        long? progressReportPeriodId,
        DateOnly periodStart,
        DateOnly periodEnd,
        string reportType,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ProgressReportPrefillDto(
            progressReportPeriodId,
            reportType,
            periodStart,
            periodEnd,
            new ProgressReportSuggestedContentDto(null, null, null, null, null, null),
            Array.Empty<ProgressReportPrefillEvidenceDto>(),
            true));
}
