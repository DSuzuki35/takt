using System;
using System.Collections.Generic;
using System.Linq;

using TAKT.App.Audio;
using TAKT.App.Settings;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers re-attaching device settings when Windows mints a new endpoint ID for the same
/// hardware, which otherwise reads as "device disabled, all channel settings gone".
/// </summary>
public sealed class DeviceIdentityReconcilerTests
{
    private static AudioDeviceInfo Device(string id, string name, int channels = 2)
    {
        return new AudioDeviceInfo(id, name, channels);
    }

    private static AppSettings SettingsFor(string deviceId, string deviceName)
    {
        var settings = new AppSettings();
        settings.EnabledDeviceIds.Add(deviceId);
        settings.DeviceNames[deviceId] = deviceName;
        settings.BufferSizes[deviceId] = 10;
        settings.ChannelDisplayNames[deviceId + ":0"] = "Seat left";
        settings.ChannelGains[deviceId + ":1"] = 1.75f;
        settings.FullVolumeDeviceIds.Add(deviceId);
        return settings;
    }

    [Fact]
    public void Reconcile_MigratesEveryKey_WhenEndpointIdChanged()
    {
        AppSettings settings = SettingsFor("old-id", "Shaker Amp");
        var present = new List<AudioDeviceInfo> { Device("new-id", "Shaker Amp") };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal(new[] { "new-id" }, settings.EnabledDeviceIds);
        Assert.Equal(10, settings.BufferSizes["new-id"]);
        Assert.Equal("Seat left", settings.ChannelDisplayNames["new-id:0"]);
        Assert.Equal(1.75f, settings.ChannelGains["new-id:1"]);
        Assert.False(settings.BufferSizes.ContainsKey("old-id"));
        Assert.False(settings.ChannelDisplayNames.ContainsKey("old-id:0"));
        Assert.Equal(new[] { "new-id" }, settings.FullVolumeDeviceIds);
        Assert.Equal(new[] { "Shaker Amp" }, result.Rematched);
        Assert.Empty(result.Missing);
    }

    [Fact]
    public void Reconcile_MigratesFullVolumeOptIn_ForADeviceThatIsNotEnabled()
    {
        // Hold can be ticked before the device is enabled, and that key churns like any
        // other. Left behind, the preference silently reverts the next time Windows remints
        // the ID — with no notice, because an absent disabled device does not warrant one.
        var settings = new AppSettings();
        settings.DeviceNames["old-id"] = "Shaker Amp";
        settings.FullVolumeDeviceIds.Add("old-id");
        var present = new List<AudioDeviceInfo> { Device("new-id", "Shaker Amp") };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal(new[] { "new-id" }, settings.FullVolumeDeviceIds);
        Assert.False(result.HasNotice);
    }

    [Fact]
    public void Reconcile_DoesNotCollapseTwoStaleHoldsOntoOnePresentDevice()
    {
        // Two identically named amps, one connected: migrating both would put the same ID in
        // the list twice and destroy the second preference outright. Leaving it unresolved
        // under the dead ID is recoverable; losing it is not.
        var settings = new AppSettings();
        settings.DeviceNames["old-a"] = "Shaker Amp";
        settings.DeviceNames["old-b"] = "Shaker Amp";
        settings.FullVolumeDeviceIds.Add("old-a");
        settings.FullVolumeDeviceIds.Add("old-b");
        var present = new List<AudioDeviceInfo> { Device("new-id", "Shaker Amp") };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Single(settings.FullVolumeDeviceIds, id => string.Equals(id, "new-id", StringComparison.Ordinal));
        Assert.Equal(2, settings.FullVolumeDeviceIds.Count);
        Assert.Contains(settings.FullVolumeDeviceIds, id => id is "old-a" or "old-b");
    }

    [Fact]
    public void Reconcile_PicksTheUnclaimedTwin_WhenOneSameNamedEndpointAlreadyHolds()
    {
        // Two same-named endpoints present, one already carrying the preference. The claimed
        // one must not even count toward ambiguity — otherwise the stale entry is stranded
        // despite having exactly one valid home.
        var settings = new AppSettings();
        settings.DeviceNames["old-id"] = "Shaker Amp";
        settings.FullVolumeDeviceIds.Add("old-id");
        settings.FullVolumeDeviceIds.Add("held-id");
        var present = new List<AudioDeviceInfo>
        {
            Device("held-id", "Shaker Amp"),
            Device("free-id", "Shaker Amp"),
        };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal(new[] { "free-id", "held-id" }, settings.FullVolumeDeviceIds.OrderBy(id => id).ToArray());
    }

    [Fact]
    public void Reconcile_LeavesFullVolumeOptOutAlone_WhenEndpointIdChanged()
    {
        // The amp that needs its volume pinned is exactly the one whose ID churns, so a
        // migration that silently opted the device back out would undo the user's fix.
        AppSettings settings = SettingsFor("old-id", "Shaker Amp");
        settings.FullVolumeDeviceIds.Clear();
        var present = new List<AudioDeviceInfo> { Device("new-id", "Shaker Amp") };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Empty(settings.FullVolumeDeviceIds);
    }

