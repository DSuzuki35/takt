using TAKT.App.Audio;
using TAKT.App.UI;

using Xunit;

namespace TAKT.App.Tests;

public sealed class DeviceViewModelStatusTests
{
    [Fact]
    public void OutputSummaryReportsConfiguredDevicesAndChannelsTogether()
    {
        Assert.Equal("2 devices · 6 channels", OutputStatusSummary.DeviceAndChannelSummary(2, 6));
    }

    [Fact]
    public void OutputSummary_CountsConfiguredCataloguedOutputsAndReportsActualStatus()
    {
        AudioDeviceInfo[] devices =
        {
            new("wasapi", "Windows endpoint", 2),
            new("asio:Driver", "ASIO endpoint", 4),
        };
        AudioEngineStatus[] statuses =
        {
            new("asio:Driver", "ASIO endpoint", 4, AudioEngineState.Running, 0, null,
                new BufferTiming(5, 240, 48000, 4)),
        };

        Assert.Equal(1, OutputStatusSummary.CountConfigured(devices, new[] { "asio:Driver", "missing" }));
        Assert.Equal("ASIO", OutputStatusSummary.BackendSummary(statuses));
        Assert.Equal("240 fr @ 48 kHz = 5.0 ms", OutputStatusSummary.ActualBufferSummary(statuses));
    }

    [Fact]
    public void Refresh_ExposesBackendChannelCountAndActualDriverBuffer()
    {
        var device = new AudioDeviceInfo("asio:Test Driver", "Test output", 4);
        var viewModel = new DeviceViewModel(
            device,
            isEnabled: true,
            bufferMilliseconds: 5,
            holdFullVolume: false,
            isDefaultOutput: false,
            _ => { },
            _ => { },
            _ => { });

        viewModel.Refresh(
            new AudioEngineStatus(
                device.Id,
                device.Name,
                device.ChannelCount,
                AudioEngineState.Running,
                underrunCount: 0,
                failureReason: null,
                new BufferTiming(requestedMilliseconds: 5, bufferFrames: 240, sampleRate: 48000, minimumDevicePeriodMs: 4)),
            systemVolume: null);

        Assert.Equal("ASIO", viewModel.Backend);
        Assert.Equal(4, viewModel.ChannelCount);
        Assert.Equal("240 fr @ 48 kHz = 5.0 ms", viewModel.ActualBuffer);
        Assert.True(viewModel.IsRunning);
    }

    [Fact]
    public void Refresh_UsesMutedStateWhenAConfiguredEngineIsStopped()
    {
        var device = new AudioDeviceInfo("device", "Test output", 2);
        var viewModel = new DeviceViewModel(device, true, 5, false, false, _ => { }, _ => { }, _ => { });

        viewModel.Refresh(null, systemVolume: null);

        Assert.Equal("WASAPI exclusive", viewModel.Backend);
        Assert.Equal("Actual: not opened", viewModel.ActualBuffer);
        Assert.False(viewModel.IsRunning);
    }
}
