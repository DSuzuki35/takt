using System;
using System.Globalization;
using System.Linq;
using System.Windows;

using TAKT.App.Settings;
using TAKT.App.UI;
using TAKT.App.Updates;
using TAKT.Update;

namespace TAKT.App;

public partial class App : Application
{
    /// <summary>
    /// Command-line switch that makes TAKT report a successful first render and exit.
    /// </summary>
    /// <remarks>
    /// Exists so an automated test can assert the app actually composes a frame at startup.
    /// A window that launches but never renders is invisible to every unit test in the
    /// suite, which is exactly how a fully black window shipped once.
    /// </remarks>
    public const string RenderSelfTestSwitch = "--render-selftest";

    /// <summary>Optional render-self-test selector for one Atlas workspace page.</summary>
    public const string RenderSelfTestPageSwitchPrefix = "--render-selftest-page=";

    /// <summary>Optional isolated render-self-test window width selector.</summary>
    public const string RenderSelfTestWidthSwitchPrefix = "--render-selftest-width=";

    /// <summary>Marker written to standard output when the self-test render succeeds.</summary>
    public const string RenderSelfTestMarker = "TAKT-RENDER-OK";

    private SingleInstanceGate? _instanceGate;

    /// <summary>Gets whether this process was started to self-test its first render.</summary>
    public static bool IsRenderSelfTest { get; private set; }

    /// <summary>Gets the page requested by the render-self-test process.</summary>
    public static AppPage RenderSelfTestPage { get; private set; } = AppPage.Overview;

    /// <summary>Gets the optional width requested by the isolated render test.</summary>
    public static double? RenderSelfTestWidth { get; private set; }

    /// <summary>Gets the gate held by this instance, when it owns the single-instance slot.</summary>
    public SingleInstanceGate? InstanceGate => _instanceGate;

    /// <summary>
    /// Gates startup on the build expiry and on the single-instance claim before the
    /// main window is created.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        foreach (string argument in e.Args)
        {
            if (string.Equals(argument, RenderSelfTestSwitch, StringComparison.OrdinalIgnoreCase))
            {
                IsRenderSelfTest = true;
            }

            if (argument.StartsWith(RenderSelfTestPageSwitchPrefix, StringComparison.OrdinalIgnoreCase)
                && Enum.TryParse(argument[RenderSelfTestPageSwitchPrefix.Length..], ignoreCase: true, out AppPage page))
            {
                RenderSelfTestPage = page;
            }

            if (argument.StartsWith(RenderSelfTestWidthSwitchPrefix, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(
                    argument[RenderSelfTestWidthSwitchPrefix.Length..],
                    NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out double width)
                && width >= 990d)
            {
                RenderSelfTestWidth = width;
            }
        }

        bool pending;
        try
        {
            if (UpdateHost.Busy())
            {
                Shutdown();
                return;
            }
            if (!IsRenderSelfTest)
            {
                WindowsStartup.RemoveLegacyRegistration();
            }

            pending = UpdateHost.Pending(AppContext.BaseDirectory);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not check the TAKT installation. " + ex.Message, "TAKT updates");
            Shutdown();
            return;
        }
        if (!SingleInstanceGate.TryAcquire(new SettingsStore().SettingsPath, out _instanceGate))
        {
            Environment.Exit(0);
            return;
        }

        base.OnStartup(e);
        MainWindow = ChooseStartupWindow<Window>(BuildExpiration.IsExpired, pending,
            e.Args.Contains("--update-only", StringComparer.OrdinalIgnoreCase),
            () => new MainWindow(), () => new UpdateWindow(pending));
        MainWindow.Show();
    }

    internal static T ChooseStartupWindow<T>(bool expired, bool pending, bool updateOnly, Func<T> normal, Func<T> updates)
        => expired || pending || updateOnly ? updates() : normal();

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        _instanceGate?.Dispose();
        _instanceGate = null;
        base.OnExit(e);
    }
}
