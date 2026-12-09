using System;

namespace TAKT.App.Audio;

/// <summary>
/// Which output path an engine drives.
/// </summary>
public enum AudioBackend
{
    /// <summary>A Windows render endpoint opened in WASAPI exclusive mode.</summary>
    WasapiExclusive,

    /// <summary>An ASIO driver, addressed by name rather than by endpoint.</summary>
    Asio,
}

/// <summary>
/// Maps device IDs to the backend that serves them.
/// </summary>
/// <remarks>
/// ASIO drivers are not Windows endpoints: they have no endpoint ID, no entry in the render
/// device list, and no Windows volume. Rather than thread a parallel device concept through
/// settings, the channel pool, engine reconciliation, and the device rows, an ASIO driver is
/// given a synthetic device ID of <c>asio:&lt;driver name&gt;</c>. Everything keyed by device
/// ID — <c>EnabledDeviceIds</c>, <c>BufferSizes</c>, <c>ChannelGains</c>, the
/// <c>&lt;id&gt;:&lt;channel&gt;</c> naming keys, reconciliation — then works unchanged, and no
/// settings migration is needed.
/// <para>
/// The prefix is deliberately not a valid Windows endpoint ID (those are brace-delimited
/// GUIDs), so the two namespaces cannot collide.
/// </para>
/// </remarks>
public static class AudioBackends
{
    /// <summary>Device-ID prefix marking an ASIO driver.</summary>
    public const string AsioPrefix = "asio:";

    /// <summary>
    /// Gets the backend serving a device ID.
    /// </summary>
    /// <param name="deviceId">Device ID from settings or the catalog.</param>
    /// <returns>The backend that owns it.</returns>
    public static AudioBackend Resolve(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return deviceId.StartsWith(AsioPrefix, StringComparison.Ordinal)
            ? AudioBackend.Asio
            : AudioBackend.WasapiExclusive;
    }

    /// <summary>
    /// Builds the device ID for an ASIO driver.
    /// </summary>
    /// <param name="driverName">The ASIO driver name as Windows reports it.</param>
    /// <returns>The synthetic device ID.</returns>
    public static string ToDeviceId(string driverName)
    {
        ArgumentNullException.ThrowIfNull(driverName);
        return AsioPrefix + driverName;
    }

    /// <summary>
    /// Recovers the ASIO driver name from a device ID.
    /// </summary>
    /// <param name="deviceId">A device ID produced by <see cref="ToDeviceId" />.</param>
    /// <returns>The driver name, or <see langword="null"/> when the ID is not an ASIO device.</returns>
    public static string? ToDriverName(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        return Resolve(deviceId) == AudioBackend.Asio
            ? deviceId[AsioPrefix.Length..]
            : null;
    }
}
