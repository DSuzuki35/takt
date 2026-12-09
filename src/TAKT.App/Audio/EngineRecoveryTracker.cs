using System;
using System.Collections.Generic;

namespace TAKT.App.Audio;

/// <summary>
/// Decides when a stopped-by-surprise engine should be reopened, and when to stop trying.
/// </summary>
/// <remarks>
/// An exclusive stream can die for reasons that have nothing to do with the device being gone.
/// NAudio's exclusive event-sync playback loop waits only <c>3 × latencyMilliseconds</c> for
/// the driver's buffer event and then writes a full buffer regardless of whether the driver
/// released one; at the 3 ms default that is a 9 ms window, and an interface that misses it
/// once throws out of the render loop and lands here. Before v0.7.1 that single miss was
/// terminal — the engine went <see cref="AudioEngineState.Invalidated" /> and nothing ever
/// restarted it, so a device that hiccupped once an hour was simply gone until the user
/// noticed and intervened.
/// <para>
/// The bound is on <em>consecutive</em> attempts, not lifetime attempts. A device that fails
/// five times in twenty seconds is genuinely broken and gets left alone with its failure
/// reason on display; a device that drops once and then runs clean for a minute has its budget
/// returned, so an occasional hiccup stays recoverable forever without ever becoming an
/// unbounded retry loop.
/// </para>
/// <para>
/// Not thread-safe: driven from the UI thread's existing status poll, like the rest of the
/// engine lifecycle.
/// </para>
/// </remarks>
public sealed class EngineRecoveryTracker
{
    /// <summary>Consecutive failed reopen attempts before an engine is left alone.</summary>
    public const int MaxConsecutiveAttempts = 5;

    /// <summary>How long an engine must run cleanly before its attempt budget is returned.</summary>
    public const int StabilityWindowMilliseconds = 60_000;

    /// <summary>Delay before each attempt, indexed by attempts already made.</summary>
    private static readonly int[] BackoffMilliseconds = { 0, 1_000, 2_000, 5_000, 10_000 };

    private readonly Func<long> _millisecondsProvider;
    private readonly Dictionary<string, Record> _records = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a tracker.
    /// </summary>
    /// <param name="millisecondsProvider">
    /// Monotonic millisecond source; defaults to <see cref="Environment.TickCount64" />.
    /// Tests supply their own so backoff can be driven without waiting.
    /// </param>
    public EngineRecoveryTracker(Func<long>? millisecondsProvider = null)
    {
        _millisecondsProvider = millisecondsProvider ?? (static () => Environment.TickCount64);
    }

    /// <summary>
    /// Gets the delay applied before the attempt following the given number of attempts.
    /// </summary>
    /// <param name="attemptsMade">Consecutive attempts already made.</param>
    /// <returns>The backoff in milliseconds.</returns>
    public static int GetBackoffMilliseconds(int attemptsMade)
    {
        if (attemptsMade <= 0)
        {
            return BackoffMilliseconds[0];
        }

        return attemptsMade < BackoffMilliseconds.Length
            ? BackoffMilliseconds[attemptsMade]
            : BackoffMilliseconds[^1];
    }

    /// <summary>
    /// Decides whether the caller should reopen this engine now.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="state">The engine's current state.</param>
    /// <returns><see langword="true"/> when a reopen should be attempted immediately.</returns>
    public bool ShouldRestart(string deviceId, AudioEngineState state)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        long now = _millisecondsProvider();
        if (!_records.TryGetValue(deviceId, out Record record))
        {
            record = new Record();
        }

        switch (state)
        {
            case AudioEngineState.Running:
                // A clean run for the stability window means whatever went wrong was a
                // transient, and the engine has earned its attempt budget back.
                if (record.Attempts > 0 && now - record.LastAttemptMilliseconds >= StabilityWindowMilliseconds)
                {
                    record = new Record();
                    _records[deviceId] = record;
                }

                return false;

            case AudioEngineState.Failed:
            case AudioEngineState.Invalidated:
                break;

            default:
                // Disabled, Stopped and Starting are all either deliberate or in flight.
                // Stop() is how the user and shutdown take a device out of service, and
                // reopening behind them would be a bug, not a recovery.
                return false;
        }

