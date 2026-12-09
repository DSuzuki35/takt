using NAudio.CoreAudioApi;

namespace TAKT.App.Audio;

/// <summary>
/// Decides whether an endpoint property change can alter what <see cref="DeviceCatalog" />
/// publishes.
/// </summary>
/// <remarks>
/// v0.6.6 reacted to every property key, on the reasoning that a refresh is cheap and
/// coalesced. That was true while a refresh only rebuilt rows; it stopped being true once a
/// refresh could restart engines, because opening and closing an exclusive stream changes
/// endpoint properties — so engine activity generated the notifications that drove the next
/// refresh, and a spurious restart decision would feed itself.
/// <para>
/// The catalog publishes three things: friendly name, channel count, and which endpoint is the
/// default. Only the first two arrive as property changes, so only their keys matter. Hotplug
/// and default changes have their own callbacks and are deliberately left unfiltered.
/// </para>
/// <para>
/// This filter fails <em>open and silent</em>: a wrong key means renames quietly stop
/// refreshing, with no error anywhere. The keys are therefore taken from NAudio's own
/// <see cref="PropertyKeys" /> definitions rather than transcribed, and covered by a test.
/// </para>
/// </remarks>
public static class EndpointPropertyFilter
{
    /// <summary>
    /// Gets whether a changed property warrants re-enumerating the catalog.
    /// </summary>
    /// <param name="key">The property key Windows reported.</param>
    /// <returns><see langword="true" /> when the change can alter the published device list.</returns>
    public static bool IsRelevant(PropertyKey key)
    {
        return Equals(key, PropertyKeys.PKEY_Device_FriendlyName)
            || Equals(key, PropertyKeys.PKEY_AudioEngine_DeviceFormat);
    }

    private static bool Equals(PropertyKey left, PropertyKey right)
    {
        return left.formatId == right.formatId && left.propertyId == right.propertyId;
    }
}
