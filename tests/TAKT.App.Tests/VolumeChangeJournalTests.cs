using System.Collections.Generic;
using System.Linq;

using TAKT.App.Diagnostics;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers the buffer that carries observed volume changes from the Core Audio callback to the
/// UI thread.
/// </summary>
/// <remarks>
/// Its bounds are what matter. It is fed from a COM audio callback that may not block and may
/// not grow without limit, and a diagnostics buffer that can stall the thing it observes is
/// worse than no diagnostics at all. The attribution formatting is not asserted; the queue
/// behaviour is.
/// </remarks>
public sealed class VolumeChangeJournalTests
{
    private const string DeviceId = "{0.0.0.00000000}.{device}";

    private static VolumeChangeRecord Change(float from, float to)
    {
        return new VolumeChangeRecord(DeviceId, from, to, isMuted: false);
    }

    [Fact]
    public void Drain_ReturnsNothing_WhenNoChangesWereRecorded()
    {
        var journal = new VolumeChangeJournal();
        var buffer = new List<VolumeChangeRecord>();

        Assert.Equal(0, journal.Drain(buffer));
        Assert.Empty(buffer);
        Assert.Equal(0, journal.DroppedCount);
    }

    [Fact]
    public void Drain_ReturnsRecordsInOrder()
    {
        var journal = new VolumeChangeJournal();
        journal.Record(Change(1f, 0.5f));
        journal.Record(Change(0.5f, 0.25f));

        var buffer = new List<VolumeChangeRecord>();
        Assert.Equal(2, journal.Drain(buffer));
        Assert.Equal(new[] { 0.5f, 0.25f }, buffer.Select(record => record.Scalar));
        Assert.Equal(new float?[] { 1f, 0.5f }, buffer.Select(record => record.PreviousScalar));
    }

    [Fact]
    public void Drain_EmptiesTheJournal()
    {
        var journal = new VolumeChangeJournal();
        journal.Record(Change(1f, 0.5f));

        var buffer = new List<VolumeChangeRecord>();
        journal.Drain(buffer);
        buffer.Clear();

        Assert.Equal(0, journal.Drain(buffer));
    }

    [Fact]
    public void Record_DropsTheOldest_WhenOverCapacity()
    {
        var journal = new VolumeChangeJournal();
        for (int index = 0; index < VolumeChangeJournal.Capacity + 10; index++)
        {
            journal.Record(Change(index, index + 1));
        }

        var buffer = new List<VolumeChangeRecord>();
        journal.Drain(buffer);

        // The newest entries are the interesting ones in a re-assert loop, so shedding runs
        // from the front.
        Assert.Equal(VolumeChangeJournal.Capacity, buffer.Count);
        Assert.Equal(10, journal.DroppedCount);
        Assert.Equal(VolumeChangeJournal.Capacity + 10, buffer[^1].Scalar);
    }

    [Fact]
    public void Record_AcceptsMoreEntries_AfterADrain()
    {
        var journal = new VolumeChangeJournal();
        for (int index = 0; index < VolumeChangeJournal.Capacity; index++)
        {
            journal.Record(Change(index, index + 1));
        }

        var buffer = new List<VolumeChangeRecord>();
        journal.Drain(buffer);
        buffer.Clear();

        journal.Record(Change(1f, 0.5f));
        Assert.Equal(1, journal.Drain(buffer));
        Assert.Equal(0, journal.DroppedCount);
    }

    [Fact]
    public void Record_KeepsAnUnknownPreviousLevel()
    {
        // The first notification for an endpoint has nothing cached to compare against.
        var journal = new VolumeChangeJournal();
        journal.Record(new VolumeChangeRecord(DeviceId, previousScalar: null, scalar: 0.5f, isMuted: false));

        var buffer = new List<VolumeChangeRecord>();
        journal.Drain(buffer);

        Assert.Null(buffer[0].PreviousScalar);
    }
}
