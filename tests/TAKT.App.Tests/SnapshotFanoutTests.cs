using System;
using System.Diagnostics;
using System.Reflection;

using TAKT.App.Audio;
using TAKT.App.Ipc;
using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;

using Xunit;

namespace TAKT.App.Tests;

public sealed class SnapshotFanoutTests
{
    [Fact]
    public void SnapshotDeliveryFansOutPoolTargetsToTheirOwningEngines()
    {
        using var firstEngine = new RenderEngine(new AudioDeviceInfo("first", "First", 2));
        using var secondEngine = new RenderEngine(new AudioDeviceInfo("second", "Second", 2));
        var pool = new[]
        {
            new AudioChannelInfo(0, "first", 0, 1, "first-2", "First 2"),
            new AudioChannelInfo(1, "second", 1, 0, "second-1", "Second 1"),
        };
        var buffers = new[]
        {
            new AppIpcService.EngineSnapshotBuffer(firstEngine),
            new AppIpcService.EngineSnapshotBuffer(secondEngine),
        };
        var snapshot = new[]
        {
            new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 0.5f, Frequency = 80f },
            new VoiceSnapshotEntry { VoiceId = 2, TargetChannel = 1, Gain = 0.5f, Frequency = 120f },
        };

        bool delivered = AppIpcService.TryDeliverSnapshot(
            snapshot, snapshot.Length, heartbeatFresh: true, snapshotChannelMapVersion: 4,
            snapshotQpcTimestamp: 1_000, nowQpcTimestamp: 1_000,
            new AppIpcService.PublishedRouting(4, pool, buffers));
        Assert.True(delivered);
        firstEngine.Synthesizer.RenderAdditive(new float[2], 0, 1);
        secondEngine.Synthesizer.RenderAdditive(new float[2], 0, 1);

