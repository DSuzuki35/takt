using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using TAKT.App.Diagnostics;
using TAKT.App.Settings;

namespace TAKT.App.Audio;

/// <summary>
/// Lock-consistent immutable view of the engines and channel pool used for IPC routing.
/// </summary>
internal readonly record struct AudioRoutingConfiguration(
    int ConfigurationVersion,
    RenderEngine[] Engines,
    AudioChannelInfo[] ChannelPool);

/// <summary>
/// Identifies the engine whose lifecycle changed.
/// </summary>
public sealed class EngineLifecycleEventArgs : EventArgs
{
    /// <summary>Creates engine lifecycle event arguments.</summary>
    /// <param name="deviceId">Stable endpoint ID of the engine.</param>
    public EngineLifecycleEventArgs(string deviceId)
    {
        DeviceId = deviceId;
    }

    /// <summary>Gets the stable endpoint ID.</summary>
    public string DeviceId { get; }
}

/// <summary>
/// Owns independent per-device engines and the stable flattened channel pool.
/// </summary>
public sealed class AudioEngineController : IDisposable
{
    private readonly object _lifecycleGate = new();
    private readonly DeviceCatalog _deviceCatalog;
    private readonly EngineRecoveryTracker _recovery = new();
    private readonly bool _ownsDeviceCatalog;
    private RenderEngine[] _engines = Array.Empty<RenderEngine>();
    private AudioChannelInfo[] _channelPool = Array.Empty<AudioChannelInfo>();
    private AppSettings _settings = new();
    private int _scopeCaptureEnabled;
    private int _configurationVersion;
    private int _disposed;

    /// <summary>
    /// Creates a controller and applies the initial settings without requiring an audio device.
    /// </summary>
    /// <param name="settings">Initial enabled-device and buffer settings.</param>
    /// <param name="deviceCatalog">Optional catalog, useful for application composition and tests.</param>
    public AudioEngineController(AppSettings? settings = null, DeviceCatalog? deviceCatalog = null)
    {
        _deviceCatalog = deviceCatalog ?? new DeviceCatalog();
        _ownsDeviceCatalog = deviceCatalog == null;
        ApplySettings(settings ?? new AppSettings());
    }

    /// <summary>
    /// Raised immediately before an engine opens its exclusive stream.
    /// </summary>
    /// <remarks>
    /// Raised <em>synchronously</em>, on the thread calling <see cref="StartAll" />, and
    /// handlers must complete before the open. The volume layer captures the endpoint's
    /// pre-open level here; a snapshot marshalled to another thread would be taken after the
    /// stream had already moved the level, which is the one thing it exists to capture.
    /// </remarks>
    public event EventHandler<EngineLifecycleEventArgs>? EngineStarting;

    /// <summary>
    /// Raised after an engine's exclusive stream opens successfully. Same thread contract as
    /// <see cref="EngineStarting" />; a failed open raises nothing.
    /// </summary>
    public event EventHandler<EngineLifecycleEventArgs>? EngineStarted;

    /// <summary>
    /// Gets the current immutable engine set in settings order.
    /// </summary>
    public IReadOnlyList<RenderEngine> Engines => Volatile.Read(ref _engines);

    /// <summary>
    /// Gets the current immutable flattened channel pool.
    /// </summary>
    public IReadOnlyList<AudioChannelInfo> ChannelPool => Volatile.Read(ref _channelPool);

    /// <summary>
    /// Gets a monotonically increasing configuration version.
    /// </summary>
    public int ConfigurationVersion => Volatile.Read(ref _configurationVersion);

