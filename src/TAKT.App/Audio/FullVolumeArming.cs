using System;
using System.Collections.Generic;

namespace TAKT.App.Audio;

/// <summary>
/// Decides when a level drop is TAKT's doing rather than the user's.
/// </summary>
/// <remarks>
/// v0.6.6 held the volume unconditionally: any reading below full scale was corrected within
/// 250 ms, so a deliberate turn-down was reverted five times and then blamed on the hardware.
/// The hold only ever had a claim on one thing — the level moving because TAKT took the device
/// — so that is the only thing it now acts on. Each engine start captures the level from the
/// monitor's cache immediately <em>before</em> the exclusive stream opens and arms a window
/// after it; a reading inside the window that has fallen below the snapshot is TAKT's to fix,
/// and everything else belongs to whoever moved it.
/// </remarks>
public sealed class FullVolumeArming
{
    /// <summary>
    /// How long after a stream opens a drop is still attributable to that open.
    /// </summary>
    /// <remarks>
    /// Ten poll ticks: comfortably longer than the exclusive open and the driver's own
    /// settling, long enough that a re-assertion arriving a few hundred milliseconds after a
    /// correction still lands inside it, and short enough that a user reaching for the slider
    /// afterwards is never fought.
    /// </remarks>
    public const long WindowMilliseconds = 2500;

    private readonly object _gate = new();
    private readonly Dictionary<string, ArmState> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// Records the level an endpoint sat at immediately before its stream opened.
    /// </summary>
    /// <remarks>
    /// Must be called synchronously before the open, not marshalled: a snapshot taken after
    /// the stream has already moved the level captures the very thing it exists to detect.
    /// </remarks>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <param name="scalar">The cached level, or <see langword="null"/> when the endpoint has none.</param>
    public void RecordPreOpenLevel(string deviceId, float? scalar)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        lock (_gate)
        {
            _states.TryGetValue(deviceId, out ArmState previous);
            _states[deviceId] = new ArmState(scalar, previous.ArmedAtMilliseconds);
        }
    }

    /// <summary>
    /// Opens the correction window for an endpoint whose stream has just opened.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <param name="nowMilliseconds">The caller's monotonic clock reading.</param>
    public void Arm(string deviceId, long nowMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        lock (_gate)
        {
            _states.TryGetValue(deviceId, out ArmState previous);
            _states[deviceId] = new ArmState(previous.PreOpenScalar, nowMilliseconds);
        }
    }

    /// <summary>
    /// Gets whether the correction window is currently open for an endpoint.
    /// </summary>
    /// <remarks>
    /// The window is never closed early. An immediate read-back proves the driver accepted a
    /// value, not that the value will survive — a driver can report full scale and re-assert
    /// its own level moments later, and disarming on the first success would close the window
    /// before that second reassertion could be seen or counted.
    /// </remarks>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <param name="nowMilliseconds">The caller's monotonic clock reading.</param>
    /// <returns><see langword="true" /> while the window is open.</returns>
    public bool IsArmed(string deviceId, long nowMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        lock (_gate)
        {
            return _states.TryGetValue(deviceId, out ArmState state)
                && state.ArmedAtMilliseconds is { } armedAt
                && nowMilliseconds - armedAt < WindowMilliseconds;
        }
    }

    /// <summary>
    /// Gets the level captured before an endpoint's stream last opened.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <returns>The pre-open level, or <see langword="null"/> when none was captured.</returns>
    public float? GetPreOpenLevel(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        lock (_gate)
        {
            return _states.TryGetValue(deviceId, out ArmState state) ? state.PreOpenScalar : null;
        }
    }

    /// <summary>
    /// Gets how long ago an endpoint's window was armed, for the diagnostic log.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <param name="nowMilliseconds">The caller's monotonic clock reading.</param>
    /// <returns>Milliseconds since arming, or <see langword="null"/> when never armed.</returns>
    public long? MillisecondsSinceArmed(string deviceId, long nowMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        lock (_gate)
        {
            return _states.TryGetValue(deviceId, out ArmState state) && state.ArmedAtMilliseconds is { } armedAt
                ? nowMilliseconds - armedAt
                : null;
        }
    }

    /// <summary>
    /// Drops state for endpoints that are no longer present, mirroring
    /// <see cref="FullVolumeGuard.RetainOnly" />.
    /// </summary>
    /// <param name="presentDeviceIds">The endpoint IDs currently on screen.</param>
    public void RetainOnly(IReadOnlyCollection<string> presentDeviceIds)
    {
        ArgumentNullException.ThrowIfNull(presentDeviceIds);

        var present = new HashSet<string>(presentDeviceIds, StringComparer.Ordinal);
        lock (_gate)
        {
            List<string>? gone = null;
            foreach (string tracked in _states.Keys)
            {
                if (!present.Contains(tracked))
                {
                    (gone ??= new List<string>()).Add(tracked);
                }
            }

            if (gone == null)
            {
                return;
            }

            foreach (string id in gone)
            {
                _states.Remove(id);
            }
        }
    }

    /// <summary>One endpoint's pre-open level and window start.</summary>
    private readonly struct ArmState
    {
        public ArmState(float? preOpenScalar, long? armedAtMilliseconds)
        {
            PreOpenScalar = preOpenScalar;
            ArmedAtMilliseconds = armedAtMilliseconds;
        }

        public float? PreOpenScalar { get; }

        public long? ArmedAtMilliseconds { get; }
    }
}
