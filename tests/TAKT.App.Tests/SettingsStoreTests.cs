using System;
using System.IO;

using TAKT.App.Settings;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers settings durability: a damaged or interrupted write must not silently cost the
/// user every device selection, channel name, and gain they configured.
/// </summary>
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public SettingsStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "takt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leaked temp directory must not fail the run.
        }
    }

    [Fact]
    public void DefaultSettingsPathUsesTaktAppDataDirectory()
    {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TAKT",
            "settings.json");

        Assert.Equal(expected, SettingsStore.DefaultSettingsPath);
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenNoFileExists()
    {
        var store = new SettingsStore(_path);

        AppSettings settings = store.Load();

        Assert.Empty(settings.EnabledDeviceIds);
        Assert.Equal(6f, settings.MixHeadroomDecibels);
        Assert.Equal(85f, settings.LimiterKneePercent);
        Assert.Null(store.LastLoadNotice);
    }

    [Fact]
    public void Save_RoundTripsSettings()
    {
        var store = new SettingsStore(_path);
        var settings = new AppSettings();
        settings.EnabledDeviceIds.Add("device-a");
        settings.ChannelGains["device-a:0"] = 1.5f;
        settings.MixHeadroomDecibels = 8f;
        settings.LimiterKneePercent = 90f;

        store.Save(settings);
        AppSettings loaded = new SettingsStore(_path).Load();

        Assert.Equal(new[] { "device-a" }, loaded.EnabledDeviceIds);
        Assert.Equal(1.5f, loaded.ChannelGains["device-a:0"]);
        Assert.Equal(8f, loaded.MixHeadroomDecibels);
        Assert.Equal(90f, loaded.LimiterKneePercent);
    }

    [Fact]
    public void Load_SanitizesDynamicsSettingsToTheirSupportedRanges()
    {
        File.WriteAllText(_path, "{ \"MixHeadroomDecibels\": 99, \"LimiterKneePercent\": 2 }");

        AppSettings loaded = new SettingsStore(_path).Load();

        Assert.Equal(12f, loaded.MixHeadroomDecibels);
        Assert.Equal(70f, loaded.LimiterKneePercent);
    }

    [Fact]
    public void Save_KeepsPreviousCopyAsBackup()
    {
        var store = new SettingsStore(_path);
        var first = new AppSettings();
        first.EnabledDeviceIds.Add("original");
        store.Save(first);

        var second = new AppSettings();
        second.EnabledDeviceIds.Add("replacement");
        store.Save(second);

        Assert.True(File.Exists(store.BackupPath));
        Assert.Contains("original", File.ReadAllText(store.BackupPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_LeavesNoTemporaryFileBehind()
    {
        var store = new SettingsStore(_path);

        store.Save(new AppSettings());
        store.Save(new AppSettings());

        Assert.False(File.Exists(_path + ".tmp"));
    }

    [Fact]
    public void Load_RecoversFromBackup_WhenPrimaryIsCorrupt()
    {
        var store = new SettingsStore(_path);
        var good = new AppSettings();
        good.EnabledDeviceIds.Add("recovered-device");
        store.Save(good);
        store.Save(good);

        // Simulate an interrupted write leaving a truncated primary file.
        File.WriteAllText(_path, "{ \"EnabledDeviceIds\": [ \"reco");

        AppSettings loaded = store.Load();

        Assert.Equal(new[] { "recovered-device" }, loaded.EnabledDeviceIds);
        Assert.NotNull(store.LastLoadNotice);
        Assert.Contains("recovered", store.LastLoadNotice!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("EnabledDeviceIds")]
    [InlineData("BufferSizes")]
    [InlineData("FullVolumeDeviceIds")]
    [InlineData("DeviceNames")]
    [InlineData("ChannelDisplayNames")]
    [InlineData("ChannelGains")]
    [InlineData("WindowPosition")]
    public void Load_RecoversFromBackup_WhenPrimaryHasNullRequiredMember(string memberName)
    {
        var store = new SettingsStore(_path);
        var good = new AppSettings();
        good.EnabledDeviceIds.Add("recovered-device");
        store.Save(good);
        store.Save(good);
        File.WriteAllText(_path, "{ \"" + memberName + "\": null }");

        AppSettings loaded = store.Load();

        Assert.Equal(new[] { "recovered-device" }, loaded.EnabledDeviceIds);
        Assert.NotNull(store.LastLoadNotice);
        Assert.Contains("damaged", store.LastLoadNotice!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recovered", store.LastLoadNotice!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("EnabledDeviceIds")]
    [InlineData("BufferSizes")]
    [InlineData("FullVolumeDeviceIds")]
    [InlineData("DeviceNames")]
    [InlineData("ChannelDisplayNames")]
    [InlineData("ChannelGains")]
    [InlineData("WindowPosition")]
    public void Load_ResetsToDefaults_WhenPrimaryHasNullRequiredMemberAndNoBackup(string memberName)
    {
        File.WriteAllText(_path, "{ \"" + memberName + "\": null }");
        var store = new SettingsStore(_path);

        AppSettings loaded = store.Load();

        Assert.Empty(loaded.EnabledDeviceIds);
        Assert.NotNull(store.LastLoadNotice);
        Assert.Contains("defaults", store.LastLoadNotice!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_AcceptsNullAppExecutablePath()
    {
        File.WriteAllText(_path, "{ \"AppExecutablePath\": null }");
        var store = new SettingsStore(_path);

        AppSettings loaded = store.Load();

        Assert.Null(loaded.AppExecutablePath);
        Assert.Null(store.LastLoadNotice);
    }

    [Fact]
    public void Load_ReportsReset_WhenNothingIsRecoverable()
    {
        File.WriteAllText(_path, "not json at all");
        var store = new SettingsStore(_path);

        AppSettings loaded = store.Load();

        Assert.Empty(loaded.EnabledDeviceIds);
        Assert.NotNull(store.LastLoadNotice);
        Assert.Contains("defaults", store.LastLoadNotice!, StringComparison.OrdinalIgnoreCase);
    }
}
