using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

public sealed class KeepAwakeServiceTests
{
    [Fact]
    public void EnableDisableAndToggleManagePowerRequestLifecycle()
    {
        int acquires = 0;
        int releases = 0;
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

        using var service = new KeepAwakeService(
            acquirePowerRequest: () => { acquires++; return true; },
            releasePowerRequest: () => releases++,
            utcNow: () => now);

        Assert.False(service.IsActive);
        Assert.True(service.Enable());
        Assert.True(service.IsActive);
        Assert.Null(service.ExpiresAtUtc);
        Assert.Equal(1, acquires);

        Assert.False(service.Toggle());
        Assert.False(service.IsActive);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void TimedKeepAwakeExpiresWhenClockAdvances()
    {
        int releases = 0;
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

        using var service = new KeepAwakeService(
            acquirePowerRequest: () => true,
            releasePowerRequest: () => releases++,
            utcNow: () => now);

        Assert.True(service.Enable(30));
        Assert.Equal(TimeSpan.FromMinutes(30), service.Remaining);

        now = now.AddMinutes(29);
        service.CheckExpiry();
        Assert.True(service.IsActive);
        Assert.Equal(0, releases);

        now = now.AddMinutes(1);
        service.CheckExpiry();
        Assert.False(service.IsActive);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void FailedAcquireDoesNotActivateService()
    {
        int releases = 0;
        using var service = new KeepAwakeService(
            acquirePowerRequest: () => false,
            releasePowerRequest: () => releases++,
            utcNow: () => DateTimeOffset.UtcNow);

        Assert.False(service.Enable(60));
        Assert.False(service.IsActive);
        Assert.Null(service.ExpiresAtUtc);
        Assert.Equal(0, releases);
    }
}