        if (record.Attempts >= MaxConsecutiveAttempts)
        {
            return false;
        }

        // The first failure is retried at once: the 4 Hz poll already spaces attempts far
        // enough apart that an immediate reopen is the difference between a quarter-second
        // gap and a dead device.
        if (record.Attempts == 0)
        {
            return true;
        }

        return now - record.LastAttemptMilliseconds >= GetBackoffMilliseconds(record.Attempts);
    }

    /// <summary>
    /// Records that the caller attempted a reopen.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    public void RecordAttempt(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        // A successful reopen still counts against the budget until the engine proves it can
        // hold the stream for the stability window: a device that reopens and dies a second
        // later would otherwise restart forever, one attempt per failure, never accumulating
        // any. Only sustained clean running clears the count.
        _records.TryGetValue(deviceId, out Record record);
        _records[deviceId] = new Record
        {
            Attempts = record.Attempts + 1,
            LastAttemptMilliseconds = _millisecondsProvider(),
        };
    }

    /// <summary>
    /// Gets whether this engine has exhausted its consecutive-attempt budget.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <returns><see langword="true"/> when no further attempts will be made.</returns>
    public bool HasGivenUp(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return _records.TryGetValue(deviceId, out Record record)
            && record.Attempts >= MaxConsecutiveAttempts;
    }

    /// <summary>
    /// Claims the right to report, once, that this engine has been given up on.
    /// </summary>
    /// <remarks>
    /// The give-up notice cannot be tied to a failed reopen. The budget is spent by
    /// <see cref="RecordAttempt" /> whether or not the attempt succeeded, so an engine whose
    /// fifth attempt opens cleanly and then collapses inside the stability window is refused
    /// by <see cref="ShouldRestart" /> without any attempt ever failing — silently abandoned,
    /// still displaying whatever reason it stopped with. Reporting from the refusal path
    /// instead needs this latch, because that path runs at 4 Hz forever.
    /// </remarks>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <returns><see langword="true"/> exactly once per exhausted budget.</returns>
    public bool TryReportGivenUp(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        if (!_records.TryGetValue(deviceId, out Record record)
            || record.Attempts < MaxConsecutiveAttempts
            || record.GivenUpReported)
        {
            return false;
        }

        record.GivenUpReported = true;
        _records[deviceId] = record;
        return true;
    }

    /// <summary>
    /// Gets the consecutive attempts recorded for one engine.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <returns>The attempt count, or zero when untracked.</returns>
    public int GetAttempts(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return _records.TryGetValue(deviceId, out Record record) ? record.Attempts : 0;
    }

    /// <summary>
    /// Drops tracking for one device, returning it to a full attempt budget.
    /// </summary>
    /// <remarks>
    /// Called when an engine is rebuilt — which is what changing a device's buffer does. That
    /// change is precisely the user's response to a device TAKT gave up on, so it must not be
    /// met with a tracker that has already written the device off.
    /// </remarks>
    /// <param name="deviceId">Stable endpoint ID.</param>
    public void Forget(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        _records.Remove(deviceId);
    }

    /// <summary>
    /// Drops tracking for devices that are no longer configured, so an endpoint the user
    /// disables and later re-enables starts with a full budget.
    /// </summary>
    /// <param name="deviceIds">The device IDs still configured.</param>
    public void Retain(IEnumerable<string> deviceIds)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);

        var keep = new HashSet<string>(deviceIds, StringComparer.Ordinal);
        List<string>? stale = null;
        foreach (string tracked in _records.Keys)
        {
            if (!keep.Contains(tracked))
            {
                (stale ??= new List<string>()).Add(tracked);
            }
        }

        if (stale == null)
        {
            return;
        }

        foreach (string deviceId in stale)
        {
            _records.Remove(deviceId);
        }
    }

    private struct Record
    {
        public int Attempts;
        public long LastAttemptMilliseconds;
        public bool GivenUpReported;
    }
}
