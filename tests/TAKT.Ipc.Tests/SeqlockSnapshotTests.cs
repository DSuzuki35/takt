using System;
using System.Threading;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;
using Xunit;

namespace TAKT.Ipc.Tests;

public class SeqlockSnapshotTests
{
    [Fact]
    public void SnapshotPublishSignalsTheNamedPumpEvent()
    {
        using var app = CreateApp(out TaktIpcPlugin plugin);
        using (plugin)
        {
            plugin.SnapshotWriter.Publish(7, 1, Array.Empty<VoiceSnapshotEntry>(), 0);

            Assert.True(app.SnapshotSignal.WaitOne(TimeSpan.FromSeconds(1)));
            Assert.False(app.SnapshotSignal.WaitOne(TimeSpan.FromMilliseconds(10)));
        }
    }

    [Fact]
    public void SnapshotReaderDrainsToNewestAndSkipsUnreadSnapshots()
    {
        using var app = CreateApp(out TaktIpcPlugin plugin);
        using (plugin)
        {
            var source = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
            var destination = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];

            FillPattern(source, 1);
            plugin.SnapshotWriter.Publish(7, 1, source, source.Length);
            FillPattern(source, 2);
            plugin.SnapshotWriter.Publish(8, 2, source, source.Length);
            FillPattern(source, 3);
            plugin.SnapshotWriter.Publish(9, 3, source, source.Length);

            Assert.True(app.SnapshotReader.TryRead(destination, out long mapVersion, out long timestamp, out int count));
            Assert.Equal(9, mapVersion);
            Assert.Equal(3, timestamp);
            Assert.Equal(ProtocolConstants.MaxVoices, count);
            AssertPattern(destination, timestamp, count);
            Assert.False(app.SnapshotReader.TryRead(destination, out _, out _, out _));
        }
    }

    [Fact]
    public void SnapshotReaderRealProducerConsumerNeverObserveMixedSnapshotPatterns()
    {
        using var app = CreateApp(out TaktIpcPlugin plugin);
        using (plugin)
        {
            var source = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
            var destination = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
            var producerDone = new ManualResetEventSlim(false);
            Exception? producerError = null;
            Exception? consumerError = null;
            int observedSnapshots = 0;
            const int Generations = 2_000;

            var producer = new Thread(() =>
            {
                try
                {
                    for (int generation = 1; generation <= Generations; generation++)
                    {
                        FillPattern(source, generation);
                        plugin.SnapshotWriter.Publish(generation + 10_000, generation, source, source.Length);
                    }
                }
                catch (Exception exception)
                {
                    producerError = exception;
                }
                finally
                {
                    producerDone.Set();
                }
            });

            var consumer = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        bool hasSnapshot = app.SnapshotReader.TryRead(destination, out long mapVersion, out long timestamp, out int count);
                        if (hasSnapshot)
                        {
                            Assert.Equal(timestamp + 10_000, mapVersion);
                            AssertPattern(destination, timestamp, count);
                            Interlocked.Increment(ref observedSnapshots);
                        }
                        else if (producerDone.IsSet)
                        {
                            break;
                        }
                        else
                        {
                            Thread.Yield();
                        }
                    }
                }
                catch (Exception exception)
                {
                    consumerError = exception;
                }
            });

            consumer.Start();
            producer.Start();

            Assert.True(producer.Join(TimeSpan.FromSeconds(10)), "The snapshot producer did not finish.");
            Assert.True(consumer.Join(TimeSpan.FromSeconds(10)), "The snapshot consumer did not finish.");
            producerDone.Dispose();

            Assert.Null(producerError);
            Assert.Null(consumerError);
            Assert.True(observedSnapshots > 0, "The consumer did not observe any complete snapshots.");
        }
    }

    private static TaktIpcApp CreateApp(out TaktIpcPlugin plugin)
    {
        string mappingName = "Local\\TAKT.Tests.Snapshot." + Guid.NewGuid().ToString("N");
        var app = new TaktIpcApp(mappingName);
        plugin = new TaktIpcPlugin(mappingName);
        Assert.True(plugin.TryAttach(out string reason), reason);
        return app;
    }

    private static void FillPattern(VoiceSnapshotEntry[] entries, int generation)
    {
        for (int index = 0; index < entries.Length; index++)
        {
            entries[index].VoiceId = generation;
            entries[index].TargetChannel = index;
            entries[index].Gain = generation;
            entries[index].Frequency = generation + (index / 1000f);
        }
    }

    private static void AssertPattern(VoiceSnapshotEntry[] entries, long timestamp, int count)
    {
        Assert.Equal(ProtocolConstants.MaxVoices, count);
        int generation = checked((int)timestamp);
        for (int index = 0; index < count; index++)
        {
            Assert.Equal(generation, entries[index].VoiceId);
            Assert.Equal(index, entries[index].TargetChannel);
            Assert.Equal(generation, entries[index].Gain);
            Assert.Equal(generation + (index / 1000f), entries[index].Frequency);
        }
    }
}
