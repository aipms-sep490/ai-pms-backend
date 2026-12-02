using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Notifications.Abstractions;
using AIPMS.Application.Features.Notifications.Push;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Notifications;

internal sealed class UserDeviceTokenService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    TimeProvider clock) : IUserDeviceTokenService
{
    private static readonly HashSet<string> AllowedPlatforms = new(StringComparer.Ordinal)
    {
        "ANDROID",
        "IOS",
        "WEB"
    };

    private long ActorId =>
        currentUser.IsAuthenticated && currentUser.UserId is long id
            ? id
            : throw new UnauthorizedException();

    public async Task<DeviceTokenDto> RegisterAsync(RegisterDeviceTokenRequest request, CancellationToken ct)
    {
        var userId = ActorId;
        var deviceId = request.DeviceId?.Trim() ?? string.Empty;
        var platform = request.Platform?.Trim().ToUpperInvariant() ?? string.Empty;
        var token = request.Token?.Trim() ?? string.Empty;
        var appVersion = string.IsNullOrWhiteSpace(request.AppVersion) ? null : request.AppVersion.Trim();

        if (deviceId.Length is 0 or > 128)
            throw FieldError("DeviceId", "DeviceId must be between 1 and 128 characters.");
        if (!AllowedPlatforms.Contains(platform))
            throw FieldError("Platform", "Platform must be ANDROID, IOS, or WEB.");
        if (token.Length is 0 or > 512)
            throw FieldError("Token", "Device push token must be between 1 and 512 characters.");
        if (appVersion is { Length: > 32 })
            throw FieldError("AppVersion", "AppVersion must not exceed 32 characters.");

        var now = clock.GetUtcNow().UtcDateTime;

        // Shared-device isolation: revoke any other account's active registration holding the same token or deviceId.
        var conflicting = await db.UserDeviceTokens
            .Where(x => x.UserId != userId && x.RevokedAt == null && (x.Token == token || x.DeviceId == deviceId))
            .ToListAsync(ct);
        foreach (var stale in conflicting)
        {
            stale.RevokedAt = now;
            stale.UpdatedAt = now;
        }

        var existing = await db.UserDeviceTokens
            .SingleOrDefaultAsync(x => x.UserId == userId && x.DeviceId == deviceId, ct);

        if (existing is null)
        {
            existing = new UserDeviceToken
            {
                UserId = userId,
                DeviceId = deviceId,
                Platform = platform,
                Token = token,
                AppVersion = appVersion,
                CreatedAt = now,
                UpdatedAt = now,
                RevokedAt = null
            };
            db.UserDeviceTokens.Add(existing);
        }
        else
        {
            existing.Platform = platform;
            existing.Token = token;
            existing.AppVersion = appVersion;
            existing.UpdatedAt = now;
            existing.RevokedAt = null;
        }

        await db.SaveChangesAsync(ct);

        return new DeviceTokenDto(
            existing.Id,
            existing.DeviceId,
            existing.Platform,
            existing.AppVersion,
            DateTime.SpecifyKind(existing.UpdatedAt, DateTimeKind.Utc));
    }

    public async Task RevokeAsync(string deviceId, CancellationToken ct)
    {
        var userId = ActorId;
        var cleanId = deviceId?.Trim() ?? string.Empty;
        if (cleanId.Length is 0 or > 128)
            throw FieldError("DeviceId", "DeviceId must be between 1 and 128 characters.");

        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.UserDeviceTokens
            .SingleOrDefaultAsync(x => x.UserId == userId && x.DeviceId == cleanId, ct);

        if (existing is null || existing.RevokedAt is not null)
            return;

        existing.RevokedAt = now;
        existing.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<string>> GetActiveTokensAsync(long userId, CancellationToken ct)
    {
        return await db.UserDeviceTokens.AsNoTracking()
            .Where(x => x.UserId == userId && x.RevokedAt == null)
            .OrderByDescending(x => x.UpdatedAt)
            .Select(x => x.Token)
            .Distinct()
            .ToArrayAsync(ct);
    }

    private static ValidationException FieldError(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });
}
