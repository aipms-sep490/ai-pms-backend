using System;

namespace AIPMS.Application.Features.Notifications.Push;

public sealed record RegisterDeviceTokenRequest(
    string DeviceId,
    string Platform,
    string Token,
    string? AppVersion = null);

public sealed record DeviceTokenDto(
    long Id,
    string DeviceId,
    string Platform,
    string? AppVersion,
    DateTime UpdatedAt);

/// <summary>
/// Strict metadata-only push payload. Never carries draft scores, secrets, or private body excerpts.
/// </summary>
public sealed record PushNotificationMessage(
    long UserId,
    long NotificationId,
    string NotificationType,
    string Title,
    string? RelatedEntityType,
    long? RelatedEntityId);
