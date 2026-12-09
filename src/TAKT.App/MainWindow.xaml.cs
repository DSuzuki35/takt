using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

using TAKT.App.Audio;
using TAKT.App.Diagnostics;
using TAKT.App.Ipc;
using TAKT.App.Settings;
using TAKT.App.UI;

namespace TAKT.App;

/// <summary>
/// Minimal settings, device, channel, and status shell for TAKT.
/// </summary>
public partial class MainWindow : Window, IDisposable
{
    private const uint MonitorDefaultToNearest = 2;

    private readonly DeviceCatalog _deviceCatalog;
    private readonly AudioEngineController _audioEngineController;
    private readonly AppIpcService _ipcService;
    private readonly MainViewModel _viewModel;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _exitRequested;
    private bool _savedForUpdate;
    private int _disposed;

    /// <summary>Creates the shell, loads settings, and starts app-side services.</summary>
    public MainWindow()
    {
        InitializeComponent();
        ApplyMaximizedPadding();
        ExpiryHint.Text = BuildExpiration.ShortHint;

        // Load no longer throws on a damaged file: it recovers from the backup copy and
        // reports what happened through LastLoadNotice, which the view model surfaces.
        SettingsStore settingsStore = new();
        AppSettings settings = settingsStore.Load();
        AppLog.Configure(settingsStore.SettingsPath);

        _deviceCatalog = new DeviceCatalog();

        // Deliberately constructed with no settings, so it opens no streams yet. The
        // controller's constructor applies whatever it is given and starts every engine, and
        // the volume monitor lives inside the view model below — so passing the real settings
        // here would put every device into exclusive mode before anything existed to capture
        // its pre-open level. The first stream open is the one most likely to reset the
        // hardware's volume and the one a user actually watches, so it must not be the one
        // open the hold can never see.
        _audioEngineController = new AudioEngineController(null, _deviceCatalog);
        _ipcService = new AppIpcService(_audioEngineController);
        _viewModel = new MainViewModel(
            _audioEngineController,
            _ipcService,
            _deviceCatalog,
            settingsStore,
            settings,
            Dispatcher,
            GetWindowBoundsForSave);

        // Now that the monitor and the arming subscriptions exist, open for real.
        _audioEngineController.ApplySettings(settings);
        _ipcService.Start();
        DataContext = _viewModel;
        _viewModel.CloseRequested += OnViewModelCloseRequested;
        ApplyWindowPosition(settings.WindowPosition);
        Updates.Initialize(settingsStore, settings, () => { _savedForUpdate = true; ExitFromTray(); }, false,
            available => ExpiryHint.Text = available ? "TAKT update ready · open Settings" : BuildExpiration.ShortHint,
            () => _viewModel.SaveSettings(Left, Top, Width, Height));
        ContentRendered += OnFirstRenderForUpdates;
        if (App.IsRenderSelfTest)
        {
            Width = App.RenderSelfTestWidth ?? MinWidth;
            Height = MinHeight;
            _viewModel.CurrentPage = App.RenderSelfTestPage;
            if (App.RenderSelfTestPage == AppPage.OutputDevices)
            {
                _viewModel.Devices.Insert(
                    0,
                    new DeviceViewModel(
                        new AudioDeviceInfo("render-fixture", "Disabled output preview", 2),
                        isEnabled: false,
                        bufferMilliseconds: RenderEngine.DefaultLatencyMilliseconds,
                        holdFullVolume: false,
                        isDefaultOutput: false,
                        static _ => { },
                        static _ => { },
                        static _ => { }));
            }
            else if (App.RenderSelfTestPage == AppPage.ChannelsAndDynamics)
            {
                for (int channelIndex = 0; channelIndex < 32; channelIndex++)
                {
                    var renderChannel = new ChannelViewModel(
                        new AudioChannelInfo(
                            channelIndex,
                            "render-channel",
                            0,
                            channelIndex,
                            "A." + (channelIndex + 1),
                            channelIndex == 0 ? "Render channel" : "Render channel " + (channelIndex + 1),
                            1f),
                        static (_, _) => { });
                    _viewModel.Channels.Add(renderChannel);
                    if (channelIndex == 0)
                    {
                        _viewModel.SelectedChannel = renderChannel;
                    }
                }
            }
        }

        Loaded += OnLoaded;
        Closing += OnClosing;
        // Skip per-tick UI refresh work while hidden to the tray. The channel render
        // fixture deliberately has no engine backing it, so preserve it until the smoke
        // harness samples the composed Channels page.
        IsVisibleChanged += (_, _) => _viewModel.SetUiVisible(
            IsVisible && !(App.IsRenderSelfTest && App.RenderSelfTestPage == AppPage.ChannelsAndDynamics));
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        // SimHub closed while "Close with SimHub" was on: exit for real (not to the tray).
        _exitRequested = true;
        Close();
    }

