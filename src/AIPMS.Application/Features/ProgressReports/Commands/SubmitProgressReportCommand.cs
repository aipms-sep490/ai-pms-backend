using AIPMS.Application.Abstractions.Projects;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ProgressReports.Abstractions;
using AIPMS.Application.Features.ProgressReports.DTOs;
using MediatR;

namespace AIPMS.Application.Features.ProgressReports.Commands;

public sealed record SubmitProgressReportCommand(long Id, string? ConcurrencyToken = null) : IRequest<ProgressReportDto>, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.ProgressReport, Id, ConcurrencyToken)];
}

public sealed class SubmitProgressReportCommandHandler(
    IProgressReportRepository repository,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail audit,
    TimeProvider? clock = null,
    IPublisher? publisher = null,
    IProgressReportEvidenceService? evidenceService = null) : IRequestHandler<SubmitProgressReportCommand, ProgressReportDto>
{
    public async Task<ProgressReportDto> Handle(SubmitProgressReportCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        var projectId = await repository.GetProjectIdAsync(command.Id, cancellationToken)
            ?? throw new NotFoundException("ProgressReport", command.Id);

        await executionGuard.MustBeActiveAsync(projectId, cancellationToken);

        if (!await projectAccess.CanAccessAsync(actorId, projectId, cancellationToken))
            throw new ForbiddenException("You cannot access this project's progress reports.");

        if (!currentUser.Roles.Contains(AppRoles.Admin) && !await repository.IsTeamLeaderAsync(projectId, actorId, cancellationToken))
            throw new ForbiddenException("Only the team leader can submit progress reports.");

        var status = await repository.GetStatusAsync(command.Id, cancellationToken);
        if (status != "DRAFT")
            throw new ConflictException("Progress report is already submitted.", WorkflowErrorCodes.ReportAlreadySubmitted);

        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var result = await repository.SubmitAsync(
            command.Id,
            actorId,
            now,
            async submitted =>
            {
                await audit.RecordAsync(new AuditEntry(
                    actorId,
                    "PROGRESS_REPORT_SUBMITTED",
                    "PROGRESS_REPORT",
                    submitted.Id,
                    new Dictionary<string, object?>
                    {
                        ["projectId"] = projectId,
                        ["submittedAt"] = submitted.SubmittedAt?.ToString("o"),
                        ["isLate"] = submitted.IsLate
                    }), cancellationToken);

                if (publisher != null)
                {
                    await publisher.Publish(new AIPMS.Application.Features.Notifications.Events.WorkflowNotificationEvent(
                        AIPMS.Application.Features.Notifications.Events.WorkflowNotificationKind.ProgressReportSubmitted,
                        submitted.Id,
                        actorId,
                        now), cancellationToken);
                }
            },
            cancellationToken);

        if (evidenceService is not null)
        {
            var addedFiles = await evidenceService.AutoAttachPeriodMeetingMinutesOnSubmitAsync(command.Id, actorId, cancellationToken);
            if (addedFiles > 0)
            {
                result = result with { AttachmentCount = result.AttachmentCount + addedFiles };
            }
        }

        return result;
    }
}
