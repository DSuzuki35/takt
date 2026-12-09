using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;

using TAKT.App.Audio;
using TAKT.App.Diagnostics;
using TAKT.App.Ipc;
using TAKT.App.Latency;
using TAKT.App.Settings;

namespace TAKT.App.UI;

/// <summary>
/// Dispatcher-bound composition view model for the minimal app shell.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>
    /// How long the plugin heartbeat must stay gone (after having connected) before TAKT
    /// re-checks whether SimHub actually closed for "Close with SimHub". Longer than the 1 s
    /// fade timeout so a brief SimHub stall does not immediately probe for a close.
    /// </summary>
    private const long CloseWithSimHubGraceMilliseconds = 3000;

    /// <summary>
    /// SimHub's main process name (no extension), used to distinguish a real SimHub exit from
    /// a temporary freeze: a frozen SimHub stops beating but keeps this process alive.
    /// </summary>
    private const string SimHubProcessName = "SimHubWPF";

    private readonly AudioEngineController _audioEngineController;
    private readonly AppIpcService _ipcService;
    private readonly DeviceCatalog _deviceCatalog;
    private readonly SettingsStore _settingsStore;
    private readonly Func<(double Left, double Top, double Width, double Height)> _windowBoundsProvider;
    private readonly LatencyBenchmark _latencyBenchmark;
    private readonly EndpointVolumeMonitor _endpointVolumeMonitor;
    private readonly DispatcherTimer _pollTimer;
    private readonly Dispatcher _dispatcher;
    private int _disposed;
    private int _deviceRefreshQueued;
    private bool _uiVisible = true;
    private bool _anyDeviceHasSystemVolume;
    private bool _anyDeviceCanHoldFullVolume;
    private bool _pluginHasConnected;
    private long _pluginLostAtTick;
    private string _pluginConnectionText = "Plugin disconnected";
    private string _saveStatusText = string.Empty;
    private string _snapshotAgeText = "Snapshot: none";
    private string _settingsNotice = string.Empty;
    private string _deviceNotice = string.Empty;
    private string _holdNotice = string.Empty;
    private readonly FullVolumeGuard _fullVolumeGuard = new();
    private readonly FullVolumeArming _fullVolumeArming = new();
    private readonly VolumeChangeJournal _volumeChangeJournal = new();
    private readonly List<VolumeChangeRecord> _volumeChangeBuffer = new();
    private readonly Dictionary<string, long> _lastWriteTick = new(StringComparer.Ordinal);
    private readonly Func<float[], bool> _selectedPreDynamicsScopeSource;
    private readonly Func<float[], bool> _selectedOutputScopeSource;
    private AppPage _currentPage = AppPage.Overview;
    private ChannelViewModel? _selectedChannel;

    /// <summary>
    /// Smallest level change worth a log line, matching the tolerance the device rows already
    /// use to decide a reading has visibly moved.
    /// </summary>
    private const float VisibleVolumeChange = 0.005f;

    /// <summary>
    /// Creates the app view model and starts its 4 Hz dispatcher poll.
    /// </summary>
    public MainViewModel(
        AudioEngineController audioEngineController,
        AppIpcService ipcService,
        DeviceCatalog deviceCatalog,
        SettingsStore settingsStore,
        AppSettings settings,
        Dispatcher dispatcher,
        Func<(double Left, double Top, double Width, double Height)> windowBoundsProvider)
    {
        ArgumentNullException.ThrowIfNull(audioEngineController);
        ArgumentNullException.ThrowIfNull(ipcService);
        ArgumentNullException.ThrowIfNull(deviceCatalog);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(windowBoundsProvider);

        _audioEngineController = audioEngineController;
        _ipcService = ipcService;
        _deviceCatalog = deviceCatalog;
        _settingsStore = settingsStore;
        _windowBoundsProvider = windowBoundsProvider;
        _dispatcher = dispatcher;
        // Endpoint notifications arrive on COM threads in bursts; coalesce them into one
        // dispatcher-side device refresh.
        _deviceCatalog.DevicesChanged += OnCatalogDevicesChanged;

        // Applied before the first enumeration so a user who left ASIO on sees their driver
        // in the very first device list rather than after a refresh.
        _deviceCatalog.IncludeAsioDevices = settings.EnableAsio;
        Settings = settings;
        Devices = new ObservableCollection<DeviceViewModel>();
        Channels = new ObservableCollection<ChannelViewModel>();
        EngineStatuses = new ObservableCollection<AudioEngineStatus>();
        RefreshDevicesCommand = new RelayCommand(_ => RefreshDevices());
        SaveCommand = new RelayCommand(_ => Save());
        NavigateOverviewCommand = new RelayCommand(_ => CurrentPage = AppPage.Overview);
        NavigateOutputDevicesCommand = new RelayCommand(_ => CurrentPage = AppPage.OutputDevices);
        NavigateChannelsAndDynamicsCommand = new RelayCommand(_ => CurrentPage = AppPage.ChannelsAndDynamics);
        NavigateDiagnosticsCommand = new RelayCommand(_ => CurrentPage = AppPage.Diagnostics);
        NavigateSettingsCommand = new RelayCommand(_ => CurrentPage = AppPage.Settings);
        ResetRecommendedDynamicsCommand = new RelayCommand(_ => ResetRecommendedDynamics());
        OpenLogFolderCommand = new RelayCommand(_ => OpenLogFolder());
        _selectedPreDynamicsScopeSource = TryCopySelectedPreDynamicsScope;
        _selectedOutputScopeSource = TryCopySelectedOutputScope;
        _endpointVolumeMonitor = new EndpointVolumeMonitor(_volumeChangeJournal);

        // Subscribed before any engine can start. MainWindow defers the first ApplySettings
        // until this constructor has run for exactly this reason: an engine opened earlier
        // would have no monitor to snapshot from and no window to arm.
        _audioEngineController.EngineStarting += OnEngineStarting;
        _audioEngineController.EngineStarted += OnEngineStarted;
        BuildDeviceViewModels();
        _latencyBenchmark = new LatencyBenchmark(_audioEngineController, dispatcher);
        Latency = new LatencyViewModel(_latencyBenchmark, _audioEngineController, _deviceCatalog);

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _pollTimer.Tick += OnPollTimerTick;
        Refresh();
        UpdateScopeCaptureDemand();
        _pollTimer.Start();
    }

    /// <summary>Raised when a bindable property changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Raised on the dispatcher thread when TAKT should exit because SimHub closed while
    /// "Close with SimHub" was enabled. The window turns this into a real (non-tray) exit.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>Gets the mutable settings model saved on close.</summary>
    public AppSettings Settings { get; }

    /// <summary>Gets the endpoint rows.</summary>
    public ObservableCollection<DeviceViewModel> Devices { get; }

    /// <summary>Gets the flattened channel rows.</summary>
    public ObservableCollection<ChannelViewModel> Channels { get; }

    /// <summary>Gets the current per-engine status rows.</summary>
    public ObservableCollection<AudioEngineStatus> EngineStatuses { get; }

    /// <summary>Gets the TAKT path latency benchmark panel state.</summary>
    public LatencyViewModel Latency { get; }

    /// <summary>Command that re-enumerates render endpoints (e.g. after plugging in an interface).</summary>
    public ICommand RefreshDevicesCommand { get; }

    /// <summary>Command that persists the current settings and window bounds.</summary>
    public ICommand SaveCommand { get; }

    public ICommand NavigateOverviewCommand { get; }
    public ICommand NavigateOutputDevicesCommand { get; }
    public ICommand NavigateChannelsAndDynamicsCommand { get; }
    public ICommand NavigateDiagnosticsCommand { get; }
    public ICommand NavigateSettingsCommand { get; }
    public ICommand ResetRecommendedDynamicsCommand { get; }
    public ICommand OpenLogFolderCommand { get; }

    /// <summary>Gets or sets the visible content page without changing audio lifecycle.</summary>
    public AppPage CurrentPage
    {
        get => _currentPage;
        set
        {
            if (_currentPage == value)
            {
                return;
            }

            _currentPage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOverviewPage));
            OnPropertyChanged(nameof(IsOutputDevicesPage));
            OnPropertyChanged(nameof(IsChannelsAndDynamicsPage));
            OnPropertyChanged(nameof(IsDiagnosticsPage));
            OnPropertyChanged(nameof(IsSettingsPage));
            UpdateScopeCaptureDemand();
        }
    }

    public bool IsOverviewPage => CurrentPage == AppPage.Overview;
    public bool IsOutputDevicesPage => CurrentPage == AppPage.OutputDevices;
    public bool IsChannelsAndDynamicsPage => CurrentPage == AppPage.ChannelsAndDynamics;
    public bool IsDiagnosticsPage => CurrentPage == AppPage.Diagnostics;
    public bool IsSettingsPage => CurrentPage == AppPage.Settings;

    /// <summary>Gets or sets the physical channel inspected by the dynamics workspace.</summary>
    public ChannelViewModel? SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            if (ReferenceEquals(_selectedChannel, value))
            {
                return;
            }

            if (_selectedChannel != null)
            {
                _selectedChannel.PropertyChanged -= OnSelectedChannelPropertyChanged;
            }

            _selectedChannel = value;
            if (_selectedChannel != null)
            {
                _selectedChannel.PropertyChanged += OnSelectedChannelPropertyChanged;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedChannel));
            OnPropertyChanged(nameof(SelectedPreDynamicsScopeSource));
            OnPropertyChanged(nameof(SelectedOutputScopeSource));
        }
    }

    public bool HasSelectedChannel => SelectedChannel != null;
    public Func<float[], bool> SelectedPreDynamicsScopeSource => _selectedPreDynamicsScopeSource;
    public Func<float[], bool> SelectedOutputScopeSource => _selectedOutputScopeSource;

    public double MixHeadroomDecibels
    {
        get => Settings.MixHeadroomDecibels;
        set
        {
            float sanitized = MixDynamics.SanitizeHeadroomDecibels((float)value);
            if (Math.Abs(Settings.MixHeadroomDecibels - sanitized) < 1e-6f)
            {
                return;
            }

            _audioEngineController.UpdateMixHeadroomDecibels(sanitized);
            Settings.MixHeadroomDecibels = sanitized;
            OnPropertyChanged();
        }
    }

    public double LimiterKneePercent
    {
        get => Settings.LimiterKneePercent;
        set
        {
            float sanitized = MixDynamics.SanitizeLimiterKneePercent((float)value);
            if (Math.Abs(Settings.LimiterKneePercent - sanitized) < 1e-6f)
            {
                return;
            }

            _audioEngineController.UpdateLimiterKneePercent(sanitized);
            Settings.LimiterKneePercent = sanitized;
            OnPropertyChanged();
        }
    }

    /// <summary>Gets the compact plugin connection status.</summary>
    public string PluginConnectionText => _pluginConnectionText;

    /// <summary>Gets the result of the most recent explicit save attempt.</summary>
    public string SaveStatusText => _saveStatusText;

    /// <summary>Gets whether an explicit save attempt has a status to announce.</summary>
    public bool HasSaveStatus => _saveStatusText.Length > 0;

    /// <summary>Gets the latest snapshot age status.</summary>
    public string SnapshotAgeText => _snapshotAgeText;

    /// <summary>Gets the number of catalogued endpoints actually enabled in current settings.</summary>
    public int ConfiguredOutputCount => OutputStatusSummary.CountConfigured(Devices.Select(device => device.Device), Settings.EnabledDeviceIds);

    /// <summary>Gets the compact configured-output and physical-route count for the title bar.</summary>
    public string OutputTopologySummary => OutputStatusSummary.DeviceAndChannelSummary(ConfiguredOutputCount, Channels.Count);

    /// <summary>Gets the backend mix represented by configured engine statuses.</summary>
    public string EngineBackendSummary => OutputStatusSummary.BackendSummary(EngineStatuses);

    /// <summary>Gets actual driver buffer timing rather than the requested setting.</summary>
    public string ActualBufferSummary => OutputStatusSummary.ActualBufferSummary(EngineStatuses);

    /// <summary>Gets whether any configured output is genuinely rendering.</summary>
    public bool IsAnyEngineRunning => EngineStatuses.Any(status => status.State == AudioEngineState.Running);

    /// <summary>Gets whether the plugin currently has a live heartbeat.</summary>
    public bool IsPluginConnected => _ipcService.IsPluginConnected;

    /// <summary>
    /// Gets the settings-recovery and device-reconciliation notice, or an empty string.
    /// </summary>
    public string SettingsNotice => _settingsNotice;

    /// <summary>Gets whether a settings notice is worth showing.</summary>
    public bool HasSettingsNotice => _settingsNotice.Length > 0;

    /// <summary>
    /// Merges the settings-load notice with the latest device reconciliation notice.
    /// </summary>
    /// <param name="deviceNotice">The reconciliation notice, or <see langword="null"/>.</param>
    private void UpdateSettingsNotice(string? deviceNotice)
    {
        _deviceNotice = deviceNotice ?? string.Empty;
        RebuildSettingsNotice();
    }

    /// <summary>
    /// Recombines every notice source into the single line the status panel shows.
    /// </summary>
    private void RebuildSettingsNotice()
    {
        string loadNotice = _settingsStore.LastLoadNotice ?? string.Empty;
        string combined = string.Join(
            "  ",
            new[] { loadNotice, _deviceNotice, _holdNotice }.Where(part => part.Length > 0));

        if (string.Equals(_settingsNotice, combined, StringComparison.Ordinal))
        {
            return;
        }

        _settingsNotice = combined;
        OnPropertyChanged(nameof(SettingsNotice));
        OnPropertyChanged(nameof(HasSettingsNotice));
    }

    /// <summary>Gets or sets whether the TAKT SimHub plugin launches TAKT on SimHub start.</summary>
    public bool StartWithSimHub
    {
        get => Settings.StartWithSimHub;
        set
        {
            if (Settings.StartWithSimHub == value)
            {
                return;
            }

            Settings.StartWithSimHub = value;
            // Record where the plugin can find this executable, then persist immediately so
            // the plugin sees the flag on its next SimHub start.
            Settings.AppExecutablePath = Environment.ProcessPath;
            try
            {
                _settingsStore.Save(Settings);
            }
            catch
            {
                // A failed persist just means the toggle won't survive restart; not fatal.
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Gets or sets whether TAKT exits automatically when SimHub closes.</summary>
    public bool CloseWithSimHub
    {
        get => Settings.CloseWithSimHub;
        set
        {
            if (Settings.CloseWithSimHub == value)
            {
                return;
            }

            Settings.CloseWithSimHub = value;
            try
            {
                _settingsStore.Save(Settings);
            }
            catch
            {
                // A failed persist just means the toggle won't survive restart; not fatal.
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Gets the width of the Windows-volume column: full when a meter is drawn, narrower when
    /// only the hold toggle is offered, and collapsed when no endpoint reports a volume.
    /// </summary>
    /// <remarks>
    /// A GridLength rather than a visibility because the header and the item rows are
    /// separate grids sharing one column layout: hiding the cell contents alone would
    /// leave a dead gutter down the whole list. The choice itself lives in
    /// <see cref="VolumeColumnLayout" /> so it can be tested without a window.
    /// </remarks>
    public System.Windows.GridLength SystemVolumeColumnWidth =>
        new(VolumeColumnLayout.ResolveWidth(_anyDeviceHasSystemVolume, _anyDeviceCanHoldFullVolume));

    /// <summary>
    /// Gets whether the WIN VOLUME column has anything in it — a meter, a hold toggle, or both.
    /// </summary>
    /// <remarks>
    /// Tracks the column's own visibility rather than the meter's: the header must appear
    /// whenever the column does, including on machines where every endpoint shows only the
    /// hold toggle — and, since v0.7.0 withheld the hold from the Windows default output,
    /// on machines where the only endpoint reporting a volume is that default and the column
    /// therefore carries a meter with no toggle beside it.
    /// </remarks>
    public bool AnyDeviceHasSystemVolume => _anyDeviceHasSystemVolume || _anyDeviceCanHoldFullVolume;

    /// <summary>
    /// Gets or sets whether installed ASIO drivers are offered alongside Windows endpoints.
    /// </summary>
    /// <remarks>
    /// Toggling re-enumerates through the catalog's own change notification, so the device
    /// rows and engine reconciliation pick it up by the same path as a hotplug. Enabled
    /// devices are untouched: an ASIO driver appears as an extra row, ticked by nobody.
    /// </remarks>
    public bool EnableAsio
    {
        get => Settings.EnableAsio;
        set
        {
            if (Settings.EnableAsio == value)
            {
                return;
            }

            Settings.EnableAsio = value;
            _deviceCatalog.IncludeAsioDevices = value;
            try
            {
                _settingsStore.Save(Settings);
            }
            catch
            {
                // A failed persist just means the toggle won't survive restart; not fatal.
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Gets or sets whether TAKT starts hidden in the notification area.</summary>
    public bool StartMinimized
    {
        get => Settings.StartMinimized;
        set
        {
            if (Settings.StartMinimized == value)
            {
                return;
            }

            Settings.StartMinimized = value;
            try
            {
                _settingsStore.Save(Settings);
            }
            catch
            {
                // A failed persist just means the toggle won't survive restart; not fatal.
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Records that the minimize-to-tray hint has been shown and persists it.</summary>
    public void MarkTrayHintShown()
    {
        if (Settings.TrayHintShown)
        {
            return;
        }

        Settings.TrayHintShown = true;
        try
        {
            _settingsStore.Save(Settings);
        }
        catch
        {
            // Non-fatal: the hint may show again next run if this fails to persist.
        }
    }

    /// <summary>
    /// Saves settings and the current window bounds.
    /// </summary>
    public void SaveSettings(double left, double top, double width, double height)
    {
        Settings.WindowPosition.Left = left;
        Settings.WindowPosition.Top = top;
        Settings.WindowPosition.Width = width;
        Settings.WindowPosition.Height = height;
        _settingsStore.Save(Settings);
    }

    /// <summary>
    /// Refreshes the dispatcher-bound status and activity rows.
    /// </summary>
    public void Refresh()
    {
        AudioEngineStatus[] statuses = _audioEngineController.GetStatuses();
        if (EngineStatuses.Count != statuses.Length)
        {
            EngineStatuses.Clear();
            foreach (AudioEngineStatus status in statuses)
            {
                EngineStatuses.Add(status);
            }
        }
        else
        {
            // Replace only changed rows; churning the whole collection every 250 ms forces
            // WPF to tear down and rebuild the bound visuals even when nothing changed.
            for (int index = 0; index < statuses.Length; index++)
            {
                if (!StatusEquals(EngineStatuses[index], statuses[index]))
                {
                    EngineStatuses[index] = statuses[index];
                }
            }
        }

        bool anyMeter = false;
        bool anyHold = false;
        foreach (DeviceViewModel device in Devices)
        {
            device.Refresh(FindStatus(statuses, device.Id), _endpointVolumeMonitor.GetState(device.Id));
            anyMeter |= device.HasSystemVolume;

            // The column carries the hold toggle as well as the meter, so it is needed
            // wherever Windows reports a volume at all — not only where the meter shows.
            anyHold |= device.CanHoldFullVolume;
        }

        if (_anyDeviceHasSystemVolume != anyMeter || _anyDeviceCanHoldFullVolume != anyHold)
        {
            _anyDeviceHasSystemVolume = anyMeter;
            _anyDeviceCanHoldFullVolume = anyHold;
            OnPropertyChanged(nameof(AnyDeviceHasSystemVolume));
            OnPropertyChanged(nameof(SystemVolumeColumnWidth));
        }

        Latency.RefreshTargetDevices();
        RefreshChannels();
        OnPropertyChanged(nameof(ConfiguredOutputCount));
        OnPropertyChanged(nameof(OutputTopologySummary));
        OnPropertyChanged(nameof(EngineBackendSummary));
        OnPropertyChanged(nameof(ActualBufferSummary));
        OnPropertyChanged(nameof(IsAnyEngineRunning));

        string nextConnectionText = _ipcService.IsPluginConnected ? "Plugin connected" : "Plugin disconnected";
        if (!string.Equals(_pluginConnectionText, nextConnectionText, StringComparison.Ordinal))
        {
            _pluginConnectionText = nextConnectionText;
            OnPropertyChanged(nameof(PluginConnectionText));
            OnPropertyChanged(nameof(IsPluginConnected));
        }

        double? age = _ipcService.SnapshotAgeMilliseconds;
        string nextSnapshotAgeText = age.HasValue
            ? $"Snapshot: {age.Value:0} ms ago"
            : "Snapshot: none";
        if (!string.Equals(_snapshotAgeText, nextSnapshotAgeText, StringComparison.Ordinal))
        {
            _snapshotAgeText = nextSnapshotAgeText;
            OnPropertyChanged(nameof(SnapshotAgeText));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _deviceCatalog.DevicesChanged -= OnCatalogDevicesChanged;
        _audioEngineController.EngineStarting -= OnEngineStarting;
        _audioEngineController.EngineStarted -= OnEngineStarted;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTimerTick;
        Latency.Dispose();
        _latencyBenchmark.Dispose();
        _endpointVolumeMonitor.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Re-enumerates render endpoints and rebuilds the device rows, preserving enabled
    /// state and buffer sizes from settings. Use after an interface is plugged in or removed.
    /// </summary>
    public void RefreshDevices()
    {
        // Force a real re-enumeration; the catalog otherwise serves its cached snapshot.
        _deviceCatalog.Refresh();
        Devices.Clear();
        BuildDeviceViewModels();

        // Reconcile live engines with the new device topology: an enabled device that
        // appeared, vanished, or changed channel count needs its engine (re)created.
        // ApplySettings restarts every engine, so skip it for cosmetic changes such as
        // a renamed endpoint — running audio must not glitch for those.
        if (_audioEngineController.PlanFor(Settings).HasChanges)
        {
            _audioEngineController.ApplySettings(Settings);
        }

        Latency.RefreshVariantBDevices();
        Refresh();
    }

    private void BuildDeviceViewModels()
    {
        IReadOnlyList<AudioDeviceInfo> devices;
        try
        {
            devices = _deviceCatalog.GetRenderDevices();
        }
        catch
        {
            devices = Array.Empty<AudioDeviceInfo>();
        }

        // Re-attach settings whose endpoint ID changed before reading enabled state from
        // them, otherwise a device that merely got a new ID reads as disabled.
        DeviceReconciliationResult reconciliation = DeviceIdentityReconciler.Reconcile(Settings, devices);
        if (reconciliation.Rematched.Count > 0)
        {
            try
            {
                _settingsStore.Save(Settings);
            }
            catch
            {
                // The migration still applies to this session; it just re-runs next start.
            }
        }

        UpdateSettingsNotice(reconciliation.BuildNotice());

        // Subscribe to the Windows volume of exactly the endpoints now on screen; the
        // monitor drops subscriptions for endpoints that disappeared.
        _endpointVolumeMonitor.Sync(devices);

        // Same scope for the hold's give-up history: unplugging and reconnecting is how a
        // user clears a misbehaving device, so an endpoint that leaves must not come back
        // still abandoned (or one correction away from it).
        var presentIds = devices.Select(device => device.Id).ToList();
        _fullVolumeGuard.RetainOnly(presentIds);
        _fullVolumeArming.RetainOnly(presentIds);

        string? defaultDeviceId = _deviceCatalog.GetDefaultRenderDeviceId();
        foreach (AudioDeviceInfo device in devices)
        {
            bool isEnabled = Settings.EnabledDeviceIds.Contains(device.Id, StringComparer.Ordinal);
            int buffer = Settings.BufferSizes.TryGetValue(device.Id, out int configuredBuffer)
                ? configuredBuffer
                : RenderEngine.DefaultLatencyMilliseconds;
            Devices.Add(new DeviceViewModel(
                device,
                isEnabled,
                buffer,
                Settings.FullVolumeDeviceIds.Contains(device.Id, StringComparer.Ordinal),
                string.Equals(device.Id, defaultDeviceId, StringComparison.Ordinal),
                OnDeviceSettingsChanged,
                OnFullVolumeChanged,
                OnTestToneRequested));
        }
    }

    private void RefreshChannels()
    {
        IReadOnlyList<AudioChannelInfo> pool = _audioEngineController.ChannelPool;
        bool structureChanged = Channels.Count != pool.Count;
        if (!structureChanged)
        {
            for (int index = 0; index < pool.Count; index++)
            {
                AudioChannelInfo channel = pool[index];
                ChannelViewModel current = Channels[index];
                if (!string.Equals(current.DeviceId, channel.DeviceId, StringComparison.Ordinal)
                    || current.LocalChannelIndex != channel.LocalChannelIndex)
                {
                    structureChanged = true;
                    break;
                }
            }
        }

        if (structureChanged)
        {
            Channels.Clear();
            for (int index = 0; index < pool.Count; index++)
            {
                Channels.Add(new ChannelViewModel(
                    pool[index],
                    OnChannelDisplayNameChanged,
                    _audioEngineController.TryCopyChannelScope,
                    OnChannelTestRequested,
                    OnChannelGainChanged,
                    _audioEngineController.TryCopyPreDynamicsChannelScope));
            }
        }
        else
        {
            for (int index = 0; index < pool.Count; index++)
            {
                Channels[index].RefreshDisplayName(pool[index].DisplayName);
                Channels[index].RefreshGain(pool[index].Gain);
            }
        }

        for (int index = 0; index < pool.Count; index++)
        {
            AudioChannelInfo channel = pool[index];
            bool hasEngine = _audioEngineController.TryGetEngine(channel.DeviceId, out RenderEngine? engine)
                && engine != null;
            Channels[index].RefreshEngineState(hasEngine ? engine!.State : AudioEngineState.Disabled);
            bool active = hasEngine && engine!.IsChannelActive(channel.LocalChannelIndex);
            Channels[index].RefreshVoiceActive(active);
        }

        ChannelViewModel? previouslySelectedChannel = SelectedChannel;
        if (previouslySelectedChannel != null)
        {
            SelectedChannel = Channels.FirstOrDefault(channel =>
                string.Equals(channel.DeviceId, previouslySelectedChannel.DeviceId, StringComparison.Ordinal)
                && channel.LocalChannelIndex == previouslySelectedChannel.LocalChannelIndex);
        }
        else if (Channels.Count > 0)
        {
            SelectedChannel = Channels[0];
        }
    }

    private void OnDeviceSettingsChanged(DeviceViewModel device)
    {
        _latencyBenchmark.Cancel();
        if (device.IsEnabled)
        {
            if (!Settings.EnabledDeviceIds.Contains(device.Id, StringComparer.Ordinal))
            {
                Settings.EnabledDeviceIds.Add(device.Id);
            }
        }
        else
        {
            Settings.EnabledDeviceIds.RemoveAll(id => string.Equals(id, device.Id, StringComparison.Ordinal));
        }

        Settings.BufferSizes[device.Id] = device.BufferMilliseconds;
        _audioEngineController.ApplySettings(Settings);
        Refresh();
    }

    /// <summary>
    /// Persists the per-device full-volume choice and applies it immediately.
    /// </summary>
    /// <remarks>
    /// Deliberately not routed through <see cref="OnDeviceSettingsChanged" />: that restarts
    /// every engine, and a Windows-volume toggle has no business dropping the exclusive
    /// streams — the user would hear the haptics cut out for the buffer's worth of time.
    /// </remarks>
    /// <param name="device">The device row whose toggle changed.</param>
    private void OnFullVolumeChanged(DeviceViewModel device)
    {
        if (device.HoldFullVolume)
        {
            if (!Settings.FullVolumeDeviceIds.Contains(device.Id, StringComparer.Ordinal))
            {
                Settings.FullVolumeDeviceIds.Add(device.Id);
            }
        }
        else
        {
            Settings.FullVolumeDeviceIds.RemoveAll(id => string.Equals(id, device.Id, StringComparison.Ordinal));
        }

        // Re-ticking is the user asking TAKT to try again on an endpoint it gave up on.
        _fullVolumeGuard.Forget(device.Id);

        // Acts immediately only when the box is ticked inside a correction window — within a
        // couple of seconds of TAKT taking the device. Ticking it at any other time
        // deliberately does nothing visible: the hold arms on the next stream open rather
        // than reaching for a level whose current position TAKT had no part in setting.
        EnforceFullVolume(device);
    }

    /// <summary>
    /// Drives every opted-in endpoint back to 100% when it has drifted below.
    /// </summary>
    /// <remarks>
    /// Runs on the operational poll path, deliberately **not** inside <see cref="Refresh" />:
    /// the UI refresh is skipped while the window sits in the tray, which is precisely when
    /// someone is racing and a hardware reset would otherwise go uncorrected until they
    /// happened to reopen the window.
    /// </remarks>
    private void EnforceFullVolume()
    {
        List<string>? abandoned = null;
        foreach (DeviceViewModel device in Devices)
        {
            EnforceFullVolume(device);
            if (device.ShouldHoldFullVolume && device.IsEnabled && _fullVolumeGuard.HasGivenUp(device.Id))
            {
                (abandoned ??= new List<string>()).Add(device.Name);
            }
        }

        // Deliberately neutral about the cause: the guard bounds attempts, and an attempt can
        // fail because something keeps changing the level back or because the driver refused
        // the write outright. Naming the first would be a guess, and a wrong one reads as a
        // diagnosis the user will act on.
        string notice = abandoned == null
            ? string.Empty
            : "TAKT could not keep the Windows volume at 100% on " + string.Join(", ", abandoned)
                + " — it keeps changing back, or the device refuses the change. Untick and re-tick \"hold 100%\" to try again.";

        if (!string.Equals(_holdNotice, notice, StringComparison.Ordinal))
        {
            _holdNotice = notice;
            RebuildSettingsNotice();
        }
    }

    /// <summary>
    /// Drives one endpoint back to 100% when it is enabled, opted in, and has drifted below.
    /// </summary>
    /// <param name="device">The device row to enforce.</param>
    private void EnforceFullVolume(DeviceViewModel device)
    {
        // Read the monitor rather than the row: the row's copy of the volume is only updated
        // by the UI refresh, so a tray-hidden window would hold a stale 100% and never notice
        // the drop this exists to correct.
        EndpointVolumeState? state = _endpointVolumeMonitor.GetState(device.Id);
        long now = Environment.TickCount64;
        bool isArmed = _fullVolumeArming.IsArmed(device.Id, now);
        float? preOpen = _fullVolumeArming.GetPreOpenLevel(device.Id);

        // ShouldHoldFullVolume, not HoldFullVolume: a persisted opt-in on an endpoint that has
        // since become the Windows default has no checkbox left to untick it with, and must
        // not go on quietly pinning the system volume.
        bool needsCorrection = FullVolumePolicy.ShouldEnforce(
            device.ShouldHoldFullVolume,
            device.IsEnabled,
            state,
            isArmed,
            preOpen);

        if (!needsCorrection)
        {
            // Only a settled tick outside a window clears the run. A full-scale reading inside
            // one proves nothing: it is exactly the state a re-asserting driver starts from.
            if (!isArmed)
            {
                _fullVolumeGuard.RecordSettled(device.Id);
            }

            return;
        }

        if (!_fullVolumeGuard.CanWrite(device.Id))
        {
            return;
        }

        VolumeWriteOutcome outcome = _endpointVolumeMonitor.SetFullVolume(device.Id);
        _fullVolumeGuard.RecordAttempt(device.Id);
        _lastWriteTick[device.Id] = now;

        AppLog.Write(
            $"volume write: {device.Name} {Describe(state?.Scalar)} -> "
            + $"{Describe(_endpointVolumeMonitor.GetState(device.Id)?.Scalar)} ({outcome}), "
            + $"pre-open={Describe(preOpen)}, armed={_fullVolumeArming.MillisecondsSinceArmed(device.Id, now)}ms");
    }

    private static string Describe(float? scalar) =>
        scalar is { } value ? (value * 100f).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "none";

    /// <summary>
    /// Captures an endpoint's level before its exclusive stream opens.
    /// </summary>
    /// <remarks>
    /// Runs synchronously inside the controller's start loop, before the open, which is the
    /// only moment the pre-open level still exists to be read.
    /// </remarks>
    private void OnEngineStarting(object? sender, EngineLifecycleEventArgs e)
    {
        float? preOpen = _endpointVolumeMonitor.GetState(e.DeviceId)?.Scalar;
        _fullVolumeArming.RecordPreOpenLevel(e.DeviceId, preOpen);
        AppLog.Write($"engine starting: {e.DeviceId} pre-open volume={Describe(preOpen)}");
    }

    /// <summary>
    /// Opens the correction window for an endpoint whose stream has just opened.
    /// </summary>
    private void OnEngineStarted(object? sender, EngineLifecycleEventArgs e)
    {
        long now = Environment.TickCount64;
        _fullVolumeArming.Arm(e.DeviceId, now);

        // A fresh stream open is a fresh cause and deserves its own budget of attempts rather
        // than inheriting the last window's — including when the last one ended in a give-up.
        _fullVolumeGuard.Forget(e.DeviceId);
        AppLog.Write(
            $"engine started: {e.DeviceId} first reading={Describe(_endpointVolumeMonitor.GetState(e.DeviceId)?.Scalar)}");
    }

    /// <summary>
    /// Writes out every volume change observed since the last tick, with the context that
    /// makes it attributable.
    /// </summary>
    /// <remarks>
    /// The whole point of the log: separating "the device re-asserted its own level", "something
    /// fought our write", and "the user moved the slider" is impossible from a level alone, and
    /// impossible in the callback that observes it — which may not touch a file.
    /// </remarks>
    private void DrainVolumeChanges()
    {
        _volumeChangeBuffer.Clear();
        if (_volumeChangeJournal.Drain(_volumeChangeBuffer) == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        foreach (VolumeChangeRecord record in _volumeChangeBuffer)
        {
            // A slider drag emits a notification per pixel; only log what the UI would treat
            // as a visible move, so a deliberate adjustment costs a few lines and not hundreds.
            if (record.PreviousScalar is { } previous
                && Math.Abs(previous - record.Scalar) < VisibleVolumeChange)
            {
                continue;
            }

            bool running = _audioEngineController.TryGetEngine(record.DeviceId, out RenderEngine? engine)
                && engine?.State == AudioEngineState.Running;
            long? sinceArmed = _fullVolumeArming.MillisecondsSinceArmed(record.DeviceId, now);
            long? sinceWrite = _lastWriteTick.TryGetValue(record.DeviceId, out long writtenAt)
                ? now - writtenAt
                : null;

            AppLog.Write(
                $"volume changed: {record.DeviceId} {Describe(record.PreviousScalar)} -> {Describe(record.Scalar)}"
                + $"{(record.IsMuted ? " (muted)" : string.Empty)}, engine={(running ? "running" : "stopped")}, "
                + $"armed={(sinceArmed is { } armed ? armed + "ms ago" : "never")}, "
                + $"ourWrite={(sinceWrite is { } wrote ? wrote + "ms ago" : "never")}, "
                + $"pre-open={Describe(_fullVolumeArming.GetPreOpenLevel(record.DeviceId))}");
        }
    }

    private void OnChannelDisplayNameChanged(ChannelViewModel channel, string displayName)
    {
        string key = AudioEngineController.GetChannelKey(channel.DeviceId, channel.LocalChannelIndex);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            Settings.ChannelDisplayNames.Remove(key);
        }
        else
        {
            Settings.ChannelDisplayNames[key] = displayName;
        }

        _audioEngineController.UpdateChannelDisplayName(channel.DeviceId, channel.LocalChannelIndex, displayName);
    }

    private void OnChannelGainChanged(ChannelViewModel channel, float gain)
    {
        string key = AudioEngineController.GetChannelKey(channel.DeviceId, channel.LocalChannelIndex);

        // Unity is the default, so drop the entry rather than persist a redundant 1.0.
        if (Math.Abs(gain - 1f) < 1e-4f)
        {
            Settings.ChannelGains.Remove(key);
        }
        else
        {
            Settings.ChannelGains[key] = gain;
        }

        _audioEngineController.UpdateChannelGain(channel.DeviceId, channel.LocalChannelIndex, gain);
    }

    private void OnSelectedChannelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChannelViewModel.Gain))
        {
            OnPropertyChanged(nameof(SelectedChannel));
        }
    }

    private void ResetRecommendedDynamics()
    {
        _audioEngineController.ResetMixDynamicsRecommended();
        Settings.MixHeadroomDecibels = MixDynamics.DefaultHeadroomDecibels;
        Settings.LimiterKneePercent = MixDynamics.DefaultLimiterKneePercent;
        OnPropertyChanged(nameof(MixHeadroomDecibels));
        OnPropertyChanged(nameof(LimiterKneePercent));
    }

    private void OpenLogFolder()
    {
        string? directory = AppLog.DirectoryPath;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(directory)
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            _saveStatusText = "Could not open log folder";
            OnPropertyChanged(nameof(HasSaveStatus));
            OnPropertyChanged(nameof(SaveStatusText));
        }
    }

    private bool TryCopySelectedPreDynamicsScope(float[] destination)
    {
        ChannelViewModel? channel = SelectedChannel;
        return channel != null && _audioEngineController.TryCopyPreDynamicsChannelScope(channel.DeviceId, channel.LocalChannelIndex, destination);
    }

    private bool TryCopySelectedOutputScope(float[] destination)
    {
        ChannelViewModel? channel = SelectedChannel;
        return channel != null && _audioEngineController.TryCopyChannelScope(channel.DeviceId, channel.LocalChannelIndex, destination);
    }

    private void OnTestToneRequested(string deviceId)
    {
        _audioEngineController.StartTestTone(deviceId);
    }

    private void OnChannelTestRequested(string deviceId, int localChannel)
    {
        _audioEngineController.StartChannelTest(deviceId, localChannel);
    }

    private void Save()
    {
        try
        {
            (double left, double top, double width, double height) = _windowBoundsProvider();
            SaveSettings(left, top, width, height);
            _saveStatusText = $"Saved {DateTime.Now:HH:mm:ss}";
        }
        catch
        {
            _saveStatusText = "Save failed";
        }

        OnPropertyChanged(nameof(HasSaveStatus));
        OnPropertyChanged(nameof(SaveStatusText));
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        // The operational checks always run; the UI refresh is wasted work while the window
        // is hidden in the tray.
        EvaluateCloseWithSimHub();
        EnforceFullVolume();
        DrainVolumeChanges();

        // Operational, emphatically not a UI concern: an engine that drops mid-race drops
        // while TAKT is minimised, which is the one state Refresh() does not run in. Bounded
        // and self-silencing (see AudioEngineController.RecoverStoppedEngines); in the steady
        // state it is one state comparison per engine.
        _audioEngineController.RecoverStoppedEngines();

        if (_uiVisible)
        {
            Refresh();
        }
    }

    /// <summary>
    /// Tracks window visibility so the poll skips UI refresh work while hidden to the tray.
    /// </summary>
    /// <param name="visible">Whether the main window is currently visible.</param>
    public void SetUiVisible(bool visible)
    {
        if (_uiVisible == visible)
        {
            return;
        }

        _uiVisible = visible;
        UpdateScopeCaptureDemand();
        if (visible && _disposed == 0)
        {
            Refresh();
        }
    }

    private void UpdateScopeCaptureDemand()
    {
        _audioEngineController.SetScopeCaptureEnabled(ScopeCapturePolicy.IsNeeded(_uiVisible, CurrentPage));
    }

    private void OnCatalogDevicesChanged(object? sender, EventArgs e)
    {
        // Coalesce notification bursts into a single queued dispatcher refresh.
        if (Interlocked.Exchange(ref _deviceRefreshQueued, 1) != 0)
        {
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Volatile.Write(ref _deviceRefreshQueued, 0);
            if (_disposed == 0)
            {
                RefreshDevices();
            }
        }));
    }

    private static bool StatusEquals(AudioEngineStatus left, AudioEngineStatus right)
    {
        return string.Equals(left.DeviceId, right.DeviceId, StringComparison.Ordinal)
            && string.Equals(left.DeviceName, right.DeviceName, StringComparison.Ordinal)
            && left.ChannelCount == right.ChannelCount
            && left.State == right.State
            && left.UnderrunCount == right.UnderrunCount
            && left.Timing == right.Timing
            && string.Equals(left.FailureReason, right.FailureReason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Rides the existing 4 Hz status poll (no new timer): once the plugin has connected in
    /// this session, a dropped heartbeat starts a grace window; when it elapses, TAKT exits
    /// only if the SimHub process is genuinely gone. A frozen SimHub stops beating but keeps
    /// its process alive, so it must not tear down TAKT. Standalone use never trips this
    /// because the plugin never connects.
    /// </summary>
    private void EvaluateCloseWithSimHub()
    {
        if (_ipcService.IsPluginConnected)
        {
            _pluginHasConnected = true;
            _pluginLostAtTick = 0;
            return;
        }

        if (!_pluginHasConnected || !Settings.CloseWithSimHub)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_pluginLostAtTick == 0)
        {
            _pluginLostAtTick = now;
            return;
        }

        if (now - _pluginLostAtTick < CloseWithSimHubGraceMilliseconds)
        {
            return;
        }

        // Grace elapsed. Confirm SimHub really exited before closing — a frozen SimHub keeps
        // SimHubWPF alive and must survive this check. If it is only frozen, restart the grace
        // window (this also throttles the process scan to once per grace interval).
        if (IsSimHubProcessRunning())
        {
            _pluginLostAtTick = now;
            return;
        }

        _pluginLostAtTick = 0;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Returns whether SimHub's main process is currently running. On any enumeration failure
    /// it reports <see langword="true" /> so an uncertain probe never tears down TAKT.
    /// </summary>
    private static bool IsSimHubProcessRunning()
    {
        System.Diagnostics.Process[] processes;
        try
        {
            processes = System.Diagnostics.Process.GetProcessesByName(SimHubProcessName);
        }
        catch
        {
            return true;
        }

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (System.Diagnostics.Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// Pauses the background status poll. The poll rebuilds device/channel collections,
    /// which triggers layout; running it during a window move/resize hitches the drag.
    /// </summary>
    public void SuspendPolling() => _pollTimer.Stop();

    /// <summary>Resumes the background status poll after a <see cref="SuspendPolling" />.</summary>
    public void ResumePolling()
    {
        if (_disposed != 0)
        {
            return;
        }

        _pollTimer.Start();
    }

    private static AudioEngineStatus? FindStatus(AudioEngineStatus[] statuses, string deviceId)
    {
        for (int index = 0; index < statuses.Length; index++)
        {
            if (string.Equals(statuses[index].DeviceId, deviceId, StringComparison.Ordinal))
            {
                return statuses[index];
            }
        }

        return null;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
