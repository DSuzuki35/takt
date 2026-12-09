using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using TAKT.App.Audio;
using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;

namespace TAKT.App.Ipc;

/// <summary>
/// Coordinates the app-side IPC lifetime, channel-map publication, heartbeats, and snapshot delivery.
/// </summary>
public sealed unsafe class AppIpcService : IDisposable
{
    /// <summary>
    /// Independent app heartbeat period in milliseconds.
    /// </summary>
    public const int AppHeartbeatPeriodMilliseconds = 250;

    /// <summary>
    /// Time without a plugin heartbeat before the connection is stale.
    /// </summary>
    public const int PluginHeartbeatTimeoutMilliseconds = 1000;

    private readonly AudioEngineController _audioEngineController;
    private readonly TaktIpcApp _ipc;
    private readonly VoiceSnapshotEntry[] _snapshotBuffer = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
    private readonly ChannelMapEntry[] _channelMapBuffer = new ChannelMapEntry[ProtocolConstants.MaxChannels];
    private readonly object _lifecycleGate = new();
    private readonly object _mapPublicationGate = new();
    private readonly object _deliveryGate = new();
    private PublishedRouting? _publishedRouting;
    private Timer? _heartbeatTimer;
    private Thread? _snapshotThread;
    private int _publishedConfigurationVersion = -1;
    private int _running;
    private int _disposed;
    private int _heartbeatTickRunning;
    private int _pluginHeartbeatFresh;
    private long _lastPluginHeartbeat;
    private long _lastPluginHeartbeatTimestamp;
    private long _lastSnapshotTimestamp;
    private string? _snapshotThreadFailure;
    private long _publishedChannelMapVersion;

    /// <summary>
    /// Creates the app mapping and prepares the service's fixed-size transfer buffers.
    /// </summary>
    /// <param name="audioEngineController">Controller receiving translated snapshots.</param>
    /// <param name="mappingName">Optional mapping name override.</param>
    public AppIpcService(AudioEngineController audioEngineController, string mappingName = TaktIpcApp.MappingName)
    {
        ArgumentNullException.ThrowIfNull(audioEngineController);

        _audioEngineController = audioEngineController;
        _ipc = new TaktIpcApp(mappingName);
    }

    /// <summary>
    /// Gets the owned IPC facade.
    /// </summary>
    public TaktIpcApp Ipc => _ipc;

    /// <summary>
    /// Gets whether the plugin heartbeat has changed within the configured timeout.
    /// </summary>
    public bool IsPluginConnected => Volatile.Read(ref _pluginHeartbeatFresh) != 0;

    /// <summary>
    /// Gets the last observed plugin heartbeat value.
    /// </summary>
    public long LastPluginHeartbeat => Volatile.Read(ref _lastPluginHeartbeat);

    /// <summary>
    /// Gets the latest snapshot timestamp copied from the plugin.
    /// </summary>
    public long LastSnapshotTimestamp => Volatile.Read(ref _lastSnapshotTimestamp);

    /// <summary>
    /// Gets the age of the latest copied snapshot in milliseconds.
    /// </summary>
    public double? SnapshotAgeMilliseconds
    {
        get
        {
            long timestamp = Volatile.Read(ref _lastSnapshotTimestamp);
            if (timestamp <= 0)
            {
                return null;
            }

            long elapsed = Math.Max(0, Stopwatch.GetTimestamp() - timestamp);
            return elapsed * 1000.0 / Stopwatch.Frequency;
        }
    }

    /// <summary>
    /// Gets the latest snapshot-thread failure, if the pump had to silence itself.
    /// </summary>
    public string? SnapshotThreadFailure => Volatile.Read(ref _snapshotThreadFailure);

    /// <summary>
    /// Gets the most recently published channel-map version.
    /// </summary>
    public long PublishedChannelMapVersion => Volatile.Read(ref _publishedChannelMapVersion);

