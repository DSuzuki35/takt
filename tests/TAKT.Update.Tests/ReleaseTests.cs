using TAKT.Update;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class ReleaseTests
{
    [Theory]
    [InlineData("v1.0.11", true)]
    [InlineData("v1.0.2", false)]
    [InlineData("v1.0.10", false)]
    [InlineData("v1.0.11-beta.1", false)]
    [InlineData("v01.0.11", false)]
    [InlineData("v1.0.11.0", false)]
    public void OnlyNewerCanonicalVersionsAreEligible(string tag, bool expected)
    {
        Assert.Equal(expected, ReleaseFeed.NewerVersion(tag, new Version(1, 0, 10)) != null);
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("App/bad.exe")]
    [InlineData("App/TAKT.dll:extra")]
    [InlineData("App/CON")]
    [InlineData("App/TAKT.dll.")]
    [InlineData("App/../App/TAKT.dll")]
    [InlineData("/App/TAKT.dll")]
    public void PackageRejectsUnownedNames(string name)
    {
        Assert.DoesNotContain(name, PackageLayout.Files);
    }
}
