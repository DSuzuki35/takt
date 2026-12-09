using System;
using System.Diagnostics;
using System.Threading;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// Owns the plugin-side IPC lifecycle and exposes the data-thread publication boundary.
/// </summary>
public sealed class PluginIpcService : IDisposable
{
    /// <summary>
    /// Poll interval used while the app mapping is unavailable.
    /// </summary>
    public const int ReattachPollPeriodMilliseconds = 1000;

    /// <summary>
    /// Time without a changed app heartbeat before the app is considered stale.
    /// </summary>
    public const int AppHeartbeatTimeoutMilliseconds = 1000;

    private readonly TaktIpcPlugin _ipc;
    private readonly Timer _reattachTimer;
    private int _started;
    private int _disposed;
    private int _polling;
    private TaktIpcPlugin? _attachedIpc;
    private Action<string>? _log;
    private string? _lastFailureReason;
    private long _lastChannelMapVersion;
    private long _lastAppHeartbeat;
    private long _lastAppHeartbeatTimestamp;
    private int _lastChannelCount;
    private int _appHeartbeatFresh;
    private int _appConnectionLoggedState = -1;
    private int _publishedVoiceCount;

    /// <summary>
    /// Creates a plugin IPC service.
    /// </summary>
    /// <param name="mappingName">The app mapping name to attach to.</param>
    public PluginIpcService(string mappingName = TaktIpcApp.MappingName)
    {
        _ipc = new TaktIpcPlugin(mappingName);
        _reattachTimer = new Timer(PollForMapping, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Gets whether a validated app mapping is currently attached.
    /// </summary>
    public bool IsConnected => Volatile.Read(ref _attachedIpc) != null;

    /// <summary>
    /// Gets whether a validated mapping is attached and its app heartbeat is fresh.
    /// </summary>
    public bool IsAppConnected => Volatile.Read(ref _attachedIpc) != null && Volatile.Read(ref _appHeartbeatFresh) != 0;

    /// <summary>
    /// Gets the latest attach or publication failure reason.
    /// </summary>
    public string? LastFailureReason => Volatile.Read(ref _lastFailureReason);

    /// <summary>
    /// Gets the most recent channel-map version successfully read by the plugin.
    /// </summary>
    public long LastChannelMapVersion => Interlocked.Read(ref _lastChannelMapVersion);

    /// <summary>
    /// Gets the most recently observed app heartbeat value.
    /// </summary>
    public long LastAppHeartbeat => Volatile.Read(ref _lastAppHeartbeat);

    /// <summary>
    /// Gets the number of channels in the most recently read app map.
    /// </summary>
    public int LastChannelCount => Volatile.Read(ref _lastChannelCount);

    /// <summary>
    /// Gets the number of voices in the most recently published snapshot.
    /// </summary>
    public int PublishedVoiceCount => Volatile.Read(ref _publishedVoiceCount);

    /// <summary>
    /// Starts the slow attach/reattach poller.
    /// </summary>
    public void Start()
    {
        ThrowIfDisposed();

        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _reattachTimer.Change(0, ReattachPollPeriodMilliseconds);
        }
    }

    /// <summary>
    /// Stops polling and detaches the current mapping.
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _started, 0) == 1)
        {
            _reattachTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        TaktIpcPlugin? detached = Interlocked.Exchange(ref _attachedIpc, null);
        if (detached != null)
        {
            detached.Detach();
        }

        Volatile.Write(ref _appHeartbeatFresh, 0);
        Volatile.Write(ref _appConnectionLoggedState, -1);
    }

    /// <summary>
    /// Publishes a bounded voice batch and beats the plugin heartbeat for the tick.
    /// This method performs only shared-memory access after attachment.
    /// </summary>
    /// <param name="channelMapVersion">The generation of the map used to index the batch.</param>
    /// <param name="qpcTimestamp">The query-performance-counter timestamp for the batch.</param>
    /// <param name="entries">The caller-owned preallocated voice-entry buffer.</param>
    /// <param name="count">The number of valid entries in <paramref name="entries"/>.</param>
    /// <returns><see langword="true"/> when the batch was published.</returns>
    public bool PublishSnapshot(long channelMapVersion, long qpcTimestamp, VoiceSnapshotEntry[] entries, int count)
    {
        if (entries == null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        if ((uint)count > ProtocolConstants.MaxVoices || count > entries.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Snapshot count exceeds the fixed voice capacity.");
        }

        TaktIpcPlugin? attached = Volatile.Read(ref _attachedIpc);
        if (attached == null)
        {
            return false;
        }

        try
        {
            attached.PluginHeartbeat.Beat();
            attached.SnapshotWriter.Publish(channelMapVersion, qpcTimestamp, entries, count);
            Volatile.Write(ref _publishedVoiceCount, count);
            return true;
        }
        catch (Exception exception)
        {
            MarkPublicationFailure(attached, exception);
            return false;
        }
    }

    /// <summary>
    /// Attempts to copy a newly published channel map into a caller-owned buffer.
    /// </summary>
    /// <param name="destination">The preallocated channel-entry destination.</param>
    /// <param name="count">Receives the number of copied entries.</param>
    /// <param name="version">Receives the channel-map version.</param>
    /// <returns><see langword="true"/> when a new complete map was copied.</returns>
    public bool TryReadChannelMap(ChannelMapEntry[] destination, out int count, out long version)
    {
        if (destination == null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        count = 0;
        version = 0;
        if (!IsAppConnected)
        {
            return false;
        }

        TaktIpcPlugin? attached = Volatile.Read(ref _attachedIpc);
        if (attached == null)
        {
            return false;
        }

        try
        {
            bool hasNewMap = attached.ChannelMapReader.TryRead(destination, out count, out version);
            if (hasNewMap)
            {
                Interlocked.Exchange(ref _lastChannelMapVersion, version);
                Volatile.Write(ref _lastChannelCount, count);
            }

            return hasNewMap;
        }
        catch (Exception exception)
        {
            MarkPublicationFailure(attached, exception);
            count = 0;
            version = 0;
            return false;
        }

    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _reattachTimer.Dispose();
        _ipc.Dispose();
        GC.SuppressFinalize(this);
    }

    internal void SetLogger(Action<string>? log)
    {
        _log = log;
        if (log != null && IsAppConnected)
        {
            LogAppConnectionState(connected: true);
        }
    }

    internal void LogInfo(string message)
    {
        Log(message);
    }

    private void PollForMapping(object? state)
    {
        _ = state;
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _started) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        try
        {
            TaktIpcPlugin? attached = Volatile.Read(ref _attachedIpc);
            if (attached != null)
            {
                RefreshAppHeartbeat(attached);
            }
            else if (_ipc.TryAttach(out string reason))
            {
                Volatile.Write(ref _lastFailureReason, null);
                Interlocked.Exchange(ref _lastChannelMapVersion, 0);
                Volatile.Write(ref _lastChannelCount, 0);
                Volatile.Write(ref _publishedVoiceCount, 0);
                Volatile.Write(ref _lastAppHeartbeat, 0);
                Volatile.Write(ref _lastAppHeartbeatTimestamp, 0);
                Volatile.Write(ref _appHeartbeatFresh, 0);
                Volatile.Write(ref _attachedIpc, _ipc);
            }
            else
            {
                Volatile.Write(ref _lastFailureReason, reason);
            }
        }
        catch (Exception exception)
        {
            TaktIpcPlugin? attached = Volatile.Read(ref _attachedIpc);
            if (attached != null)
            {
                MarkPublicationFailure(attached, exception);
            }

            Volatile.Write(ref _lastFailureReason, "TAKT IPC attach failed: " + exception.Message);
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    private void MarkPublicationFailure(TaktIpcPlugin attached, Exception exception)
    {
        if (Interlocked.CompareExchange(ref _attachedIpc, null, attached) == attached)
        {
            Volatile.Write(ref _appHeartbeatFresh, 0);
            Volatile.Write(ref _publishedVoiceCount, 0);
            Volatile.Write(ref _lastFailureReason, "TAKT IPC publication failed: " + exception.Message);
            LogAppConnectionState(connected: false);
        }
    }

    private void RefreshAppHeartbeat(TaktIpcPlugin attached)
    {
        long heartbeat = attached.AppHeartbeat.Read();
        long now = Stopwatch.GetTimestamp();
        long previous = Volatile.Read(ref _lastAppHeartbeat);
        if (heartbeat != previous)
        {
            Volatile.Write(ref _lastAppHeartbeat, heartbeat);
            Volatile.Write(ref _lastAppHeartbeatTimestamp, now);
            if (Interlocked.Exchange(ref _appHeartbeatFresh, 1) == 0)
            {
                LogAppConnectionState(connected: true);
            }

            return;
        }

        if (Volatile.Read(ref _appHeartbeatFresh) != 0 && IsAppHeartbeatExpired(now) &&
            Interlocked.Exchange(ref _appHeartbeatFresh, 0) != 0)
        {
            LogAppConnectionState(connected: false);
        }
    }

    private bool IsAppHeartbeatExpired(long now)
    {
        long elapsedTicks = now - Volatile.Read(ref _lastAppHeartbeatTimestamp);
        long timeoutTicks = (long)(Stopwatch.Frequency * (AppHeartbeatTimeoutMilliseconds / 1000.0));
        return elapsedTicks >= timeoutTicks;
    }

    private void Log(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // Logging must never break the heartbeat poller.
        }
    }

    private void LogAppConnectionState(bool connected)
    {
        if (_log == null)
        {
            return;
        }

        int state = connected ? 1 : 0;
        if (Interlocked.Exchange(ref _appConnectionLoggedState, state) == state)
        {
            return;
        }

        Log(connected
            ? "TAKT app heartbeat is fresh; app connected."
            : "TAKT app heartbeat is stale; app disconnected.");
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(PluginIpcService));
        }
    }
}
