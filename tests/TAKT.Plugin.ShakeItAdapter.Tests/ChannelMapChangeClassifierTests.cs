using TAKT.Ipc.Protocol;
using TAKT.Plugin.ShakeItAdapter;
using Xunit;

namespace TAKT.Plugin.ShakeItAdapter.Tests;

public unsafe class ChannelMapChangeClassifierTests
{
    [Fact]
    public void ClassifiesNameOnlyAndTopologyChangesSeparately()
    {
        ChannelMapEntry[] previous = { CreateEntry(0, 0, "A.1") };
        ChannelMapEntry[] renamed = { CreateEntry(0, 0, "Bass") };
        ChannelMapEntry[] moved = { CreateEntry(1, 0, "Bass") };

        Assert.Equal(ChannelMapChangeKind.NamesOnly, ChannelMapChangeClassifier.Classify(previous, 1, renamed, 1));
        Assert.Equal(ChannelMapChangeKind.Structural, ChannelMapChangeClassifier.Classify(previous, 1, moved, 1));
        Assert.Equal(ChannelMapChangeKind.Structural, ChannelMapChangeClassifier.Classify(previous, 1, previous, 0));
        Assert.Equal(ChannelMapChangeKind.Unchanged, ChannelMapChangeClassifier.Classify(previous, 1, previous, 1));
    }

    private static ChannelMapEntry CreateEntry(int deviceOrdinal, int channelIndex, string name)
    {
        ChannelMapEntry entry = default;
        entry.DeviceOrdinal = deviceOrdinal;
        entry.ChannelIndex = channelIndex;
        for (int index = 0; index < name.Length; index++)
        {
            entry.Name[index] = name[index];
        }

        return entry;
    }
}
