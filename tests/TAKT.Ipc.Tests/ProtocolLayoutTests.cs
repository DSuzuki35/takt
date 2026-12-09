using System.Runtime.InteropServices;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;
using Xunit;

namespace TAKT.Ipc.Tests;

public class ProtocolLayoutTests
{
    [Fact]
    public void VoiceSnapshotEntryUsesStableExplicitLayout()
    {
        Assert.Equal(16, Marshal.SizeOf<VoiceSnapshotEntry>());
        Assert.Equal(VoiceSnapshotEntry.VoiceIdOffset, Marshal.OffsetOf<VoiceSnapshotEntry>(nameof(VoiceSnapshotEntry.VoiceId)).ToInt32());
        Assert.Equal(VoiceSnapshotEntry.TargetChannelOffset, Marshal.OffsetOf<VoiceSnapshotEntry>(nameof(VoiceSnapshotEntry.TargetChannel)).ToInt32());
        Assert.Equal(VoiceSnapshotEntry.GainOffset, Marshal.OffsetOf<VoiceSnapshotEntry>(nameof(VoiceSnapshotEntry.Gain)).ToInt32());
        Assert.Equal(VoiceSnapshotEntry.FrequencyOffset, Marshal.OffsetOf<VoiceSnapshotEntry>(nameof(VoiceSnapshotEntry.Frequency)).ToInt32());
    }

    [Fact]
    public void IpcHeaderUsesCacheLinePaddedExplicitLayout()
    {
        Assert.Equal(64, Marshal.SizeOf<IpcHeader>());
        Assert.Equal(0, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.Magic)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.ProtocolVersion)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.ChannelMapVersion)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.AppHeartbeat)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.PluginHeartbeat)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<IpcHeader>(nameof(IpcHeader.SnapshotSequence)).ToInt32());
        Assert.Equal(64, IpcHeader.HeaderSize);
        Assert.Equal(0, IpcHeader.MagicOffset);
        Assert.Equal(4, IpcHeader.ProtocolVersionOffset);
        Assert.Equal(8, IpcHeader.ChannelMapVersionOffset);
        Assert.Equal(16, IpcHeader.AppHeartbeatOffset);
        Assert.Equal(24, IpcHeader.PluginHeartbeatOffset);
        Assert.Equal(32, IpcHeader.SnapshotSequenceOffset);
    }

    [Fact]
    public void ChannelMapEntryUsesFixedUtf16ExplicitLayout()
    {
        Assert.Equal(72, Marshal.SizeOf<ChannelMapEntry>());
        Assert.Equal(0, Marshal.OffsetOf<ChannelMapEntry>(nameof(ChannelMapEntry.DeviceOrdinal)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<ChannelMapEntry>(nameof(ChannelMapEntry.ChannelIndex)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<ChannelMapEntry>(nameof(ChannelMapEntry.Name)).ToInt32());
        Assert.Equal(0, ChannelMapEntry.DeviceOrdinalOffset);
        Assert.Equal(4, ChannelMapEntry.ChannelIndexOffset);
        Assert.Equal(8, ChannelMapEntry.NameOffset);
        Assert.Equal(64, ChannelMapEntry.NameSize);
        Assert.Equal(72, ChannelMapEntry.EntrySize);
    }

    [Fact]
    public void MappedFileLayoutUsesStableRegionOffsetsAndSizes()
    {
        Assert.Equal(0, MappedFileLayout.HeaderOffset);
        Assert.Equal(64, MappedFileLayout.HeaderSize);

        Assert.Equal(64, MappedFileLayout.ChannelMapOffset);
        Assert.Equal(64, MappedFileLayout.ChannelMapSequenceOffset);
        Assert.Equal(8, MappedFileLayout.ChannelMapSequenceSize);
        Assert.Equal(72, MappedFileLayout.ChannelMapCountOffset);
        Assert.Equal(4, MappedFileLayout.ChannelMapCountSize);
        Assert.Equal(76, MappedFileLayout.ChannelMapEntriesOffset);
        Assert.Equal(72, MappedFileLayout.ChannelMapEntrySize);
        Assert.Equal(2316, MappedFileLayout.ChannelMapSize);

        Assert.Equal(2432, MappedFileLayout.VoiceSnapshotOffset);
        Assert.Equal(2432, MappedFileLayout.VoiceSnapshotChannelMapVersionOffset);
        Assert.Equal(8, MappedFileLayout.VoiceSnapshotChannelMapVersionSize);
        Assert.Equal(2440, MappedFileLayout.VoiceSnapshotTimestampOffset);
        Assert.Equal(8, MappedFileLayout.VoiceSnapshotTimestampSize);
        Assert.Equal(2448, MappedFileLayout.VoiceSnapshotCountOffset);
        Assert.Equal(4, MappedFileLayout.VoiceSnapshotCountSize);
        Assert.Equal(2452, MappedFileLayout.VoiceSnapshotEntriesOffset);
        Assert.Equal(16, MappedFileLayout.VoiceSnapshotEntrySize);
        Assert.Equal(4116, MappedFileLayout.VoiceSnapshotSize);
        Assert.Equal(6548, MappedFileLayout.TotalSize);

        Assert.Equal(Marshal.SizeOf<IpcHeader>(), MappedFileLayout.HeaderSize);
        Assert.Equal(Marshal.SizeOf<ChannelMapEntry>(), MappedFileLayout.ChannelMapEntrySize);
        Assert.Equal(Marshal.SizeOf<VoiceSnapshotEntry>(), MappedFileLayout.VoiceSnapshotEntrySize);
    }

    [Fact]
    public void EightByteFieldsAreNaturallyAligned()
    {
        // 64-bit reads/writes are only atomic on naturally aligned addresses in the
        // 32-bit plugin process — every 8-byte field in the mapping must sit on an
        // 8-byte boundary.
        Assert.Equal(0, IpcHeader.ChannelMapVersionOffset % 8);
        Assert.Equal(0, IpcHeader.AppHeartbeatOffset % 8);
        Assert.Equal(0, IpcHeader.PluginHeartbeatOffset % 8);
        Assert.Equal(0, IpcHeader.SnapshotSequenceOffset % 8);
        Assert.Equal(0, MappedFileLayout.ChannelMapSequenceOffset % 8);
        Assert.Equal(0, MappedFileLayout.VoiceSnapshotChannelMapVersionOffset % 8);
        Assert.Equal(0, MappedFileLayout.VoiceSnapshotTimestampOffset % 8);
        Assert.Equal(0, MappedFileLayout.VoiceSnapshotOffset % MappedFileLayout.RegionAlignment);
    }
}
