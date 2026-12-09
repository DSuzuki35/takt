using System;
using System.IO.MemoryMappedFiles;

using TAKT.Ipc.Ipc;
using TAKT.Ipc.Protocol;
using Xunit;

namespace TAKT.Ipc.Tests;

public sealed class TaktRuntimeIdentityTests
{
    [Fact]
    public void DefaultMappingAndMagicUseTaktIdentity()
    {
        Assert.Equal("Local\\TAKT.v3", TaktIpcApp.MappingName);
        Assert.Equal(0x54414B54u, ProtocolConstants.Magic);
        Assert.Equal(3, ProtocolConstants.ProtocolVersion);
        Assert.Equal("Local\\TAKT.v3.snapshot-signal", TaktIpcApp.GetSnapshotSignalName(TaktIpcApp.MappingName));
    }

    [Fact]
    public void PluginRejectsMappingWithNonTaktMagic()
    {
        string mappingName = "Local\\TAKT.Tests." + Guid.NewGuid().ToString("N");
        using var mapping = MemoryMappedFile.CreateNew(mappingName, MappedFileLayout.TotalSize);
        using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor())
        {
            view.Write(IpcHeader.MagicOffset, unchecked((int)0xDEADBEEFu));
            view.Write(IpcHeader.ProtocolVersionOffset, ProtocolConstants.ProtocolVersion);
        }

        using var plugin = new TaktIpcPlugin(mappingName);
        Assert.False(plugin.TryAttach(out string reason));
        Assert.Contains("TAKT IPC magic mismatch", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RetainedPluginReadsNewAppMapWithAUniquePositiveSessionGeneration()
    {
        string mappingName = "Local\\TAKT.Tests.Restart." + Guid.NewGuid().ToString("N");
        using var plugin = new TaktIpcPlugin(mappingName);
        long firstVersion;

        using (var firstApp = new TaktIpcApp(mappingName))
        {
            Assert.True(plugin.TryAttach(out string reason), reason);
            firstVersion = firstApp.ChannelMapWriter.Publish(Array.Empty<ChannelMapEntry>(), 0);
            Assert.True(plugin.ChannelMapReader.TryRead(new ChannelMapEntry[ProtocolConstants.MaxChannels], out _, out long observedFirstVersion));
            Assert.Equal(firstVersion, observedFirstVersion);
        }

        using var secondApp = new TaktIpcApp(mappingName);
        long secondVersion = secondApp.ChannelMapWriter.Publish(Array.Empty<ChannelMapEntry>(), 0);

        Assert.True(plugin.ChannelMapReader.TryRead(new ChannelMapEntry[ProtocolConstants.MaxChannels], out _, out long observedSecondVersion));
        Assert.True(secondVersion > 0);
        Assert.Equal(secondVersion, observedSecondVersion);
        Assert.NotEqual(firstVersion, secondVersion);
    }
}
