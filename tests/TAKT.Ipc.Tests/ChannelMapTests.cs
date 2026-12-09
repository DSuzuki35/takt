using System;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;
using Xunit;

namespace TAKT.Ipc.Tests;

public unsafe class ChannelMapTests
{
    [Fact]
    public void ChannelMapRoundTripPreservesEntriesAndFixedUtf16Names()
    {
        using var app = CreateApp(out TaktIpcPlugin plugin);
        using (plugin)
        {
            var source = new[]
            {
                CreateEntry(0, 0, "A.1 — Bass shaker"),
                CreateEntry(1, 3, "B.4"),
                CreateEntry(2, 7, new string('X', ProtocolConstants.MaxChannelNameChars)),
            };
            var destination = new ChannelMapEntry[ProtocolConstants.MaxChannels];

            long publishedVersion = app.ChannelMapWriter.Publish(source, source.Length);
            Assert.True(publishedVersion > 0);
            Assert.True(plugin.ChannelMapReader.TryRead(destination, out int count, out long version));
            Assert.Equal(source.Length, count);
            Assert.Equal(publishedVersion, version);

            for (int index = 0; index < count; index++)
            {
                Assert.Equal(source[index].DeviceOrdinal, destination[index].DeviceOrdinal);
                Assert.Equal(source[index].ChannelIndex, destination[index].ChannelIndex);
                Assert.Equal(GetName(source[index]), GetName(destination[index]));
            }

            Assert.False(plugin.ChannelMapReader.TryRead(destination, out _, out _));
        }
    }

    [Fact]
    public void ChannelMapVersionBumpBecomesVisibleWithTheNewMap()
    {
        using var app = CreateApp(out TaktIpcPlugin plugin);
        using (plugin)
        {
            var firstMap = new[] { CreateEntry(0, 0, "A.1") };
            var secondMap = new[] { CreateEntry(1, 0, "B.1"), CreateEntry(1, 1, "B.2") };
            var destination = new ChannelMapEntry[ProtocolConstants.MaxChannels];

            long firstPublishedVersion = app.ChannelMapWriter.Publish(firstMap, firstMap.Length);
            Assert.True(plugin.ChannelMapReader.TryRead(destination, out int firstCount, out long firstVersion));
            Assert.Equal(1, firstCount);
            Assert.Equal(firstPublishedVersion, firstVersion);
            Assert.Equal("A.1", GetName(destination[0]));

            long secondPublishedVersion = app.ChannelMapWriter.Publish(secondMap, secondMap.Length);
            Assert.True(plugin.ChannelMapReader.TryRead(destination, out int secondCount, out long secondVersion));
            Assert.Equal(2, secondCount);
            Assert.Equal(secondPublishedVersion, secondVersion);
            Assert.True(secondVersion > firstVersion);
            Assert.Equal("B.1", GetName(destination[0]));
            Assert.Equal("B.2", GetName(destination[1]));
        }
    }

    private static TaktIpcApp CreateApp(out TaktIpcPlugin plugin)
    {
        string mappingName = "Local\\TAKT.Tests.ChannelMap." + Guid.NewGuid().ToString("N");
        var app = new TaktIpcApp(mappingName);
        plugin = new TaktIpcPlugin(mappingName);
        Assert.True(plugin.TryAttach(out string reason), reason);
        return app;
    }

    private static ChannelMapEntry CreateEntry(int deviceOrdinal, int channelIndex, string name)
    {
        if (name.Length > ProtocolConstants.MaxChannelNameChars)
        {
            throw new ArgumentOutOfRangeException(nameof(name));
        }

        ChannelMapEntry entry = default;
        entry.DeviceOrdinal = deviceOrdinal;
        entry.ChannelIndex = channelIndex;
        char* destination = entry.Name;
        for (int index = 0; index < name.Length; index++)
        {
            destination[index] = name[index];
        }

        return entry;
    }

    private static string GetName(ChannelMapEntry entry)
    {
        char* source = entry.Name;
        int length = 0;
        while (length < ProtocolConstants.MaxChannelNameChars && source[length] != '\0')
        {
            length++;
        }

        return new string(source, 0, length);
    }
}
