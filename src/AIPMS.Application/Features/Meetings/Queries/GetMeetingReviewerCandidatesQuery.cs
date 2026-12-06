using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Meetings.Abstractions;
using MediatR;

namespace AIPMS.Application.Features.Meetings.Queries;

public sealed record MeetingReviewerCandidateDto(long UserId, string FullName, string Role);

public sealed record GetMeetingReviewerCandidatesQuery(long ProjectId) : IRequest<IReadOnlyList<MeetingReviewerCandidateDto>>;

public sealed class GetMeetingReviewerCandidatesQueryHandler(
    IMeetingRepository repository,
    IProjectAccessService projectAccess,
    ICurrentUser currentUser) : IRequestHandler<GetMeetingReviewerCandidatesQuery, IReadOnlyList<MeetingReviewerCandidateDto>>
{
    public async Task<IReadOnlyList<MeetingReviewerCandidateDto>> Handle(
        GetMeetingReviewerCandidatesQuery query,
        CancellationToken cancellationToken)
    {
        var actorId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        if (!await repository.ProjectExistsAsync(query.ProjectId, cancellationToken))
            throw new NotFoundException("Project", query.ProjectId);
        if (!await projectAccess.CanAccessAsync(actorId, query.ProjectId, cancellationToken))
            throw new ForbiddenException("You cannot access this project's meetings.");

        return await repository.GetActiveGateReviewerCandidatesAsync(query.ProjectId, cancellationToken);
    }
}
