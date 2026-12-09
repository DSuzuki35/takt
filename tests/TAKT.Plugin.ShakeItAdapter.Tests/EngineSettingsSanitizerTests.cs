using Newtonsoft.Json.Linq;

using Xunit;

namespace TAKT.Plugin.ShakeItAdapter.Tests;

public class EngineSettingsSanitizerTests
{
    [Fact]
    public void StripsProfileOutputManagerWithoutTypeName()
    {
        // Regression: a profile saved with "Include output settings in profile" persists
        // an OutputManager object without TypeName, which SimHub's converter cannot load
        // ("Value cannot be null. Parameter name: value") on every subsequent startup.
        JObject settings = JObject.Parse(@"{
            ""Profiles"": [
                { ""Name"": ""Poisoned"", ""IncludeOutputSettingsInProfile"": true,
                  ""OutputManager"": { ""IsEnabled"": true }, ""EffectsContainers"": [] }
            ]
        }");

        var stripped = EmbeddedEngineHost.StripInvalidProfileOutputManagers(settings);

        Assert.Equal(new[] { "Poisoned" }, stripped);
        Assert.Null(settings["Profiles"]![0]!["OutputManager"]);
        Assert.NotNull(settings["Profiles"]![0]!["EffectsContainers"]);
    }

    [Fact]
    public void PreservesProfileOutputManagerWithTypeName()
    {
        JObject settings = JObject.Parse(@"{
            ""Profiles"": [
                { ""Name"": ""Healthy"", ""OutputManager"": { ""TypeName"": ""SomeManager"" } }
            ]
        }");

        var stripped = EmbeddedEngineHost.StripInvalidProfileOutputManagers(settings);

        Assert.Empty(stripped);
        Assert.NotNull(settings["Profiles"]![0]!["OutputManager"]);
    }

    [Fact]
    public void IgnoresTopLevelOutputManagerAndMissingProfiles()
    {
        // The top-level OutputManager binds to a concretely-typed property and bypasses
        // the converter; it must not be touched. Absent/odd shapes must not throw.
        JObject settings = JObject.Parse(@"{ ""OutputManager"": { ""IsEnabled"": true } }");

        Assert.Empty(EmbeddedEngineHost.StripInvalidProfileOutputManagers(settings));
        Assert.NotNull(settings["OutputManager"]);
        Assert.Empty(EmbeddedEngineHost.StripInvalidProfileOutputManagers(new JObject()));
        Assert.Empty(EmbeddedEngineHost.StripInvalidProfileOutputManagers(JValue.CreateNull()));
    }
}
