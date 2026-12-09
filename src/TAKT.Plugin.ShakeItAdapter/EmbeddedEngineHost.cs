using System;
using System.Windows.Controls;

using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.DataPlugins.ShakeItV3;
using SimHub.Plugins.DataPlugins.ShakeItV3.Settings;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// Owns the permanently embedded ShakeIt engine used by TAKT.
/// </summary>
public sealed class EmbeddedEngineHost : IDisposable
{
    /// <summary>
    /// JSON property name of a ShakeIt profile's serialized output manager. This names a
    /// wire-format field, not the local <see cref="OutputManager"/> property.
    /// </summary>
    private const string OutputManagerJsonProperty = "OutputManager";

    /// <summary>
    /// SimHub action names for the engine's Controls tab. These match the names
    /// <c>ShakeITV3PluginBase.ConfigureControls</c> uses, so a profile bound under stock
    /// ShakeIt keeps working if the engine is ever hosted outside device mode.
    /// </summary>
    /// <summary>
    /// Title SimHub gives the engine's output tab. Kept here because
    /// <see cref="AdapterSettingsControl"/> matches on it to collapse that tab.
    /// </summary>
    internal const string ChannelsControlTitle = "TAKT Embedded";

    private const string IncrementGainAction = "MainFeedbackLevelIncrement";
    private const string DecrementGainAction = "MainFeedbackLevelDecrement";
    private const string ToggleMuteAction = "ToggleMuteFeedback";
    private const string ResetCalibrationAction = "ResetCalibration";

    private readonly PluginManager _pluginManager;
    private readonly AdapterSettings _adapterSettings;
    private readonly Action<string> _log;
    private TaktEmbeddedEngine? _engine;
    private int _dataUpdateFailureReported;

