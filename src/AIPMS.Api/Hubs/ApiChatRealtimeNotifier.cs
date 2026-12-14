using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Chat;
using AIPMS.Application.Features.Chat.Abstractions;

namespace AIPMS.Api.Hubs;

internal sealed class ApiChatRealtimeNotifier(ChatDelivery delivery) : IChatRealtimeNotifier
{
    public Task NotifyMessageLinksChangedAsync(
        long conversationId,
        long messageId,
        ChatMessageLinkDto link,
        CancellationToken ct = default)
    {
        var payload = new
        {
            schemaVersion = 1,
            conversationId = conversationId.ToString(CultureInfo.InvariantCulture),
            messageId = messageId.ToString(CultureInfo.InvariantCulture),
            linkId = link.Id,
            linkType = link.LinkType,
            targetId = link.TargetId,
            secondaryTaskId = link.SecondaryTaskId,
            targetLabel = link.TargetLabel,
            liveStatus = link.LiveStatus,
            targetCode = link.TargetCode
        };
        return delivery.SendAsync(conversationId, "MessageLinksChanged", payload, ct);
    }
}
