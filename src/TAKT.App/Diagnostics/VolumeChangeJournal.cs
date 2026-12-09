using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace TAKT.App.Diagnostics;

/// <summary>
/// One observed change to an endpoint's Windows volume.
/// </summary>
public readonly struct VolumeChangeRecord
{
    /// <summary>Creates a volume change record.</summary>
    /// <param name="deviceId">The endpoint whose level changed.</param>
    /// <param name="previousScalar">The level being replaced, or <see langword="null"/> when unknown.</param>
    /// <param name="scalar">The new level.</param>
    /// <param name="isMuted">Whether the endpoint is muted.</param>
    public VolumeChangeRecord(string deviceId, float? previousScalar, float scalar, bool isMuted)
    {
        DeviceId = deviceId;
        PreviousScalar = previousScalar;
        Scalar = scalar;
        IsMuted = isMuted;
    }

    /// <summary>Gets the endpoint whose level changed.</summary>
    public string DeviceId { get; }

    /// <summary>Gets the level this change replaced, when it was known.</summary>
    public float? PreviousScalar { get; }

    /// <summary>Gets the new level.</summary>
    public float Scalar { get; }

    /// <summary>Gets whether the endpoint is muted.</summary>
    public bool IsMuted { get; }
}

/// <summary>
/// Carries observed volume changes from the Core Audio notification callback to the UI thread.
/// </summary>
/// <remarks>
/// The notification callback is the one place every level change in the system becomes visible
/// to TAKT — the user's slider, a driver re-asserting, and TAKT's own writes all arrive there —
/// which makes it the only place that can answer why the volume moved. It is also an arbitrary
/// COM thread forbidden from blocking or re-entering COM, so it cannot touch a file. It records
/// here instead and the 4 Hz poll drains on the UI thread, where the app already does its I/O.
/// <para>
/// Bounded and non-blocking in both directions: a full journal drops its oldest entry and counts
/// the loss rather than growing without limit or stalling an audio callback. A diagnostics buffer
/// that can block the thing it observes is worse than no diagnostics.
/// </para>
/// </remarks>
public sealed class VolumeChangeJournal
{
    /// <summary>
    /// Entries retained before the oldest is dropped. At 4 Hz drains this is far more than a
    /// slider drag produces between ticks; it exists to bound a pathological re-assert loop.
    /// </summary>
    public const int Capacity = 256;

    private readonly ConcurrentQueue<VolumeChangeRecord> _records = new();
    private int _count;
    private long _dropped;

    /// <summary>Gets how many entries have been discarded for want of room.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Records one observed change. Safe to call from any thread, including a COM callback.
    /// </summary>
    /// <param name="record">The observed change.</param>
    public void Record(VolumeChangeRecord record)
    {
        _records.Enqueue(record);
        if (Interlocked.Increment(ref _count) <= Capacity)
        {
            return;
        }

        // Over capacity: shed the oldest so the newest is always retained. A re-assert loop
        // makes the most recent entries the interesting ones.
        if (_records.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _count);
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>
    /// Moves every pending entry into the caller's buffer.
    /// </summary>
    /// <param name="destination">Caller-owned buffer, appended to.</param>
    /// <returns>How many entries were drained.</returns>
    public int Drain(List<VolumeChangeRecord> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        int drained = 0;
        while (_records.TryDequeue(out VolumeChangeRecord record))
        {
            Interlocked.Decrement(ref _count);
            destination.Add(record);
            drained++;
        }

        return drained;
    }
}
