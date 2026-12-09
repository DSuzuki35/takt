using System;

using NAudio.CoreAudioApi;

using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers which endpoint property changes wake the device catalog.
/// </summary>
/// <remarks>
/// This filter fails open and silent: a wrong key means renames or format changes quietly
/// stop refreshing, with no error to notice. The keys come from NAudio's own definitions
/// rather than transcribed GUIDs, and these tests assert that the ones the catalog depends
/// on pass while an unrelated key does not.
/// </remarks>
public sealed class EndpointPropertyFilterTests
{
    [Fact]
    public void IsRelevant_AcceptsFriendlyName_BecauseTheCatalogPublishesIt()
    {
        Assert.True(EndpointPropertyFilter.IsRelevant(PropertyKeys.PKEY_Device_FriendlyName));
    }

    [Fact]
    public void IsRelevant_AcceptsDeviceFormat_BecauseChannelCountComesFromIt()
    {
        Assert.True(EndpointPropertyFilter.IsRelevant(PropertyKeys.PKEY_AudioEngine_DeviceFormat));
    }

    [Fact]
    public void IsRelevant_RejectsAnUnrelatedKey()
    {
        // The v0.7.0 narrowing: reacting to every key meant TAKT's own exclusive-stream opens
        // drove refreshes, and a refresh can restart engines, which opens more streams.
        var unrelated = new PropertyKey(new Guid("11111111-2222-3333-4444-555555555555"), 7);

        Assert.False(EndpointPropertyFilter.IsRelevant(unrelated));
    }

    [Fact]
    public void IsRelevant_RejectsAMatchingGuid_WithADifferentPropertyId()
    {
        // Property IDs distinguish keys within one format GUID, so comparing the GUID alone
        // would quietly re-admit most of what this filter exists to exclude.
        PropertyKey friendlyName = PropertyKeys.PKEY_Device_FriendlyName;
        var sameGuidOtherId = new PropertyKey(friendlyName.formatId, friendlyName.propertyId + 1);

        Assert.False(EndpointPropertyFilter.IsRelevant(sameGuidOtherId));
    }
}