    /// <summary>
    /// Starts the independent heartbeat timer and dedicated snapshot pump.
    /// </summary>
    public void Start()
    {
        ThrowIfDisposed();

        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _running) != 0)
            {
                return;
            }

            PublishChannelMapIfChanged(force: true);
            _audioEngineController.StartAll();
            long pluginHeartbeat = _ipc.PluginHeartbeat.Read();
            Volatile.Write(ref _lastPluginHeartbeat, pluginHeartbeat);
            Volatile.Write(ref _lastPluginHeartbeatTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref _pluginHeartbeatFresh, 0);
            Volatile.Write(ref _snapshotThreadFailure, null);
            Volatile.Write(ref _running, 1);
            _heartbeatTimer = new Timer(
                HeartbeatTick,
                null,
                TimeSpan.Zero,
                TimeSpan.FromMilliseconds(AppHeartbeatPeriodMilliseconds));
            _snapshotThread = new Thread(PumpSnapshots)
            {
                IsBackground = true,
                Name = "TAKT IPC snapshot pump",
                Priority = ThreadPriority.AboveNormal,
            };
            _snapshotThread.Start();
        }
    }

    /// <summary>
    /// Stops the snapshot pump, heartbeat timer, and all app-side IPC activity.
    /// </summary>
    public void Stop()
    {
        if (Volatile.Read(ref _running) == 0)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _running, 0) == 0)
            {
                return;
            }

            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            Thread? snapshotThread = _snapshotThread;
            _snapshotThread = null;
            if (snapshotThread != null && snapshotThread != Thread.CurrentThread)
            {
                snapshotThread.Join(TimeSpan.FromSeconds(2));
            }

            Volatile.Write(ref _pluginHeartbeatFresh, 0);
        }
    }

    /// <summary>
    /// Publishes the current controller channel pool immediately.
    /// </summary>
    /// <returns>The new channel-map version.</returns>
    public long PublishChannelMap()
    {
        ThrowIfDisposed();
        return PublishChannelMapIfChanged(force: true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _ipc.Dispose();
        GC.SuppressFinalize(this);
    }

    private long PublishChannelMapIfChanged(bool force)
    {
        lock (_mapPublicationGate)
        {
            AudioRoutingConfiguration configuration = _audioEngineController.CaptureRoutingConfiguration();
            if (!force
                && configuration.ConfigurationVersion == _publishedConfigurationVersion
                && Volatile.Read(ref _publishedRouting) != null)
            {
                return Volatile.Read(ref _publishedChannelMapVersion);
            }

            int count = Math.Min(configuration.ChannelPool.Length, ProtocolConstants.MaxChannels);
            for (int index = 0; index < count; index++)
            {
                AudioChannelInfo channel = configuration.ChannelPool[index];
                ChannelMapEntry entry = default;
                entry.DeviceOrdinal = channel.DeviceOrdinal;
                entry.ChannelIndex = channel.LocalChannelIndex;
                CopyChannelName(ref entry, channel.DisplayName);
                _channelMapBuffer[index] = entry;
            }

            long version = _ipc.ChannelMapWriter.Publish(_channelMapBuffer, count);
            var buffers = new EngineSnapshotBuffer[configuration.Engines.Length];
            for (int index = 0; index < configuration.Engines.Length; index++)
            {
                buffers[index] = new EngineSnapshotBuffer(configuration.Engines[index]);
            }

            lock (_deliveryGate)
            {
                Volatile.Write(ref _publishedRouting, new PublishedRouting(version, configuration.ChannelPool, buffers));
            }
            _publishedConfigurationVersion = configuration.ConfigurationVersion;
            Volatile.Write(ref _publishedChannelMapVersion, version);
            return version;
        }
    }

    private void HeartbeatTick(object? state)
    {
        if (Interlocked.Exchange(ref _heartbeatTickRunning, 1) != 0 || Volatile.Read(ref _running) == 0)
        {
            return;
        }

        try
        {
            _ipc.AppHeartbeat.Beat();
            long heartbeat = _ipc.PluginHeartbeat.Read();
            long now = Stopwatch.GetTimestamp();
            lock (_deliveryGate)
            {
                if (heartbeat != Volatile.Read(ref _lastPluginHeartbeat))
                {
                    Volatile.Write(ref _lastPluginHeartbeat, heartbeat);
                    Volatile.Write(ref _lastPluginHeartbeatTimestamp, now);
                    Volatile.Write(ref _pluginHeartbeatFresh, 1);
                }
                else if (IsHeartbeatExpired(now) && Interlocked.Exchange(ref _pluginHeartbeatFresh, 0) != 0)
                {
                    FadeAllEngines();
                }
            }
        }
        catch
        {
            // The timer must not terminate the app when an IPC view is being torn down.
        }
        finally
        {
            Volatile.Write(ref _heartbeatTickRunning, 0);
        }
    }

    private void PumpSnapshots()
    {
        while (Volatile.Read(ref _running) != 0)
        {
            try
            {
                PumpSnapshotIteration();
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _snapshotThreadFailure, exception.Message);
                FadeAllEngines();
            }

            _ipc.SnapshotSignal.WaitOne(50);
        }
    }

    internal static bool TryDeliverSnapshot(
        VoiceSnapshotEntry[] snapshot,
        int count,
        bool heartbeatFresh,
        long snapshotChannelMapVersion,
        long snapshotQpcTimestamp,
        long nowQpcTimestamp,
        PublishedRouting route)
    {
        if (!heartbeatFresh
            || snapshotChannelMapVersion != route.ChannelMapVersion
            || !IsSnapshotTimestampFresh(snapshotQpcTimestamp, nowQpcTimestamp))
        {
            return false;
        }

        DeliverSnapshot(snapshot, count, route.ChannelPool, route.EngineBuffers);
        return true;
    }

    internal bool TryDeliverCurrentSnapshot(
        VoiceSnapshotEntry[] snapshot,
        int count,
        long snapshotChannelMapVersion,
        long snapshotQpcTimestamp,
        long nowQpcTimestamp)
    {
        lock (_deliveryGate)
        {
            PublishedRouting? route = Volatile.Read(ref _publishedRouting);
            return route != null && TryDeliverSnapshot(
                snapshot,
                count,
                IsPluginConnected,
                snapshotChannelMapVersion,
                snapshotQpcTimestamp,
                nowQpcTimestamp,
                route);
        }
    }

    private void PumpSnapshotIteration()
    {
        PublishChannelMapIfChanged(force: false);
        bool hasNewSnapshot = _ipc.SnapshotReader.TryRead(
            _snapshotBuffer,
            out long channelMapVersion,
            out long qpcTimestamp,
            out int count);
        if (hasNewSnapshot)
        {
            Volatile.Write(ref _lastSnapshotTimestamp, qpcTimestamp);
        }

        bool shouldPumpDiagnosticTones = ShouldPumpDiagnosticTones();
        if (hasNewSnapshot)
        {
            bool delivered = TryDeliverCurrentSnapshot(
                _snapshotBuffer,
                count,
                channelMapVersion,
                qpcTimestamp,
                Stopwatch.GetTimestamp());
            if (!delivered && shouldPumpDiagnosticTones)
            {
                PumpDiagnosticTones();
            }
        }
        else if (shouldPumpDiagnosticTones)
        {
            PumpDiagnosticTones();
        }
    }

    private void PumpDiagnosticTones()
    {
        lock (_deliveryGate)
        {
            PublishedRouting? route = Volatile.Read(ref _publishedRouting);
            if (route != null)
            {
                DeliverSnapshot(Array.Empty<VoiceSnapshotEntry>(), 0, route.ChannelPool, route.EngineBuffers);
            }
        }
    }

    private static bool IsSnapshotTimestampFresh(long snapshotQpcTimestamp, long nowQpcTimestamp)
    {
        if (snapshotQpcTimestamp <= 0 || snapshotQpcTimestamp > nowQpcTimestamp)
        {
            return false;
        }

        long timeoutTicks = Stopwatch.Frequency * PluginHeartbeatTimeoutMilliseconds / 1000;
        return nowQpcTimestamp - snapshotQpcTimestamp <= timeoutTicks;
    }

    private static void DeliverSnapshot(
        VoiceSnapshotEntry[] snapshot,
        int count,
        AudioChannelInfo[] pool,
        EngineSnapshotBuffer[] buffers)
    {
        for (int engineIndex = 0; engineIndex < buffers.Length; engineIndex++)
        {
            EngineSnapshotBuffer engineBuffer = buffers[engineIndex];
            int localCount = 0;
            for (int sourceIndex = 0; sourceIndex < count; sourceIndex++)
            {
                VoiceSnapshotEntry source = snapshot[sourceIndex];
                if ((uint)source.TargetChannel >= (uint)pool.Length || localCount == engineBuffer.Entries.Length)
                {
                    continue;
                }

                AudioChannelInfo channel = pool[source.TargetChannel];
                if (!string.Equals(channel.DeviceId, engineBuffer.Engine.Device.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                source.TargetChannel = channel.LocalChannelIndex;
                engineBuffer.Entries[localCount++] = source;
            }

            bool testToneActive = engineBuffer.Engine.IsTestToneActive;
            if (testToneActive)
            {
                int testToneChannel = engineBuffer.Engine.TestToneChannel;
                int firstChannel = testToneChannel == -1 ? 0 : testToneChannel;
                int endChannel = testToneChannel == -1
                    ? engineBuffer.Engine.Device.ChannelCount
                    : testToneChannel + 1;
                for (int channel = firstChannel;
                     channel < endChannel
                     && (uint)channel < (uint)engineBuffer.Engine.Device.ChannelCount
                     && localCount < engineBuffer.Entries.Length;
                     channel++)
                {
                    engineBuffer.Entries[localCount++] = new VoiceSnapshotEntry
                    {
                        VoiceId = int.MinValue,
                        TargetChannel = channel,
                        Gain = 0.2f,
                        Frequency = engineBuffer.Engine.TestToneFrequency,
                    };
                }
            }

            engineBuffer.Engine.SubmitSnapshot(engineBuffer.Entries, localCount);
            engineBuffer.TestToneWasActive = testToneActive;
            engineBuffer.NextTestToneTimestamp = testToneActive
                ? Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 20)
                : 0;
        }
    }

    private bool ShouldPumpDiagnosticTones()
    {
        long now = Stopwatch.GetTimestamp();
        bool shouldPump = false;
        PublishedRouting? route = Volatile.Read(ref _publishedRouting);
        if (route == null)
        {
            return false;
        }

        foreach (EngineSnapshotBuffer buffer in route.EngineBuffers)
        {
            bool active = buffer.Engine.IsTestToneActive;
            if (active && now >= buffer.NextTestToneTimestamp)
            {
                shouldPump = true;
            }
            else if (!active && buffer.TestToneWasActive)
            {
                shouldPump = true;
            }
        }

        return shouldPump;
    }

    private void FadeAllEngines()
    {
        foreach (RenderEngine engine in _audioEngineController.Engines)
        {
            engine.FadeAllVoices();
        }
    }

    private bool IsHeartbeatExpired(long now)
    {
        long elapsedTicks = now - Volatile.Read(ref _lastPluginHeartbeatTimestamp);
        long timeoutTicks = (long)(Stopwatch.Frequency * (PluginHeartbeatTimeoutMilliseconds / 1000.0));
        return elapsedTicks >= timeoutTicks;
    }

    private static void CopyChannelName(ref ChannelMapEntry entry, string name)
    {
        fixed (char* destination = entry.Name)
        {
            int length = Math.Min(name.Length, ProtocolConstants.MaxChannelNameChars);
            for (int index = 0; index < length; index++)
            {
                destination[index] = name[index];
            }

            if (length < ProtocolConstants.MaxChannelNameChars)
            {
                destination[length] = '\0';
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    internal sealed class EngineSnapshotBuffer
    {
        public EngineSnapshotBuffer(RenderEngine engine)
        {
            Engine = engine;
            Entries = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
        }

        public RenderEngine Engine { get; }

        public VoiceSnapshotEntry[] Entries { get; }

        public bool TestToneWasActive { get; set; }

        public long NextTestToneTimestamp { get; set; }
    }

    internal sealed class PublishedRouting
    {
        public PublishedRouting(long channelMapVersion, AudioChannelInfo[] channelPool, EngineSnapshotBuffer[] engineBuffers)
        {
            ChannelMapVersion = channelMapVersion;
            ChannelPool = channelPool ?? throw new ArgumentNullException(nameof(channelPool));
            EngineBuffers = engineBuffers ?? throw new ArgumentNullException(nameof(engineBuffers));
        }

        public long ChannelMapVersion { get; }

        public AudioChannelInfo[] ChannelPool { get; }

        public EngineSnapshotBuffer[] EngineBuffers { get; }
    }
}
