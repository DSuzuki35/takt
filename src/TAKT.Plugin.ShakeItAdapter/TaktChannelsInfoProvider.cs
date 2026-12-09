using System;
using System.Collections.Generic;

using GameReaderCommon.Enums;
using TAKT.Ipc.Protocol;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.Settings;
using SimHub.Plugins.Devices;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// Presents the app-owned channel pool to SimHub's ShakeIt routing UI.
/// </summary>
public sealed unsafe class TaktChannelsInfoProvider : IShakeItChannelsInfoProvider
{
    private readonly PluginIpcService _ipcService;
    private readonly object _channelsGate = new();
    private readonly ChannelMapEntry[] _mapBuffer = new ChannelMapEntry[ProtocolConstants.MaxChannels];
    private readonly ChannelMapEntry[] _appliedMap = new ChannelMapEntry[ProtocolConstants.MaxChannels];
    private readonly ChannelInformation[] _channelSlots = new ChannelInformation[ProtocolConstants.MaxChannels];
    private readonly List<ChannelInformation> _channels = new List<ChannelInformation>(ProtocolConstants.MaxChannels);
    private List<ChannelInformation> _snapshotChannels = new List<ChannelInformation>(ProtocolConstants.MaxChannels);
    private Func<IReadOnlyList<ChannelInformation>>? _offlineChannelProvider;
    private Action<ChannelMapEntry[], int>? _channelMapObserver;
    private int _channelCount;
    private long _appliedChannelMapVersion;
    private bool _hasLiveChannelMap;
    private bool _offlineCacheLoaded;
    private ShakeItSettings? _settings;

    /// <summary>
    /// Creates a channel provider backed by the plugin IPC service.
    /// </summary>
    /// <param name="ipcService">The service that reads the app-published channel map.</param>
    /// <param name="offlineChannelProvider">Optional injectable last-known channel cache seam.</param>
    public TaktChannelsInfoProvider(
        PluginIpcService ipcService,
        Func<IReadOnlyList<ChannelInformation>>? offlineChannelProvider = null)
    {
        _ipcService = ipcService ?? throw new ArgumentNullException(nameof(ipcService));
        _offlineChannelProvider = offlineChannelProvider;

        for (int index = 0; index < _channelSlots.Length; index++)
        {
            _channelSlots[index] = new ChannelInformation();
        }
    }

    internal void ConfigurePersistence(AdapterSettings settings)
    {
        if (settings == null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        lock (_channelsGate)
        {
            _offlineChannelProvider = settings.GetLastKnownChannels;
            _channelMapObserver = settings.UpdateLastKnownChannels;
            _offlineCacheLoaded = false;
        }
    }

    /// <summary>
    /// Raised after a structurally changed channel map has been applied to the stable channel objects.
    /// </summary>
    public event Action? ChannelMapChanged;

    /// <summary>
    /// Gets the stable settings key used by SimHub for this output.
    /// </summary>
    public string DefaultSettingsKey => "TAKT";

    /// <summary>
    /// Gets whether the app-side IPC mapping is currently attached.
    /// </summary>
    public bool IsConnected => _ipcService.IsAppConnected;

    /// <summary>
    /// Reads the latest app-published channel names, or the injected offline cache
    /// when the app is disconnected before a channel map has been received.
    /// </summary>
    /// <param name="manager">The owning output manager.</param>
    /// <returns>The stable channel list used by the ShakeIt editor and output manager.</returns>
    public List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager)
    {
        _ = manager;
        lock (_channelsGate)
        {
            RefreshChannels();
            return _channels;
        }
    }

    /// <summary>
    /// Gets the stable channel list and the exact map generation used to produce it.
    /// </summary>
    /// <param name="manager">The owning output manager.</param>
    /// <param name="channelMapVersion">Receives the generation applied to the returned list.</param>
    /// <returns>The stable channel list used by the output manager.</returns>
    public List<ChannelInformation> GetChannelsForSnapshot(
        MotorsWithFrequencyOutputManagerBase manager,
        out long channelMapVersion)
    {
        _ = manager;

        lock (_channelsGate)
        {
            RefreshChannels();
            channelMapVersion = _appliedChannelMapVersion;
            return _snapshotChannels;
        }
    }

    /// <summary>
    /// Creates an enabled activation for a channel not yet represented in settings.
    /// </summary>
    /// <param name="placement">The effect placement.</param>
    /// <param name="manager">The owning output manager.</param>
    /// <returns>A default-enabled channel activation.</returns>
    public ChannelActivation CreateDefaultActivationFor(
        FFBPlacement placement,
        MotorsWithFrequencyOutputManagerBase manager)
    {
        _ = placement;
        _ = manager;
        return new ChannelActivation { IsEnabled = true };
    }