    private async void OnFirstRenderForUpdates(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRenderForUpdates;
        await Updates.StartupAsync();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Suspend the background status poll while the window is being moved or resized;
        // its collection rebuilds trigger layout and hitch the drag otherwise.
        var source = PresentationSource.FromVisual(this) as HwndSource;
        source?.AddHook(WndProc);

        SetupTrayIcon();

        if (Application.Current is App app && app.InstanceGate != null)
        {
            // Fires on a thread-pool thread when a second launch stands down and asks us
            // to come forward instead.
            app.InstanceGate.ActivationRequested += OnActivationRequested;
        }

        if (App.IsRenderSelfTest)
        {
            // Armed alongside the start-minimized handler rather than instead of it, so the
            // self-test covers that path too: ContentRendered firing at all is the proof
            // that a frame was composed before the window went to the tray.
            ContentRendered += OnContentRenderedSelfTest;
        }

        if (_viewModel.Settings.StartMinimized)
        {
            // Must NOT hide from here. Loaded fires re-entrantly inside Window.Show(), so
            // hiding at this point aborts the first render pass while the in-flight Show()
            // goes on to re-assert visibility — the window ends up visible, permanently
            // black, and never repaints. ContentRendered is the first moment a complete
            // frame exists, after which Hide()/Show() behave normally.
            ContentRendered += OnContentRenderedStartMinimized;
        }
    }

    private void OnContentRenderedStartMinimized(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRenderedStartMinimized;
        MinimizeToTray();
    }

