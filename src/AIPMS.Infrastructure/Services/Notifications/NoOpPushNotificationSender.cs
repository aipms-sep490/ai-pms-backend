using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Notifications.Abstractions;
using AIPMS.Application.Features.Notifications.Push;
using Microsoft.Extensions.Logging;

namespace AIPMS.Infrastructure.Services.Notifications;

/// <summary>
/// Safe default push sender when FCM/APNs credentials are not configured on the host.
/// Logs only non-sensitive metadata (never logs device tokens or private content).
/// </summary>
internal sealed class NoOpPushNotificationSender(
    ILogger<NoOpPushNotificationSender> logger) : IPushNotificationSender
{
    public Task SendAsync(
        IReadOnlyList<string> deviceTokens,
        PushNotificationMessage message,
        CancellationToken ct)
    {
        if (deviceTokens.Count > 0)
        {
            logger.LogDebug(
                "Push dispatch skipped (NoOp sender active): userId={UserId}, notificationId={NotificationId}, entityType={EntityType}, tokenCount={TokenCount}",
                message.UserId,
                message.NotificationId,
                message.RelatedEntityType,
                deviceTokens.Count);
        }

        return Task.CompletedTask;
    }
}
