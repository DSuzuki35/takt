using System.Runtime.InteropServices;

namespace TAKT.Ipc.Protocol;

/// <summary>
/// Fixed-layout header at the beginning of a TAKT memory-mapped file.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = HeaderSize)]
public struct IpcHeader
{
    /// <summary>
    /// The cache-line size used to pad the header and isolate its counters.
    /// </summary>
    public const int CacheLineSize = 64;

    /// <summary>
    /// Size of the header in bytes.
    /// </summary>
    public const int HeaderSize = CacheLineSize;

    /// <summary>
    /// Byte offset of <see cref="Magic"/>.
    /// </summary>
    public const int MagicOffset = 0;

    /// <summary>
    /// Byte offset of <see cref="ProtocolVersion"/>.
    /// </summary>
    public const int ProtocolVersionOffset = 4;

    /// <summary>
    /// Byte offset of <see cref="ChannelMapVersion"/>.
    /// </summary>
    public const int ChannelMapVersionOffset = 8;

    /// <summary>
    /// Byte offset of <see cref="AppHeartbeat"/>.
    /// </summary>
    public const int AppHeartbeatOffset = 16;

    /// <summary>
    /// Byte offset of <see cref="PluginHeartbeat"/>.
    /// </summary>
    public const int PluginHeartbeatOffset = 24;

    /// <summary>
    /// Byte offset of <see cref="SnapshotSequence"/>.
    /// </summary>
    public const int SnapshotSequenceOffset = 32;

    /// <summary>
    /// Mapping magic value. Must equal <see cref="ProtocolConstants.Magic"/>.
    /// </summary>
    [FieldOffset(MagicOffset)]
    public uint Magic;

    /// <summary>
    /// Fixed-layout protocol version. Must equal <see cref="ProtocolConstants.ProtocolVersion"/>.
    /// </summary>
    [FieldOffset(ProtocolVersionOffset)]
    public int ProtocolVersion;

    /// <summary>
    /// Monotonically increasing channel-map version published by the app.
    /// </summary>
    [FieldOffset(ChannelMapVersionOffset)]
    public long ChannelMapVersion;

    /// <summary>
    /// App heartbeat counter.
    /// </summary>
    [FieldOffset(AppHeartbeatOffset)]
    public long AppHeartbeat;

    /// <summary>
    /// Plugin heartbeat counter.
    /// </summary>
    [FieldOffset(PluginHeartbeatOffset)]
    public long PluginHeartbeat;

    /// <summary>
    /// Snapshot seqlock word; odd values indicate a write in progress.
    /// </summary>
    [FieldOffset(SnapshotSequenceOffset)]
    public long SnapshotSequence;
}
