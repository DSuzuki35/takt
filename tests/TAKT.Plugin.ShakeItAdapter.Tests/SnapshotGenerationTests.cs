using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;
using TAKT.Plugin.ShakeItAdapter;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using Xunit;

namespace TAKT.Plugin.ShakeItAdapter.Tests;

public unsafe sealed class SnapshotGenerationTests
{
    [Fact]
    public void OfflineCacheUsesGenerationZeroUntilALiveMapReplacesIt()
    {
        string mappingName = "Local\\TAKT.Tests.ProviderOfflineCache." + Guid.NewGuid().ToString("N");
        using var app = new TaktIpcApp(mappingName);
        using var service = new PluginIpcService(mappingName);
        var provider = new TaktChannelsInfoProvider(
            service,
            () => new[] { new ChannelInformation { Name = "Cached 1" } });
        service.Start();

        var cachedChannels = provider.GetChannelsForSnapshot(null!, out long cachedGeneration);

        Assert.Equal(0, cachedGeneration);
        Assert.Single(cachedChannels);
        Assert.Equal("Cached 1", cachedChannels[0].Name);

        WaitForFreshAttachment(app, service);
        long liveGeneration = app.ChannelMapWriter.Publish(
            new[] { CreateChannelMapEntry("Live 1") }, 1);
        var liveChannels = provider.GetChannelsForSnapshot(null!, out long observedGeneration);

        Assert.Equal(liveGeneration, observedGeneration);
        Assert.Single(liveChannels);
        Assert.Equal("Live 1", liveChannels[0].Name);
    }

    [Fact]
    public void ProviderRetainsTheLiveMapWhenHeartbeatReconnectsWithoutANewMap()
    {
        string mappingName = "Local\\TAKT.Tests.ProviderHeartbeatRecovery." + Guid.NewGuid().ToString("N");
        using var app = new TaktIpcApp(mappingName);
        using var service = new PluginIpcService(mappingName);
        var provider = new TaktChannelsInfoProvider(
            service,
            () => new[] { new ChannelInformation { Name = "Cached 1" } });
        service.Start();

        WaitForFreshAttachment(app, service);
        long liveGeneration = app.ChannelMapWriter.Publish(
            new[] { CreateChannelMapEntry("Live 1") }, 1);
        var liveChannels = provider.GetChannelsForSnapshot(null!, out long observedLiveGeneration);

        Assert.Equal(liveGeneration, observedLiveGeneration);
        Assert.Equal("Live 1", Assert.Single(liveChannels).Name);

        WaitForStaleHeartbeat(service);
        var offlineChannels = provider.GetChannelsForSnapshot(null!, out long offlineGeneration);

        Assert.Equal(liveGeneration, offlineGeneration);
        Assert.Equal("Live 1", Assert.Single(offlineChannels).Name);

        WaitForFreshAttachment(app, service);
        var recoveredChannels = provider.GetChannelsForSnapshot(null!, out long recoveredGeneration);

        Assert.Equal(liveGeneration, recoveredGeneration);
        Assert.Equal("Live 1", Assert.Single(recoveredChannels).Name);

        long nextGeneration = app.ChannelMapWriter.Publish(
            new[] { CreateChannelMapEntry("Live 2"), CreateChannelMapEntry("Live 3") }, 2);
        var nextChannels = provider.GetChannelsForSnapshot(null!, out long observedNextGeneration);

        Assert.Equal(nextGeneration, observedNextGeneration);
        Assert.Collection(
            nextChannels,
            channel => Assert.Equal("Live 2", channel.Name),
            channel => Assert.Equal("Live 3", channel.Name));
    }

    [Fact]
    public void ProviderRefreshDoesNotMutateTheChannelsCapturedWithAnOlderGeneration()
    {
        string mappingName = "Local\\TAKT.Tests.ProviderSnapshot." + Guid.NewGuid().ToString("N");
        using var app = new TaktIpcApp(mappingName);
        using var service = new PluginIpcService(mappingName);
        var provider = new TaktChannelsInfoProvider(service);
        service.Start();

        WaitForFreshAttachment(app, service);
        long firstGeneration = app.ChannelMapWriter.Publish(
            new[] { CreateChannelMapEntry("First 1") }, 1);
        var capturedChannels = provider.GetChannelsForSnapshot(null!, out long capturedGeneration);

        long secondGeneration = app.ChannelMapWriter.Publish(
            new[] { CreateChannelMapEntry("Second 1"), CreateChannelMapEntry("Second 2") }, 2);
        List<ChannelInformation>? refreshedChannels = null;
        long refreshedGeneration = 0;
        var refresh = new Thread(() => refreshedChannels = provider.GetChannelsForSnapshot(null!, out refreshedGeneration));
        refresh.Start();
        Assert.True(refresh.Join(TimeSpan.FromSeconds(2)), "The provider refresh did not complete.");

        Assert.Equal(firstGeneration, capturedGeneration);
        Assert.Single(capturedChannels);
        Assert.Equal("First 1", capturedChannels[0].Name);
        Assert.NotEqual(capturedGeneration, secondGeneration);
        Assert.Equal(secondGeneration, refreshedGeneration);
        Assert.NotNull(refreshedChannels);
        Assert.Collection(
            refreshedChannels!,
            channel => Assert.Equal("Second 1", channel.Name),
            channel => Assert.Equal("Second 2", channel.Name));
    }

    [Fact]
    public void PublishSnapshotRetainsTheBatchGenerationAfterTheAppMapAdvances()
    {
        string mappingName = "Local\\TAKT.Tests.PluginSnapshot." + Guid.NewGuid().ToString("N");
        using var app = new TaktIpcApp(mappingName);
        using var service = new PluginIpcService(mappingName);
        service.Start();

        WaitForFreshAttachment(app, service);

        long capturedGeneration = app.ChannelMapWriter.Publish(Array.Empty<ChannelMapEntry>(), 0);
        long laterGeneration = app.ChannelMapWriter.Publish(Array.Empty<ChannelMapEntry>(), 0);
        var source = new[] { new VoiceSnapshotEntry { VoiceId = 1, TargetChannel = 0, Gain = 1f, Frequency = 80f } };
        var destination = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];

        Assert.True(service.PublishSnapshot(capturedGeneration, Stopwatch.GetTimestamp(), source, source.Length));
        Assert.True(app.SnapshotReader.TryRead(destination, out long observedGeneration, out _, out int count));
        Assert.Equal(1, count);
        Assert.Equal(capturedGeneration, observedGeneration);
        Assert.NotEqual(laterGeneration, observedGeneration);
    }

    private static void WaitForFreshAttachment(TaktIpcApp app, PluginIpcService service)
    {
        Assert.True(SpinWait.SpinUntil(
            () =>
            {
                app.AppHeartbeat.Beat();
                return service.IsAppConnected;
            },
            TimeSpan.FromSeconds(4)),
            "The in-memory app mapping did not attach with a fresh heartbeat.");
    }

    private static void WaitForStaleHeartbeat(PluginIpcService service)
    {
        Assert.True(SpinWait.SpinUntil(
            () => !service.IsAppConnected,
            TimeSpan.FromSeconds(4)),
            "The app heartbeat did not become stale.");
    }

    private static ChannelMapEntry CreateChannelMapEntry(string name)
    {
        var entry = new ChannelMapEntry();
        char* destination = entry.Name;
        for (int index = 0; index < name.Length; index++)
        {
            destination[index] = name[index];
        }

        return entry;
    }
}
