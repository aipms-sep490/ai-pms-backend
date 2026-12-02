using System;
using System.Collections.Generic;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Notifications.Push;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Mappers;
using AIPMS.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;
using TaskEntity = AIPMS.Infrastructure.Persistence.Generated.Models.Task;

namespace AIPMS.UnitTests.Notifications;

public sealed class UserDeviceTokenServiceTests
{
    private static AipmsDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private sealed class FakeCurrentUser(long userId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => userId;
        public string? Email => $"user{userId}@example.test";
        public string? FullName => $"User {userId}";
        public IReadOnlyCollection<string> Roles => ["STUDENT"];
        public bool IsInRole(string role) => role == "STUDENT";
    }

    [Fact]
    public async Task Register_RevokesPreviousOwnerOnSharedDevice_And_RevokeIsIdempotent()
    {
        await using var db = CreateDb();
        db.Users.AddRange(
            new User { Id = 1, Email = "a@example.test", FullName = "User A", PasswordHash = "h", Status = "ACTIVE" },
            new User { Id = 2, Email = "b@example.test", FullName = "User B", PasswordHash = "h", Status = "ACTIVE" });
        await db.SaveChangesAsync();

        var serviceA = new UserDeviceTokenService(db, new FakeCurrentUser(1), TimeProvider.System);
        var serviceB = new UserDeviceTokenService(db, new FakeCurrentUser(2), TimeProvider.System);

        var regA = await serviceA.RegisterAsync(
            new RegisterDeviceTokenRequest("device-shared-1", "android", "fcm-token-xyz", "1.2.0"),
            CancellationToken.None);

        Assert.Equal("ANDROID", regA.Platform);
        Assert.Equal(["fcm-token-xyz"], await serviceA.GetActiveTokensAsync(1, CancellationToken.None));

        // User B signs in on the exact same phone -> User A's active token must be revoked immediately.
        await serviceB.RegisterAsync(
            new RegisterDeviceTokenRequest("device-shared-1", "ANDROID", "fcm-token-xyz", "1.2.0"),
            CancellationToken.None);

        Assert.Empty(await serviceA.GetActiveTokensAsync(1, CancellationToken.None));
        Assert.Equal(["fcm-token-xyz"], await serviceB.GetActiveTokensAsync(2, CancellationToken.None));

        // User B signs out -> revoke device token (idempotent on second call).
        await serviceB.RevokeAsync("device-shared-1", CancellationToken.None);
        await serviceB.RevokeAsync("device-shared-1", CancellationToken.None);

        Assert.Empty(await serviceB.GetActiveTokensAsync(2, CancellationToken.None));
    }

    [Fact]
    public async Task Register_RejectsInvalidPlatformOrEmptyInputs()
    {
        await using var db = CreateDb();
        var service = new UserDeviceTokenService(db, new FakeCurrentUser(1), TimeProvider.System);

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.RegisterAsync(new RegisterDeviceTokenRequest("dev-1", "WINDOWS", "tok-1"), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.RegisterAsync(new RegisterDeviceTokenRequest("", "ANDROID", "tok-1"), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.RegisterAsync(new RegisterDeviceTokenRequest("dev-1", "IOS", ""), CancellationToken.None));
    }

    [Fact]
    public void TaskMapper_ExposesV4FiveAxisReadFields()
    {
        var flaggedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var entity = new TaskEntity
        {
            Id = 55,
            MilestoneId = 3,
            Title = "Integrate Payment API",
            Status = "IN_PROGRESS",
            Priority = "HIGH",
            CreatedBy = 1,
            CreatedAt = flaggedAt,
            UpdatedAt = flaggedAt,
            ConcurrencyToken = Guid.NewGuid(),
            TaskCategory = "FEATURE",
            DisciplineSubStatus = "API_READY",
            HandoffFlag = "WAITING_FOR_MKT",
            HandoffFlaggedAt = flaggedAt
        };

        var dto = entity.ToDto();

        Assert.Equal("FEATURE", dto.TaskCategory);
        Assert.Equal("API_READY", dto.DisciplineSubStatus);
        Assert.Equal("WAITING_FOR_MKT", dto.HandoffFlag);
        Assert.Equal(flaggedAt, dto.HandoffFlaggedAt);
    }
}
