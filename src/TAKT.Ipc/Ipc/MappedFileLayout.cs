using System.Runtime.InteropServices;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Byte layout of the TAKT memory-mapped file.
/// </summary>
public static class MappedFileLayout
{
    /// <summary>
    /// Region alignment in bytes. Every region starts cache-line aligned so that all
    /// 8-byte fields inside are naturally aligned — required for atomic 64-bit
    /// reads/writes from the 32-bit plugin process.
    /// </summary>
    public const int RegionAlignment = 64;

    /// <summary>
    /// Offset of the header region.
    /// </summary>
    public const int HeaderOffset = 0;

    /// <summary>
    /// Size of the header region.
    /// </summary>
    public static readonly int HeaderSize = Marshal.SizeOf<IpcHeader>();

    /// <summary>
    /// Offset of the channel-map region.
    /// </summary>
    public static readonly int ChannelMapOffset = HeaderOffset + HeaderSize;

    /// <summary>
    /// Size of the channel-map seqlock word in bytes.
    /// </summary>
    public static readonly int ChannelMapSequenceSize = sizeof(long);

    /// <summary>
    /// Offset of the channel-map seqlock word.
    /// </summary>
    public static readonly int ChannelMapSequenceOffset = ChannelMapOffset;

    /// <summary>
    /// Offset of the channel count in the channel-map region.
    /// </summary>
    public static readonly int ChannelMapCountOffset = ChannelMapSequenceOffset + ChannelMapSequenceSize;

    /// <summary>
    /// Size of the channel count in bytes.
    /// </summary>
    public static readonly int ChannelMapCountSize = sizeof(int);

    /// <summary>
    /// Offset of the first <see cref="ChannelMapEntry"/> in the channel-map region.
    /// </summary>
    public static readonly int ChannelMapEntriesOffset = ChannelMapCountOffset + ChannelMapCountSize;

    /// <summary>
    /// Size of one channel-map entry in bytes.
    /// </summary>
    public static readonly int ChannelMapEntrySize = Marshal.SizeOf<ChannelMapEntry>();

    /// <summary>
    /// Size of the channel-map region in bytes.
    /// </summary>
    public static readonly int ChannelMapSize =
        ChannelMapEntriesOffset - ChannelMapOffset + (ProtocolConstants.MaxChannels * ChannelMapEntrySize);

    /// <summary>
    /// Offset of the voice-snapshot region, rounded up to <see cref="RegionAlignment"/>
    /// so the 8-byte timestamp and all entries are naturally aligned.
    /// </summary>
    public static readonly int VoiceSnapshotOffset = AlignUp(ChannelMapOffset + ChannelMapSize);

    /// <summary>
    /// Offset of the channel-map generation in the voice-snapshot region.
    /// </summary>
    public static readonly int VoiceSnapshotChannelMapVersionOffset = VoiceSnapshotOffset;

    /// <summary>
    /// Size of the channel-map generation in bytes.
    /// </summary>
    public static readonly int VoiceSnapshotChannelMapVersionSize = sizeof(long);

    /// <summary>
    /// Offset of the QPC timestamp in the voice-snapshot region.
    /// </summary>
    public static readonly int VoiceSnapshotTimestampOffset = VoiceSnapshotChannelMapVersionOffset + VoiceSnapshotChannelMapVersionSize;

    /// <summary>
    /// Size of the QPC timestamp in bytes.
    /// </summary>
    public static readonly int VoiceSnapshotTimestampSize = sizeof(long);

    /// <summary>
    /// Offset of the voice count in the voice-snapshot region.
    /// </summary>
    public static readonly int VoiceSnapshotCountOffset = VoiceSnapshotTimestampOffset + VoiceSnapshotTimestampSize;

    /// <summary>
    /// Size of the voice count in bytes.
    /// </summary>
    public static readonly int VoiceSnapshotCountSize = sizeof(int);

    /// <summary>
    /// Offset of the first <see cref="VoiceSnapshotEntry"/> in the voice-snapshot region.
    /// </summary>
    public static readonly int VoiceSnapshotEntriesOffset = VoiceSnapshotCountOffset + VoiceSnapshotCountSize;

    /// <summary>
    /// Size of one voice-snapshot entry in bytes.
    /// </summary>
    public static readonly int VoiceSnapshotEntrySize = Marshal.SizeOf<VoiceSnapshotEntry>();

    /// <summary>
    /// Size of the voice-snapshot region in bytes.
    /// </summary>
    public static readonly int VoiceSnapshotSize =
        VoiceSnapshotEntriesOffset - VoiceSnapshotOffset + (ProtocolConstants.MaxVoices * VoiceSnapshotEntrySize);

    /// <summary>
    /// Total size of the memory-mapped file layout in bytes.
    /// </summary>
    public static readonly int TotalSize = VoiceSnapshotOffset + VoiceSnapshotSize;

    private static int AlignUp(int value)
    {
        return (value + RegionAlignment - 1) & ~(RegionAlignment - 1);
    }
}
