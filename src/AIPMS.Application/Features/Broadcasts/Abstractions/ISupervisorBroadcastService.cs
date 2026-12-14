using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.Broadcasts.Abstractions;

public interface ISupervisorBroadcastService
{
    Task<SupervisorBroadcastDto> CreateAsync(CreateSupervisorBroadcastRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<SupervisorBroadcastDto>> ListForLecturerAsync(CancellationToken ct = default);
    Task<SupervisorBroadcastTargetDto> VerifyTargetAsync(long broadcastId, long targetId, VerifyBroadcastTargetRequest request, CancellationToken ct = default);
    Task<SupervisorBroadcastTargetDto> RemindTargetAsync(long broadcastId, long targetId, CancellationToken ct = default);
    Task<IReadOnlyList<ProjectBroadcastItemDto>> ListForProjectAsync(long projectId, CancellationToken ct = default);
    Task<ProjectBroadcastItemDto> AcknowledgeAsync(long projectId, long targetId, AcknowledgeBroadcastRequest? request, CancellationToken ct = default);
    Task<ProjectBroadcastItemDto> RespondAsync(long projectId, long targetId, RespondBroadcastRequest request, CancellationToken ct = default);
}
