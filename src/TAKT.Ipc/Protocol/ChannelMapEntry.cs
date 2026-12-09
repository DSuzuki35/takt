using System.Runtime.InteropServices;

namespace TAKT.Ipc.Protocol;

/// <summary>
/// One fixed-size channel in the app-published channel map.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = EntrySize)]
public unsafe struct ChannelMapEntry
{
    /// <summary>
    /// Byte offset of <see cref="DeviceOrdinal"/>.
    /// </summary>
    public const int DeviceOrdinalOffset = 0;

    /// <summary>
    /// Byte offset of <see cref="ChannelIndex"/>.
    /// </summary>
    public const int ChannelIndexOffset = 4;

    /// <summary>
    /// Byte offset of <see cref="Name"/>.
    /// </summary>
    public const int NameOffset = 8;

    /// <summary>
    /// Size of the fixed UTF-16 channel name in bytes.
    /// </summary>
    public const int NameSize = ProtocolConstants.MaxChannelNameChars * sizeof(char);

    /// <summary>
    /// Size of one channel-map entry in bytes.
    /// </summary>
    public const int EntrySize = NameOffset + NameSize;

    /// <summary>
    /// Ordinal of the output device owning the channel.
    /// </summary>
    [FieldOffset(DeviceOrdinalOffset)]
    public int DeviceOrdinal;

    /// <summary>
    /// Zero-based channel index on the owning output device.
    /// </summary>
    [FieldOffset(ChannelIndexOffset)]
    public int ChannelIndex;

    /// <summary>
    /// Null-terminated UTF-16 display name with room for <see cref="ProtocolConstants.MaxChannelNameChars"/> characters.
    /// </summary>
    [FieldOffset(NameOffset)]
    public fixed char Name[ProtocolConstants.MaxChannelNameChars];
}
