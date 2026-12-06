using AIPMS.Application.Abstractions.Projects;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Meetings.Abstractions;
using AIPMS.Application.Features.Meetings.DTOs;
using MediatR;

namespace AIPMS.Application.Features.Meetings.Commands;

public sealed record UpdateMeetingNotesCommand(
    long Id,
    UpdateMeetingNotesRequest Request, string? ConcurrencyToken = null) : IRequest<MeetingDto>, IExecutionMutation
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ExecutionWrite> Writes => [new(ExecutionResource.Meeting, Id, ConcurrencyToken ?? Request.ConcurrencyToken)];
}

public sealed class UpdateMeetingNotesCommandHandler(
    IMeetingRepository repository,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    ICurrentUser currentUser,
    IAuditTrail audit,
    TimeProvider clock) : IRequestHandler<UpdateMeetingNotesCommand, MeetingDto>
{
    public async Task<MeetingDto> Handle(UpdateMeetingNotesCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        var projectId = await repository.GetProjectIdAsync(command.Id, cancellationToken)
            ?? throw new NotFoundException("Meeting", command.Id);

        await executionGuard.MustBeActiveAsync(projectId, cancellationToken);

        if (!await projectAccess.CanAccessAsync(actorId, projectId, cancellationToken)
            && !await repository.CanAccessMeetingAsGateReviewerAsync(command.Id, projectId, actorId, cancellationToken))
            throw new ForbiddenException("You cannot access this project's meetings.");

        if (!currentUser.Roles.Contains(AppRoles.Admin) && !await repository.CanManageMeetingAsync(command.Id, actorId, cancellationToken))
            throw new ForbiddenException("Only the meeting organizer, team leader, or assigned supervisor can update meeting notes.");

        var status = await repository.GetStatusAsync(command.Id, cancellationToken);
        if (status == "CANCELLED")
            throw new ConflictException("Cancelled meetings cannot be modified.");

        var now = clock.GetUtcNow().UtcDateTime;
        var result = await repository.UpdateNotesAsync(
            command.Id,
            command.Request.MeetingNotes,
            command.Request.Attendances,
            now,
            command.Request.Minutes,
            command.Request.Decisions,
            command.Request.Blockers,
            async updated =>
            {
                await audit.RecordAsync(new AuditEntry(
                    actorId,
                    "MEETING_NOTES_UPDATED",
                    "MEETING",
                    updated.Id,
                    new Dictionary<string, object?>
                    {
                        ["projectId"] = projectId,
                        ["status"] = updated.Status
                    }), cancellationToken);
            },
            cancellationToken);

        return result;
    }
}