        Assert.True(firstEngine.IsChannelActive(1));
        Assert.False(firstEngine.IsChannelActive(0));
        Assert.True(secondEngine.IsChannelActive(0));
        Assert.False(secondEngine.IsChannelActive(1));
    }

    [Fact]
    public void SnapshotDeliveryRejectsOldGenerationBeforeItCanTargetReplacementPool()
    {
        using var secondEngine = new RenderEngine(new AudioDeviceInfo("second", "Second", 2));
        var newPool = new[] { new AudioChannelInfo(0, "second", 0, 0, "second-1", "Second 1") };
        var buffers = new[] { new AppIpcService.EngineSnapshotBuffer(secondEngine) };
        var snapshot = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };

        bool delivered = AppIpcService.TryDeliverSnapshot(
            snapshot, 1, heartbeatFresh: true, snapshotChannelMapVersion: 4,
            snapshotQpcTimestamp: 1_000, nowQpcTimestamp: 1_000,
            new AppIpcService.PublishedRouting(5, newPool, buffers));

        Assert.False(delivered);
        secondEngine.Synthesizer.RenderAdditive(new float[2], 0, 1);
        Assert.False(secondEngine.IsChannelActive(0));
    }

    [Fact]
    public void PumpIterationRejectedSnapshotWithoutDiagnosticsDoesNotClearTheCurrentVoice()
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("amp", "Amp", 2));
        using var controller = new AudioEngineController();
        using var service = new AppIpcService(controller, "Local\\TAKT.Tests.RejectedSnapshot." + Guid.NewGuid().ToString("N"));
        using var plugin = new TaktIpcPlugin(service.Ipc.InstanceMappingName);

        SetControllerRouting(controller, engine, "amp", configurationVersion: 10);
        long generation = service.PublishChannelMap();
        var validSnapshot = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };
        Assert.True(plugin.TryAttach(out string reason), reason);
        SetField(service, "_pluginHeartbeatFresh", 1);
        long now = Stopwatch.GetTimestamp();
        Assert.True(service.TryDeliverCurrentSnapshot(validSnapshot, 1, generation, now, now));
        engine.Synthesizer.RenderAdditive(new float[960], 0, 480);
        float gainBeforeRejection = engine.Synthesizer.GetCurrentGain(1);
        Assert.True(gainBeforeRejection > 0f);

        plugin.SnapshotWriter.Publish(
            generation + 1,
            Stopwatch.GetTimestamp(),
            new[] { new VoiceSnapshotEntry { VoiceId = 2, TargetChannel = 0, Gain = 1f, Frequency = 80f } },
            1);
        InvokePumpIteration(service);
        engine.Synthesizer.RenderAdditive(new float[960], 0, 480);

        Assert.Equal(gainBeforeRejection, engine.Synthesizer.GetCurrentGain(1));
    }

    [Fact]
    public void CurrentRouteRejectsAnOlderGenerationAfterPublishingANewerMap()
    {
        using var controller = new AudioEngineController();
        using var service = new AppIpcService(controller, "Local\\TAKT.Tests.CurrentRoute." + Guid.NewGuid().ToString("N"));
        long firstGeneration = service.PublishChannelMap();
        long secondGeneration = service.PublishChannelMap();
        var snapshot = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };
        SetField(service, "_pluginHeartbeatFresh", 1);

        bool delivered = service.TryDeliverCurrentSnapshot(
            snapshot, 1, firstGeneration,
            snapshotQpcTimestamp: 1_000, nowQpcTimestamp: 1_000);

        Assert.NotEqual(firstGeneration, secondGeneration);
        Assert.False(delivered);
    }

    [Fact]
    public void PumpIterationRejectsOldRouteSnapshotAndStillPumpsTheCurrentDiagnosticTone()
    {
        using var firstEngine = new RenderEngine(new AudioDeviceInfo("amp-a", "Amp A", 2));
        using var secondEngine = new RenderEngine(new AudioDeviceInfo("amp-b", "Amp B", 2));
        using var controller = new AudioEngineController();
        using var service = new AppIpcService(controller, "Local\\TAKT.Tests.PumpRoute." + Guid.NewGuid().ToString("N"));
        using var plugin = new TaktIpcPlugin(service.Ipc.InstanceMappingName);

        SetControllerRouting(controller, firstEngine, "amp-a", configurationVersion: 10);
        long firstGeneration = service.PublishChannelMap();
        SetControllerRouting(controller, secondEngine, "amp-b", configurationVersion: 11);
        long secondGeneration = service.PublishChannelMap();
        secondEngine.RequestTestTone(1_000, targetChannel: 0, frequency: 80f);
        Assert.True(plugin.TryAttach(out string reason), reason);
        plugin.SnapshotWriter.Publish(
            firstGeneration,
            Stopwatch.GetTimestamp(),
            new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } },
            1);
        SetField(service, "_pluginHeartbeatFresh", 1);

        InvokePumpIteration(service);
        firstEngine.Synthesizer.RenderAdditive(new float[2], 0, 1);
        secondEngine.Synthesizer.RenderAdditive(new float[2], 0, 1);

        Assert.NotEqual(firstGeneration, secondGeneration);
        Assert.False(firstEngine.IsChannelActive(0));
        Assert.True(secondEngine.IsChannelActive(0));
    }

    [Fact]
    public void SnapshotDeliveryRejectsStaleHeartbeatAfterFade()
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("engine", "Engine", 2));
        var pool = new[] { new AudioChannelInfo(0, "engine", 0, 0, "engine-1", "Engine 1") };
        var buffers = new[] { new AppIpcService.EngineSnapshotBuffer(engine) };
        var snapshot = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };

        engine.FadeAllVoices();
        bool delivered = AppIpcService.TryDeliverSnapshot(
            snapshot, 1, heartbeatFresh: false, snapshotChannelMapVersion: 5,
            snapshotQpcTimestamp: 1_000, nowQpcTimestamp: 1_000,
            new AppIpcService.PublishedRouting(5, pool, buffers));

        Assert.False(delivered);
        for (int block = 0; block < 300; block++)
        {
            engine.Synthesizer.Render(new float[960], 480);
        }

        Assert.False(engine.IsChannelActive(0));
    }

    [Fact]
    public void SnapshotDeliveryRequiresARecentNonFutureTimestamp()
    {
        long timeoutTicks = Stopwatch.Frequency * AppIpcService.PluginHeartbeatTimeoutMilliseconds / 1000;
        AssertTimestampAcceptance(0, timeoutTicks * 3, expected: false);
        AssertTimestampAcceptance(timeoutTicks * 3 + 1, timeoutTicks * 3, expected: false);
        AssertTimestampAcceptance(timeoutTicks * 2, timeoutTicks * 3, expected: true);
        AssertTimestampAcceptance(timeoutTicks * 2 - 1, timeoutTicks * 3, expected: false);
    }

    [Fact]
    public void SnapshotDeliveryDoesNotResurrectAnExpiredSnapshotAfterHeartbeatReconnects()
    {
        long timeoutTicks = Stopwatch.Frequency * AppIpcService.PluginHeartbeatTimeoutMilliseconds / 1000;
        AssertTimestampAcceptance(timeoutTicks - 1, timeoutTicks * 2, expected: false);
    }

    private static void AssertTimestampAcceptance(long timestamp, long now, bool expected)
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("engine", "Engine", 2));
        var pool = new[] { new AudioChannelInfo(0, "engine", 0, 0, "engine-1", "Engine 1") };
        var buffers = new[] { new AppIpcService.EngineSnapshotBuffer(engine) };
        var snapshot = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };

        bool delivered = AppIpcService.TryDeliverSnapshot(
            snapshot, 1, heartbeatFresh: true, snapshotChannelMapVersion: 5,
            snapshotQpcTimestamp: timestamp, nowQpcTimestamp: now,
            new AppIpcService.PublishedRouting(5, pool, buffers));

        Assert.Equal(expected, delivered);
    }

    private static void SetControllerRouting(
        AudioEngineController controller,
        RenderEngine engine,
        string deviceId,
        int configurationVersion)
    {
        SetField(controller, "_engines", new[] { engine });
        SetField(
            controller,
            "_channelPool",
            new[] { new AudioChannelInfo(0, deviceId, 0, 0, deviceId + "-1", deviceId + " 1") });
        SetField(controller, "_configurationVersion", configurationVersion);
    }

    private static void InvokePumpIteration(AppIpcService service)
    {
        MethodInfo? method = typeof(AppIpcService).GetMethod("PumpSnapshotIteration", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(service, null);
    }

    private static void SetField(object instance, string name, object value)
    {
        FieldInfo? field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(instance, value);
    }
}
