using System;
using System.Collections.Generic;

using Newtonsoft.Json.Linq;
using TAKT.Ipc.Protocol;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// Adapter-owned settings persisted by the documented entry plugin.
/// </summary>
public sealed unsafe class AdapterSettings
{
    private List<ChannelInformation>? _fallbackChannels;

    /// <summary>
    /// Gets or sets the serialized embedded ShakeIt engine settings.
    /// </summary>
    public JToken EngineSettings { get; set; } = new JObject();

    /// <summary>
    /// Gets or sets the last channel map observed from the app.
    /// </summary>
    public List<PersistedChannel> LastKnownChannels { get; set; } = new List<PersistedChannel>();

    /// <summary>
    /// Creates settings from a previously persisted token, falling back to defaults when it is absent or invalid.
    /// </summary>
    /// <param name="settingsToken">The persisted adapter settings token.</param>
    /// <returns>A usable adapter settings instance.</returns>
    public static AdapterSettings FromToken(JToken? settingsToken)
    {
        if (settingsToken == null || settingsToken.Type == JTokenType.Null)
        {
            return new AdapterSettings();
        }

        try
        {
            return settingsToken.ToObject<AdapterSettings>() ?? new AdapterSettings();
        }
        catch
        {
            return new AdapterSettings();
        }
    }

    /// <summary>
    /// Serializes the adapter settings for the entry plugin's common-settings store.
    /// </summary>
    /// <returns>The persisted adapter settings token.</returns>
    public JToken ToToken()
    {
        return JToken.FromObject(this);
    }

    /// <summary>
    /// Gets a SimHub channel-information list suitable for the provider's offline seam.
    /// </summary>
    /// <returns>The cached channel names in their last published order.</returns>
    public IReadOnlyList<ChannelInformation> GetLastKnownChannels()
    {
        LastKnownChannels ??= new List<PersistedChannel>();
        if (_fallbackChannels != null)
        {
            return _fallbackChannels;
        }

        _fallbackChannels = new List<ChannelInformation>(Math.Min(LastKnownChannels.Count, ProtocolConstants.MaxChannels));
        for (int index = 0; index < LastKnownChannels.Count && index < ProtocolConstants.MaxChannels; index++)
        {
            _fallbackChannels.Add(new ChannelInformation
            {
                Name = LastKnownChannels[index].Name ?? string.Empty
            });
        }

        return _fallbackChannels;
    }

    /// <summary>
    /// Replaces the persisted channel cache with the latest app-published map.
    /// </summary>
    /// <param name="entries">The provider-owned channel-map buffer.</param>
    /// <param name="count">The number of valid entries in the buffer.</param>
    public void UpdateLastKnownChannels(ChannelMapEntry[] entries, int count)
    {
        if (entries == null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        LastKnownChannels ??= new List<PersistedChannel>();
        int boundedCount = Math.Min(Math.Min(count, entries.Length), ProtocolConstants.MaxChannels);
        LastKnownChannels.Clear();
        for (int index = 0; index < boundedCount; index++)
        {
            ChannelMapEntry entry = entries[index];
            LastKnownChannels.Add(new PersistedChannel
            {
                DeviceOrdinal = entry.DeviceOrdinal,
                ChannelIndex = entry.ChannelIndex,
                Name = ReadName(entry)
            });
        }

        _fallbackChannels = null;
    }

    private static string ReadName(ChannelMapEntry entry)
    {
        char* source = entry.Name;
        int length = 0;
        while (length < ProtocolConstants.MaxChannelNameChars && source[length] != '\0')
        {
            length++;
        }

        return new string(source, 0, length);
    }
}

/// <summary>
/// Serializable identity and display name for one cached TAKT channel.
/// </summary>
public sealed class PersistedChannel
{
    /// <summary>
    /// Gets or sets the app device ordinal.
    /// </summary>
    public int DeviceOrdinal { get; set; }

    /// <summary>
    /// Gets or sets the zero-based device-local channel index.
    /// </summary>
    public int ChannelIndex { get; set; }

    /// <summary>
    /// Gets or sets the channel display name.
    /// </summary>
    public string? Name { get; set; }
}
