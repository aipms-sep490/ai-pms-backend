using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Chat;
using AIPMS.Application.Features.Chat.Abstractions;
using AIPMS.Application.Features.Tasks.Events;
using AIPMS.Infrastructure.Persistence.Generated;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Chat;

/// <summary>
/// Synchronizes Task status transitions to Chat Live Cards in realtime via SignalR MessageLinksChanged.
/// Uses filtered index ix_cml_task_lookup for sub-millisecond lookup.
/// </summary>
internal sealed class TaskStatusChangedChatSyncHandler(
    AipmsDbContext db,
    IChatRealtimeNotifier realtimeNotifier) : INotificationHandler<TaskStatusChangedNotification>
{
    public async Task Handle(TaskStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        var links = await db.ChatMessageLinks.AsNoTracking()
            .Where(l => l.LinkType == "TASK" && l.TargetId == notification.TaskId)
            .ToArrayAsync(cancellationToken);

        foreach (var link in links)
        {
            var dto = new ChatMessageLinkDto(
                link.Id,
                link.LinkType,
                link.TargetId,
                link.SecondaryTaskId,
                link.TargetLabel,
                notification.NewStatus,
                $"TASK-{link.TargetId}");
            await realtimeNotifier.NotifyMessageLinksChangedAsync(link.ConversationId, link.MessageId, dto, cancellationToken);
        }
    }
}
