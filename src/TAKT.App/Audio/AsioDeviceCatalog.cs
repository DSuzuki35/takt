using System;
using System.Collections.Generic;

using NAudio.Wave;

using TAKT.App.Diagnostics;

namespace TAKT.App.Audio;

/// <summary>
/// Enumerates installed ASIO drivers as devices TAKT can drive.
/// </summary>
/// <remarks>
/// Experimental, and opt-in for a reason. Naming a driver is free, but learning its channel
/// count means <em>instantiating</em> it, and an ASIO driver is third-party code that may hang,
/// throw, or open a modal control panel on load — with the interface's other client (a DAW,
/// or SimHub itself) potentially already holding it. None of that is acceptable to inflict on
/// a user who never asked for ASIO, so nothing here runs unless the setting is on.
/// <para>
/// ASIO is a <em>device-compatibility</em> backend rather than a latency play (ARCHI §2): it
/// exists for interfaces whose WASAPI endpoints hide channels or refuse formats. TAKT's
/// measured WASAPI-exclusive path already sits at the metric-2 target.
/// </para>
/// </remarks>
public static class AsioDeviceCatalog
{
    /// <summary>
    /// Enumerates ASIO drivers that could be opened, skipping any that misbehave.
    /// </summary>
    /// <returns>One entry per usable driver, or an empty list when ASIO is unavailable.</returns>
    public static IReadOnlyList<AudioDeviceInfo> Enumerate()
    {
        var devices = new List<AudioDeviceInfo>();

        string[] driverNames;
        try
        {
            driverNames = AsioOut.GetDriverNames();
        }
        catch (Exception exception)
        {
            // No ASIO installed at all is the common case, and is not a fault.
            AppLog.Write($"asio: driver enumeration failed ({exception.GetType().Name})");
            return devices;
        }

        foreach (string driverName in driverNames)
        {
            if (string.IsNullOrWhiteSpace(driverName))
            {
                continue;
            }

            try
            {
                // Instantiated only to read the channel count, then released immediately. The
                // engine opens its own instance when the device is actually enabled.
                using var probe = new AsioOut(driverName);
                int channelCount = probe.DriverOutputChannelCount;
                if (channelCount <= 0)
                {
                    AppLog.Write($"asio: '{driverName}' reports no output channels; skipped");
                    continue;
                }

                if (channelCount > TAKT.Ipc.Protocol.ProtocolConstants.MaxChannels)
                {
                    // Same ceiling the WASAPI path enforces, for the same reason: the IPC
                    // channel map is fixed-capacity. Clamped rather than skipped, so a 64-channel
                    // interface is still usable for its first 32.
                    AppLog.Write(
                        $"asio: '{driverName}' exposes {channelCount} channels; "
                        + $"clamped to {TAKT.Ipc.Protocol.ProtocolConstants.MaxChannels}");
                    channelCount = TAKT.Ipc.Protocol.ProtocolConstants.MaxChannels;
                }

                devices.Add(new AudioDeviceInfo(
                    AudioBackends.ToDeviceId(driverName),
                    driverName + " (ASIO)",
                    channelCount));
                AppLog.Write($"asio: '{driverName}' available, {channelCount} channels");
            }
            catch (Exception exception)
            {
                // A driver that throws on load, is already held exclusively by another host,
                // or is installed but broken must not take the whole device list down with it.
                AppLog.Write($"asio: '{driverName}' unavailable ({exception.GetType().Name}); skipped");
            }
        }

        return devices;
    }
}
