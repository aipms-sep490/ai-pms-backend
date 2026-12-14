using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.Chat.Abstractions;

public interface IChatPromotionService
{
    Task<ChatMessageLinkDto> PromoteToTaskAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToTaskRequest request,
        CancellationToken ct = default);

    Task<ChatMessageLinkDto> PromoteToDecisionAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToDecisionRequest request,
        CancellationToken ct = default);

    Task<ChatMessageLinkDto> PromoteToEvidenceAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToEvidenceRequest request,
        CancellationToken ct = default);
}

public interface IChatRealtimeNotifier
{
    Task NotifyMessageLinksChangedAsync(
        long conversationId,
        long messageId,
        ChatMessageLinkDto link,
        CancellationToken ct = default);
}
