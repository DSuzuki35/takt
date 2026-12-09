using System.Linq;
using System.Reflection;
using SimHub.Plugins;
using TAKT.Plugin;
using Xunit;

namespace TAKT.Plugin.ShakeItAdapter.Tests;

public sealed class PluginBrandingTests
{
    [Fact]
    public void SimHubEntryPointAdvertisesTakt()
    {
        CustomAttributeData attribute = CustomAttributeData
            .GetCustomAttributes(typeof(TaktPlugin))
            .Single(candidate => candidate.AttributeType == typeof(PluginNameAttribute));

        Assert.Equal("TAKT", attribute.ConstructorArguments.Single().Value);
        Assert.Equal("TAKT", new TaktPlugin().LeftMenuTitle);
    }
}
