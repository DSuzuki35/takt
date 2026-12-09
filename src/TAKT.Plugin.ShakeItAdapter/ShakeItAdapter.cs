using System;

using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// Late-loaded adapter containing all direct ShakeIt integration code.
/// </summary>
public sealed class ShakeItAdapter : IShakeItAdapter, IDisposable
{
    private Action<string>? _log;
    private AdapterSettings? _settings;
    private EmbeddedEngineHost? _engineHost;
    private AdapterSettingsControl? _settingsControl;

    /// <summary>
    /// Initializes the permanent embedded engine from persisted settings.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="engineSettings">The persisted engine and adapter settings token.</param>
    /// <param name="log">A callback for adapter diagnostics.</param>
    public void Initialize(PluginManager pluginManager, JToken engineSettings, Action<string> log)
    {
        _ = pluginManager ?? throw new ArgumentNullException(nameof(pluginManager));
        _settings = AdapterSettings.FromToken(engineSettings);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _engineHost = new EmbeddedEngineHost(pluginManager, _settings, _log);
        _engineHost.Initialize();
        _log("ShakeIt adapter initialized with the permanent embedded engine.");
    }

    /// <summary>
    /// Receives one SimHub data tick and pumps the embedded engine.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="data">The current game data.</param>
    public void OnDataUpdate(PluginManager pluginManager, ref GameData data)
    {
        _engineHost?.OnDataUpdate(pluginManager, ref data);
    }

    /// <summary>
    /// Gets the compact adapter status and native ShakeIt settings surface.
    /// </summary>
    /// <returns>The adapter settings control.</returns>
    public object GetSettingsControl()
    {
        if (_settingsControl == null)
        {
            // SimHub can request the settings surface before Initialize has run, so fall
            // back to discarding diagnostics rather than refusing to build the control.
            _settingsControl = new AdapterSettingsControl(
                GetStatus,
                _engineHost?.GetNativeSettingsControl(),
                _log ?? (_ => { }));
        }

        return _settingsControl;
    }

    /// <summary>
    /// Gets the current engine settings and persisted channel cache.
    /// </summary>
    /// <returns>The adapter settings token.</returns>
    public JToken GetEngineSettings()
    {
        AdapterSettings settings = _settings ?? new AdapterSettings();
        if (_engineHost != null)
        {
            settings.EngineSettings = _engineHost.GetSettingsJToken();
        }

        return settings.ToToken();
    }

    /// <summary>
    /// Stops the embedded engine and releases adapter resources.
    /// </summary>
    public void Shutdown()
    {
        _settingsControl?.Dispose();
        _settingsControl = null;
        _engineHost?.Shutdown();
        _engineHost = null;
        _settings = null;
        _log = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Shutdown();
        GC.SuppressFinalize(this);
    }

    private AdapterStatusSnapshot GetStatus()
    {
        PluginIpcService? ipcService = _engineHost?.IpcService;
        TaktOutputManager? outputManager = _engineHost?.OutputManager;
        return new AdapterStatusSnapshot(
            ipcService?.IsAppConnected ?? false,
            ipcService?.LastChannelCount ?? 0,
            ipcService?.PublishedVoiceCount ?? 0,
            outputManager?.CaptureErrorCount ?? 0);
    }
}
