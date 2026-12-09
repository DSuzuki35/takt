using TAKT.Ipc.Ipc;
using Xunit;

namespace TAKT.Ipc.Tests;

public sealed class TaktTypeIdentityTests
{
    [Fact]
    public void AppAndPluginFacadesUseTaktTypeNames()
    {
        Assert.Equal("TaktIpcApp", typeof(TaktIpcApp).Name);
        Assert.Equal("TaktIpcPlugin", typeof(TaktIpcPlugin).Name);
    }
}
