using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Owns the app side of the TAKT memory-mapped file.
/// </summary>
public sealed unsafe class TaktIpcApp : IDisposable
{
    /// <summary>
    /// Default local mapping name shared by the app and plugin.
    /// </summary>
    public const string MappingName = "Local\\TAKT.v3";

    /// <summary>
    /// Gets the named auto-reset event used to wake the app-side snapshot pump.
    /// </summary>
    /// <param name="mappingName">The shared mapping name.</param>
    /// <returns>The derived event name.</returns>
    public static string GetSnapshotSignalName(string mappingName)
    {
        if (string.IsNullOrWhiteSpace(mappingName))
        {
            throw new ArgumentException("A mapping name is required.", nameof(mappingName));
        }

        return mappingName + ".snapshot-signal";
    }

    /// <summary>
    /// Creates and initializes the app-owned mapping.
    /// </summary>
    /// <param name="mappingName">Mapping name, defaulting to <see cref="MappingName"/>.</param>
    public TaktIpcApp(string mappingName = MappingName)
    {
        if (string.IsNullOrWhiteSpace(mappingName))
        {
            throw new ArgumentException("A mapping name is required.", nameof(mappingName));
        }

        InstanceMappingName = mappingName;

        MemoryMappedFile? mapping = null;
        MemoryMappedViewAccessor? view = null;
        HeartbeatSlot? appHeartbeat = null;
        HeartbeatSlot? pluginHeartbeat = null;
        ChannelMapWriter? channelMapWriter = null;
        SnapshotReader? snapshotReader = null;
        EventWaitHandle? snapshotSignal = null;

        try
        {
            mapping = MemoryMappedFile.CreateOrOpen(mappingName, MappedFileLayout.TotalSize, MemoryMappedFileAccess.ReadWrite);
            view = mapping.CreateViewAccessor(0, MappedFileLayout.TotalSize, MemoryMappedFileAccess.ReadWrite);
            InitializeHeader(view);

            appHeartbeat = new HeartbeatSlot(view, IpcHeader.AppHeartbeatOffset);
            pluginHeartbeat = new HeartbeatSlot(view, IpcHeader.PluginHeartbeatOffset);
            channelMapWriter = new ChannelMapWriter(view);
            snapshotReader = new SnapshotReader(view);
            snapshotSignal = new EventWaitHandle(false, EventResetMode.AutoReset, GetSnapshotSignalName(mappingName));

            Mapping = mapping;
            View = view;
            AppHeartbeat = appHeartbeat;
            PluginHeartbeat = pluginHeartbeat;
            ChannelMapWriter = channelMapWriter;
            SnapshotReader = snapshotReader;
            SnapshotSignal = snapshotSignal;

            mapping = null;
            view = null;
            appHeartbeat = null;
            pluginHeartbeat = null;
            channelMapWriter = null;
            snapshotReader = null;
            snapshotSignal = null;
        }
        catch
        {
            snapshotReader?.Dispose();
            snapshotSignal?.Dispose();
            channelMapWriter?.Dispose();
            pluginHeartbeat?.Dispose();
            appHeartbeat?.Dispose();
            view?.Dispose();
            mapping?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Mapping name used by this app facade.
    /// </summary>
    public string InstanceMappingName { get; }

    /// <summary>
    /// The owned memory-mapped file.
    /// </summary>
    public MemoryMappedFile Mapping { get; }

    /// <summary>
    /// Complete read/write view of the fixed IPC layout.
    /// </summary>
    public MemoryMappedViewAccessor View { get; }

    /// <summary>
    /// App heartbeat writer.
    /// </summary>
    public HeartbeatSlot AppHeartbeat { get; }

    /// <summary>
    /// Plugin heartbeat reader.
    /// </summary>
    public HeartbeatSlot PluginHeartbeat { get; }

    /// <summary>
    /// App-side channel-map publisher.
    /// </summary>
    public ChannelMapWriter ChannelMapWriter { get; }

    /// <summary>
    /// App-side voice-snapshot reader.
    /// </summary>
    public SnapshotReader SnapshotReader { get; }

    /// <summary>
    /// Auto-reset event signaled after a plugin snapshot is published.
    /// </summary>
    public EventWaitHandle SnapshotSignal { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        SnapshotReader.Dispose();
        SnapshotSignal.Dispose();
        ChannelMapWriter.Dispose();
        PluginHeartbeat.Dispose();
        AppHeartbeat.Dispose();
        View.Dispose();
        Mapping.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void InitializeHeader(MemoryMappedViewAccessor view)
    {
        using (var mappedView = new MappedViewPointer(view, MappedFileLayout.HeaderSize))
        {
            byte* pointer = mappedView.Pointer;
            Volatile.Write(ref *(int*)(pointer + IpcHeader.MagicOffset), unchecked((int)ProtocolConstants.Magic));
            Volatile.Write(ref *(int*)(pointer + IpcHeader.ProtocolVersionOffset), ProtocolConstants.ProtocolVersion);
            Volatile.Write(ref *(long*)(pointer + IpcHeader.ChannelMapVersionOffset), CreateSessionChannelMapVersion());
            Volatile.Write(ref *(long*)(pointer + IpcHeader.AppHeartbeatOffset), 0L);
            Volatile.Write(ref *(long*)(pointer + IpcHeader.PluginHeartbeatOffset), 0L);
            Volatile.Write(ref *(long*)(pointer + IpcHeader.SnapshotSequenceOffset), 0L);
        }
    }

    private static long CreateSessionChannelMapVersion()
    {
        long version;
        do
        {
            version = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0) & 0x3FFF_FFFF_FFFF_FFFFL;
        }
        while (version == 0);

        return version;
    }
}
