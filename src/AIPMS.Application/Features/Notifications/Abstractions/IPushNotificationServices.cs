using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Notifications.Push;

namespace AIPMS.Application.Features.Notifications.Abstractions;

public interface IUserDeviceTokenService
{
    Task<DeviceTokenDto> RegisterAsync(RegisterDeviceTokenRequest request, CancellationToken ct);
    Task RevokeAsync(string deviceId, CancellationToken ct);
    Task<IReadOnlyList<string>> GetActiveTokensAsync(long userId, CancellationToken ct);
}

public interface IPushNotificationSender
{
    Task SendAsync(
        IReadOnlyList<string> deviceTokens,
        PushNotificationMessage message,
        CancellationToken ct);
}
