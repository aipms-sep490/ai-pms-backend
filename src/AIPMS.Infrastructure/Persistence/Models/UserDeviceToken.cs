using System;

namespace AIPMS.Infrastructure.Persistence.Models;

public sealed class UserDeviceToken
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string Platform { get; set; } = "ANDROID";
    public string Token { get; set; } = string.Empty;
    public string? AppVersion { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