    /// <summary>
    /// Leaves platform-default effect settings unchanged; the app owns channel hardware.
    /// </summary>
    /// <param name="effectsContainerBase">The effect container.</param>
    /// <param name="shakeItProfile">The owning profile.</param>
    public void LoadDefaultPlatformSettings(EffectsContainerBase effectsContainerBase, ShakeItProfile shakeItProfile)
    {
        _ = effectsContainerBase;
        _ = shakeItProfile;
    }

    /// <summary>
    /// Ignores collapsed channel output because the output manager publishes voices directly.
    /// </summary>
    /// <param name="values">The collapsed values supplied by the stock path.</param>
    public void UpdateOutput(Dictionary<int, ChannelValue> values)
    {
        _ = values;
    }

    /// <summary>
    /// Releases no hardware resources; the IPC service is owned by the output manager.
    /// </summary>
    public void Stop()
    {
    }

    /// <summary>
    /// Gets the frequency range accepted by the tone synthesizer.
    /// </summary>
    /// <returns>The tone range accepted by the synthesizer (10 Hz to 1 kHz).</returns>
    public FrequencyRange HardwareFrequencyRange()
    {
        return new FrequencyRange(10, 1000);
    }

    /// <summary>
    /// Stores the current ShakeIt settings for the future adapter settings seam.
    /// </summary>
    /// <param name="shakeItSettings">The owning ShakeIt settings.</param>
    public void SetSettings(ShakeItSettings shakeItSettings)
    {
        _settings = shakeItSettings;
    }

    /// <summary>
    /// Returns no hardware-specific settings controls.
    /// </summary>
    /// <returns>An empty settings-control sequence.</returns>
    public IEnumerable<DeviceSettingControl> GetSettingsControls()
    {
        return Array.Empty<DeviceSettingControl>();
    }

    private void ApplyChannelMap(int count, long channelMapVersion)
    {
        ChannelMapChangeKind changeKind = ChannelMapChangeClassifier.Classify(
            _appliedMap,
            _channelCount,
            _mapBuffer,
            count);

        if (changeKind == ChannelMapChangeKind.Structural)
        {
            _channels.Clear();
        }

        _channelCount = count;
        _appliedChannelMapVersion = channelMapVersion;
        _hasLiveChannelMap = true;
        _offlineCacheLoaded = false;
        var nextSnapshotChannels = new List<ChannelInformation>(count);

        for (int index = 0; index < count; index++)
        {
            string name = ReadName(_mapBuffer[index]);
            if (_channelSlots[index].Name != name)
            {
                _channelSlots[index].Name = name;
            }

            if (changeKind == ChannelMapChangeKind.Structural)
            {
                _channels.Add(_channelSlots[index]);
            }

            nextSnapshotChannels.Add(new ChannelInformation { Name = name });

            _appliedMap[index] = _mapBuffer[index];
        }

        // A batch holds this list with the generation returned above. Publish a new list for
        // every refreshed map so a UI refresh cannot change its membership mid-batch, while
        // retaining the interface-required stable list for the editor.
        _snapshotChannels = nextSnapshotChannels;

        try
        {
            _channelMapObserver?.Invoke(_mapBuffer, count);
        }
        catch (Exception exception)
        {
            _ipcService.LogInfo("TAKT channel-map cache update failed: " + exception.Message);
        }

        if (changeKind == ChannelMapChangeKind.Structural)
        {
            try
            {
                ChannelMapChanged?.Invoke();
            }
            catch (Exception exception)
            {
                _ipcService.LogInfo("TAKT channel-map refresh notification failed: " + exception.Message);
            }
        }
    }

    private void ApplyOfflineCache()
    {
        if (_hasLiveChannelMap || _offlineCacheLoaded)
        {
            return;
        }

        _offlineCacheLoaded = true;
        if (_offlineChannelProvider == null)
        {
            return;
        }

        IReadOnlyList<ChannelInformation>? cachedChannels = _offlineChannelProvider();
        if (cachedChannels == null)
        {
            return;
        }

        int count = Math.Min(cachedChannels.Count, _channelSlots.Length);
        _channels.Clear();
        _channelCount = count;
        _appliedChannelMapVersion = 0;
        var nextSnapshotChannels = new List<ChannelInformation>(count);
        for (int index = 0; index < count; index++)
        {
            _channelSlots[index].Name = cachedChannels[index].Name;
            _channels.Add(_channelSlots[index]);
            nextSnapshotChannels.Add(new ChannelInformation { Name = _channelSlots[index].Name });
        }

        _snapshotChannels = nextSnapshotChannels;
    }

    private void RefreshChannels()
    {
        if (_ipcService.IsAppConnected && _ipcService.TryReadChannelMap(_mapBuffer, out int count, out long version))
        {
            ApplyChannelMap(count, version);
        }
        else if (!_ipcService.IsAppConnected)
        {
            ApplyOfflineCache();
        }
    }

    private static string ReadName(ChannelMapEntry entry)
    {
        char* source = entry.Name;
        {
            int length = 0;
            while (length < ProtocolConstants.MaxChannelNameChars && source[length] != '\0')
            {
                length++;
            }

            return new string(source, 0, length);
        }
    }
}