    /// <summary>Enables scope capture only while a visible page needs visualization samples.</summary>
    public void SetScopeCaptureEnabled(bool enabled)
    {
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _scopeCaptureEnabled, enabled ? 1 : 0);
            foreach (RenderEngine engine in _engines)
            {
                engine.SetScopeCaptureEnabled(enabled);
            }
        }
    }

    /// <summary>
    /// Captures the engine set and channel pool from the same lifecycle-lock epoch.
    /// </summary>
    internal AudioRoutingConfiguration CaptureRoutingConfiguration()
    {
        lock (_lifecycleGate)
        {
            return new AudioRoutingConfiguration(_configurationVersion, _engines, _channelPool);
        }
    }

    /// <summary>
    /// Gets a copy of the settings currently driving the controller.
    /// </summary>
    public AppSettings Settings
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _settings.Clone();
            }
        }
    }

    /// <summary>
    /// Applies enabled devices and buffer sizes, restarting affected engines.
    /// </summary>
    /// <param name="settings">New settings to apply.</param>
    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        lock (_lifecycleGate)
        {
            RenderEngine[] previousEngines = _engines;
            IReadOnlyList<EngineDescriptor> desired = BuildDesiredEngines(settings, previousEngines);
            EngineReconciliationResult plan = EngineReconciliation.Plan(
                DescribeEngines(previousEngines),
                desired);

            AppLog.Write(
                $"apply: retain=[{string.Join(", ", plan.Retain)}] "
                + $"create=[{string.Join(", ", plan.Create.Select(d => d.DeviceId))}] "
                + $"dispose=[{string.Join(", ", plan.Dispose)}]");

            var disposing = new HashSet<string>(plan.Dispose, StringComparer.Ordinal);
            var retained = new Dictionary<string, RenderEngine>(StringComparer.Ordinal);
            foreach (RenderEngine engine in previousEngines)
            {
                if (disposing.Contains(engine.Device.Id))
                {
                    engine.Dispose();
                }
                else
                {
                    retained[engine.Device.Id] = engine;
                }
            }

            // Rebuild in desired order: device ordinal drives the A.1/B.2 channel labels
            // published to SimHub, so retained engines must keep their place in the pool.
            IReadOnlyList<AudioDeviceInfo> catalogued = GetDevicesSafely();
            List<RenderEngine> nextEngines = new();
            foreach (EngineDescriptor descriptor in desired)
            {
                if (retained.TryGetValue(descriptor.DeviceId, out RenderEngine? existing))
                {
                    nextEngines.Add(existing);
                    continue;
                }

                AudioDeviceInfo? device = FindDevice(catalogued, descriptor.DeviceId);
                if (device == null)
                {
                    continue;
                }

                try
                {
                    var engine = new RenderEngine(device, descriptor.LatencyMilliseconds);
                    engine.SetScopeCaptureEnabled(Volatile.Read(ref _scopeCaptureEnabled) != 0);
                    nextEngines.Add(engine);
                }
                catch
                {
                    // An invalid device shape cannot be made into a useful engine. It is omitted
                    // from the pool; valid devices remain independently usable.
                }
            }

            _settings = settings.Clone();
            _engines = nextEngines.ToArray();

            // A rebuilt engine is a fresh start, and changing a device's buffer is exactly how
            // a user answers a device TAKT stopped reopening — that answer must not be met by
            // a tracker still holding the old give-up.
            foreach (EngineDescriptor created in plan.Create)
            {
                _recovery.Forget(created.DeviceId);
            }

            _recovery.Retain(_engines.Select(engine => engine.Device.Id));

            // Retained engines get their gains re-applied too: gain is live-updatable and must
            // never be a reason to drop a running exclusive stream.
            foreach (RenderEngine engine in _engines)
            {
                ApplyChannelGainsToEngine(engine, _settings);
                ApplyMixDynamicsToEngine(engine, _settings);
            }

            _channelPool = BuildChannelPool(_engines, _settings);
            Interlocked.Increment(ref _configurationVersion);
        }

        StartAll();
    }

    /// <summary>
    /// Builds the engine set the given settings ask for, in pool order.
    /// </summary>
    /// <remarks>
    /// Channel count for an endpoint that already has a <em>running</em> engine is taken from
    /// that engine rather than the catalog. The catalog reads <c>MixFormat.Channels</c>, which
    /// is the shared-mode format; while TAKT holds a device in exclusive mode its own
    /// negotiated format is the authority, and a driver that reports a different shared-mode
    /// count in that state would otherwise fail the comparison on every pass — restart,
    /// reopen, property notification, refresh, restart.
    /// </remarks>
    private IReadOnlyList<EngineDescriptor> BuildDesiredEngines(
        AppSettings settings,
        RenderEngine[] currentEngines)
    {
        IReadOnlyList<AudioDeviceInfo> devices = GetDevicesSafely();
        var desired = new List<EngineDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string deviceId in settings.EnabledDeviceIds)
        {
            AudioDeviceInfo? device = FindDevice(devices, deviceId);
            if (device == null || !seen.Add(device.Id))
            {
                continue;
            }

            int latency = settings.BufferSizes.TryGetValue(device.Id, out int configuredLatency)
                ? configuredLatency
                : RenderEngine.DefaultLatencyMilliseconds;

            int channelCount = device.ChannelCount;
            foreach (RenderEngine engine in currentEngines)
            {
                if (string.Equals(engine.Device.Id, device.Id, StringComparison.Ordinal)
                    && engine.State == AudioEngineState.Running)
                {
                    channelCount = engine.Device.ChannelCount;
                    break;
                }
            }

            desired.Add(new EngineDescriptor(device.Id, channelCount, latency));
        }

        return desired;
    }

    /// <summary>
    /// Describes the live engine set for reconciliation.
    /// </summary>
    /// <param name="engines">The engines to describe.</param>
    /// <returns>One descriptor per engine, in pool order.</returns>
    private static IReadOnlyList<EngineDescriptor> DescribeEngines(RenderEngine[] engines)
    {
        var descriptors = new List<EngineDescriptor>(engines.Length);
        foreach (RenderEngine engine in engines)
        {
            descriptors.Add(new EngineDescriptor(
                engine.Device.Id,
                engine.Device.ChannelCount,
                engine.LatencyMilliseconds));
        }

        return descriptors;
    }

    /// <summary>
    /// Gets the engine set the given settings would produce, for callers deciding whether an
    /// apply is needed at all.
    /// </summary>
    /// <param name="settings">Settings to evaluate.</param>
    /// <returns>The reconciliation plan against the live engine set.</returns>
    public EngineReconciliationResult PlanFor(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_lifecycleGate)
        {
            RenderEngine[] engines = _engines;
            return EngineReconciliation.Plan(DescribeEngines(engines), BuildDesiredEngines(settings, engines));
        }
    }

    /// <summary>
    /// Starts each configured engine independently, retaining failure status per device.
    /// </summary>
    public void StartAll()
    {
        ThrowIfDisposed();
        RenderEngine[] engines = Volatile.Read(ref _engines);
        foreach (RenderEngine engine in engines)
        {
            // An engine already running is not reopened by TryStart, so it must not look like
            // a stream open to the volume layer either — arming a window for it would give the
            // hold a licence to act on a level nothing had disturbed.
            if (engine.State == AudioEngineState.Running)
            {
                continue;
            }

            string deviceId = engine.Device.Id;
            EngineStarting?.Invoke(this, new EngineLifecycleEventArgs(deviceId));
            bool started = engine.TryStart();
            AppLog.Write($"engine start: {deviceId} -> {(started ? "running" : engine.FailureReason ?? "failed")}");
            if (started)
            {
                EngineStarted?.Invoke(this, new EngineLifecycleEventArgs(deviceId));
            }
        }
    }

    /// <summary>
    /// Reopens engines that stopped without being asked to, within a bounded attempt budget.
    /// </summary>
    /// <remarks>
    /// An exclusive stream can die for reasons unrelated to the device: NAudio's exclusive
    /// event-sync loop waits only <c>3 × latency</c> for the driver's buffer event and then
    /// writes regardless, so an interface that misses that window once throws out of the
    /// render loop. Before v0.7.1 that was terminal — the engine sat
    /// <see cref="AudioEngineState.Invalidated" /> and nothing reopened it, which is what a
    /// user experiences as "it disconnects every ten minutes and never comes back".
    /// <para>
    /// Deliberate stops are never touched: <see cref="RenderEngine.Stop" /> leaves an engine
    /// <see cref="AudioEngineState.Stopped" />, and only <c>Failed</c> and <c>Invalidated</c>
    /// are recovered. Called from the existing status poll, so no new timer and nothing runs
    /// in the steady state beyond a state comparison per engine.
    /// </para>
    /// </remarks>
    /// <returns>The number of engines reopened successfully.</returns>
    public int RecoverStoppedEngines()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        RenderEngine[] engines = Volatile.Read(ref _engines);
        int recovered = 0;

        foreach (RenderEngine engine in engines)
        {
            string deviceId = engine.Device.Id;
            AudioEngineState state = engine.State;
            if (!_recovery.ShouldRestart(deviceId, state))
            {
                // A budget can run out without any reopen having failed: the fifth attempt
                // may open cleanly and collapse again before the stability window returns it.
                // Nothing below runs in that case, so the device would sit dead displaying
                // the reason it stopped, looking like it was still being retried.
                if ((state == AudioEngineState.Failed || state == AudioEngineState.Invalidated)
                    && _recovery.TryReportGivenUp(deviceId))
                {
                    int spent = _recovery.GetAttempts(deviceId);
                    AppLog.Write($"engine recovery: {deviceId} giving up after {spent} attempts");
                    engine.MarkDeviceInvalidated(
                        (engine.FailureReason ?? "The audio device stopped.")
                        + $" Stopped reopening after {spent} attempts.");
                }

                continue;
            }

            int attempt = _recovery.GetAttempts(deviceId) + 1;
            AppLog.Write(
                $"engine recovery: {deviceId} attempt {attempt}/{EngineRecoveryTracker.MaxConsecutiveAttempts} "
                + $"after {state}: {engine.FailureReason ?? "no reason given"}");
            _recovery.RecordAttempt(deviceId);

            // Same lifecycle contract as StartAll: the volume layer captures the endpoint's
            // pre-open level synchronously here, and a recovery reopen moves that level
            // exactly like the first open did.
            EngineStarting?.Invoke(this, new EngineLifecycleEventArgs(deviceId));
            bool started = engine.TryStart();
            AppLog.Write($"engine recovery: {deviceId} -> {(started ? "running" : engine.FailureReason ?? "failed")}");

            if (started)
            {
                EngineStarted?.Invoke(this, new EngineLifecycleEventArgs(deviceId));
                recovered++;
                continue;
            }

            if (_recovery.TryReportGivenUp(deviceId))
            {
                // Say so rather than leaving a device that looks like it is still trying.
                AppLog.Write($"engine recovery: {deviceId} giving up after {attempt} attempts");
                engine.MarkDeviceInvalidated(
                    (engine.FailureReason ?? "The audio device stopped.")
                    + $" Stopped reopening after {attempt} attempts.");
            }
        }

        return recovered;
    }

    /// <summary>
    /// Stops all configured engines and leaves their channel pool intact.
    /// </summary>
    public void StopAll()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RenderEngine[] engines = Volatile.Read(ref _engines);
        foreach (RenderEngine engine in engines)
        {
            engine.Stop();
        }
    }

    /// <summary>
    /// Gets a point-in-time status for every configured engine.
    /// </summary>
    /// <returns>Independent per-device engine statuses.</returns>
    public AudioEngineStatus[] GetStatuses()
    {
        RenderEngine[] engines = Volatile.Read(ref _engines);
        var statuses = new AudioEngineStatus[engines.Length];
        for (int index = 0; index < engines.Length; index++)
        {
            statuses[index] = engines[index].GetStatus();
        }

        return statuses;
    }

    /// <summary>
    /// Finds an enabled engine by its stable endpoint ID.
    /// </summary>
    /// <param name="deviceId">Endpoint ID.</param>
    /// <param name="engine">Matching engine, when enabled.</param>
    /// <returns><see langword="true"/> when the endpoint is enabled.</returns>
    public bool TryGetEngine(string deviceId, out RenderEngine? engine)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        foreach (RenderEngine candidate in Volatile.Read(ref _engines))
        {
            if (string.Equals(candidate.Device.Id, deviceId, StringComparison.Ordinal))
            {
                engine = candidate;
                return true;
            }
        }

        engine = null;
        return false;
    }

    /// <summary>
    /// Injects a bounded diagnostic 40 Hz snapshot into one enabled device.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="durationMilliseconds">Diagnostic duration, capped at ten seconds.</param>
    /// <returns><see langword="true"/> when the engine accepted the diagnostic snapshot.</returns>
    public bool StartTestTone(string deviceId, int durationMilliseconds = 2000)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        if (!TryGetEngine(deviceId, out RenderEngine? engine)
            || engine == null
            || engine.State != AudioEngineState.Running)
        {
            return false;
        }

        engine.RequestTestTone(durationMilliseconds);
        return true;
    }

    /// <summary>
    /// Arms an externally-triggered latency measurement on one running device engine.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="startQpc">Measurement start timestamp in the Stopwatch clock domain.</param>
    /// <returns><see langword="true" /> when the target engine accepted the measurement.</returns>
    public bool ArmLatencyMeasurement(string deviceId, long startQpc)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        if (!TryGetEngine(deviceId, out RenderEngine? engine)
            || engine == null
            || engine.State != AudioEngineState.Running)
        {
            return false;
        }

        engine.ArmLatencyMeasurement(startQpc);
        return true;
    }

    /// <summary>
    /// Injects a short diagnostic tone into one local channel of a running device.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="localChannel">Zero-based local channel index.</param>
    /// <param name="durationMilliseconds">Diagnostic duration, capped by the engine.</param>
    /// <param name="frequency">Diagnostic frequency in hertz.</param>
    /// <returns><see langword="true" /> when the running engine accepted the request.</returns>
    public bool StartChannelTest(
        string deviceId,
        int localChannel,
        int durationMilliseconds = 350,
        float frequency = 60f)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        if (!TryGetEngine(deviceId, out RenderEngine? engine)
            || engine == null
            || engine.State != AudioEngineState.Running
            || (uint)localChannel >= (uint)engine.Device.ChannelCount)
        {
            return false;
        }

        engine.RequestTestTone(durationMilliseconds, localChannel, frequency);
        return true;
    }

    /// <summary>
    /// Copies a recent rendered scope for one local channel of an enabled device.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="localChannel">Zero-based local channel index.</param>
    /// <param name="destination">Caller-owned destination sample buffer.</param>
    /// <returns><see langword="true" /> when a running engine supplied a scope.</returns>
    public bool TryCopyChannelScope(string deviceId, int localChannel, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(destination);
        return TryGetEngine(deviceId, out RenderEngine? engine)
            && engine != null
            && engine.TryCopyChannelScope(localChannel, destination);
    }

    /// <summary>Copies the recent additive scope before global and per-channel dynamics.</summary>
    public bool TryCopyPreDynamicsChannelScope(string deviceId, int localChannel, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(destination);
        return TryGetEngine(deviceId, out RenderEngine? engine)
            && engine != null
            && engine.TryCopyPreDynamicsChannelScope(localChannel, destination);
    }

    /// <summary>Updates global mix headroom live and records the sanitized setting.</summary>
    public void UpdateMixHeadroomDecibels(float decibels)
    {
        ThrowIfDisposed();
        float sanitized = MixDynamics.SanitizeHeadroomDecibels(decibels);
        lock (_lifecycleGate)
        {
            _settings.MixHeadroomDecibels = sanitized;
            ApplyMixHeadroomToEngines(_engines, sanitized);

            Interlocked.Increment(ref _configurationVersion);
        }
    }

    /// <summary>Updates the soft-limiter knee live and records the sanitized setting.</summary>
    public void UpdateLimiterKneePercent(float percent)
    {
        ThrowIfDisposed();
        float sanitized = MixDynamics.SanitizeLimiterKneePercent(percent);
        lock (_lifecycleGate)
        {
            _settings.LimiterKneePercent = sanitized;
            ApplyLimiterKneeToEngines(_engines, sanitized);

            Interlocked.Increment(ref _configurationVersion);
        }
    }

    /// <summary>Restores the recommended live dynamics settings without reopening engines.</summary>
    public void ResetMixDynamicsRecommended()
    {
        UpdateMixHeadroomDecibels(MixDynamics.DefaultHeadroomDecibels);
        UpdateLimiterKneePercent(MixDynamics.DefaultLimiterKneePercent);
    }

    /// <summary>
    /// Updates one persisted channel display name without restarting its audio engine.
    /// </summary>
    /// <param name="deviceId">Stable owning endpoint ID.</param>
    /// <param name="localChannelIndex">Zero-based local channel index.</param>
    /// <param name="displayName">New display name; blank values restore the stable label.</param>
    public void UpdateChannelDisplayName(string deviceId, int localChannelIndex, string displayName)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(displayName);
        ThrowIfDisposed();

        lock (_lifecycleGate)
        {
            string key = GetChannelKey(deviceId, localChannelIndex);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                _settings.ChannelDisplayNames.Remove(key);
            }
            else
            {
                _settings.ChannelDisplayNames[key] = displayName;
            }

            _channelPool = BuildChannelPool(_engines, _settings);
            Interlocked.Increment(ref _configurationVersion);
        }
    }

    /// <summary>
    /// Updates one channel's linear output gain without restarting its audio engine. The
    /// change takes effect immediately on a running engine and is persisted into settings.
    /// </summary>
    /// <param name="deviceId">Stable owning endpoint ID.</param>
    /// <param name="localChannelIndex">Zero-based local channel index.</param>
    /// <param name="gain">Linear gain multiplier (1.0 = unity).</param>
    public void UpdateChannelGain(string deviceId, int localChannelIndex, float gain)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ThrowIfDisposed();

        float sanitized = float.IsNaN(gain) || float.IsInfinity(gain)
            ? 1f
            : Math.Clamp(gain, 0f, VoiceSynthesizer.MaxChannelGain);

        lock (_lifecycleGate)
        {
            string key = GetChannelKey(deviceId, localChannelIndex);

            // Unity is the default, so drop the entry rather than persist a redundant 1.0.
            if (Math.Abs(sanitized - 1f) < 1e-4f)
            {
                _settings.ChannelGains.Remove(key);
            }
            else
            {
                _settings.ChannelGains[key] = sanitized;
            }

            // _engines is only mutated under _lifecycleGate, so this read is stable here.
            if (TryGetEngine(deviceId, out RenderEngine? engine) && engine != null)
            {
                engine.SetChannelGain(localChannelIndex, sanitized);
            }

            _channelPool = BuildChannelPool(_engines, _settings);
            Interlocked.Increment(ref _configurationVersion);
        }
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
            foreach (RenderEngine engine in _engines)
            {
                engine.Dispose();
            }

            _engines = Array.Empty<RenderEngine>();
            _channelPool = Array.Empty<AudioChannelInfo>();
        }

        if (_ownsDeviceCatalog)
        {
            _deviceCatalog.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private IReadOnlyList<AudioDeviceInfo> GetDevicesSafely()
    {
        try
        {
            return _deviceCatalog.GetRenderDevices();
        }
        catch
        {
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    private static AudioDeviceInfo? FindDevice(IReadOnlyList<AudioDeviceInfo> devices, string deviceId)
    {
        for (int index = 0; index < devices.Count; index++)
        {
            if (string.Equals(devices[index].Id, deviceId, StringComparison.Ordinal))
            {
                return devices[index];
            }
        }

        return null;
    }

    private static void ApplyChannelGainsToEngine(RenderEngine engine, AppSettings settings)
    {
        for (int localChannel = 0; localChannel < engine.Device.ChannelCount; localChannel++)
        {
            string key = GetChannelKey(engine.Device.Id, localChannel);
            engine.SetChannelGain(localChannel, ResolveChannelGain(settings, key));
        }
    }

    private static void ApplyMixDynamicsToEngine(RenderEngine engine, AppSettings settings)
    {
        engine.SetMixHeadroomDecibels(settings.MixHeadroomDecibels);
        engine.SetLimiterKneePercent(settings.LimiterKneePercent);
    }

    /// <summary>Applies a live headroom update to every running engine without reopening streams.</summary>
    internal static void ApplyMixHeadroomToEngines(IReadOnlyList<RenderEngine> engines, float decibels)
    {
        ArgumentNullException.ThrowIfNull(engines);
        foreach (RenderEngine engine in engines)
        {
            engine.SetMixHeadroomDecibels(decibels);
        }
    }

    /// <summary>Applies a live limiter update to every running engine without reopening streams.</summary>
    internal static void ApplyLimiterKneeToEngines(IReadOnlyList<RenderEngine> engines, float percent)
    {
        ArgumentNullException.ThrowIfNull(engines);
        foreach (RenderEngine engine in engines)
        {
            engine.SetLimiterKneePercent(percent);
        }
    }

    private static bool ContainsDevice(List<RenderEngine> engines, string deviceId)
    {
        foreach (RenderEngine engine in engines)
        {
            if (string.Equals(engine.Device.Id, deviceId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static AudioChannelInfo[] BuildChannelPool(RenderEngine[] engines, AppSettings settings)
    {
        int channelCount = 0;
        for (int index = 0; index < engines.Length; index++)
        {
            channelCount += engines[index].Device.ChannelCount;
        }

        var pool = new AudioChannelInfo[Math.Min(channelCount, TAKT.Ipc.Protocol.ProtocolConstants.MaxChannels)];
        int poolIndex = 0;
        for (int deviceOrdinal = 0; deviceOrdinal < engines.Length; deviceOrdinal++)
        {
            AudioDeviceInfo device = engines[deviceOrdinal].Device;
            for (int localChannel = 0; localChannel < device.ChannelCount && poolIndex < pool.Length; localChannel++)
            {
                string key = GetChannelKey(device.Id, localChannel);
                string stableLabel = GetStableChannelLabel(deviceOrdinal, localChannel);
                string displayName = settings.ChannelDisplayNames.TryGetValue(key, out string? configuredName)
                    && !string.IsNullOrWhiteSpace(configuredName)
                    ? configuredName
                    : stableLabel;
                pool[poolIndex] = new AudioChannelInfo(
                    poolIndex,
                    device.Id,
                    deviceOrdinal,
                    localChannel,
                    stableLabel,
                    displayName,
                    ResolveChannelGain(settings, key));
                poolIndex++;
            }
        }

        return pool;
    }

    /// <summary>
    /// Builds the stable settings key for one local device channel.
    /// </summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="localChannelIndex">Zero-based local channel index.</param>
    /// <returns>Persisted channel-name key.</returns>
    public static string GetChannelKey(string deviceId, int localChannelIndex)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return deviceId + ":" + localChannelIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Resolves the persisted linear gain for one channel, defaulting to unity when the value
    /// is absent or not a finite positive number.
    /// </summary>
    private static float ResolveChannelGain(AppSettings settings, string key)
    {
        if (settings.ChannelGains.TryGetValue(key, out float gain)
            && !float.IsNaN(gain)
            && !float.IsInfinity(gain)
            && gain >= 0f)
        {
            return Math.Min(gain, VoiceSynthesizer.MaxChannelGain);
        }

        return 1f;
    }

    private static string GetStableChannelLabel(int deviceOrdinal, int localChannel)
    {
        string deviceLabel = deviceOrdinal < 26
            ? ((char)('A' + deviceOrdinal)).ToString()
            : (deviceOrdinal + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return deviceLabel + "." + (localChannel + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
