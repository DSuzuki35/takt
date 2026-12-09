using System;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using TAKT.Plugin.UI;
using SimHub.Plugins;

namespace TAKT.Plugin;

/// <summary>
/// Documented-SDK-only SimHub entry point for TAKT.
/// </summary>
[PluginName("TAKT")]
[PluginAuthor("Dan Suzuki")]
[PluginDescription("Low-latency SimHub haptic output bridge.")]
public sealed class TaktPlugin : IPlugin, IDataPlugin, IWPFSettingsV2
{
    private const string AdapterTypeName = "TAKT.Plugin.ShakeItAdapter.ShakeItAdapter";
    private const string AdapterAssemblyFileName = "TAKT.Plugin.ShakeItAdapter.dll";

    private IShakeItAdapter? _adapter;
    private string _statusMessage = "TAKT has not been initialized.";

    /// <summary>
    /// Gets or sets the active SimHub plugin manager.
    /// </summary>
    public PluginManager PluginManager { get; set; } = null!;

    /// <summary>
    /// Gets the title shown in SimHub's left navigation.
    /// </summary>
    public string LeftMenuTitle => "TAKT";

    /// <summary>
    /// Gets the SimHub navigation icon — the monochrome TAKT clock-trace mark.
    /// </summary>
    public ImageSource PictureIcon => _pictureIcon ??= CreatePictureIcon();

    private static ImageSource? _pictureIcon;

