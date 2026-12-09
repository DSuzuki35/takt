using System.Linq;

using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers which engines a settings change actually restarts.
/// </summary>
/// <remarks>
/// The stakes run both ways. Restarting an engine that should have been retained reopens its
/// exclusive stream, which is the event that makes the hardware this feature exists for drop
/// to 50% — and it glitches audio mid-race. Retaining one that should have restarted leaves an
/// engine on a stale format. Neither is observable from a unit test of the view model, which
/// is why the decision is a pure function.
/// </remarks>
public sealed class EngineReconciliationTests
{
    private const string DeviceA = "{0.0.0.00000000}.{a}";
    private const string DeviceB = "{0.0.0.00000000}.{b}";

    private static EngineDescriptor Engine(string id, int channels = 2, int latency = 10)
    {
        return new EngineDescriptor(id, channels, latency);
    }

    [Fact]
    public void Plan_RetainsEverything_WhenNothingChanged()
    {
        var current = new[] { Engine(DeviceA), Engine(DeviceB) };
        var desired = new[] { Engine(DeviceA), Engine(DeviceB) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Equal(new[] { DeviceA, DeviceB }, plan.Retain);
        Assert.Empty(plan.Create);
        Assert.Empty(plan.Dispose);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void Plan_LeavesUnrelatedEnginesAlone_WhenOneDeviceIsAdded()
    {
        // v0.6.6 disposed and recreated every engine here, resetting the volume on devices
        // the user had not touched.
        var current = new[] { Engine(DeviceA) };
        var desired = new[] { Engine(DeviceA), Engine(DeviceB) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Equal(new[] { DeviceA }, plan.Retain);
        Assert.Equal(new[] { DeviceB }, plan.Create.Select(d => d.DeviceId));
        Assert.Empty(plan.Dispose);
    }

    [Fact]
    public void Plan_DisposesOnlyTheRemovedEngine()
    {
        var current = new[] { Engine(DeviceA), Engine(DeviceB) };
        var desired = new[] { Engine(DeviceA) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Equal(new[] { DeviceA }, plan.Retain);
        Assert.Empty(plan.Create);
        Assert.Equal(new[] { DeviceB }, plan.Dispose);
    }

    [Fact]
    public void Plan_RestartsAnEngine_WhenItsChannelCountChanged()
    {
        var current = new[] { Engine(DeviceA, channels: 2) };
        var desired = new[] { Engine(DeviceA, channels: 8) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Empty(plan.Retain);
        Assert.Equal(new[] { DeviceA }, plan.Create.Select(d => d.DeviceId));
        Assert.Equal(new[] { DeviceA }, plan.Dispose);
    }

    [Fact]
    public void Plan_RestartsAnEngine_WhenItsLatencyChanged()
    {
        // Buffer-size edits route through ApplySettings, and only worked under v0.6.6
        // because everything restarted regardless.
        var current = new[] { Engine(DeviceA, latency: 10) };
        var desired = new[] { Engine(DeviceA, latency: 3) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Empty(plan.Retain);
        Assert.Equal(new[] { DeviceA }, plan.Create.Select(d => d.DeviceId));
        Assert.Equal(new[] { DeviceA }, plan.Dispose);
    }

    [Fact]
    public void Plan_RestartsOnlyTheChangedEngine()
    {
        var current = new[] { Engine(DeviceA), Engine(DeviceB, latency: 10) };
        var desired = new[] { Engine(DeviceA), Engine(DeviceB, latency: 50) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Equal(new[] { DeviceA }, plan.Retain);
        Assert.Equal(new[] { DeviceB }, plan.Create.Select(d => d.DeviceId));
        Assert.Equal(new[] { DeviceB }, plan.Dispose);
    }

    [Fact]
    public void Plan_PreservesDesiredOrder_SoChannelLabelsDoNotMove()
    {
        // Device ordinal drives the A.1/B.2 labels published to SimHub; a reordering here
        // would silently rename every channel the user has routed effects to.
        var current = new[] { Engine(DeviceB) };
        var desired = new[] { Engine(DeviceA), Engine(DeviceB) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, desired);

        Assert.Equal(new[] { DeviceA }, plan.Create.Select(d => d.DeviceId));
        Assert.Equal(new[] { DeviceB }, plan.Retain);
    }

    [Fact]
    public void Plan_DisposesEverything_WhenNoDevicesRemain()
    {
        var current = new[] { Engine(DeviceA), Engine(DeviceB) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(current, System.Array.Empty<EngineDescriptor>());

        Assert.Empty(plan.Retain);
        Assert.Empty(plan.Create);
        Assert.Equal(new[] { DeviceA, DeviceB }, plan.Dispose);
        Assert.True(plan.HasChanges);
    }

    [Fact]
    public void Plan_CreatesEverything_FromAnEmptyStart()
    {
        // The startup path: the controller is built with no settings so it opens no streams
        // until the volume layer exists to watch them.
        var desired = new[] { Engine(DeviceA), Engine(DeviceB) };

        EngineReconciliationResult plan = EngineReconciliation.Plan(System.Array.Empty<EngineDescriptor>(), desired);

        Assert.Empty(plan.Retain);
        Assert.Equal(new[] { DeviceA, DeviceB }, plan.Create.Select(d => d.DeviceId));
        Assert.Empty(plan.Dispose);
    }
}
