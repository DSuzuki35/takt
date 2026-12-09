using TAKT.App.Audio;
using TAKT.App.UI;

using Xunit;

namespace TAKT.App.Tests;

public sealed class ChannelViewModelScopeTests
{
    [Fact]
    public void PreDynamicsScopeSourcePreservesTheChannelIdentityForTheComparisonGraph()
    {
        var channel = new AudioChannelInfo(4, "endpoint-a", 0, 2, "A.3", "Left", 0.75f);
        string? capturedDeviceId = null;
        int capturedChannel = -1;
        var viewModel = new ChannelViewModel(
            channel,
            static (_, _) => { },
            preDynamicsScopeSource: (deviceId, localChannel, _) =>
            {
                capturedDeviceId = deviceId;
                capturedChannel = localChannel;
                return true;
            });

        bool copied = viewModel.PreDynamicsScopeSource(viewModel.DeviceId, viewModel.LocalChannelIndex, new float[8]);

        Assert.True(copied);
        Assert.Equal("endpoint-a", capturedDeviceId);
        Assert.Equal(2, capturedChannel);
    }
}
