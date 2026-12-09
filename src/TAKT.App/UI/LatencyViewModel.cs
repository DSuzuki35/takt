using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

using TAKT.App.Audio;
using TAKT.App.Latency;

namespace TAKT.App.UI;

/// <summary>
/// Dispatcher-bound state for the averaged A/B latency panel.
/// </summary>
public sealed class LatencyViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly LatencyBenchmark _benchmark;
    private readonly AudioEngineController _audioEngineController;
    private readonly DeviceCatalog _deviceCatalog;
    private AudioDeviceInfo? _selectedTargetDevice;
    private AudioDeviceInfo? _selectedVariantBDevice;
    private Variant _selectedVariant = Variant.A;
    private int _disposed;

    /// <summary>Creates the latency panel state.</summary>
    public LatencyViewModel(
        LatencyBenchmark benchmark,
        AudioEngineController audioEngineController,
        DeviceCatalog deviceCatalog)
    {
        ArgumentNullException.ThrowIfNull(benchmark);
        ArgumentNullException.ThrowIfNull(audioEngineController);
        ArgumentNullException.ThrowIfNull(deviceCatalog);

        _benchmark = benchmark;
        _audioEngineController = audioEngineController;
        _deviceCatalog = deviceCatalog;
        AvailableVariants = new[] { Variant.A, Variant.B };
        TargetDevices = new ObservableCollection<AudioDeviceInfo>();
        VariantBDevices = new ObservableCollection<AudioDeviceInfo>();
        RecentResults = new ObservableCollection<string>();
        RunCommand = new RelayCommand(_ => RunOrCancel(), _ => CanRun);
        _benchmark.StateChanged += OnBenchmarkStateChanged;
        _benchmark.MeasurementCompleted += OnMeasurementCompleted;
        _benchmark.RunCompleted += OnRunCompleted;
        RefreshTargetDevices();
        RefreshVariantBDevices();
    }

    /// <summary>Raised when a bindable property changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the selectable measurement variants.</summary>
    public IReadOnlyList<Variant> AvailableVariants { get; }

    /// <summary>Gets the currently enabled endpoint choices.</summary>
    public ObservableCollection<AudioDeviceInfo> TargetDevices { get; }

    /// <summary>Gets all currently active render endpoints for passive Variant B.</summary>
    public ObservableCollection<AudioDeviceInfo> VariantBDevices { get; }

    /// <summary>Gets the recent per-cycle and aggregate results, newest first.</summary>
    public ObservableCollection<string> RecentResults { get; }

    /// <summary>Gets or sets the endpoint used by the next run.</summary>
    public AudioDeviceInfo? SelectedTargetDevice
    {
        get => _selectedTargetDevice;
        set
        {
            if (string.Equals(_selectedTargetDevice?.Id, value?.Id, StringComparison.Ordinal))
            {
                return;
            }

            _selectedTargetDevice = value;
            _benchmark.TargetDeviceId = value?.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRun));
            ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>Gets or sets the active render endpoint listened to by Variant B.</summary>
    public AudioDeviceInfo? SelectedVariantBDevice
    {
        get => _selectedVariantBDevice;
        set
        {
            if (string.Equals(_selectedVariantBDevice?.Id, value?.Id, StringComparison.Ordinal))
            {
                return;
            }

            _selectedVariantBDevice = value;
            _benchmark.VariantBDeviceId = value?.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRun));
            ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>Gets or sets the selected A/B path.</summary>
    public Variant SelectedVariant
    {
        get => _selectedVariant;
        set
        {
            if (_selectedVariant == value)
            {
                return;
            }

            _selectedVariant = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ResultText));
            OnPropertyChanged(nameof(VariantBHintVisibility));
            OnPropertyChanged(nameof(VariantBHintText));
            OnPropertyChanged(nameof(VariantATargetVisibility));
            OnPropertyChanged(nameof(VariantBTargetVisibility));
            OnPropertyChanged(nameof(CanRun));
            ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>Command that starts the selected ten-cycle run or cancels an active run.</summary>
    public ICommand RunCommand { get; }

    /// <summary>Gets the live cycle state and running average.</summary>
    public string StatusText
    {
        get
        {
            string suffix = _benchmark.RunningAverageMs is double average
                ? $" · running avg {FormatMs(average)} ms"
                : string.Empty;

            return _benchmark.State switch
            {
                LatencyBenchmarkState.Armed => $"Click SimHub Test ({_benchmark.CycleIndex}/{_benchmark.CycleCount}){suffix}",
                LatencyBenchmarkState.Measuring => $"Measuring ({_benchmark.CycleIndex}/{_benchmark.CycleCount}){suffix}",
                LatencyBenchmarkState.CoolingDown => $"Cooling down ({_benchmark.CycleIndex}/{_benchmark.CycleCount}){suffix}",
                LatencyBenchmarkState.NoClickDetected => _benchmark.StatusMessage ?? "No click detected",
                LatencyBenchmarkState.Completed => $"Run complete · average {FormatMs(GetSelectedAverage())} ms",
                _ => "Ready - run ten clicks on SimHub Test",
            };
        }
    }

    /// <summary>Gets the current or final average for the selected variant.</summary>
    public string ResultText => FormatMs(
        _benchmark.IsRunActive ? _benchmark.RunningAverageMs : GetSelectedAverage());

    /// <summary>Gets the Variant A final average.</summary>
    public string AverageAText => FormatMs(_benchmark.LastAverageA);

    /// <summary>Gets the Variant B final average.</summary>
    public string AverageBText => FormatMs(_benchmark.LastAverageB);

    /// <summary>Gets the A/B gain text when both variants have completed.</summary>
    public string GainText
    {
        get
        {
            double? gain = _benchmark.GainMs;
            if (!gain.HasValue || !_benchmark.LastAverageA.HasValue || !_benchmark.LastAverageB.HasValue)
            {
                return string.Empty;
            }

            string comparison = gain.Value >= 0 ? "faster" : "slower";
            return $"TAKT is {FormatMs(Math.Abs(gain.Value))} ms {comparison} ({VariantDisplay.Name(Variant.A)} {FormatMs(_benchmark.LastAverageA)} vs {VariantDisplay.Name(Variant.B)} {FormatMs(_benchmark.LastAverageB)})";
        }
    }

    /// <summary>Gets whether the gain line should be visible.</summary>
    public Visibility GainVisibility => string.IsNullOrEmpty(GainText) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Gets the Variant B setup guidance visibility.</summary>
    public Visibility VariantBHintVisibility => SelectedVariant == Variant.B ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Gets whether the Variant A enabled-engine selector is visible.</summary>
    public Visibility VariantATargetVisibility => SelectedVariant == Variant.A ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Gets whether the Variant B passive-listener selector is visible.</summary>
    public Visibility VariantBTargetVisibility => SelectedVariant == Variant.B ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Gets the Variant B setup guidance.</summary>
    public string VariantBHintText => SelectedVariant == Variant.B
        ? "Pick the device SimHub outputs to (shared mode) - this only listens, nothing is put in exclusive mode."
        : string.Empty;

    /// <summary>Gets the run/cancel button label.</summary>
    public string RunButtonText => _benchmark.IsRunActive ? "Cancel" : "Run";

    /// <summary>Gets whether the target and variant selectors can change.</summary>
    public bool CanConfigure => !_benchmark.IsRunActive;

    /// <summary>Gets whether the run command can currently execute.</summary>
    public bool CanRun
    {
        get
        {
            if (_benchmark.IsRunActive)
            {
                return true;
            }

            if (SelectedVariant == Variant.B)
            {
                return _selectedVariantBDevice != null;
            }

            return _selectedTargetDevice != null
                && _audioEngineController.TryGetEngine(_selectedTargetDevice.Id, out RenderEngine? engine)
                && engine != null
                && engine.State == AudioEngineState.Running;
        }
    }

    /// <summary>
    /// Refreshes both the enabled-engine selector and the all-render-device Variant B selector.
    /// </summary>
    public void RefreshTargetDevices()
    {
        string? selectedId = _selectedTargetDevice?.Id;
        AudioDeviceInfo[] devices = _audioEngineController.Engines
            .Select(engine => engine.Device)
            .ToArray();

        bool deviceSetChanged = TargetDevices.Count != devices.Length;
        if (!deviceSetChanged)
        {
            for (int index = 0; index < devices.Length; index++)
            {
                if (!string.Equals(TargetDevices[index].Id, devices[index].Id, StringComparison.Ordinal))
                {
                    deviceSetChanged = true;
                    break;
                }
            }
        }

        if (deviceSetChanged)
        {
            TargetDevices.Clear();
            foreach (AudioDeviceInfo device in devices)
            {
                TargetDevices.Add(device);
            }
        }

        AudioDeviceInfo? nextSelection = devices.FirstOrDefault(device => string.Equals(device.Id, selectedId, StringComparison.Ordinal))
            ?? devices.FirstOrDefault();
        if (!string.Equals(_selectedTargetDevice?.Id, nextSelection?.Id, StringComparison.Ordinal))
        {
            SelectedTargetDevice = nextSelection;
        }
        else
        {
            OnPropertyChanged(nameof(CanRun));
            ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _benchmark.StateChanged -= OnBenchmarkStateChanged;
        _benchmark.MeasurementCompleted -= OnMeasurementCompleted;
        _benchmark.RunCompleted -= OnRunCompleted;
        GC.SuppressFinalize(this);
    }

    private void RunOrCancel()
    {
        if (_benchmark.IsRunActive)
        {
            _benchmark.Cancel();
            return;
        }

        _benchmark.StartRun(SelectedVariant, LatencyBenchmark.DefaultCycleCount);
    }

    /// <summary>
    /// Rebuilds the Variant B endpoint list from the device catalog. This reads the
    /// catalog's cached snapshot; it runs at construction and on device changes, never
    /// on the status poll (the enumeration behind a stale cache is expensive COM work).
    /// </summary>
    public void RefreshVariantBDevices()
    {
        string? selectedId = _selectedVariantBDevice?.Id;
        AudioDeviceInfo[] devices;
        try
        {
            // Windows endpoints only. This list feeds a WASAPI loopback capture of SimHub's
            // own output, which has no meaning for an ASIO driver — it is not an endpoint,
            // nothing routes to it through the Windows mixer, and the capture would simply
            // fail to open.
            devices = _deviceCatalog.GetRenderDevices()
                .Where(device => AudioBackends.Resolve(device.Id) == AudioBackend.WasapiExclusive)
                .ToArray();
        }
        catch
        {
            devices = Array.Empty<AudioDeviceInfo>();
        }

        bool deviceSetChanged = VariantBDevices.Count != devices.Length;
        if (!deviceSetChanged)
        {
            for (int index = 0; index < devices.Length; index++)
            {
                if (!string.Equals(VariantBDevices[index].Id, devices[index].Id, StringComparison.Ordinal))
                {
                    deviceSetChanged = true;
                    break;
                }
            }
        }

        if (deviceSetChanged)
        {
            VariantBDevices.Clear();
            foreach (AudioDeviceInfo device in devices)
            {
                VariantBDevices.Add(device);
            }
        }

        string? defaultDeviceId = null;
        try
        {
            defaultDeviceId = _deviceCatalog.GetDefaultRenderDeviceId();
        }
        catch
        {
            // Device enumeration can race endpoint removal; the first active endpoint is a safe fallback.
        }

        AudioDeviceInfo? nextSelection = devices.FirstOrDefault(device => string.Equals(device.Id, selectedId, StringComparison.Ordinal))
            ?? devices.FirstOrDefault(device => string.Equals(device.Id, defaultDeviceId, StringComparison.Ordinal))
            ?? devices.FirstOrDefault();
        if (!string.Equals(_selectedVariantBDevice?.Id, nextSelection?.Id, StringComparison.Ordinal))
        {
            SelectedVariantBDevice = nextSelection;
        }
        else
        {
            OnPropertyChanged(nameof(CanRun));
            ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
        }
    }

    private void OnBenchmarkStateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(AverageAText));
        OnPropertyChanged(nameof(AverageBText));
        OnPropertyChanged(nameof(GainText));
        OnPropertyChanged(nameof(GainVisibility));
        ((RelayCommand)RunCommand).RaiseCanExecuteChanged();
    }

    private void OnMeasurementCompleted(object? sender, LatencyMeasurementCompletedEventArgs args)
    {
        RecentResults.Insert(0, $"{VariantDisplay.Name(args.Variant)} {args.CycleIndex}/{args.CycleCount}  {FormatMs(args.LatencyMs)} ms");
        while (RecentResults.Count > 20)
        {
            RecentResults.RemoveAt(RecentResults.Count - 1);
        }
    }

    private void OnRunCompleted(object? sender, LatencyRunCompletedEventArgs args)
    {
        RecentResults.Insert(0, $"{VariantDisplay.Name(args.Variant)} avg {FormatMs(args.AverageMs)} ms  min {FormatMs(args.MinimumMs)}  max {FormatMs(args.MaximumMs)}");
        while (RecentResults.Count > 20)
        {
            RecentResults.RemoveAt(RecentResults.Count - 1);
        }

        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(AverageAText));
        OnPropertyChanged(nameof(AverageBText));
        OnPropertyChanged(nameof(GainText));
        OnPropertyChanged(nameof(GainVisibility));
    }

    private double? GetSelectedAverage()
    {
        return SelectedVariant == Variant.A ? _benchmark.LastAverageA : _benchmark.LastAverageB;
    }

    private static string FormatMs(double? value)
    {
        return value.HasValue
            ? value.Value.ToString("0.00", CultureInfo.CurrentCulture)
            : "—";
    }

    private static string FormatMs(double value)
    {
        return value.ToString("0.00", CultureInfo.CurrentCulture);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