    /// <summary>
    /// Creates an embedded-engine host.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="adapterSettings">The persisted adapter settings and channel cache.</param>
    /// <param name="log">The callback receiving lifecycle diagnostics.</param>
    public EmbeddedEngineHost(PluginManager pluginManager, AdapterSettings adapterSettings, Action<string> log)
    {
        _pluginManager = pluginManager ?? throw new ArgumentNullException(nameof(pluginManager));
        _adapterSettings = adapterSettings ?? throw new ArgumentNullException(nameof(adapterSettings));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Gets whether the embedded engine has been initialized.
    /// </summary>
    public bool IsInitialized => _engine != null;

    /// <summary>
    /// Gets the active TAKT output manager, when initialized.
    /// </summary>
    public TaktOutputManager? OutputManager => _engine?.Settings.CurrentOutputManager as TaktOutputManager;

    /// <summary>
    /// Gets the IPC service belonging to the active output manager.
    /// </summary>
    public PluginIpcService? IpcService => OutputManager?.IpcService;

    /// <summary>
    /// Initializes the embedded engine from persisted settings, or defaults when absent.
    /// </summary>
    public void Initialize()
    {
        if (_engine != null)
        {
            return;
        }

        var engine = new TaktEmbeddedEngine();
        try
        {
            JToken engineSettings = (_adapterSettings.EngineSettings ?? new JObject()).DeepClone();
            SanitizeEngineSettings(engineSettings);
            engine.Init(_pluginManager, engineSettings);
            ConfigureOutputManagers(engine.Settings);
            ConfigureControlActions(engine.Settings);
            _engine = engine;
            _log("TAKT embedded ShakeIt engine initialized.");
        }
        catch
        {
            try
            {
                // When Init threw inside settings deserialization the engine's settings
                // field was never assigned, and End() would only add a misleading
                // NullReferenceException on top of the original failure.
                if (engine.Settings != null)
                {
                    engine.End(_pluginManager);
                }
            }
            catch (Exception cleanupException)
            {
                _log("Embedded engine cleanup after initialization failure failed: " + cleanupException.Message);
            }

            throw;
        }
    }

    /// <summary>
    /// Removes persisted per-profile output-manager objects that lack a "TypeName".
    /// SimHub's OutputManagerJsonConverter resolves profile output managers via
    /// jObject["TypeName"], and TaktOutputManager's base chain never serializes one,
    /// so a profile saved with "Include output settings in profile" enabled poisons the
    /// settings file and deterministically fails every subsequent engine Init with
    /// "Value cannot be null. Parameter name: value". Stripping the block is safe:
    /// SimHub recreates the profile output manager and the adapter re-wires it; effect
    /// channel mappings live in each container's settings store and are preserved.
    /// </summary>
    /// <param name="engineSettings">The engine settings token to sanitize in place.</param>
    private void SanitizeEngineSettings(JToken engineSettings)
    {
        foreach (string profileName in StripInvalidProfileOutputManagers(engineSettings))
        {
            _log($"Profile '{profileName}': removed persisted output settings without TypeName " +
                 "(works around a ShakeIt profile deserialization failure; effects and channel mappings are preserved).");
        }
    }

    /// <summary>
    /// Removes profile output-manager objects lacking a string "TypeName" from the token.
    /// </summary>
    /// <param name="engineSettings">The engine settings token to sanitize in place.</param>
    /// <returns>The display names of the profiles that were stripped.</returns>
    internal static System.Collections.Generic.List<string> StripInvalidProfileOutputManagers(JToken engineSettings)
    {
        var strippedProfiles = new System.Collections.Generic.List<string>();
        if (engineSettings is not JObject root || root["Profiles"] is not JArray profiles)
        {
            return strippedProfiles;
        }

        foreach (JToken profileToken in profiles)
        {
            if (profileToken is not JObject profile)
            {
                continue;
            }

            if (profile[OutputManagerJsonProperty] is JObject outputManager
                && outputManager["TypeName"]?.Type != JTokenType.String)
            {
                profile.Remove(OutputManagerJsonProperty);
                strippedProfiles.Add(profile["Name"]?.Value<string>() ?? "(unnamed)");
            }
        }

        return strippedProfiles;
    }

    /// <summary>
    /// Pumps one SimHub data tick through the embedded engine.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="data">The current game data.</param>
    public void OnDataUpdate(PluginManager pluginManager, ref GameData data)
    {
        TaktEmbeddedEngine? engine = _engine;
        if (engine == null)
        {
            return;
        }

        try
        {
            GameData engineData = data;
            engine.DataUpdate(pluginManager, ref engineData);
        }
        catch (Exception exception)
        {
            if (System.Threading.Interlocked.Exchange(ref _dataUpdateFailureReported, 1) == 0)
            {
                _log("Embedded engine data update failed: " + exception.Message);
            }
        }
    }

    /// <summary>
    /// Gets the current embedded ShakeIt settings as a JSON token.
    /// </summary>
    /// <returns>The engine settings token, or the last persisted token if not initialized.</returns>
    public JToken GetSettingsJToken()
    {
        TaktEmbeddedEngine? engine = _engine;
        JToken settings = engine == null
            ? (_adapterSettings.EngineSettings ?? new JObject()).DeepClone()
            : JToken.FromObject(engine.Settings);

        // Save-side symmetry with Initialize: never persist a profile output-manager
        // block that would poison the next startup.
        SanitizeEngineSettings(settings);
        return settings;
    }

    /// <summary>
    /// Gets the native ShakeIt settings control.
    /// </summary>
    /// <returns>The native control, or <see langword="null"/> when not initialized.</returns>
    public Control? GetNativeSettingsControl()
    {
        return _engine?.GetWPFSettingsControl(_pluginManager);
    }

    /// <summary>
    /// Ends the embedded engine and releases its output resources.
    /// </summary>
    public void Shutdown()
    {
        TaktEmbeddedEngine? engine = _engine;
        _engine = null;
        if (engine == null)
        {
            return;
        }

        try
        {
            engine.End(_pluginManager);
            _log("TAKT embedded ShakeIt engine ended.");
        }
        catch (Exception exception)
        {
            _log("Embedded engine shutdown failed: " + exception.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Shutdown();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Registers the gain / mute / calibration actions that back the engine's "Controls"
    /// tab, and publishes their action names into the engine settings.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ShakeITV3PluginBase.Init</c> only calls its own <c>ConfigureControls</c> when the
    /// engine is NOT hosted from a device. TAKT hosts it with <c>fromDevice: true</c>
    /// (needed for the GameLoaded capability wiring and for settings to live in the
    /// adapter's own store), so SimHub skips that step and leaves every
    /// <c>ShakeItSettings.Actions</c> name null.
    /// </para>
    /// <para>
    /// The Controls tab binds each row's <c>ControlsEditor.ActionName</c> to one of those
    /// null names, so "Click to configure" resolved to no action and the click was
    /// swallowed — the tab rendered but could not be used. Registering the same four
    /// actions here restores it, and the bindings are what make the rows live, so the
    /// names must be assigned after registration.
    /// </para>
    /// </remarks>
    /// <param name="settings">The initialized engine settings.</param>
    private void ConfigureControlActions(ShakeItSettings settings)
    {
        Type engineType = typeof(TaktEmbeddedEngine);

        // PluginManager.AddAction keeps the FIRST delegate registered under a name, so
        // these resolve the live settings at invoke time instead of capturing the instance
        // being initialized: a hotplug engine restart builds a fresh ShakeItSettings, and a
        // captured one would leave every bound key driving a dead object.
        _pluginManager.AddAction(
            IncrementGainAction,
            engineType,
            (_, _) => WithActiveSettings(active => AdjustGlobalGain(active, +active.GainChangeStep)));
        _pluginManager.AddAction(
            DecrementGainAction,
            engineType,
            (_, _) => WithActiveSettings(active => AdjustGlobalGain(active, -active.GainChangeStep)));
        _pluginManager.AddAction(
            ToggleMuteAction,
            engineType,
            (_, _) => WithActiveSettings(active => active.IsMuted = !active.IsMuted));
        _pluginManager.AddAction(
            ResetCalibrationAction,
            engineType,
            (_, _) => WithActiveSettings(active => active.CalibrationResetRequested = true));

        // ShakeItSettings.Actions exposes internal setters, so the names go in by
        // reflection. A SimHub update that renames them costs the Controls tab, nothing
        // else, hence the silent catch rather than a failed engine start.
        try
        {
            string prefix = engineType.Name + ".";
            SetActionName(settings, "Increment", prefix + IncrementGainAction);
            SetActionName(settings, "Decrement", prefix + DecrementGainAction);
            SetActionName(settings, "ToggleMute", prefix + ToggleMuteAction);
            SetActionName(settings, "ResetCalibration", prefix + ResetCalibrationAction);
        }
        catch (Exception exception)
        {
            _log("Embedded engine control actions could not be published to the Controls tab: "
                 + exception.Message);
        }
    }

    /// <summary>
    /// Runs a control action against the currently initialized engine settings, or does
    /// nothing when the engine is stopped.
    /// </summary>
    /// <param name="action">The action to apply to the live settings.</param>
    private void WithActiveSettings(Action<ShakeItSettings> action)
    {
        ShakeItSettings? settings = _engine?.Settings;
        if (settings == null)
        {
            return;
        }

        action(settings);
    }

    /// <summary>
    /// Applies a gain delta to the active profile, matching SimHub's own 0-100 clamp.
    /// </summary>
    /// <param name="settings">The engine settings.</param>
    /// <param name="delta">The percentage-point change to apply.</param>
    private static void AdjustGlobalGain(ShakeItSettings settings, int delta)
    {
        ShakeItProfile? profile = settings.CurrentProfile;
        if (profile == null)
        {
            return;
        }

        // Stock ShakeIt unmutes on any gain change, so a bound gain key always produces
        // an audible result rather than silently moving a muted level.
        settings.IsMuted = false;
        profile.EffectiveGlobalGain = Math.Round(Math.Min(100.0, Math.Max(0.0, profile.EffectiveGlobalGain + delta)));
    }

    /// <summary>
    /// Assigns one internal <c>ShakeItSettings.Actions</c> name by reflection.
    /// </summary>
    /// <param name="settings">The engine settings.</param>
    /// <param name="propertyName">The action property to assign.</param>
    /// <param name="actionName">The registered SimHub action name.</param>
    private static void SetActionName(ShakeItSettings settings, string propertyName, string actionName)
    {
        object actions = settings.Actions;
        System.Reflection.PropertyInfo property = actions.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException($"ShakeItSettings.Actions has no '{propertyName}' property.");
        property.SetValue(actions, actionName, null);
    }

    private void ConfigureOutputManagers(ShakeItSettings settings)
    {
        ConfigureOutputManager(settings.OutputManager);
        foreach (ShakeItProfile profile in settings.Profiles)
        {
            ConfigureOutputManager(profile.OutputManager);
        }
    }

    private void ConfigureOutputManager(SimHub.Plugins.DataPlugins.ShakeItV3.Settings.IOutputManager? outputManager)
    {
        if (outputManager is TaktOutputManager taktOutputManager)
        {
            taktOutputManager.ConfigureAdapterSettings(_adapterSettings, _log);
        }
    }
}

/// <summary>
/// Direct ShakeITV3PluginBase subclass used by the production adapter host.
/// </summary>
/// <remarks>
/// The plugin name is what SimHub's control-mapping picker shows as the owner of this
/// engine's gain and mute actions; without it the picker lists them under a blank name.
/// </remarks>
[PluginName("TAKT")]
internal sealed class TaktEmbeddedEngine :
    ShakeITV3PluginBase<TaktOutputManager, ShakeItSettings<TaktOutputManager>>,
    ISubPlugin
{
    /// <summary>
    /// Creates the embedded engine in SimHub's from-device mode.
    /// </summary>
    internal TaktEmbeddedEngine()
        : base("TAKTEmbedded", EmbeddedEngineHost.ChannelsControlTitle, fromDevice: true)
    {
    }
}
