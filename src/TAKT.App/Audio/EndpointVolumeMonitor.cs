using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

using NAudio.CoreAudioApi;

using TAKT.App.Diagnostics;

namespace TAKT.App.Audio;

/// <summary>
/// The Windows master volume of one render endpoint, and whether it reaches an
/// exclusive-mode stream.
/// </summary>
public readonly struct EndpointVolumeState
{
    /// <summary>
    /// Creates an endpoint volume reading.
    /// </summary>
    /// <param name="scalar">Master volume as a 0-1 scalar (the Windows slider position).</param>
    /// <param name="isMuted">Whether the endpoint is muted in Windows.</param>
    /// <param name="volumeReachesOutput">Whether the endpoint attenuates in hardware.</param>
    /// <param name="muteReachesOutput">Whether the endpoint mutes in hardware.</param>
    public EndpointVolumeState(float scalar, bool isMuted, bool volumeReachesOutput, bool muteReachesOutput)
    {
        Scalar = scalar;
        IsMuted = isMuted;
        VolumeReachesOutput = volumeReachesOutput;
        MuteReachesOutput = muteReachesOutput;
    }

    /// <summary>Gets the master volume as a 0-1 scalar.</summary>
    public float Scalar { get; }

    /// <summary>Gets whether the endpoint is muted in Windows.</summary>
    public bool IsMuted { get; }

    /// <summary>
    /// Gets whether the Windows volume slider actually attenuates TAKT's output.
    /// </summary>
    /// <remarks>
    /// TAKT opens endpoints in WASAPI exclusive mode, which bypasses the Windows audio
    /// engine — and with it the software mixer that normally applies the volume slider.
    /// The slider still reaches the stream when the endpoint attenuates in hardware, which
    /// <c>IAudioEndpointVolume::QueryHardwareSupport</c> reports. USB interfaces and
    /// amplifiers commonly do; HDMI/DisplayPort and on-board GPU audio endpoints commonly
    /// do not, and there the slider has no effect on haptics at all.
    /// </remarks>
    public bool VolumeReachesOutput { get; }

    /// <summary>
    /// Gets whether the Windows mute actually silences TAKT's output.
    /// </summary>
    /// <remarks>
    /// Reported by a flag of its own, and endpoints really do differ: an NVIDIA HDMI
    /// endpoint typically reports hardware mute but software volume, so muting it silences
    /// an exclusive stream that a 0% slider would leave at full level. Treating the two as
    /// one signal would give exactly the wrong advice on such a device.
    /// </remarks>
    public bool MuteReachesOutput { get; }
}

/// <summary>
/// What actually happened when TAKT drove an endpoint to full scale.
/// </summary>
/// <remarks>
/// v0.6.6 reported this as a boolean meaning "the COM call did not throw", which is not the
/// same question. Drivers return <c>S_OK</c> and then ignore, clamp, or revert the value, and
/// when the level never moves no notification fires to correct the cache — so a write that did
/// nothing looked indistinguishable from one that worked, forever. The guard counts every
/// attempt regardless of which of these it was; the distinction is for cache accuracy and for
/// the log, where "accepted but did not land" is the case worth naming in a tester's file.
/// </remarks>
public enum VolumeWriteOutcome
{
    /// <summary>The endpoint was unknown, disposed, or the write threw.</summary>
    Failed,

    /// <summary>The endpoint read back at full scale.</summary>
    ReachedFullScale,

    /// <summary>The write was accepted but the endpoint did not read back at full scale.</summary>
    DidNotReachFullScale,
}

