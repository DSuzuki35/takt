using System;

using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace TAKT.Plugin;

/// <summary>
/// Indirection boundary between the documented SimHub plugin entry point and the
/// separately loaded ShakeIt compatibility adapter.
/// </summary>
public interface IShakeItAdapter
{
    /// <summary>
    /// Initializes the adapter after the SimHub compatibility checks pass.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="engineSettings">The persisted embedded-engine settings, or an empty token for defaults.</param>
    /// <param name="log">A callback for adapter diagnostics.</param>
    void Initialize(PluginManager pluginManager, JToken engineSettings, Action<string> log);

    /// <summary>
    /// Forwards one data tick to the late-loaded adapter.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="data">A copy of the current game data.</param>
    void OnDataUpdate(PluginManager pluginManager, ref GameData data);

    /// <summary>
    /// Gets the optional WPF control hosting the adapter status and native ShakeIt settings.
    /// </summary>
    /// <returns>The adapter control, or <see langword="null"/> when unavailable.</returns>
    object GetSettingsControl();

    /// <summary>
    /// Gets the current embedded-engine settings and adapter channel cache for persistence.
    /// </summary>
    /// <returns>A JSON token containing the adapter settings.</returns>
    JToken GetEngineSettings();

    /// <summary>
    /// Releases adapter resources before the plugin shuts down.
    /// </summary>
    void Shutdown();
}
