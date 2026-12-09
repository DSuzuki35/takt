using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers the attribution the hold rests on: which level drops belong to TAKT taking the
/// device, and which belong to whoever moved the slider.
/// </summary>
public sealed class FullVolumeArmingTests
{
    private const string DeviceId = "{0.0.0.00000000}.{device}";

    [Fact]
    public void IsArmed_IsFalse_BeforeAnyStreamOpens()
    {
        var arming = new FullVolumeArming();

        Assert.False(arming.IsArmed(DeviceId, nowMilliseconds: 0));
        Assert.Null(arming.GetPreOpenLevel(DeviceId));
    }

    [Fact]
    public void Arm_OpensTheWindow_ForItsFullDuration()
    {
        var arming = new FullVolumeArming();
        arming.Arm(DeviceId, nowMilliseconds: 1000);

        Assert.True(arming.IsArmed(DeviceId, 1000));
        Assert.True(arming.IsArmed(DeviceId, 1000 + FullVolumeArming.WindowMilliseconds - 1));
    }

    [Fact]
    public void IsArmed_IsFalse_OnceTheWindowExpires()
    {
        var arming = new FullVolumeArming();
        arming.Arm(DeviceId, nowMilliseconds: 1000);

        Assert.False(arming.IsArmed(DeviceId, 1000 + FullVolumeArming.WindowMilliseconds));
    }

    [Fact]
    public void TheWindowStaysOpen_AfterTheLevelReadsFullScale()
    {
        // Deliberately no early disarm. An immediate read-back proves the driver accepted a
        // value, not that it will keep it — a driver can report full scale and re-assert its
        // own level 300 ms later, and closing the window on first success would hide exactly
        // that case from the guard.
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, 1f);
        arming.Arm(DeviceId, nowMilliseconds: 0);

        Assert.True(arming.IsArmed(DeviceId, 300));
        Assert.True(arming.IsArmed(DeviceId, 600));
    }

    [Fact]
    public void RecordPreOpenLevel_SurvivesArming()
    {
        // The snapshot is taken before the open and read on every tick of the window that
        // follows, so arming must not discard it.
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, 0.8f);
        arming.Arm(DeviceId, nowMilliseconds: 500);

        Assert.Equal(0.8f, arming.GetPreOpenLevel(DeviceId));
    }

    [Fact]
    public void RecordPreOpenLevel_OverwritesTheSnapshot_OnASecondOpen()
    {
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, 1f);
        arming.Arm(DeviceId, nowMilliseconds: 0);
        arming.RecordPreOpenLevel(DeviceId, 0.5f);
        arming.Arm(DeviceId, nowMilliseconds: 10_000);

        Assert.Equal(0.5f, arming.GetPreOpenLevel(DeviceId));
        Assert.True(arming.IsArmed(DeviceId, 10_000));
    }

    [Fact]
    public void RecordPreOpenLevel_AcceptsAnEndpointWithNoReading()
    {
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, null);

        Assert.Null(arming.GetPreOpenLevel(DeviceId));
    }

    [Fact]
    public void MillisecondsSinceArmed_ReportsTheWindowAge()
    {
        var arming = new FullVolumeArming();
        arming.Arm(DeviceId, nowMilliseconds: 1000);

        Assert.Equal(250, arming.MillisecondsSinceArmed(DeviceId, 1250));
        Assert.Null(arming.MillisecondsSinceArmed("{0.0.0.00000000}.{other}", 1250));
    }

    [Fact]
    public void RetainOnly_DropsState_ForEndpointsThatDisappeared()
    {
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, 1f);
        arming.Arm(DeviceId, nowMilliseconds: 0);

        arming.RetainOnly(new[] { "{0.0.0.00000000}.{other}" });

        Assert.False(arming.IsArmed(DeviceId, 0));
        Assert.Null(arming.GetPreOpenLevel(DeviceId));
    }

    [Fact]
    public void RetainOnly_KeepsState_ForEndpointsStillPresent()
    {
        var arming = new FullVolumeArming();
        arming.RecordPreOpenLevel(DeviceId, 1f);
        arming.Arm(DeviceId, nowMilliseconds: 0);

        arming.RetainOnly(new[] { DeviceId });

        Assert.True(arming.IsArmed(DeviceId, 100));
        Assert.Equal(1f, arming.GetPreOpenLevel(DeviceId));
    }

    [Fact]
    public void Endpoints_AreTrackedIndependently()
    {
        var arming = new FullVolumeArming();
        const string other = "{0.0.0.00000000}.{other}";
        arming.Arm(DeviceId, nowMilliseconds: 0);

        Assert.True(arming.IsArmed(DeviceId, 100));
        Assert.False(arming.IsArmed(other, 100));
    }
}
