using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers when TAKT writes an endpoint's Windows volume — the app's only volume write, and
/// one that runs off the operational poll rather than the UI refresh, so a regression here
/// is invisible in the window.
/// </summary>
/// <remarks>
/// Rewritten for v0.7.0. v0.6.6 enforced unconditionally and so reverted deliberate
/// adjustments within 250 ms, which is what the field reported as the volume "jumping" and
/// "setting itself". The rule now needs evidence that TAKT caused the drop: an open correction
/// window, and a level below where the endpoint sat before the stream opened.
/// </remarks>
public sealed class FullVolumePolicyTests
{
    private static EndpointVolumeState At(float scalar, bool volumeReachesOutput = true)
    {
        return new EndpointVolumeState(scalar, isMuted: false, volumeReachesOutput, muteReachesOutput: true);
    }

    [Fact]
    public void ShouldEnforce_DrivesTheEndpoint_WhenItDroppedInsideTheWindow()
    {
        // The reported symptom: hardware that resets itself to midpoint when the exclusive
        // stream opens. It sat at full scale before the open and reads half now.
        Assert.True(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f),
            isArmed: true,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_DrivesTheEndpoint_WhenItDroppedFromAPartialLevel()
    {
        // The pre-open level is the drop detector, not a target: an endpoint the user ran at
        // 80% that halves on the open is still TAKT's doing, and the box says hold 100%.
        Assert.True(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.4f),
            isArmed: true,
            preOpenScalar: 0.8f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenTheWindowIsClosed()
    {
        // The v0.7.0 fix. Outside the window a low level is the user's business — this is the
        // exact case that used to be fought five times and then blamed on the hardware.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f),
            isArmed: false,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenTheLevelDidNotDrop()
    {
        // Inside the window, but sitting where it already was. Nothing moved it, so the open
        // did not cause it and driving it to 100% would override a deliberate setting.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f),
            isArmed: true,
            preOpenScalar: 0.5f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenTheDropIsWithinTolerance()
    {
        // A scalar that round-trips a hair under its pre-open value has not moved; treating
        // that as a drop would correct an endpoint nothing touched.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f - (FullVolumePolicy.DropTolerance / 2f)),
            isArmed: true,
            preOpenScalar: 0.5f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenNoPreOpenLevelWasCaptured()
    {
        // No evidence the level moved means nothing to attribute to the open.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f),
            isArmed: true,
            preOpenScalar: null));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenNotOptedIn()
    {
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: false,
            isEnabled: true,
            At(0.5f),
            isArmed: true,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenTaktIsNotDrivingTheDevice()
    {
        // Pinning the volume of an endpoint TAKT has no engine on would be reaching into a
        // device the user did not hand over.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: false,
            At(0.5f),
            isArmed: true,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenAlreadyAtFullScale()
    {
        // Exact equality would re-issue the write forever on hardware that reports back a
        // hair under what was set, so the threshold sits just below 1.0.
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(FullVolumePolicy.FullScaleThreshold),
            isArmed: true,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_LeavesItAlone_WhenTheEndpointReportsNoVolume()
    {
        Assert.False(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            state: null,
            isArmed: true,
            preOpenScalar: 1f));
    }

    [Fact]
    public void ShouldEnforce_DrivesSoftwareVolumeEndpoints_Too()
    {
        // Deliberately not gated on VolumeReachesOutput. The pain is the level resetting
        // itself, which is real whether or not the slider reaches the exclusive stream.
        Assert.True(FullVolumePolicy.ShouldEnforce(
            holdFullVolume: true,
            isEnabled: true,
            At(0.5f, volumeReachesOutput: false),
            isArmed: true,
            preOpenScalar: 1f));
    }
}
