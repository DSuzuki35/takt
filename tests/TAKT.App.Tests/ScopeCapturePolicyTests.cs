using System;
using System.Reflection;

using NAudio.Wave;

using TAKT.App.Audio;
using TAKT.App.UI;
using TAKT.Ipc.Protocol;

using Xunit;

namespace TAKT.App.Tests;

public sealed class ScopeCapturePolicyTests
{
    [Theory]
    [InlineData(true, AppPage.Overview, true)]
    [InlineData(true, AppPage.ChannelsAndDynamics, true)]
    [InlineData(true, AppPage.OutputDevices, false)]
    [InlineData(true, AppPage.Diagnostics, false)]
    [InlineData(true, AppPage.Settings, false)]
    [InlineData(false, AppPage.Overview, false)]
    [InlineData(false, AppPage.ChannelsAndDynamics, false)]
    [InlineData(false, AppPage.OutputDevices, false)]
    [InlineData(false, AppPage.Diagnostics, false)]
    [InlineData(false, AppPage.Settings, false)]
    public void ScopeCaptureMatchesVisibleScopePages(bool visible, AppPage page, bool expected)
        => Assert.Equal(expected, ScopeCapturePolicy.IsNeeded(visible, page));

    [Fact]
    public void ScopeCaptureDisableDropsSamplesAndReenableStartsWithFreshTaps()
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("scope-test", "Scope test", 1));
        ISampleProvider provider = CreateInMemoryProvider(engine);
        float[] block = new float[200];

        Assert.True(engine.Synthesizer.SubmitSnapshot(
            new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } },
            1));
        provider.Read(block, 0, block.Length);
        Assert.Null(GetTap(engine, "_scopeTap"));
        Assert.Null(GetTap(engine, "_preDynamicsScopeTap"));

        engine.SetScopeCaptureEnabled(true);
        ChannelScopeTap firstOutputTap = Assert.IsType<ChannelScopeTap>(GetTap(engine, "_scopeTap"));
        ChannelScopeTap firstPreDynamicsTap = Assert.IsType<ChannelScopeTap>(GetTap(engine, "_preDynamicsScopeTap"));
        Assert.False(firstOutputTap.TryCopy(0, new float[1]));
        Assert.False(firstPreDynamicsTap.TryCopy(0, new float[1]));

        provider.Read(block, 0, block.Length);
        Assert.True(firstOutputTap.TryCopy(0, new float[1]));
        Assert.True(firstPreDynamicsTap.TryCopy(0, new float[1]));

        engine.SetScopeCaptureEnabled(false);
        Assert.Null(GetTap(engine, "_scopeTap"));
        Assert.Null(GetTap(engine, "_preDynamicsScopeTap"));

        engine.SetScopeCaptureEnabled(true);
        ChannelScopeTap secondOutputTap = Assert.IsType<ChannelScopeTap>(GetTap(engine, "_scopeTap"));
        ChannelScopeTap secondPreDynamicsTap = Assert.IsType<ChannelScopeTap>(GetTap(engine, "_preDynamicsScopeTap"));
        Assert.NotSame(firstOutputTap, secondOutputTap);
        Assert.NotSame(firstPreDynamicsTap, secondPreDynamicsTap);
        Assert.False(secondOutputTap.TryCopy(0, new float[1]));
        Assert.False(secondPreDynamicsTap.TryCopy(0, new float[1]));

        provider.Read(block, 0, block.Length);
        Assert.True(secondOutputTap.TryCopy(0, new float[1]));
        Assert.True(secondPreDynamicsTap.TryCopy(0, new float[1]));
    }

    private static ISampleProvider CreateInMemoryProvider(RenderEngine engine)
    {
        Type providerType = typeof(RenderEngine).GetNestedType("VoiceSampleProvider", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Could not locate the in-memory render provider.");
        return (ISampleProvider)(Activator.CreateInstance(providerType, engine, 48_000, 1)
            ?? throw new InvalidOperationException("Could not construct the in-memory render provider."));
    }

    private static object? GetTap(RenderEngine engine, string fieldName) =>
        typeof(RenderEngine).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(engine);
}
