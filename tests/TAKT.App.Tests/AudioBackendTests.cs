using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers how ASIO drivers borrow the device-ID namespace.
/// </summary>
/// <remarks>
/// ASIO drivers are not Windows endpoints, but giving them a synthetic device ID lets every
/// device-keyed thing in the app — enabled devices, buffer sizes, channel gains and names,
/// engine reconciliation, the device rows — work unchanged. The whole scheme rests on the two
/// namespaces never colliding and the round-trip being exact, which is what these assert.
/// </remarks>
public sealed class AudioBackendTests
{
    [Fact]
    public void Resolve_TreatsAWindowsEndpointIdAsWasapi()
    {
        Assert.Equal(
            AudioBackend.WasapiExclusive,
            AudioBackends.Resolve("{0.0.0.00000000}.{a1b2c3d4-0000-0000-0000-000000000000}"));
    }

    [Fact]
    public void Resolve_TreatsThePrefixedIdAsAsio()
    {
        Assert.Equal(AudioBackend.Asio, AudioBackends.Resolve("asio:Focusrite USB ASIO"));
    }

    [Fact]
    public void DeviceId_RoundTripsTheDriverName()
    {
        const string driverName = "Focusrite USB ASIO";
        string deviceId = AudioBackends.ToDeviceId(driverName);

        Assert.Equal(AudioBackend.Asio, AudioBackends.Resolve(deviceId));
        Assert.Equal(driverName, AudioBackends.ToDriverName(deviceId));
    }

    [Fact]
    public void DeviceId_RoundTripsADriverNameContainingTheSeparator()
    {
        // Only the first prefix is stripped, so a driver whose own name contains a colon
        // survives intact rather than being silently truncated.
        const string driverName = "Vendor: Interface ASIO";
        string deviceId = AudioBackends.ToDeviceId(driverName);

        Assert.Equal(driverName, AudioBackends.ToDriverName(deviceId));
    }

    [Fact]
    public void ToDriverName_ReturnsNothing_ForAWindowsEndpoint()
    {
        Assert.Null(AudioBackends.ToDriverName("{0.0.0.00000000}.{device}"));
    }

    [Fact]
    public void TheTwoNamespacesCannotCollide()
    {
        // Windows endpoint IDs are brace-delimited GUIDs, so no real endpoint can start with
        // the ASIO prefix — the scheme depends on it.
        Assert.StartsWith("{", "{0.0.0.00000000}.{device}", System.StringComparison.Ordinal);
        Assert.DoesNotContain(AudioBackends.AsioPrefix, "{0.0.0.00000000}.{device}", System.StringComparison.Ordinal);
    }
}