    [Fact]
    public void Reconcile_RemembersNameUnderNewId_AfterMigration()
    {
        AppSettings settings = SettingsFor("old-id", "Shaker Amp");
        var present = new List<AudioDeviceInfo> { Device("new-id", "Shaker Amp") };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal("Shaker Amp", settings.DeviceNames["new-id"]);
        Assert.False(settings.DeviceNames.ContainsKey("old-id"));
    }

    [Fact]
    public void Reconcile_LeavesSettingsIntact_WhenDeviceIsSimplyUnplugged()
    {
        AppSettings settings = SettingsFor("old-id", "Shaker Amp");

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, Array.Empty<AudioDeviceInfo>());

        // Absence is not obsolescence: an amp that is switched off must keep its config.
        Assert.Equal(new[] { "old-id" }, settings.EnabledDeviceIds);
        Assert.Equal("Seat left", settings.ChannelDisplayNames["old-id:0"]);
        Assert.Equal(new[] { "Shaker Amp" }, result.Missing);
        Assert.Empty(result.Rematched);
    }

    [Fact]
    public void Reconcile_DoesNotMigrate_WhenTwoDevicesShareTheName()
    {
        AppSettings settings = SettingsFor("old-id", "Speakers");
        var present = new List<AudioDeviceInfo>
        {
            Device("candidate-a", "Speakers"),
            Device("candidate-b", "Speakers"),
        };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        // Guessing between identical names could route haptics to the wrong hardware.
        Assert.Equal(new[] { "old-id" }, settings.EnabledDeviceIds);
        Assert.Empty(result.Rematched);
        Assert.Equal(new[] { "Speakers" }, result.Missing);
    }

    [Fact]
    public void Reconcile_DoesNotStealADeviceAlreadyEnabledUnderItsOwnId()
    {
        AppSettings settings = SettingsFor("old-id", "Speakers");
        settings.EnabledDeviceIds.Add("live-id");
        settings.DeviceNames["live-id"] = "Speakers";
        var present = new List<AudioDeviceInfo> { Device("live-id", "Speakers") };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Contains("old-id", settings.EnabledDeviceIds);
        Assert.Contains("live-id", settings.EnabledDeviceIds);
        Assert.Empty(result.Rematched);
    }

    [Fact]
    public void Reconcile_DoesNotRematchAnEnabledDeviceOntoAnotherRememberedId()
    {
        // An endpoint ID remembered for another same-named amp is still a real device
        // identity, even when it is not currently enabled. Reusing it would silently
        // transfer amp-a's configuration to amp-b while amp-a is temporarily unplugged.
        AppSettings settings = SettingsFor("amp-a", "Shaker Amp");
        settings.DeviceNames["amp-b"] = "Shaker Amp";
        var present = new List<AudioDeviceInfo> { Device("amp-b", "Shaker Amp") };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal(new[] { "amp-a" }, settings.EnabledDeviceIds);
        Assert.Empty(result.Rematched);
        Assert.Equal(new[] { "Shaker Amp" }, result.Missing);
    }

    [Fact]
    public void Reconcile_DoesNotRematchFullVolumePreferenceOntoAnotherRememberedId()
    {
        // The full-volume pass must honor every remembered endpoint identity too. Otherwise
        // a stale preference can be moved onto the other of two identically named amps.
        var settings = new AppSettings();
        settings.DeviceNames["amp-a"] = "Shaker Amp";
        settings.DeviceNames["amp-b"] = "Shaker Amp";
        settings.FullVolumeDeviceIds.Add("amp-a");
        var present = new List<AudioDeviceInfo> { Device("amp-b", "Shaker Amp") };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal(new[] { "amp-a" }, settings.FullVolumeDeviceIds);
    }

    [Fact]
    public void Reconcile_IsQuiet_WhenEverythingMatches()
    {
        AppSettings settings = SettingsFor("device-a", "Shaker Amp");
        var present = new List<AudioDeviceInfo> { Device("device-a", "Shaker Amp") };

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.False(result.HasNotice);
        Assert.Null(result.BuildNotice());
    }

    [Fact]
    public void Reconcile_CountsLegacyEntriesWithoutNames_RatherThanNamingThemUnknown()
    {
        var settings = new AppSettings();
        settings.EnabledDeviceIds.Add("legacy-one");
        settings.EnabledDeviceIds.Add("legacy-two");

        DeviceReconciliationResult result = DeviceIdentityReconciler.Reconcile(settings, Array.Empty<AudioDeviceInfo>());

        Assert.Equal(2, result.UnnamedMissing);
        Assert.Empty(result.Missing);
        Assert.Contains("2 saved devices", result.BuildNotice()!, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconcile_RecordsNamesForNewlySeenDevices()
    {
        var settings = new AppSettings();
        var present = new List<AudioDeviceInfo> { Device("device-a", "Shaker Amp") };

        DeviceIdentityReconciler.Reconcile(settings, present);

        Assert.Equal("Shaker Amp", settings.DeviceNames["device-a"]);
    }
}
