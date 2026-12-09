using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

using NAudio.CoreAudioApi;
using NAudio.Wave;

using TAKT.App.Diagnostics;
using TAKT.Ipc.Protocol;

namespace TAKT.App.Audio;

/// <summary>
/// Lifecycle and render bridge for one output device.
/// </summary>
/// <remarks>
/// Named for what it does rather than how, since v0.7.0: the synthesis, scope tap, gain
/// staging, test tones, and latency instrumentation are identical whichever backend carries
/// the samples, and only the few lines that open the output differ. WASAPI exclusive is the
/// measured path (ARCHI §10); ASIO is experimental and exists for interfaces whose WASAPI
/// endpoints hide channels or refuse formats, not as a latency play.
/// </remarks>
public sealed class RenderEngine : IDisposable
{
    /// <summary>
    /// Default event-buffer latency in milliseconds.
    /// </summary>
    public const int DefaultLatencyMilliseconds = 3;

    /// <summary>
    /// Smallest supported event-buffer latency in milliseconds.
    /// </summary>
    public const int MinimumLatencyMilliseconds = 1;

    /// <summary>
    /// Largest supported event-buffer latency in milliseconds.
    /// </summary>
    public const int MaximumLatencyMilliseconds = 1000;

    /// <summary>
    /// NAudio keeps its initialised <c>AudioClient</c> private and exposes neither the buffer
    /// size nor the effective latency, so the only way to report what the driver actually
    /// settled on is to reach for the field. Resolved once; a null result (a future NAudio
    /// renaming it) degrades to an unmeasured <see cref="BufferTiming" />, never to a failure.
    /// </summary>
    private static readonly FieldInfo? WasapiAudioClientField =
        typeof(WasapiOut).GetField("audioClient", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly object _lifecycleGate = new();
    private readonly float[] _channelGains;
    private int _bufferFrames;
    private int _bufferSampleRate;
    private double _minimumDevicePeriodMs;
    private IWavePlayer? _output;
    private MMDeviceEnumerator? _deviceEnumerator;
    private MMDevice? _device;
    private RenderWaveProvider? _provider;
    private ChannelScopeTap? _scopeTap;
    private ChannelScopeTap? _preDynamicsScopeTap;
    private float _mixHeadroomDecibels = MixDynamics.DefaultHeadroomDecibels;
    private float _limiterKneePercent = MixDynamics.DefaultLimiterKneePercent;
    private int _stopping;
    private int _disposed;
    private int _scheduledReleaseGeneration;
    private int _streamGeneration;
    private long _underrunCount;
    private long _testToneUntilTimestamp;
    private long _testToneRequestedAt;
    private int _testToneLatencyMeasured;
    private int _testToneChannel = -1;
    private float _testToneFrequency = 40f;
    private double _lastTestToneLatencyMs;
    private long _externalMeasurementStartQpc;
    private int _externalLatencyMeasured;
    private double _lastExternalLatencyMs;
    private AudioEngineState _state = AudioEngineState.Stopped;
    private string? _failureReason;

    /// <summary>
    /// Creates a stopped engine without opening the endpoint.
    /// </summary>
    /// <param name="device">Endpoint to render.</param>
    /// <param name="latencyMilliseconds">Requested event-buffer latency.</param>
    public RenderEngine(AudioDeviceInfo device, int latencyMilliseconds = DefaultLatencyMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (device.ChannelCount > ProtocolConstants.MaxChannels)
        {
            throw new ArgumentOutOfRangeException(nameof(device), "The device exposes more channels than the IPC channel capacity.");
        }

        Device = device;
        Backend = AudioBackends.Resolve(device.Id);
        LatencyMilliseconds = ClampLatency(latencyMilliseconds);
        _channelGains = new float[device.ChannelCount];
        Array.Fill(_channelGains, 1f);
        Synthesizer = new VoiceSynthesizer(VoiceSynthesizer.DefaultSampleRate, device.ChannelCount);
    }

    /// <summary>
    /// Gets the endpoint represented by this engine.
    /// </summary>
    public AudioDeviceInfo Device { get; }

    /// <summary>
    /// Gets the output path this engine drives.
    /// </summary>
    public AudioBackend Backend { get; }

    /// <summary>
    /// Gets the configured event-buffer latency in milliseconds.
    /// </summary>
    /// <remarks>
    /// Honoured by the WASAPI path. ASIO drivers own their buffer size — it is set in the
    /// driver's own control panel — so this is recorded but inert for an ASIO engine.
    /// </remarks>
    public int LatencyMilliseconds { get; private set; }

    /// <summary>
    /// Gets what the driver actually settled on, as opposed to what was requested.
    /// </summary>
    /// <remarks>
    /// Unmeasured until the stream has opened, and unmeasured for the lifetime of a backend
    /// that will not report its buffer. See <see cref="BufferTiming" /> for why the request
    /// and the result are not the same number.
    /// </remarks>
    public BufferTiming Timing => new(
        LatencyMilliseconds,
        Volatile.Read(ref _bufferFrames),
        Volatile.Read(ref _bufferSampleRate),
        Volatile.Read(ref _minimumDevicePeriodMs));

    /// <summary>
    /// Gets the current device-specific synthesizer.
    /// </summary>
    public VoiceSynthesizer Synthesizer { get; private set; }

    /// <summary>
    /// Gets the current engine state.
    /// </summary>
    public AudioEngineState State => _state;

    /// <summary>
    /// Gets the number of render failures observed by this endpoint.
    /// </summary>
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    /// <summary>
    /// Gets the latest failure or invalidation reason, if any.
    /// </summary>
    public string? FailureReason => Volatile.Read(ref _failureReason);

    /// <summary>
    /// Updates the requested latency. A running engine must be restarted by its controller.
    /// </summary>
    /// <param name="latencyMilliseconds">New event-buffer latency.</param>
    public void SetLatency(int latencyMilliseconds)
    {
        ThrowIfDisposed();
        LatencyMilliseconds = ClampLatency(latencyMilliseconds);
    }

    /// <summary>
    /// Sets one local channel's linear output gain. Takes effect immediately on a running
    /// engine (no restart) and is retained across engine restarts and synthesizer rebuilds.
    /// </summary>
    /// <param name="localChannel">Zero-based local channel index.</param>
    /// <param name="gain">Linear gain multiplier (1.0 = unity).</param>
    public void SetChannelGain(int localChannel, float gain)
    {
        ThrowIfDisposed();
        if ((uint)localChannel >= (uint)_channelGains.Length || float.IsNaN(gain) || float.IsInfinity(gain))
        {
            return;
        }

        float clamped = Math.Clamp(gain, 0f, VoiceSynthesizer.MaxChannelGain);
        Volatile.Write(ref _channelGains[localChannel], clamped);
        Synthesizer.SetChannelGain(localChannel, clamped);
    }

    /// <summary>
    /// Gets one local channel's current linear output gain.
    /// </summary>
    /// <param name="localChannel">Zero-based local channel index.</param>
    /// <returns>The channel's linear gain multiplier, or 1.0 when out of range.</returns>
    public float GetChannelGain(int localChannel)
    {
        return (uint)localChannel < (uint)_channelGains.Length
            ? Volatile.Read(ref _channelGains[localChannel])
            : 1f;
    }

    /// <summary>Sets global mix headroom and applies it to the running synthesizer immediately.</summary>
    public void SetMixHeadroomDecibels(float decibels)
    {
        ThrowIfDisposed();
        float sanitized = MixDynamics.SanitizeHeadroomDecibels(decibels);
        Volatile.Write(ref _mixHeadroomDecibels, sanitized);
        Synthesizer.SetMixHeadroomDecibels(sanitized);
    }

    /// <summary>Gets the retained global mix headroom for this engine.</summary>
    public float GetMixHeadroomDecibels() => Volatile.Read(ref _mixHeadroomDecibels);

    /// <summary>Sets the soft-limiter knee and applies it to the running synthesizer immediately.</summary>
    public void SetLimiterKneePercent(float percent)
    {
        ThrowIfDisposed();
        float sanitized = MixDynamics.SanitizeLimiterKneePercent(percent);
        Volatile.Write(ref _limiterKneePercent, sanitized);
        Synthesizer.SetLimiterKneePercent(sanitized);
    }

    /// <summary>Gets the retained limiter knee percentage for this engine.</summary>
    public float GetLimiterKneePercent() => Volatile.Read(ref _limiterKneePercent);

    private void ApplyChannelGainsToSynthesizer()
    {
        int count = Math.Min(_channelGains.Length, Synthesizer.ChannelCount);
        for (int channel = 0; channel < count; channel++)
        {
            Synthesizer.SetChannelGain(channel, Volatile.Read(ref _channelGains[channel]));
        }
    }

    private void ApplyMixDynamicsToSynthesizer()
    {
        Synthesizer.SetMixHeadroomDecibels(Volatile.Read(ref _mixHeadroomDecibels));
        Synthesizer.SetLimiterKneePercent(Volatile.Read(ref _limiterKneePercent));
    }

    /// <summary>
    /// Opens and starts the endpoint. Hardware and format failures become status instead of escaping.
    /// </summary>
    /// <returns><see langword="true"/> when the event-driven render stream is running.</returns>
    public bool TryStart()
    {
        ThrowIfDisposed();

        lock (_lifecycleGate)
        {
            if (_state == AudioEngineState.Running)
            {
                return true;
            }

            CleanupResources();

            // Everything opened from here belongs to a new stream. Deferred cleanup queued
            // for the previous one must not touch it: recovery reopens this same engine, and
            // a stale release landing afterwards would dispose a live output while the state
            // still said Running — an engine that reports healthy and plays nothing.
            Interlocked.Increment(ref _streamGeneration);

            _state = AudioEngineState.Starting;
            Volatile.Write(ref _failureReason, null);
            Volatile.Write(ref _stopping, 0);

            try
            {
                WaveFormat format;
                IWavePlayer output;

                if (Backend == AudioBackend.Asio)
                {
                    (output, format) = OpenAsio();
                }
                else
                {
                    _deviceEnumerator = new MMDeviceEnumerator();
                    _device = _deviceEnumerator.GetDevice(Device.Id);

                    // MMDevice.AudioClient activates a fresh COM client on every property
                    // access; negotiate against one client and dispose it afterwards.
                    using (AudioClient negotiationClient = _device.AudioClient)
                    {
                        format = NegotiateFormat(_device, negotiationClient, Device.ChannelCount);

                        // The endpoint's own floor, read while a client is already open. It is
                        // what makes a request the driver refuses explicable rather than
                        // mysterious, so it is captured even though nothing enforces it.
                        Volatile.Write(ref _minimumDevicePeriodMs, ReadMinimumDevicePeriodMs(negotiationClient));
                    }

                    output = new WasapiOut(_device, AudioClientShareMode.Exclusive, useEventSync: true, LatencyMilliseconds);
                }

                ValidateOutputFormat(format, Device.ChannelCount);

                RebuildSynthesizer(format.SampleRate, format.Channels);

                var sampleProvider = new VoiceSampleProvider(this, format.SampleRate, format.Channels);
                _provider = new RenderWaveProvider(sampleProvider, format);
                _output = output;
                _output.PlaybackStopped += OnPlaybackStopped;
                _output.Init(_provider);
                _state = AudioEngineState.Running;
                _output.Play();
                if (_state != AudioEngineState.Running)
                {
                    CleanupResources();
                    return false;
                }

                CaptureBufferTiming(output, format);
                return true;
            }
            catch (Exception exception)
            {
                CleanupResources();
                SetFailure(AudioEngineState.Failed, GetFailureReason(exception));
                return false;
            }
        }
    }

    /// <summary>
    /// Stops and releases this endpoint without changing other engines.
    /// </summary>
    public void Stop()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            Volatile.Write(ref _stopping, 1);
            CleanupResources();
            _state = AudioEngineState.Stopped;
            Volatile.Write(ref _failureReason, null);
        }
    }

    /// <summary>
    /// Marks this endpoint invalid and requests silence for its voices.
    /// </summary>
    /// <param name="reason">Reason suitable for status display or logging.</param>
    public void MarkDeviceInvalidated(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        SetFailure(AudioEngineState.Invalidated, string.IsNullOrWhiteSpace(reason) ? "Audio device was invalidated." : reason);
        Synthesizer.FadeAllVoices();
        ScheduleResourceRelease();
    }

    /// <summary>
    /// Submits translated local-channel snapshot rows to this engine.
    /// </summary>
    /// <param name="entries">Preallocated local snapshot rows.</param>
    /// <param name="count">Number of rows.</param>
    /// <returns><see langword="true"/> when the synthesizer accepted the inactive target buffer.</returns>
    public bool SubmitSnapshot(VoiceSnapshotEntry[] entries, int count)
    {
        ThrowIfDisposed();
        return Synthesizer.SubmitSnapshot(entries, count);
    }

    /// <summary>
    /// Reconciles the synthesizer to a negotiated stream format while retaining every live
    /// mix control. Kept internal so the real start path and hardware-free regression tests
    /// share exactly one reconfiguration policy.
    /// </summary>
    internal void RebuildSynthesizer(int sampleRate, int channelCount)
    {
        if (sampleRate <= 0 || channelCount <= 0)
        {
            throw new ArgumentOutOfRangeException(sampleRate <= 0 ? nameof(sampleRate) : nameof(channelCount));
        }

        if (sampleRate != Synthesizer.SampleRate || channelCount != Synthesizer.ChannelCount)
        {
            Synthesizer = new VoiceSynthesizer(sampleRate, channelCount);
        }

        ApplyChannelGainsToSynthesizer();
        ApplyMixDynamicsToSynthesizer();
    }

    /// <summary>
    /// Requests a causal fade for all voices on this endpoint.
    /// </summary>
    public void FadeAllVoices()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            Synthesizer.FadeAllVoices();
        }
    }

    /// <summary>
    /// Gets whether a local output channel currently has voice gain.
    /// </summary>
    /// <param name="channel">Zero-based local channel.</param>
    /// <returns><see langword="true"/> when the channel is active.</returns>
    public bool IsChannelActive(int channel)
    {
        return Synthesizer.IsChannelActive(channel);
    }

    /// <summary>
    /// Copies the recent rendered waveform for one local channel when the endpoint is running.
    /// </summary>
    /// <param name="localChannel">Zero-based local channel.</param>
    /// <param name="destination">Caller-owned destination sample buffer.</param>
    /// <returns><see langword="true" /> when a current scope was copied.</returns>
    public bool TryCopyChannelScope(int localChannel, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (State != AudioEngineState.Running)
        {
            return false;
        }

        ChannelScopeTap? scopeTap = Volatile.Read(ref _scopeTap);
        return scopeTap != null && scopeTap.TryCopy(localChannel, destination);
    }

    /// <summary>Copies the recent additive waveform before headroom, channel gain, and limiting.</summary>
    public bool TryCopyPreDynamicsChannelScope(int localChannel, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (State != AudioEngineState.Running)
        {
            return false;
        }

        ChannelScopeTap? scopeTap = Volatile.Read(ref _preDynamicsScopeTap);
        return scopeTap != null && scopeTap.TryCopy(localChannel, destination);
    }

    /// <summary>
    /// Enables or disables the optional visual scope taps without touching synthesis or the
    /// output device. The UI invokes this away from the audio callback.
    /// </summary>
    public void SetScopeCaptureEnabled(bool enabled)
    {
        if (!enabled)
        {
            Volatile.Write(ref _preDynamicsScopeTap, null);
            Volatile.Write(ref _scopeTap, null);
            return;
        }

        // Do allocation here, never from the render callback. Publishing fresh taps also
        // ensures a newly visible page cannot display samples accumulated on an old page.
        var preDynamics = new ChannelScopeTap(Device.ChannelCount);
        var output = new ChannelScopeTap(Device.ChannelCount);
        Volatile.Write(ref _preDynamicsScopeTap, preDynamics);
        Volatile.Write(ref _scopeTap, output);
    }

    /// <summary>
    /// Requests a diagnostic tone to be merged by the app's single snapshot pump.
    /// </summary>
    /// <param name="durationMilliseconds">Requested diagnostic duration.</param>
    /// <param name="targetChannel">Zero-based local channel, or -1 for every channel.</param>
    /// <param name="frequency">Diagnostic frequency in hertz.</param>
    public void RequestTestTone(int durationMilliseconds, int targetChannel = -1, float frequency = 40f)
    {
        ThrowIfDisposed();
        int duration = Math.Clamp(durationMilliseconds, 1, 10_000);
        long now = Stopwatch.GetTimestamp();
        long durationTicks = (long)(Stopwatch.Frequency * (duration / 1000.0));
        Volatile.Write(ref _testToneChannel, targetChannel);
        Volatile.Write(ref _testToneFrequency, frequency);
        Volatile.Write(ref _testToneRequestedAt, now);
        Volatile.Write(ref _testToneLatencyMeasured, 0);
        Volatile.Write(ref _testToneUntilTimestamp, now + durationTicks);
    }

    /// <summary>Gets the requested local test channel, or -1 for every channel.</summary>
    public int TestToneChannel => Volatile.Read(ref _testToneChannel);

    /// <summary>Gets the requested diagnostic test frequency in hertz.</summary>
    public float TestToneFrequency => Volatile.Read(ref _testToneFrequency);

    /// <summary>
    /// Gets the most recently measured request-to-DAC-handoff latency in milliseconds,
    /// or zero if no diagnostic tone has been rendered yet.
    /// </summary>
    public double LastTestToneLatencyMs => Volatile.Read(ref _lastTestToneLatencyMs);

    /// <summary>
    /// Gets the most recently measured externally-triggered click-to-DAC-handoff latency,
    /// or zero if no external measurement has completed yet.
    /// </summary>
    public double LastExternalLatencyMs => Volatile.Read(ref _lastExternalLatencyMs);

    /// <summary>
    /// Raised from the render path when an armed external measurement sees its first
    /// non-silent output. The value is the output timestamp in the Stopwatch clock domain.
    /// </summary>
    public event Action<long>? LatencyMeasured;

    /// <summary>
    /// Arms an externally-triggered measurement starting at the supplied Stopwatch timestamp.
    /// </summary>
    /// <param name="startQpc">Start timestamp in the <see cref="Stopwatch" /> clock domain.</param>
    public void ArmLatencyMeasurement(long startQpc)
    {
        ThrowIfDisposed();
        if (startQpc <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startQpc), startQpc, "A positive Stopwatch timestamp is required.");
        }

        Volatile.Write(ref _externalMeasurementStartQpc, 0);
        Volatile.Write(ref _externalLatencyMeasured, 0);
        Volatile.Write(ref _externalMeasurementStartQpc, startQpc);
    }

    internal bool NeedsTestToneMeasurement =>
        Volatile.Read(ref _testToneRequestedAt) != 0 && Volatile.Read(ref _testToneLatencyMeasured) == 0;

    internal bool NeedsOutputMeasurement
    {
        get
        {
            if (NeedsTestToneMeasurement)
            {
                return true;
            }

            long startQpc = Volatile.Read(ref _externalMeasurementStartQpc);
            return startQpc != 0
                && Volatile.Read(ref _externalLatencyMeasured) == 0
                && Stopwatch.GetTimestamp() >= startQpc;
        }
    }

    internal void RecordOutputMeasurement()
    {
        if (NeedsTestToneMeasurement)
        {
            RecordTestToneOutput();
        }

        RecordExternalLatencyOutput();
    }

    internal void RecordTestToneOutput()
    {
        if (Volatile.Read(ref _testToneLatencyMeasured) != 0)
        {
            return;
        }

        long requestedAt = Volatile.Read(ref _testToneRequestedAt);
        if (requestedAt == 0)
        {
            return;
        }

        Volatile.Write(ref _testToneLatencyMeasured, 1);
        double ms = (Stopwatch.GetTimestamp() - requestedAt) * 1000.0 / Stopwatch.Frequency;
        Volatile.Write(ref _lastTestToneLatencyMs, ms);

        // This runs on the render thread; file I/O must happen elsewhere. Capture the
        // values and hand the write to the thread pool.
        string deviceName = Device.Name;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TAKT", "spike");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dir, "latency.log"),
                    $"{deviceName}\trequest->DAC-handoff\t{ms:F2} ms\n");
            }
            catch
            {
                // Diagnostic-only; never disturb anything on a logging failure.
            }
        });
    }

    private void RecordExternalLatencyOutput()
    {
        long startQpc = Volatile.Read(ref _externalMeasurementStartQpc);
        if (startQpc == 0 || Volatile.Read(ref _externalLatencyMeasured) != 0)
        {
            return;
        }

        long outputQpc = Stopwatch.GetTimestamp();
        if (outputQpc < startQpc || Interlocked.CompareExchange(ref _externalLatencyMeasured, 1, 0) != 0)
        {
            return;
        }

        double ms = (outputQpc - startQpc) * 1000.0 / Stopwatch.Frequency;
        Volatile.Write(ref _lastExternalLatencyMs, ms);

        try
        {
            LatencyMeasured?.Invoke(outputQpc);
        }
        catch
        {
            // Measurement observers must never be allowed to break the render path.
        }
    }

    /// <summary>
    /// Gets whether the diagnostic tone request is still active.
    /// </summary>
    public bool IsTestToneActive => Volatile.Read(ref _testToneUntilTimestamp) > Stopwatch.GetTimestamp();

    /// <summary>
    /// Returns a point-in-time status snapshot for controller aggregation.
    /// </summary>
    /// <returns>Current engine status.</returns>
    public AudioEngineStatus GetStatus()
    {
        return new AudioEngineStatus(Device.Id, Device.Name, Device.ChannelCount, State, UnderrunCount, FailureReason, Timing);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            Volatile.Write(ref _stopping, 1);
            CleanupResources();
            _state = AudioEngineState.Stopped;
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Opens the ASIO driver behind this device and settles on a format it accepts.
    /// </summary>
    /// <remarks>
    /// ASIO negotiates far less than WASAPI does: the driver owns its buffer size (set in its
    /// own control panel, not by TAKT — the per-device buffer setting is inert here) and
    /// exposes one sample rate at a time. So rather than probing a candidate list, this asks
    /// the driver what it supports and takes the first match, preferring the rate the
    /// synthesizer is already running at to avoid rebuilding it.
    /// <para>
    /// NAudio's <c>AsioOut</c> always presents 32-bit float to its <c>IWaveProvider</c> and
    /// converts to the driver's native sample type itself, so the format handed back here is
    /// always IEEE float — the render path needs no ASIO-specific conversion.
    /// </para>
    /// </remarks>
    /// <returns>The opened player and the format to render into it.</returns>
    private (IWavePlayer Output, WaveFormat Format) OpenAsio()
    {
        string driverName = AudioBackends.ToDriverName(Device.Id)
            ?? throw new InvalidOperationException("The device is not an ASIO device.");

        var asio = new AsioOut(driverName);
        try
        {
            int sampleRate = ResolveAsioSampleRate(asio);

            // The driver may expose more outputs than the device advertises (the catalog
            // clamps to the IPC channel ceiling); render only what the pool knows about.
            asio.ChannelOffset = 0;
            return (asio, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, Device.ChannelCount));
        }
        catch
        {
            asio.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Picks a sample rate the ASIO driver accepts.
    /// </summary>
    /// <param name="asio">The opened driver.</param>
    /// <returns>A supported rate.</returns>
    private int ResolveAsioSampleRate(AsioOut asio)
    {
        // The synthesizer's current rate first, so an engine restart on an unchanged device
        // does not force a synthesizer rebuild and lose phase continuity for no reason.
        foreach (int candidate in new[] { Synthesizer.SampleRate, VoiceSynthesizer.DefaultSampleRate, 44100, 96000 })
        {
            try
            {
                if (asio.IsSampleRateSupported(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // A driver that refuses to answer is treated as not supporting the rate.
            }
        }

        // Nothing matched: hand back the default and let Init fail with the driver's own
        // error, which is more informative than one invented here.
        return VoiceSynthesizer.DefaultSampleRate;
    }

    private static WaveFormat NegotiateFormat(MMDevice device, AudioClient audioClient, int channelCount)
    {
        // Consumer endpoints in exclusive mode almost always want integer PCM at their
        // configured rate; float32 (accepted in shared mode) is usually rejected. Try a
        // candidate list from most-preferred to most-compatible. ConvertBlock already
        // emits float/16/24/32-bit, so any of these is renderable.
        foreach (WaveFormat candidate in EnumerateCandidateFormats(device, audioClient, channelCount))
        {
            if (audioClient.IsFormatSupported(AudioClientShareMode.Exclusive, candidate))
            {
                return candidate;
            }

            if (audioClient.IsFormatSupported(AudioClientShareMode.Exclusive, candidate, out WaveFormatExtensible? closestMatch)
                && closestMatch != null
                && closestMatch.Channels == channelCount)
            {
                return closestMatch;
            }
        }

        throw new InvalidOperationException("The endpoint does not support an exclusive render format.");
    }

    private static IEnumerable<WaveFormat> EnumerateCandidateFormats(MMDevice device, AudioClient audioClient, int channelCount)
    {
        // The format the endpoint is configured for in Windows sound settings is the
        // one exclusive mode is most likely to accept verbatim — some hardware (e.g.
        // Sensit! Haptic Core) accepts nothing else.
        WaveFormat? configured = TryReadConfiguredDeviceFormat(device);
        if (configured != null && configured.Channels == channelCount)
        {
            yield return configured;
        }

        yield return WaveFormat.CreateIeeeFloatWaveFormat(VoiceSynthesizer.DefaultSampleRate, channelCount);

        foreach (int sampleRate in new[] { VoiceSynthesizer.DefaultSampleRate, 44100, 96000 })
        {
            foreach (int bits in new[] { 16, 24, 32 })
            {
                // Multichannel (>2) endpoints in exclusive mode require an explicit
                // channel mask carried by WAVEFORMATEXTENSIBLE, and many reject any
                // mask other than the standard speaker layout for their channel
                // count (NAudio's constructor fills the first N speaker bits, which
                // is 0xFF for 8ch instead of the 7.1 mask 0x63F).
                foreach (int channelMask in CandidateChannelMasks(channelCount))
                {
                    yield return CreateExtensiblePcmFormat(sampleRate, bits, channelCount, channelMask);
                }

                yield return new WaveFormatExtensible(sampleRate, bits, channelCount);
                yield return new WaveFormat(sampleRate, bits, channelCount);
            }
        }

        // The device's configured shared/default format, last resort.
        yield return audioClient.MixFormat;
    }

    /// <summary>
    /// Reads the endpoint's configured device format (PKEY_AudioEngine_DeviceFormat).
    /// </summary>
    /// <returns>The configured format, or <see langword="null"/> when unavailable.</returns>
    private static WaveFormat? TryReadConfiguredDeviceFormat(MMDevice device)
    {
        try
        {
            var deviceFormatKey = new PropertyKey(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), 0);
            if (!device.Properties.Contains(deviceFormatKey))
            {
                return null;
            }

            if (device.Properties[deviceFormatKey].Value is not byte[] blob || blob.Length < 16)
            {
                return null;
            }

            var handle = System.Runtime.InteropServices.GCHandle.Alloc(blob, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                return WaveFormat.MarshalFromPtr(handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<int> CandidateChannelMasks(int channelCount)
    {
        int standardMask = channelCount switch
        {
            1 => 0x4,       // FC
            2 => 0x3,       // FL FR
            4 => 0x33,      // quad
            6 => 0x3F,      // 5.1
            8 => 0x63F,     // 7.1
            _ => (1 << channelCount) - 1,
        };
        yield return standardMask;

        int firstBitsMask = (1 << channelCount) - 1;
        if (firstBitsMask != standardMask)
        {
            yield return firstBitsMask;
        }
    }

    /// <summary>
    /// Builds a PCM WAVEFORMATEXTENSIBLE with an explicit channel mask, which
    /// NAudio's constructors cannot express.
    /// </summary>
    private static WaveFormat CreateExtensiblePcmFormat(int sampleRate, int bitsPerSample, int channelCount, int channelMask)
    {
        int blockAlign = channelCount * bitsPerSample / 8;
        byte[] blob = new byte[40];
        WriteUInt16(blob, 0, 0xFFFE);                                   // WAVE_FORMAT_EXTENSIBLE
        WriteUInt16(blob, 2, (ushort)channelCount);
        WriteUInt32(blob, 4, (uint)sampleRate);
        WriteUInt32(blob, 8, (uint)(sampleRate * blockAlign));
        WriteUInt16(blob, 12, (ushort)blockAlign);
        WriteUInt16(blob, 14, (ushort)bitsPerSample);
        WriteUInt16(blob, 16, 22);                                      // cbSize
        WriteUInt16(blob, 18, (ushort)bitsPerSample);                   // wValidBitsPerSample
        WriteUInt32(blob, 20, (uint)channelMask);
        new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray().CopyTo(blob, 24); // KSDATAFORMAT_SUBTYPE_PCM

        var handle = System.Runtime.InteropServices.GCHandle.Alloc(blob, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return WaveFormat.MarshalFromPtr(handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
    }

    private static void WriteUInt16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static void ValidateOutputFormat(WaveFormat format, int expectedChannels)
    {
        if (format.Channels != expectedChannels || format.SampleRate <= 0 || format.BlockAlign <= 0)
        {
            throw new InvalidOperationException("The endpoint returned an incompatible render format.");
        }

        if (format.BitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new InvalidOperationException("The endpoint returned an unsupported sample width.");
        }
    }

    /// <summary>
    /// Records the buffer the backend actually opened, once the stream is running.
    /// </summary>
    /// <remarks>
    /// Best-effort by construction. Every backend reports this differently and one of them
    /// only through a private field, so a failure here leaves the timing unmeasured and the
    /// UI shows nothing rather than a guess. It must never cost a working stream.
    /// </remarks>
    /// <param name="output">The started player.</param>
    /// <param name="format">The negotiated render format, used when the backend has no opinion.</param>
    private void CaptureBufferTiming(IWavePlayer output, WaveFormat format)
    {
        int frames = 0;
        int sampleRate = format.SampleRate;

        try
        {
            switch (output)
            {
                // ASIO drivers own their buffer outright — it is set in the driver's control
                // panel, not by TAKT — which makes reporting it the only way a user can see
                // what they are actually running.
                case AsioOut asio:
                    frames = asio.FramesPerBuffer;
                    break;

                case WasapiOut wasapi:
                    sampleRate = wasapi.OutputWaveFormat?.SampleRate ?? sampleRate;
                    if (WasapiAudioClientField?.GetValue(wasapi) is AudioClient client)
                    {
                        frames = client.BufferSize;
                    }

                    break;
            }
        }
        catch (Exception exception)
        {
            // Diagnostics are not worth a stream. Leave it unmeasured.
            AppLog.Write($"buffer readback failed: {Device.Id}: {exception.Message}");
            frames = 0;
        }

        Volatile.Write(ref _bufferSampleRate, frames > 0 ? sampleRate : 0);
        Volatile.Write(ref _bufferFrames, frames);

        if (frames > 0)
        {
            AppLog.Write(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "engine buffer: {0} requested={1}ms actual={2}fr@{3}Hz={4:0.00}ms devicePeriodMin={5:0.00}ms",
                    Device.Id,
                    LatencyMilliseconds,
                    frames,
                    sampleRate,
                    frames * 1000.0 / sampleRate,
                    Volatile.Read(ref _minimumDevicePeriodMs)));
        }
    }

    /// <summary>
    /// Reads the endpoint's minimum device period in milliseconds.
    /// </summary>
    /// <param name="client">An activated, not necessarily initialised, audio client.</param>
    /// <returns>The period in milliseconds, or zero when the driver will not say.</returns>
    private static double ReadMinimumDevicePeriodMs(AudioClient client)
    {
        try
        {
            // REFERENCE_TIME is 100-nanosecond units.
            return client.MinimumDevicePeriod / 10_000.0;
        }
        catch
        {
            return 0;
        }
    }

    private static int ClampLatency(int latencyMilliseconds)
    {
        return Math.Clamp(latencyMilliseconds, MinimumLatencyMilliseconds, MaximumLatencyMilliseconds);
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs eventArgs)
    {
        if (Volatile.Read(ref _stopping) == 0)
        {
            // Through the same formatter as an open failure. This is the path a mid-race
            // dropout actually takes, so it is the one that most needs the HRESULT and the
            // larger-buffer hint — AUDCLNT_E_BUFFER_TOO_LARGE arrives here, not at open.
            string reason = eventArgs.Exception == null
                ? "The audio device stopped unexpectedly."
                : "The audio device stopped: " + GetFailureReason(eventArgs.Exception);
            MarkDeviceInvalidated(reason);
        }
    }

    private void IncrementUnderrun()
    {
        Interlocked.Increment(ref _underrunCount);
    }

    private void SetFailure(AudioEngineState state, string reason)
    {
        Volatile.Write(ref _failureReason, reason);
        _state = state;
    }

    private void ScheduleResourceRelease()
    {
        // Deduped per stream rather than globally. A single "one release in flight" latch
        // suppresses the request belonging to a *replacement* stream that failed while an
        // older release was still queued, and that stream's output and audio client are then
        // held until the next open or disposal. Recovery reopens this same engine repeatedly,
        // so that case is the normal one here, not an exotic one.
        int generation = Volatile.Read(ref _streamGeneration);

        if (Interlocked.Exchange(ref _scheduledReleaseGeneration, generation) == generation)
        {
            return;
        }

        if (!ThreadPool.QueueUserWorkItem(static state => state.ReleaseResourcesAfterFailure(), this, preferLocal: false))
        {
            // Nothing will run, so leave no generation claimed: the next failure re-queues.
            Volatile.Write(ref _scheduledReleaseGeneration, 0);
        }
    }

    private void ReleaseResourcesAfterFailure()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            lock (_lifecycleGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                // The engine state is the authority on what may be disposed, not the
                // generation this work was queued for. TryStart may have opened a replacement
                // since then, and disposing that would leave an engine reporting Running with
                // nothing behind it; conversely a replacement that has *also* failed by now is
                // exactly what still needs releasing, whichever failure queued this. TryStart
                // holds the same gate for the whole open, so Running here cannot be in flight.
                if (_state == AudioEngineState.Running)
                {
                    return;
                }

                Volatile.Write(ref _stopping, 1);
                CleanupResources();
            }
        }
        catch (Exception exception)
        {
            SetFailure(AudioEngineState.Failed, "The audio render path failed and cleanup failed: " + GetFailureReason(exception));
        }
    }

    private void CleanupResources()
    {
        // The measured buffer belongs to a live stream; a stopped engine has none.
        Volatile.Write(ref _bufferFrames, 0);
        Volatile.Write(ref _bufferSampleRate, 0);

        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                _output.Stop();
            }
            catch
            {
                // A failed or invalidated endpoint is already being taken out of service.
            }

            _output.Dispose();
            _output = null;
        }

        _provider = null;
        _device?.Dispose();
        _device = null;
        _deviceEnumerator?.Dispose();
        _deviceEnumerator = null;
    }

    private static string GetFailureReason(Exception exception)
    {
        string message = string.IsNullOrWhiteSpace(exception.Message)
            ? "The audio device could not be started."
            : exception.Message;

        // WASAPI reports everything as an HRESULT behind a generic CLR message, so a field
        // log without the code says only that "an error occurred" — which cannot distinguish
        // an interface that went away from one that missed a buffer deadline. Those want
        // opposite responses from the user, so the code is always carried.
        if (exception is COMException com)
        {
            string? name = DescribeAudioClientError(com.HResult);
            message += string.Format(
                CultureInfo.CurrentCulture,
                " (HRESULT 0x{0:X8}{1})",
                (uint)com.HResult,
                name == null ? string.Empty : " " + name);

            string? hint = GetAudioClientHint(com.HResult);
            if (hint != null)
            {
                message += " " + hint;
            }
        }

        return message;
    }

    /// <summary>
    /// Names the WASAPI error codes worth naming in a log or a status line.
    /// </summary>
    /// <param name="hresult">The COM error code.</param>
    /// <returns>The <c>AUDCLNT_*</c> name, or <see langword="null"/> when it is not one.</returns>
    private static string? DescribeAudioClientError(int hresult) => (uint)hresult switch
    {
        0x88890001 => "AUDCLNT_E_NOT_INITIALIZED",
        0x88890003 => "AUDCLNT_E_WRONG_ENDPOINT_TYPE",
        0x88890004 => "AUDCLNT_E_DEVICE_INVALIDATED",
        0x88890006 => "AUDCLNT_E_BUFFER_TOO_LARGE",
        0x88890008 => "AUDCLNT_E_UNSUPPORTED_FORMAT",
        0x8889000A => "AUDCLNT_E_DEVICE_IN_USE",
        0x8889000E => "AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED",
        0x88890010 => "AUDCLNT_E_SERVICE_NOT_RUNNING",
        0x88890013 => "AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL",
        0x88890015 => "AUDCLNT_E_INCORRECT_BUFFER_SIZE",
        0x88890017 => "AUDCLNT_E_CPUUSAGE_EXCEEDED",
        0x88890019 => "AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED",
        0x88890020 => "AUDCLNT_E_INVALID_DEVICE_PERIOD",
        0x88890026 => "AUDCLNT_E_RESOURCES_INVALIDATED",
        _ => null,
    };

    /// <summary>
    /// Turns the timing-related WASAPI failures into the one thing the user can act on.
    /// </summary>
    /// <param name="hresult">The COM error code.</param>
    /// <returns>A suggestion, or <see langword="null"/> when there is nothing useful to say.</returns>
    private static string? GetAudioClientHint(int hresult) => (uint)hresult switch
    {
        // All four mean the stream could not be serviced in time rather than that anything
        // is wrong with the hardware, and a larger buffer is the fix for every one of them.
        0x88890006 or 0x88890015 or 0x88890017 or 0x88890020 =>
            "Try a larger buffer for this device.",
        // These two look alike and want opposite responses: one means close the other app,
        // the other means Windows itself is refusing exclusive mode for this endpoint and no
        // amount of closing applications will help.
        0x8889000A =>
            "Another application holds this device in exclusive mode.",
        0x8889000E =>
            "Exclusive mode is disabled for this device in Windows Sound settings "
            + "(Properties -> Advanced -> Allow applications to take exclusive control).",
        _ => null,
    };

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private sealed class RenderWaveProvider : IWaveProvider
    {
        private const int RenderBlockFrames = 8192;
        private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
        private readonly VoiceSampleProvider _sampleProvider;
        private readonly RenderEngine _owner;
        private readonly int _channelCount;
        private readonly float[] _sampleBuffer;
        private readonly bool _isFloat;
        private int _renderThreadConfigured;

        public RenderWaveProvider(VoiceSampleProvider sampleProvider, WaveFormat waveFormat)
        {
            _sampleProvider = sampleProvider;
            _owner = sampleProvider.Owner;
            WaveFormat = waveFormat;
            _channelCount = waveFormat.Channels;
            _sampleBuffer = new float[RenderBlockFrames * _channelCount];
            _isFloat = waveFormat.Encoding == WaveFormatEncoding.IeeeFloat
                || (waveFormat is WaveFormatExtensible extensible && extensible.SubFormat == IeeeFloatSubFormat);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null || offset < 0 || count < 0 || buffer.Length - offset < count)
            {
                throw new ArgumentOutOfRangeException(nameof(buffer));
            }

            try
            {
                ConfigureRenderThread();
                int frameBytes = WaveFormat.BlockAlign;
                int frameCount = count / frameBytes;
                int frame = 0;
                while (frame < frameCount)
                {
                    int blockFrames = Math.Min(RenderBlockFrames, frameCount - frame);
                    int requestedSamples = blockFrames * _channelCount;
                    int readSamples = _sampleProvider.Read(_sampleBuffer, 0, requestedSamples);
                    if (readSamples < requestedSamples)
                    {
                        Array.Clear(_sampleBuffer, readSamples, requestedSamples - readSamples);
                        _owner.IncrementUnderrun();
                    }

                    // A fully silent block cannot satisfy a measurement scan and converts
                    // to a constant fill, so both per-sample loops are skipped.
                    bool silentBlock = _sampleProvider.LastBlockWasSilent && readSamples == requestedSamples;
                    if (!silentBlock && _owner.NeedsOutputMeasurement)
                    {
                        for (int scan = 0; scan < readSamples; scan++)
                        {
                            if (_sampleBuffer[scan] != 0f)
                            {
                                _owner.RecordOutputMeasurement();
                                break;
                            }
                        }
                    }

                    int blockOffset = offset + (frame * frameBytes);
                    if (silentBlock)
                    {
                        FillSilence(buffer, blockOffset, blockFrames * frameBytes);
                    }
                    else
                    {
                        ConvertBlock(buffer, blockOffset, blockFrames);
                    }

                    frame += blockFrames;
                }

                int writtenBytes = frameCount * frameBytes;
                if (writtenBytes < count)
                {
                    Array.Clear(buffer, offset + writtenBytes, count - writtenBytes);
                }

                return count;
            }
            catch
            {
                Array.Clear(buffer, offset, count);
                _owner.IncrementUnderrun();
                _owner.SetFailure(AudioEngineState.Failed, "The audio render path failed and was silenced.");
                _owner.Synthesizer.FadeAllVoices();
                _owner.ScheduleResourceRelease();
                return count;
            }
        }

        /// <summary>
        /// Writes digital silence without per-sample conversion. Zero bytes are silence for
        /// float and signed 16/24/32-bit PCM; 8-bit PCM is unsigned, so its silence is the
        /// midpoint value that <see cref="ConvertBlock"/> produces for a 0f sample.
        /// </summary>
        private void FillSilence(byte[] destination, int destinationOffset, int byteCount)
        {
            if (!_isFloat && WaveFormat.BitsPerSample == 8)
            {
                Array.Fill(destination, (byte)127, destinationOffset, byteCount);
            }
            else
            {
                Array.Clear(destination, destinationOffset, byteCount);
            }
        }

        private void ConvertBlock(byte[] destination, int destinationOffset, int frameCount)
        {
            bool isFloat = _isFloat;

            int sampleCount = frameCount * _channelCount;
            int byteIndex = destinationOffset;
            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                float sample = Math.Clamp(_sampleBuffer[sampleIndex], -1f, 1f);
                if (isFloat)
                {
                    int bits = BitConverter.SingleToInt32Bits(sample);
                    destination[byteIndex++] = (byte)bits;
                    destination[byteIndex++] = (byte)(bits >> 8);
                    destination[byteIndex++] = (byte)(bits >> 16);
                    destination[byteIndex++] = (byte)(bits >> 24);
                    continue;
                }

                switch (WaveFormat.BitsPerSample)
                {
                    case 8:
                        destination[byteIndex++] = (byte)((sample + 1f) * 127.5f);
                        break;
                    case 16:
                        int shortSample = (int)(sample * short.MaxValue);
                        destination[byteIndex++] = (byte)shortSample;
                        destination[byteIndex++] = (byte)(shortSample >> 8);
                        break;
                    case 24:
                        int mediumSample = (int)(sample * 8388607f);
                        destination[byteIndex++] = (byte)mediumSample;
                        destination[byteIndex++] = (byte)(mediumSample >> 8);
                        destination[byteIndex++] = (byte)(mediumSample >> 16);
                        break;
                    case 32:
                        int integerSample = (int)(sample * 2147483647f);
                        destination[byteIndex++] = (byte)integerSample;
                        destination[byteIndex++] = (byte)(integerSample >> 8);
                        destination[byteIndex++] = (byte)(integerSample >> 16);
                        destination[byteIndex++] = (byte)(integerSample >> 24);
                        break;
                    default:
                        throw new InvalidOperationException("Unsupported sample width.");
                }
            }
        }

        private void ConfigureRenderThread()
        {
            if (Interlocked.Exchange(ref _renderThreadConfigured, 1) == 0)
            {
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.Highest;
                }
                catch
                {
                    // Thread priority is advisory and cannot prevent rendering.
                }
            }
        }
    }

    private sealed class VoiceSampleProvider : ISampleProvider
    {
        private readonly RenderEngine _owner;

        public VoiceSampleProvider(RenderEngine owner, int sampleRate, int channelCount)
        {
            _owner = owner;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channelCount);
        }

        public RenderEngine Owner => _owner;

        public WaveFormat WaveFormat { get; }

        /// <summary>
        /// Gets whether the most recent <see cref="Read"/> produced pure silence, letting
        /// the wave layer skip per-sample conversion. Only valid on the render thread.
        /// </summary>
        public bool LastBlockWasSilent { get; private set; }

        public int Read(float[] buffer, int offset, int count)
        {
            if (buffer == null || offset < 0 || count < 0 || buffer.Length - offset < count)
            {
                throw new ArgumentOutOfRangeException(nameof(buffer));
            }

            int frameCount = count / WaveFormat.Channels;
            int renderedSamples = frameCount * WaveFormat.Channels;
            bool rendered = _owner.Synthesizer.RenderAdditive(buffer, offset, frameCount);
            LastBlockWasSilent = !rendered;
            ChannelScopeTap? preDynamicsScopeTap = Volatile.Read(ref _owner._preDynamicsScopeTap);
            if (preDynamicsScopeTap != null)
            {
                if (rendered)
                {
                    preDynamicsScopeTap.Append(buffer, offset, frameCount);
                }
                else
                {
                    preDynamicsScopeTap.AppendSilence(frameCount);
                }
            }

            if (rendered)
            {
                _owner.Synthesizer.ApplyMixDynamics(buffer, offset, frameCount);
            }

            _owner.Synthesizer.CompleteRender();
            ChannelScopeTap? scopeTap = Volatile.Read(ref _owner._scopeTap);
            if (scopeTap != null)
            {
                if (rendered)
                {
                    scopeTap.Append(buffer, offset, frameCount);
                }
                else
                {
                    scopeTap.AppendSilence(frameCount);
                }
            }

            if (renderedSamples < count)
            {
                Array.Clear(buffer, offset + renderedSamples, count - renderedSamples);
            }

            return count;
        }
    }
}
