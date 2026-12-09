using System;
using System.Collections.Generic;

namespace TAKT.App.Audio;

/// <summary>
/// Stops TAKT fighting an endpoint that will not stay at full scale.
/// </summary>
/// <remarks>
/// The hold corrects a level that drops; it assumes the correction sticks. A field report of
/// a device snapping back to 50% <em>the moment</em> the slider is moved says that assumption
/// can fail: something re-asserts the old level in response to the change itself. Left
/// unbounded, the 4 Hz poll and that something would trade writes forever — inaudible on a
/// software-volume endpoint, audible pumping on a hardware one, and in both cases a silent
/// flail.
/// <para>
/// What is counted is <em>corrective writes issued inside one armed window</em>, not writes
/// that visibly failed. At the instant of a write the two cases are indistinguishable: a
/// driver that refuses outright and one that accepts the value and undoes it 300 ms later both
/// read back the same way, and only the next correction inside the same window reveals which
/// happened. Counting attempts catches both — which is exactly the pair the give-up notice
/// already declines to tell apart. Same reasoning as the v0.6.5 selector fix: a mechanism that
/// fails loudly once is worth more than one that fails quietly forever.
/// </para>
/// </remarks>
public sealed class FullVolumeGuard
{
    /// <summary>
    /// Corrective writes tolerated within one armed window before an endpoint is left alone.
    /// At the 4 Hz poll this is 1.25 s of tug-of-war — far more than the single correction a
    /// legitimate one-off reset (an engine start, a hotplug) produces.
    /// </summary>
    public const int MaxConsecutiveCorrections = 5;

    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets whether this endpoint may still be written to.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <returns><see langword="true" /> until the endpoint has been abandoned.</returns>
    public bool CanWrite(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return !HasGivenUp(deviceId);
    }

    /// <summary>
    /// Records that a corrective write was issued for this endpoint.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    public void RecordAttempt(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        int count = _attempts.TryGetValue(deviceId, out int previous) ? previous : 0;
        if (count >= MaxConsecutiveCorrections)
        {
            return;
        }

        _attempts[deviceId] = count + 1;
    }

    /// <summary>
    /// Records a tick on which this endpoint needed no correction and no window was open.
    /// </summary>
    /// <remarks>
    /// Clearing is deliberately restricted to ticks outside a window. A full-scale reading
    /// <em>inside</em> one clears nothing, because that is precisely the state a re-asserting
    /// driver starts from moments before it undoes the write. An endpoint already abandoned
    /// stays abandoned so its notice survives the window; <see cref="Forget" /> — called when
    /// the user re-ticks the box, and on each newly armed window — is what retries it.
    /// </remarks>
    /// <param name="deviceId">The stable endpoint ID.</param>
    public void RecordSettled(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        if (HasGivenUp(deviceId))
        {
            return;
        }

        _attempts.Remove(deviceId);
    }

    /// <summary>
    /// Gets whether the hold has stopped correcting one endpoint.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <returns><see langword="true" /> when the endpoint has been left alone.</returns>
    public bool HasGivenUp(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return _attempts.TryGetValue(deviceId, out int count) && count >= MaxConsecutiveCorrections;
    }

    /// <summary>
    /// Drops history for endpoints that are no longer present.
    /// </summary>
    /// <remarks>
    /// An endpoint that disappears while abandoned would otherwise come back abandoned — or
    /// with a nearly exhausted run — even though unplugging and reconnecting is exactly what
    /// a user does to clear a misbehaving device. Windows reuses endpoint IDs, so identity
    /// alone cannot distinguish "the same device, still broken" from "the same device, freshly
    /// reconnected"; presence can.
    /// </remarks>
    /// <param name="presentDeviceIds">The endpoint IDs currently on screen.</param>
    public void RetainOnly(IReadOnlyCollection<string> presentDeviceIds)
    {
        ArgumentNullException.ThrowIfNull(presentDeviceIds);

        var present = new HashSet<string>(presentDeviceIds, StringComparer.Ordinal);
        List<string>? gone = null;
        foreach (string tracked in _attempts.Keys)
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
            _attempts.Remove(id);
        }
    }

    /// <summary>
    /// Clears one endpoint's history so the hold will try again.
    /// </summary>
    /// <remarks>
    /// Re-ticking the box is the user saying "try again", and is the deliberate way out of a
    /// give-up without restarting TAKT. A newly armed window says the same thing implicitly:
    /// a fresh stream open is a fresh cause, and deserves its own budget of attempts rather
    /// than inheriting the last one's.
    /// </remarks>
    /// <param name="deviceId">The stable endpoint ID.</param>
    public void Forget(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        _attempts.Remove(deviceId);
    }
}
