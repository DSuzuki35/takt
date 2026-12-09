using TAKT.Updater;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class HandoffTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("CANCEL\n", false)]
    [InlineData("INSTALL\n", true)]
    public async Task OnlyAnExplicitCommitAfterReadinessLetsTheHelperProceed(string message, bool proceed)
    {
        using var output = new StringWriter();
        using var input = new StringReader(message);
        Assert.Equal(proceed, await Program.AcceptHandoffAsync(input, output));
        Assert.Equal("READY" + Environment.NewLine, output.ToString());
    }
}
