using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Attaches the plugin side to an app-created TAKT memory-mapped file.
/// </summary>
public sealed unsafe class TaktIpcPlugin : IDisposable
{
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private HeartbeatSlot? _appHeartbeat;
    private HeartbeatSlot? _pluginHeartbeat;
    private SnapshotWriter? _snapshotWriter;
    private ChannelMapReader? _channelMapReader;
    private EventWaitHandle? _snapshotSignal;

    /// <summary>
    /// Creates a detached plugin facade.
    /// </summary>
    /// <param name="mappingName">Mapping name, defaulting to <see cref="TaktIpcApp.MappingName"/>.</param>
    public TaktIpcPlugin(string mappingName = TaktIpcApp.MappingName)
    {
        if (string.IsNullOrWhiteSpace(mappingName))
        {
            throw new ArgumentException("A mapping name is required.", nameof(mappingName));
        }

        MappingName = mappingName;
    }

    /// <summary>
    /// Mapping name used by this plugin facade.
    /// </summary>
    public string MappingName { get; }

    /// <summary>
    /// Gets whether the plugin is currently attached to a validated mapping.
    /// </summary>
    public bool IsAttached => _mapping != null;

    /// <summary>
    /// Gets the most recent attach failure reason, if any.
    /// </summary>
    public string? LastFailureReason { get; private set; }

    /// <summary>
    /// Attached mapping handle.
    /// </summary>
    public MemoryMappedFile Mapping => _mapping ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Attached read/write view of the fixed IPC layout.
    /// </summary>
    public MemoryMappedViewAccessor View => _view ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// App heartbeat reader.
    /// </summary>
    public HeartbeatSlot AppHeartbeat => _appHeartbeat ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Plugin heartbeat writer.
    /// </summary>
    public HeartbeatSlot PluginHeartbeat => _pluginHeartbeat ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Plugin-side voice-snapshot publisher.
    /// </summary>
    public SnapshotWriter SnapshotWriter => _snapshotWriter ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Opened auto-reset event used to wake the app-side snapshot pump.
    /// </summary>
    public EventWaitHandle SnapshotSignal => _snapshotSignal ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Plugin-side channel-map reader.
    /// </summary>
    public ChannelMapReader ChannelMapReader => _channelMapReader ?? throw new InvalidOperationException("The plugin IPC facade is not attached.");

    /// <summary>
    /// Attaches to the named mapping when it exists and validates its protocol identity.
    /// </summary>
    /// <param name="reason">Empty on success; otherwise a caller-loggable refusal reason.</param>
    /// <returns><see langword="true"/> when attachment succeeds; otherwise <see langword="false"/>.</returns>
    public bool TryAttach(out string reason)
    {
        Detach();
        LastFailureReason = null;

        MemoryMappedFile? mapping = null;
        MemoryMappedViewAccessor? view = null;
        HeartbeatSlot? appHeartbeat = null;
        HeartbeatSlot? pluginHeartbeat = null;
        SnapshotWriter? snapshotWriter = null;
        ChannelMapReader? channelMapReader = null;
        EventWaitHandle? snapshotSignal = null;

        try
        {
            mapping = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            view = mapping.CreateViewAccessor(0, MappedFileLayout.TotalSize, MemoryMappedFileAccess.ReadWrite);

            ValidateHeader(view, out int actualMagic, out int actualProtocolVersion);
            if (unchecked((uint)actualMagic) != ProtocolConstants.Magic)
            {
                reason = $"TAKT IPC magic mismatch: expected 0x{ProtocolConstants.Magic:X8}, actual 0x{unchecked((uint)actualMagic):X8}.";
                LastFailureReason = reason;
                return false;
            }

            if (actualProtocolVersion != ProtocolConstants.ProtocolVersion)
            {
                reason = $"TAKT IPC protocol mismatch: expected version {ProtocolConstants.ProtocolVersion}, actual version {actualProtocolVersion}.";
                LastFailureReason = reason;
                return false;
            }

            appHeartbeat = new HeartbeatSlot(view, IpcHeader.AppHeartbeatOffset);
            pluginHeartbeat = new HeartbeatSlot(view, IpcHeader.PluginHeartbeatOffset);
            snapshotSignal = EventWaitHandle.OpenExisting(TaktIpcApp.GetSnapshotSignalName(MappingName));
            snapshotWriter = new SnapshotWriter(view, snapshotSignal);
            channelMapReader = new ChannelMapReader(view);

            _mapping = mapping;
            _view = view;
            _appHeartbeat = appHeartbeat;
            _pluginHeartbeat = pluginHeartbeat;
            _snapshotWriter = snapshotWriter;
            _channelMapReader = channelMapReader;
            _snapshotSignal = snapshotSignal;

            mapping = null;
            view = null;
            appHeartbeat = null;
            pluginHeartbeat = null;
            snapshotWriter = null;
            channelMapReader = null;
            snapshotSignal = null;
            reason = string.Empty;
            return true;
        }
        catch (Exception exception) when (IsAttachFailure(exception))
        {
            reason = $"Unable to attach to TAKT IPC mapping '{MappingName}': {exception.Message}";
            LastFailureReason = reason;
            return false;
        }
        finally
        {
            channelMapReader?.Dispose();
            snapshotWriter?.Dispose();
            snapshotSignal?.Dispose();
            pluginHeartbeat?.Dispose();
            appHeartbeat?.Dispose();
            view?.Dispose();
            mapping?.Dispose();
        }
    }

    /// <summary>
    /// Detaches from the current mapping, if attached.
    /// </summary>
    public void Detach()
    {
        _channelMapReader?.Dispose();
        _snapshotWriter?.Dispose();
        _snapshotSignal?.Dispose();
        _pluginHeartbeat?.Dispose();
        _appHeartbeat?.Dispose();
        _view?.Dispose();
        _mapping?.Dispose();
        _channelMapReader = null;
        _snapshotSignal = null;
        _snapshotWriter = null;
        _pluginHeartbeat = null;
        _appHeartbeat = null;
        _view = null;
        _mapping = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Detach();
        GC.SuppressFinalize(this);
    }

    private static void ValidateHeader(MemoryMappedViewAccessor view, out int actualMagic, out int actualProtocolVersion)
    {
        using (var mappedView = new MappedViewPointer(view, MappedFileLayout.HeaderSize))
        {
            byte* pointer = mappedView.Pointer;
            actualMagic = Volatile.Read(ref *(int*)(pointer + IpcHeader.MagicOffset));
            actualProtocolVersion = Volatile.Read(ref *(int*)(pointer + IpcHeader.ProtocolVersionOffset));
        }
    }

    private static bool IsAttachFailure(Exception exception)
    {
        return exception is ArgumentException
            || exception is FileNotFoundException
            || exception is IOException
            || exception is WaitHandleCannotBeOpenedException
            || exception is UnauthorizedAccessException;
    }
}
