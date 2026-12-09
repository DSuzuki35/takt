using TAKT.App.UI;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers the WIN VOLUME column's three states. The header grid and the item rows size from
/// the same number, so a wrong value is a silent layout fault — a dead gutter, or device
/// names clipped by space reserved for a meter that is not drawn.
/// </summary>
public sealed class VolumeColumnLayoutTests
{
    [Fact]
    public void ResolveWidth_ReservesMeterSpace_WhenAnyEndpointDrawsOne()
    {
        Assert.Equal(VolumeColumnLayout.MeterWidth, VolumeColumnLayout.ResolveWidth(anyMeter: true, anyToggle: true));
    }

    [Fact]
    public void ResolveWidth_NarrowsToTheToggle_WhenNoEndpointDrawsAMeter()
    {
        // The dev-machine case: every endpoint is software-volume, so the column carries only
        // the hold toggle and meter space would come straight out of the device-name column.
        Assert.Equal(
            VolumeColumnLayout.ToggleOnlyWidth,
            VolumeColumnLayout.ResolveWidth(anyMeter: false, anyToggle: true));
    }

    [Fact]
    public void ResolveWidth_Collapses_WhenNoEndpointReportsAVolume()
    {
        Assert.Equal(
            VolumeColumnLayout.CollapsedWidth,
            VolumeColumnLayout.ResolveWidth(anyMeter: false, anyToggle: false));
    }

    [Fact]
    public void ResolveWidth_KeepsMeterSpace_EvenIfToggleEligibilityIsSomehowNarrower()
    {
        // A meter implies a volume reading, so this combination should not arise; if it ever
        // does, reserving too much beats clipping the meter.
        Assert.Equal(
            VolumeColumnLayout.MeterWidth,
            VolumeColumnLayout.ResolveWidth(anyMeter: true, anyToggle: false));
    }

    [Fact]
    public void ToggleOnlyWidth_IsNarrowerThanMeterWidth()
    {
        // The whole point of the middle state; if these ever converge the state is pointless.
        Assert.True(VolumeColumnLayout.ToggleOnlyWidth < VolumeColumnLayout.MeterWidth);
        Assert.True(VolumeColumnLayout.CollapsedWidth < VolumeColumnLayout.ToggleOnlyWidth);
    }

    [Fact]
    public void ResolveWidth_KeepsMeterWidth_WhenTheOnlyVolumeEndpointIsTheDefaultOutput()
    {
        // v0.7.0 withholds the hold toggle from the Windows default output, so a machine
        // whose only volume-reporting endpoint is that default draws a meter with no toggle
        // beside it. The column still needs meter width; what must not happen is the header
        // disappearing while the gutter stays (MainViewModel.AnyDeviceHasSystemVolume).
        Assert.Equal(
            VolumeColumnLayout.MeterWidth,
            VolumeColumnLayout.ResolveWidth(anyMeter: true, anyToggle: false));
    }
}