/// <summary>
/// Tracks the Windows master volume of each catalogued render endpoint.
/// </summary>
/// <remarks>
/// Values are cached and refreshed from Core Audio's volume notification callback, so
/// readers never touch COM: the UI poll reads a plain cached struct, keeping this off the
/// idle CPU budget the same way <see cref="DeviceCatalog"/> does for enumeration.
/// </remarks>
public sealed class EndpointVolumeMonitor : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, EndpointWatch> _watches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EndpointVolumeState> _states = new(StringComparer.Ordinal);
    private readonly VolumeChangeJournal? _journal;
    private MMDeviceEnumerator? _enumerator;
    private int _disposed;

    /// <summary>
    /// Creates a volume monitor backed by its own Core Audio enumerator.
    /// </summary>
    /// <param name="journal">
    /// Optional sink for observed level changes. Supplied so the notification callback — the
    /// only place the user's slider, a driver re-asserting, and TAKT's own writes are all
    /// visible — can feed the diagnostic log without doing I/O on a COM thread.
    /// </param>
    public EndpointVolumeMonitor(VolumeChangeJournal? journal = null)
    {
        _journal = journal;
        _enumerator = new MMDeviceEnumerator();
    }

    /// <summary>
    /// Subscribes to the given endpoints and drops any that are no longer present.
    /// </summary>
    /// <param name="devices">The current catalogued render endpoints.</param>
    public void Sync(IReadOnlyList<AudioDeviceInfo> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_gate)
        {
            MMDeviceEnumerator? enumerator = _enumerator;
            if (enumerator == null)
            {
                return;
            }

            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (AudioDeviceInfo device in devices)
            {
                wanted.Add(device.Id);
            }

            var removed = new List<string>();
            foreach (KeyValuePair<string, EndpointWatch> watch in _watches)
            {
                if (!wanted.Contains(watch.Key))
                {
                    removed.Add(watch.Key);
                }
            }

            foreach (string id in removed)
            {
                _watches[id].Dispose();
                _watches.Remove(id);
                _states.TryRemove(id, out _);
            }

            foreach (AudioDeviceInfo device in devices)
            {
                if (_watches.ContainsKey(device.Id))
                {
                    continue;
                }

                try
                {
                    MMDevice endpoint = enumerator.GetDevice(device.Id);
                    AudioEndpointVolume volume = endpoint.AudioEndpointVolume;
                    string id = device.Id;
                    EEndpointHardwareSupport support = volume.HardwareSupport;
                    bool volumeReachesOutput = (support & EEndpointHardwareSupport.Volume) != 0;
                    bool muteReachesOutput = (support & EEndpointHardwareSupport.Mute) != 0;

                    void Handler(AudioVolumeNotificationData data) =>
                        OnVolumeNotification(id, data, volumeReachesOutput, muteReachesOutput);

                    volume.OnVolumeNotification += Handler;
                    _watches.Add(id, new EndpointWatch(endpoint, volume, Handler));
                    _states[id] = new EndpointVolumeState(
                        volume.MasterVolumeLevelScalar,
                        volume.Mute,
                        volumeReachesOutput,
                        muteReachesOutput);
                }
                catch
                {
                    // The endpoint can vanish mid-sync, or expose no volume interface at
                    // all; either way it simply reports no volume until the next sync.
                }
            }
        }
    }

    /// <summary>
    /// Drives one endpoint's Windows master volume to full scale.
    /// </summary>
    /// <remarks>
    /// The only writer in the app, and deliberately callable from the UI thread only: the
    /// COM objects it touches were activated on that thread by <see cref="Sync" />, and the
    /// volume notification callback is explicitly forbidden from calling back into COM.
    /// </remarks>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <returns>What the endpoint actually did with the change.</returns>
    public VolumeWriteOutcome SetFullVolume(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || Volatile.Read(ref _disposed) != 0)
        {
            return VolumeWriteOutcome.Failed;
        }

        lock (_gate)
        {
            if (!_watches.TryGetValue(deviceId, out EndpointWatch? watch))
            {
                return VolumeWriteOutcome.Failed;
            }

            float readBack;
            try
            {
                watch.Volume.MasterVolumeLevelScalar = 1f;

                // Read back rather than assume. Caching the requested 1f was v0.6.6's silent
                // failure: on a driver that accepts and ignores the write, no notification
                // follows to correct it, so the cache read full scale forever — the UI showed
                // 100% while Windows showed 50%, the policy saw no drift and stopped
                // correcting, and the guard never counted up so nothing was ever reported.
                readBack = watch.Volume.MasterVolumeLevelScalar;
            }
            catch
            {
                // An endpoint that vanished mid-write, or one whose driver refuses the
                // change, simply stays where it is; the next poll will try again.
                return VolumeWriteOutcome.Failed;
            }

            if (_states.TryGetValue(deviceId, out EndpointVolumeState previous))
            {
                _states[deviceId] = new EndpointVolumeState(
                    readBack,
                    previous.IsMuted,
                    previous.VolumeReachesOutput,
                    previous.MuteReachesOutput);
            }

            // The notification callback still writes this entry lock-free, so a notification
            // sampled before this write can in principle land after it and leave a stale
            // value. With read-back in place that value is at worst one poll tick (250 ms)
            // old and is superseded by the next notification or correction; the failure mode
            // this replaces was a cache that stayed wrong indefinitely. A sequence-stamping
            // scheme would close the remaining gap and is deliberately not built — it buys
            // 250 ms of accuracy on a diagnostic readout at the price of ordering logic
            // across a COM callback boundary.
            return readBack >= FullVolumePolicy.FullScaleThreshold
                ? VolumeWriteOutcome.ReachedFullScale
                : VolumeWriteOutcome.DidNotReachFullScale;
        }
    }

    /// <summary>
    /// Reads the cached volume of one endpoint.
    /// </summary>
    /// <param name="deviceId">The stable endpoint ID.</param>
    /// <returns>The cached state, or <see langword="null"/> when the endpoint has none.</returns>
    public EndpointVolumeState? GetState(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        return _states.TryGetValue(deviceId, out EndpointVolumeState state) ? state : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (EndpointWatch watch in _watches.Values)
            {
                watch.Dispose();
            }

            _watches.Clear();
            _states.Clear();
            _enumerator?.Dispose();
            _enumerator = null;
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Caches a volume change. Runs on an arbitrary COM thread, so it only writes the
    /// cached struct and never calls back into COM or the UI.
    /// </summary>
    /// <param name="deviceId">The endpoint whose volume changed.</param>
    /// <param name="data">The notification payload.</param>
    /// <param name="volumeReachesOutput">The endpoint's hardware-attenuation capability, which does not change.</param>
    /// <param name="muteReachesOutput">The endpoint's hardware-mute capability, which does not change.</param>
    private void OnVolumeNotification(
        string deviceId,
        AudioVolumeNotificationData data,
        bool volumeReachesOutput,
        bool muteReachesOutput)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Capture what is being replaced here, in the callback: this is the only point that
        // still sees the previous value, and the delta is what makes a logged change
        // attributable. Nothing else is computed on this thread.
        float? previousScalar = _states.TryGetValue(deviceId, out EndpointVolumeState previous)
            ? previous.Scalar
            : null;

        _states[deviceId] = new EndpointVolumeState(
            data.MasterVolume,
            data.Muted,
            volumeReachesOutput,
            muteReachesOutput);

        _journal?.Record(new VolumeChangeRecord(deviceId, previousScalar, data.MasterVolume, data.Muted));
    }

    /// <summary>
    /// One endpoint's live COM objects and its notification subscription.
    /// </summary>
    private sealed class EndpointWatch : IDisposable
    {
        private readonly MMDevice _endpoint;
        private readonly AudioEndpointVolume _volume;
        private readonly AudioEndpointVolumeNotificationDelegate _handler;

        public EndpointWatch(MMDevice endpoint, AudioEndpointVolume volume, AudioEndpointVolumeNotificationDelegate handler)
        {
            _endpoint = endpoint;
            _volume = volume;
            _handler = handler;
        }

        /// <summary>Gets the endpoint's live volume interface.</summary>
        public AudioEndpointVolume Volume => _volume;

        public void Dispose()
        {
            try
            {
                _volume.OnVolumeNotification -= _handler;
            }
            catch
            {
                // The endpoint may already be torn down during shutdown.
            }

            try
            {
                // Disposing the device also unregisters and disposes its cached
                // AudioEndpointVolume, which is what releases the COM callback.
                _endpoint.Dispose();
            }
            catch
            {
                // Same: never let endpoint teardown escape.
            }
        }
    }
}