    private static DrawingImage CreatePictureIcon()
    {
        // Two periods of a square wave (the Taktgeber clock trace), monochrome, on a 24x24 grid.
        var geometry = Geometry.Parse("M2.5 16.5 H6.5 V7.5 H11.5 V16.5 H16.5 V7.5 H21.5");
        var pen = new Pen(Brushes.White, 1.75)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        var group = new DrawingGroup();
        // Transparent padding box (larger than the trace) so SimHub renders the mark
        // smaller and centred in its menu slot instead of stretching it to fill.
        group.Children.Add(new GeometryDrawing(
            Brushes.Transparent, null, new RectangleGeometry(new System.Windows.Rect(-8, -8, 40, 40))));
        group.Children.Add(new GeometryDrawing(null, pen, geometry));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>
    /// Initializes the documented entry point and conditionally loads the adapter.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    public void Init(PluginManager pluginManager)
    {
        PluginManager = pluginManager;
        string simHubDirectory = GetSimHubDirectory();
        try
        {
            _ = File.GetAttributes(Path.Combine(simHubDirectory, UpdateMarkers.SimHub));
            _statusMessage = "TAKT update pending. Close SimHub and reopen TAKT to complete recovery.";
            Log(_statusMessage);
            return;
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _statusMessage = "Unable to verify TAKT update state: " + ex.Message;
            Log(_statusMessage);
            return;
        }
        TryStartAppWithSimHub();
        SimHubCompatibilityResult compatibility = SimHubCompatibilityCheck.Check(simHubDirectory);
        _statusMessage = compatibility.StatusMessage;
        Log(_statusMessage);

        if (!compatibility.IsCompatible)
        {
            return;
        }

        IShakeItAdapter? loadedAdapter = null;
        try
        {
            loadedAdapter = LoadAdapter(simHubDirectory);
            JToken engineSettings = this.ReadCommonSettings("EngineSettings", () => new JObject());
            loadedAdapter.Initialize(pluginManager, engineSettings, Log);
            _adapter = loadedAdapter;
            _statusMessage = compatibility.StatusMessage + " Adapter loaded.";
            Log(_statusMessage);
        }
        catch (Exception ex)
        {
            try
            {
                loadedAdapter?.Shutdown();
            }
            catch (Exception shutdownException)
            {
                Log("Adapter shutdown after load failure also failed: " + shutdownException.Message);
            }

            _statusMessage = "Supported SimHub build, but the ShakeIt adapter could not be loaded: " + ex.Message;
            Log(_statusMessage);
            // The message alone has proven insufficient for field diagnosis; the full
            // stack (with inner exceptions) lands in the same SimHub log users share.
            Log("Adapter load failure detail: " + ex);
        }
    }

    /// <summary>
    /// Forwards the data tick to the adapter through a local ref so the adapter can
    /// never reassign SimHub's caller-owned reference. (GameData is a class — the
    /// object itself is intentionally shared, not copied.)
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <param name="data">The current game data.</param>
    public void DataUpdate(PluginManager pluginManager, ref GameData data)
    {
        IShakeItAdapter? adapter = _adapter;
        if (adapter == null)
        {
            return;
        }

        try
        {
            GameData adapterData = data;
            adapter.OnDataUpdate(pluginManager, ref adapterData);
        }
        catch (Exception ex)
        {
            Log("Adapter data update failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Shuts down the late-loaded adapter without allowing cleanup failures to take
    /// down SimHub.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    public void End(PluginManager pluginManager)
    {
        IShakeItAdapter? adapter = _adapter;
        _adapter = null;

        JToken? engineSettings = null;
        if (adapter != null)
        {
            try
            {
                engineSettings = adapter.GetEngineSettings();
            }
            catch (Exception ex)
            {
                Log("Adapter settings read failed during shutdown: " + ex.Message);
            }
        }

        try
        {
            adapter?.Shutdown();
        }
        catch (Exception ex)
        {
            Log("Adapter shutdown failed: " + ex.Message);
        }

        if (engineSettings != null)
        {
            try
            {
                this.SaveCommonSettings("EngineSettings", engineSettings);
            }
            catch (Exception ex)
            {
                Log("Adapter settings save failed during shutdown: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Creates the settings tab containing the compatibility status and adapter controls.
    /// </summary>
    /// <param name="pluginManager">The active SimHub plugin manager.</param>
    /// <returns>The TAKT settings control.</returns>
    public Control GetWPFSettingsControl(PluginManager pluginManager)
    {
        object? adapterControl = null;
        IShakeItAdapter? adapter = _adapter;
        if (adapter != null)
        {
            try
            {
                adapterControl = adapter.GetSettingsControl();
            }
            catch (Exception ex)
            {
                Log("Adapter settings control failed: " + ex.Message);
            }
        }

        return new PluginSettingsControl(_statusMessage, adapterControl);
    }

    private static IShakeItAdapter LoadAdapter(string simHubDirectory)
    {
        string adapterPath = Path.Combine(simHubDirectory, AdapterAssemblyFileName);
        if (!File.Exists(adapterPath))
        {
            throw new FileNotFoundException("Adapter assembly was not found at '" + adapterPath + "'.", adapterPath);
        }

        var adapterAssembly = Assembly.LoadFrom(adapterPath);
        var adapterType = adapterAssembly.GetType(AdapterTypeName, true, false)!;
        object adapter = Activator.CreateInstance(adapterType)!;
        if (adapter is not IShakeItAdapter shakeItAdapter)
        {
            throw new InvalidOperationException("Adapter type does not implement IShakeItAdapter.");
        }

        return shakeItAdapter;
    }

    /// <summary>
    /// Launches the TAKT desktop app when the user has opted into "Start with SimHub".
    /// The flag and executable path live in the app's own settings file; this reads them
    /// and starts the process if it is not already running. Failures never surface to SimHub.
    /// </summary>
    private static void TryStartAppWithSimHub()
    {
        try
        {
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TAKT",
                "settings.json");
            if (!File.Exists(settingsPath))
            {
                return;
            }

            var settings = JObject.Parse(File.ReadAllText(settingsPath));
            if ((settings.Value<bool?>("StartWithSimHub") ?? false) == false)
            {
                return;
            }

            string? executablePath = settings.Value<string>("AppExecutablePath");
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                Log("Start-with-SimHub is on but the TAKT executable path is missing or invalid.");
                return;
            }

            string processName = Path.GetFileNameWithoutExtension(executablePath);
            if (System.Diagnostics.Process.GetProcessesByName(processName).Length > 0)
            {
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = true,
            });
            Log("Launched TAKT (start-with-SimHub).");
        }
        catch (Exception ex)
        {
            Log("Start-with-SimHub launch failed: " + ex.Message);
        }
    }

    private static string GetSimHubDirectory()
    {
        string? assemblyDirectory = Path.GetDirectoryName(typeof(TaktPlugin).Assembly.Location);
        return string.IsNullOrWhiteSpace(assemblyDirectory) ? AppDomain.CurrentDomain.BaseDirectory : assemblyDirectory;
    }

    private static void Log(string message)
    {
        try
        {
            SimHub.Logging.Current.Info("[TAKT] " + message);
        }
        catch
        {
            // Logging must never cross the SimHub plugin boundary as an exception.
        }
    }
}
