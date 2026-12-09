using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers the bound on the full-volume hold: how many corrective writes an endpoint gets
/// before TAKT stops fighting it, and every route back.
/// </summary>
/// <remarks>
/// Rewritten for v0.7.0. v0.6.6 counted consecutive <em>ticks</em> needing correction, but the
/// monitor cached its own write as a success, so the very next tick cleared the run and the
/// bound was effectively unreachable. Counting corrective writes inside one armed window makes
/// it reachable — and catches the driver that accepts a write and undoes it moments later,
/// which no read-back could distinguish at the instant of writing.
/// </remarks>
public sealed class FullVolumeGuardTests
{
    private const string DeviceId = "{0.0.0.00000000}.{device}";

    [Fact]
    public void CanWrite_IsTrue_ForAnEndpointWithNoHistory()
    {
        var guard = new FullVolumeGuard();

        Assert.True(guard.CanWrite(DeviceId));
        Assert.False(guard.HasGivenUp(DeviceId));
    }

    [Fact]
    public void CanWrite_StaysTrue_UpToTheLimit()
    {
        var guard = new FullVolumeGuard();

        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            Assert.True(guard.CanWrite(DeviceId));
            guard.RecordAttempt(DeviceId);
        }

        // The limit is a count of attempts made, so it trips on the write after the last one.
        Assert.False(guard.CanWrite(DeviceId));
        Assert.True(guard.HasGivenUp(DeviceId));
    }

    [Fact]
    public void RecordSettled_ClearsTheRun_SoALaterDropIsCorrectedAgain()
    {
        var guard = new FullVolumeGuard();
        guard.RecordAttempt(DeviceId);
        guard.RecordAttempt(DeviceId);

        guard.RecordSettled(DeviceId);

        // A fresh budget: an endpoint that misbehaves once per session is corrected every
        // time rather than accumulating its way to being written off.
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            Assert.True(guard.CanWrite(DeviceId));
            guard.RecordAttempt(DeviceId);
        }

        Assert.True(guard.HasGivenUp(DeviceId));
    }

    [Fact]
    public void RecordSettled_DoesNotRevive_AnAbandonedEndpoint()
    {
        var guard = new FullVolumeGuard();
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        guard.RecordSettled(DeviceId);

        // Otherwise the give-up notice would vanish the moment the window closed, and the
        // user would never learn TAKT had stopped trying.
        Assert.True(guard.HasGivenUp(DeviceId));
        Assert.False(guard.CanWrite(DeviceId));
    }

    [Fact]
    public void RecordAttempt_DoesNotOverflow_PastTheLimit()
    {
        var guard = new FullVolumeGuard();
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections * 3; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        Assert.True(guard.HasGivenUp(DeviceId));
        guard.Forget(DeviceId);

        // One Forget must be enough to retry, however long the endpoint misbehaved.
        Assert.True(guard.CanWrite(DeviceId));
    }

    [Fact]
    public void Forget_RetriesAnAbandonedEndpoint()
    {
        var guard = new FullVolumeGuard();
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        Assert.True(guard.HasGivenUp(DeviceId));

        // Re-ticking the box, and every newly armed window, is the user or a fresh stream
        // open saying "try again".
        guard.Forget(DeviceId);

        Assert.False(guard.HasGivenUp(DeviceId));
        Assert.True(guard.CanWrite(DeviceId));
    }

    [Fact]
    public void RetainOnly_DropsHistory_ForEndpointsThatDisappeared()
    {
        var guard = new FullVolumeGuard();
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        // Unplugging and reconnecting is what a user actually does with a misbehaving device;
        // it must not come back still abandoned.
        guard.RetainOnly(new[] { "{0.0.0.00000000}.{other}" });

        Assert.False(guard.HasGivenUp(DeviceId));
        Assert.True(guard.CanWrite(DeviceId));
    }

    [Fact]
    public void RetainOnly_KeepsHistory_ForEndpointsStillPresent()
    {
        var guard = new FullVolumeGuard();
        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        guard.RetainOnly(new[] { DeviceId });

        Assert.True(guard.HasGivenUp(DeviceId));
    }

    [Fact]
    public void Endpoints_AreTrackedIndependently()
    {
        var guard = new FullVolumeGuard();
        const string other = "{0.0.0.00000000}.{other}";

        for (int attempt = 0; attempt < FullVolumeGuard.MaxConsecutiveCorrections; attempt++)
        {
            guard.RecordAttempt(DeviceId);
        }

        Assert.True(guard.HasGivenUp(DeviceId));
        Assert.False(guard.HasGivenUp(other));
        Assert.True(guard.CanWrite(other));
    }
}
