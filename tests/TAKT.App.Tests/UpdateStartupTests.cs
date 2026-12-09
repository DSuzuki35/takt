using System;
using Xunit;

namespace TAKT.App.Tests;

public sealed class UpdateStartupTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void RestrictedStartupNeverConstructsTheAudioShell(bool expired, bool pending, bool updateOnly)
    {
        Assert.Equal("updates", App.ChooseStartupWindow(expired, pending, updateOnly,
            () => throw new InvalidOperationException("Audio and IPC must stay closed."), () => "updates"));
    }
}