    /// <summary>
    /// Announces that startup finished, then stays alive so the harness can inspect the
    /// real window state.
    /// </summary>
    /// <remarks>
    /// Exiting here instead would make the check worthless: ContentRendered fires even when
    /// the window never composes a frame, which is precisely the black-window failure. Only
    /// the on-screen window — visible and painted, or properly hidden to the tray — tells
    /// the two apart, so the process waits to be examined and killed.
    /// </remarks>
    private void OnContentRenderedSelfTest(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRenderedSelfTest;
        // ContentRendered proves WPF has composed a visual, but its D3D surface may still
        // be a frame behind the visual tree. Publish the harness marker after the render
        // queue drains so its screenshot is of that composed frame, not a valid-yet-empty
        // title bar surface.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            Console.Out.WriteLine(App.RenderSelfTestMarker + ":" + App.RenderSelfTestPage);
            Console.Out.Flush();

            // Safety net so an abandoned self-test process never outlives its harness.
            var selfTestTimeout = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30),
            };
            selfTestTimeout.Tick += (_, _) =>
            {
                selfTestTimeout.Stop();
                _exitRequested = true;
                Close();
            };
            selfTestTimeout.Start();
        });
    }

    private void OnActivationRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(RestoreFromTray));
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "TAKT",
            Visible = false,
        };

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch
        {
            // No icon is preferable to a crash; the tray entry still works without one.
        }

        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open TAKT", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Exit", null, (_, _) => ExitFromTray());
        _trayIcon.ContextMenuStrip = menu;
    }

    private void MinimizeToTray()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = true;
            if (!_viewModel.Settings.TrayHintShown)
            {
                _trayIcon.ShowBalloonTip(
                    4000,
                    "TAKT is still running",
                    "Closing minimizes TAKT to the tray. Right-click the tray icon to exit.",
                    System.Windows.Forms.ToolTipIcon.Info);
                _viewModel.MarkTrayHintShown();
            }
        }

        Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
        }
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmEnterSizeMove = 0x0231;
        const int WmExitSizeMove = 0x0232;

        switch (msg)
        {
            case WmEnterSizeMove:
                _viewModel.SuspendPolling();
                break;
            case WmExitSizeMove:
                _viewModel.ResumePolling();
                break;
        }

        return IntPtr.Zero;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        SystemCommands.MinimizeWindow(this);
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        SystemCommands.CloseWindow(this);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        ApplyMaximizedPadding();
    }

    private (double Left, double Top, double Width, double Height) GetWindowBoundsForSave()
    {
        if (WindowState != WindowState.Normal && RestoreBounds.Width > 0 && RestoreBounds.Height > 0)
        {
            return (RestoreBounds.Left, RestoreBounds.Top, RestoreBounds.Width, RestoreBounds.Height);
        }

        return (Left, Top, Width, Height);
    }

    private void ApplyMaximizedPadding()
    {
        ShellRoot.Padding = WindowState == WindowState.Maximized
            ? GetMaximizedPadding()
            : new Thickness(0);
    }

    private Thickness GetMaximizedPadding()
    {
        IntPtr windowHandle = new WindowInteropHelper(this).Handle;
        IntPtr monitorHandle = windowHandle == IntPtr.Zero
            ? IntPtr.Zero
            : MonitorFromWindow(windowHandle, MonitorDefaultToNearest);

        if (monitorHandle != IntPtr.Zero)
        {
            MonitorInfo monitorInfo = new()
            {
                Size = Marshal.SizeOf<MonitorInfo>(),
            };

            if (GetMonitorInfo(monitorHandle, ref monitorInfo))
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                return new Thickness(
                    Math.Max(0, (monitorInfo.Work.Left - monitorInfo.Monitor.Left) / dpi.DpiScaleX),
                    Math.Max(0, (monitorInfo.Work.Top - monitorInfo.Monitor.Top) / dpi.DpiScaleY),
                    Math.Max(0, (monitorInfo.Monitor.Right - monitorInfo.Work.Right) / dpi.DpiScaleX),
                    Math.Max(0, (monitorInfo.Monitor.Bottom - monitorInfo.Work.Bottom) / dpi.DpiScaleY));
            }
        }

        Rect workArea = SystemParameters.WorkArea;
        return new Thickness(
            Math.Max(0, workArea.Left),
            Math.Max(0, workArea.Top),
            Math.Max(0, SystemParameters.PrimaryScreenWidth - workArea.Right),
            Math.Max(0, SystemParameters.PrimaryScreenHeight - workArea.Bottom));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    private void ApplyWindowPosition(WindowPosition position)
    {
        if (position.Left.HasValue)
        {
            Left = position.Left.Value;
        }

        if (position.Top.HasValue)
        {
            Top = position.Top.Value;
        }

        if (position.Width.HasValue && position.Width.Value >= MinWidth)
        {
            Width = position.Width.Value;
        }

        if (position.Height.HasValue && position.Height.Value >= MinHeight)
        {
            Height = position.Height.Value;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // Clicking the X (or any close request that isn't an explicit tray "Exit")
        // hides TAKT to the tray instead of shutting it down.
        if (!_exitRequested)
        {
            e.Cancel = true;
            MinimizeToTray();
            return;
        }

        if (!_savedForUpdate)
        {
            _viewModel.SaveSettings(Left, Top, Width, Height);
        }
        Updates.Stop();
        Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _viewModel.CloseRequested -= OnViewModelCloseRequested;
        _viewModel.Dispose();
        _ipcService.Dispose();
        _audioEngineController.Dispose();
        _deviceCatalog.Dispose();
        GC.SuppressFinalize(this);
    }
}
