using System;
using System.Collections.Generic;
using System.Linq;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>Pure display summaries shared by the shell's output-health surfaces.</summary>
public static class OutputStatusSummary
{
    /// <summary>Formats the compact topology shown beside the title-bar connection state.</summary>
    public static string DeviceAndChannelSummary(int deviceCount, int channelCount)
    {
        return $"{deviceCount} devices · {channelCount} channels";
    }

    public static int CountConfigured(
        IEnumerable<AudioDeviceInfo> cataloguedDevices,
        IEnumerable<string> enabledDeviceIds)
    {
        ArgumentNullException.ThrowIfNull(cataloguedDevices);
        ArgumentNullException.ThrowIfNull(enabledDeviceIds);

        var enabled = new HashSet<string>(enabledDeviceIds, StringComparer.Ordinal);
        return cataloguedDevices.Count(device => enabled.Contains(device.Id));
    }

    public static string BackendSummary(IEnumerable<AudioEngineStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        string[] backends = statuses
            .Select(status => AudioBackends.Resolve(status.DeviceId) == AudioBackend.Asio ? "ASIO" : "WASAPI")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return backends.Length == 0 ? "No configured engine" : string.Join(" + ", backends);
    }

    public static string ActualBufferSummary(IEnumerable<AudioEngineStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        string[] buffers = statuses
            .Select(status => status.BufferText)
            .Where(text => text.Length > 0)
            .ToArray();
        return buffers.Length == 0 ? "Actual: not opened" : string.Join(" · ", buffers);
    }
}
