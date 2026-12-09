using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;

using TAKT.App.Audio;

namespace TAKT.App.Latency;

/// <summary>
/// Measurement paths supported by the latency harness.
/// </summary>
public enum Variant
{
    /// <summary>TAKT's own WASAPI-exclusive render path.</summary>
    A,

    /// <summary>SimHub's shared-mode output measured through loopback.</summary>
    B,
}

/// <summary>Dispatcher-owned state of a latency run.</summary>
public enum LatencyBenchmarkState
{
    /// <summary>No measurement is active.</summary>
    Idle,

    /// <summary>The hook is waiting for the user's click.</summary>
    Armed,

    /// <summary>A click was captured and the selected path is waiting for output.</summary>
    Measuring,

    /// <summary>A completed cycle is waiting before the next cycle is armed.</summary>
    CoolingDown,

    /// <summary>A run was completed and its aggregate is available.</summary>
    Completed,

    /// <summary>A run ended without completing all cycles.</summary>
    NoClickDetected,
}

/// <summary>
/// Coordinates the global trigger and the selected latency measurement path.
/// </summary>
public sealed class LatencyBenchmark : IDisposable
{
    /// <summary>Default number of clicks in a run.</summary>
    public const int DefaultCycleCount = 10;

    /// <summary>Maximum number of cycles accepted by one run.</summary>
    public const int MaximumCycleCount = 100;

    /// <summary>Maximum time allowed for each click-to-output cycle.</summary>
    public static readonly TimeSpan MeasurementTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Pause between completed cycles and the next arm.</summary>
    public static readonly TimeSpan CycleCooldown = TimeSpan.FromMilliseconds(800);

    private readonly AudioEngineController _audioEngineController;
    private readonly Dispatcher _dispatcher;
    private readonly GlobalMouseHook _mouseHook;
    private readonly DispatcherTimer _timeoutTimer;
    private readonly DispatcherTimer _resultTimer;
    private readonly DispatcherTimer _cooldownTimer;
    private readonly List<double> _cycleResults = new();
    private RenderEngine? _armedEngine;
    private LoopbackLatencyProbe? _loopbackProbe;
    private string? _targetDeviceId;
    private string? _statusMessage;
    private long _armedClickQpc;
    private long _pendingOutputQpc;
    private double _pendingLoopbackLatencyMs = double.NaN;
    private double _lastResultMs = double.NaN;
    private double? _lastAverageA;
    private double? _lastAverageB;
    private Variant _activeVariant;
    private int _cycleIndex;
    private int _cycleCount;
    private string? _variantBDeviceId;
    private int _state;
    private int _disposed;

    /// <summary>Creates a benchmark and installs its UI-thread mouse hook.</summary>
    public LatencyBenchmark(AudioEngineController audioEngineController, Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(audioEngineController);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();

        _audioEngineController = audioEngineController;
        _dispatcher = dispatcher;
        _mouseHook = new GlobalMouseHook(dispatcher);
        _mouseHook.ClickCaptured += OnClickCaptured;

        _timeoutTimer = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
        {
            Interval = MeasurementTimeout,
        };
        _timeoutTimer.Tick += OnTimeout;

        _resultTimer = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        _resultTimer.Tick += OnResultPoll;

        _cooldownTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = CycleCooldown,
        };
        _cooldownTimer.Tick += OnCooldown;
    }

    /// <summary>Raised on the WPF dispatcher after each completed cycle.</summary>
    public event EventHandler<LatencyMeasurementCompletedEventArgs>? MeasurementCompleted;

    /// <summary>Raised on the WPF dispatcher when a run completes.</summary>
    public event EventHandler<LatencyRunCompletedEventArgs>? RunCompleted;

    /// <summary>Raised on the WPF dispatcher when run state or aggregate data changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Gets or sets the enabled TAKT endpoint selected for Variant A.</summary>
    public string? TargetDeviceId
    {
        get => _targetDeviceId;
        set
        {
            ThrowIfDisposed();
            _dispatcher.VerifyAccess();
            _targetDeviceId = value;
        }
    }

    /// <summary>Gets or sets the active render endpoint selected for passive Variant B loopback.</summary>
    public string? VariantBDeviceId
    {
        get => _variantBDeviceId;
        set
        {
            ThrowIfDisposed();
            _dispatcher.VerifyAccess();
            _variantBDeviceId = value;
        }
    }

    /// <summary>Gets the variant used by the active or most recent run.</summary>
    public Variant ActiveVariant => _activeVariant;

    /// <summary>Gets the current run state.</summary>
    public LatencyBenchmarkState State => (LatencyBenchmarkState)Volatile.Read(ref _state);

    /// <summary>Gets whether a multi-cycle run is active.</summary>
    public bool IsRunActive => State is LatencyBenchmarkState.Armed
        or LatencyBenchmarkState.Measuring
        or LatencyBenchmarkState.CoolingDown;

    /// <summary>Gets the current one-based cycle number.</summary>
    public int CycleIndex => _cycleIndex;

    /// <summary>Gets the configured number of cycles in the current run.</summary>
    public int CycleCount => _cycleCount;

    /// <summary>Gets the current run's average, or <see langword="null" /> before its first result.</summary>
    public double? RunningAverageMs => _cycleResults.Count == 0 ? null : CalculateAverage(_cycleResults);

    /// <summary>Gets the most recent completed single-cycle result.</summary>
    public double? LastResultMs
    {
        get
        {
            double result = Volatile.Read(ref _lastResultMs);
            return double.IsNaN(result) ? null : result;
        }
    }

    /// <summary>Gets the most recent completed Variant A run average.</summary>
    public double? LastAverageA => _lastAverageA;

    /// <summary>Gets the most recent completed Variant B run average.</summary>
    public double? LastAverageB => _lastAverageB;

    /// <summary>Gets Variant B average minus Variant A average when both exist.</summary>
    public double? GainMs => _lastAverageA.HasValue && _lastAverageB.HasValue
        ? _lastAverageB.Value - _lastAverageA.Value
        : null;

    /// <summary>Gets the current timeout or setup message.</summary>
    public string? StatusMessage => _statusMessage;

    /// <summary>Gets the per-cycle values from the active or most recent run.</summary>
    public IReadOnlyList<double> CycleResults => _cycleResults;

    /// <summary>Runs one cycle, preserving the original Phase 1 API.</summary>
    public void Arm(Variant variant)
    {
        StartRun(variant, 1);
    }

    /// <summary>Starts an averaged run on the selected target device.</summary>
    /// <param name="variant">TAKT exclusive or SimHub loopback path.</param>
    /// <param name="cycles">Number of click cycles, defaulting to ten.</param>
    public void StartRun(Variant variant, int cycles = DefaultCycleCount)
    {
        ThrowIfDisposed();
        _dispatcher.VerifyAccess();
        if (cycles is < 1 or > MaximumCycleCount)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles), cycles, $"Cycles must be between 1 and {MaximumCycleCount}.");
        }

        if (variant is not (Variant.A or Variant.B))
        {
            throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown latency variant.");
        }

        CleanupRun();

        _activeVariant = variant;
        _cycleIndex = 1;
        _cycleCount = cycles;
        _cycleResults.Clear();
        _statusMessage = null;

        if (variant == Variant.A && !HasRunningTarget())
        {
            AbortRun("The Variant A target device is not running.");
            return;
        }

        if (variant == Variant.B)
        {
            string? deviceId = _variantBDeviceId;
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                AbortRun("Select an active render device for Variant B.");
                return;
            }

            try
            {
                _loopbackProbe = new LoopbackLatencyProbe(deviceId);
                _loopbackProbe.Detected += OnLoopbackDetected;
            }
            catch
            {
                AbortRun("The loopback capture could not be opened.");
                return;
            }
        }

        if (!ArmCurrentCycle())
        {
            AbortRun("The latency cycle could not be armed.");
        }
    }

    /// <summary>Cancels an active run.</summary>
    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _dispatcher.VerifyAccess();
        CleanupRun();
        _statusMessage = "Run cancelled.";
        SetState(LatencyBenchmarkState.Idle);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timeoutTimer.Stop();
        _timeoutTimer.Tick -= OnTimeout;
        _resultTimer.Stop();
        _resultTimer.Tick -= OnResultPoll;
        _cooldownTimer.Stop();
        _cooldownTimer.Tick -= OnCooldown;
        CleanupRun();
        _mouseHook.ClickCaptured -= OnClickCaptured;
        _mouseHook.Dispose();
        GC.SuppressFinalize(this);
    }

    private bool HasRunningTarget()
    {
        return _targetDeviceId != null
            && _audioEngineController.TryGetEngine(_targetDeviceId, out RenderEngine? engine)
            && engine != null
            && engine.State == AudioEngineState.Running;
    }

    private bool ArmCurrentCycle()
    {
        ClearCycleMeasurement();

        if (_activeVariant == Variant.A)
        {
            if (_targetDeviceId == null
                || !_audioEngineController.TryGetEngine(_targetDeviceId, out RenderEngine? engine)
                || engine == null
                || engine.State != AudioEngineState.Running)
            {
                return false;
            }

            _armedEngine = engine;
            _armedEngine.LatencyMeasured += OnLatencyMeasured;
        }
        else if (_loopbackProbe == null)
        {
            return false;
        }

        _mouseHook.Arm();
        SetState(LatencyBenchmarkState.Armed);
        _timeoutTimer.Start();
        return true;
    }

    private void OnClickCaptured(object? sender, ClickCapturedEventArgs args)
    {
        if (State != LatencyBenchmarkState.Armed)
        {
            return;
        }

        Volatile.Write(ref _armedClickQpc, args.ClickQpc);
        SetState(LatencyBenchmarkState.Measuring);
        _resultTimer.Start();

        try
        {
            if (_activeVariant == Variant.A)
            {
                if (_targetDeviceId == null
                    || !_audioEngineController.ArmLatencyMeasurement(_targetDeviceId, args.ClickQpc))
                {
                    AbortRun("The target device stopped before the click was measured.");
                }
            }
            else if (_loopbackProbe == null)
            {
                AbortRun("The loopback probe is unavailable.");
            }
            else
            {
                _loopbackProbe.Start(args.ClickQpc);
            }
        }
        catch
        {
            AbortRun("The latency measurement could not start.");
        }
    }

    private void OnLatencyMeasured(long outputQpc)
    {
        if (Volatile.Read(ref _state) == (int)LatencyBenchmarkState.Measuring)
        {
            // The render callback publishes only a primitive timestamp. The dispatcher timer
            // consumes it so the audio thread never queues UI work or allocates.
            Volatile.Write(ref _pendingOutputQpc, outputQpc);
        }
    }

    private void OnLoopbackDetected(double latencyMs)
    {
        if (Volatile.Read(ref _state) == (int)LatencyBenchmarkState.Measuring)
        {
            Volatile.Write(ref _pendingLoopbackLatencyMs, latencyMs);
        }
    }

    private void OnResultPoll(object? sender, EventArgs e)
    {
        if (State != LatencyBenchmarkState.Measuring)
        {
            return;
        }

        double latencyMs;
        if (_activeVariant == Variant.A)
        {
            long outputQpc = Interlocked.Exchange(ref _pendingOutputQpc, 0);
            if (outputQpc == 0)
            {
                return;
            }

            long clickQpc = Volatile.Read(ref _armedClickQpc);
            latencyMs = (outputQpc - clickQpc) * 1000.0 / Stopwatch.Frequency;
        }
        else
        {
            latencyMs = Volatile.Read(ref _pendingLoopbackLatencyMs);
            if (double.IsNaN(latencyMs))
            {
                return;
            }

            Volatile.Write(ref _pendingLoopbackLatencyMs, double.NaN);
        }

        if (latencyMs < 0 || double.IsNaN(latencyMs) || double.IsInfinity(latencyMs))
        {
            return;
        }

        CompleteCycle(latencyMs);
    }

    private void CompleteCycle(double latencyMs)
    {
        ClearCycleMeasurement();
        _lastResultMs = latencyMs;
        _cycleResults.Add(latencyMs);
        double runningAverage = CalculateAverage(_cycleResults);
        MeasurementCompleted?.Invoke(
            this,
            new LatencyMeasurementCompletedEventArgs(_activeVariant, latencyMs, _cycleIndex, _cycleCount, runningAverage));

        if (_cycleIndex >= _cycleCount)
        {
            CompleteRun();
            return;
        }

        SetState(LatencyBenchmarkState.CoolingDown);
        _cooldownTimer.Start();
    }

    private void OnCooldown(object? sender, EventArgs e)
    {
        if (State != LatencyBenchmarkState.CoolingDown)
        {
            return;
        }

        _cooldownTimer.Stop();
        _cycleIndex++;
        if (!ArmCurrentCycle())
        {
            AbortRun("The next latency cycle could not be armed.");
        }
    }

    private void OnTimeout(object? sender, EventArgs e)
    {
        if (State is not (LatencyBenchmarkState.Armed or LatencyBenchmarkState.Measuring))
        {
            return;
        }

        AbortRun($"No click detected on cycle {_cycleIndex}/{_cycleCount}; run cancelled.");
    }

    private void CompleteRun()
    {
        double average = CalculateAverage(_cycleResults);
        double minimum = double.MaxValue;
        double maximum = double.MinValue;
        foreach (double result in _cycleResults)
        {
            minimum = Math.Min(minimum, result);
            maximum = Math.Max(maximum, result);
        }

        if (_activeVariant == Variant.A)
        {
            _lastAverageA = average;
        }
        else
        {
            _lastAverageB = average;
        }

        CleanupRun();
        _statusMessage = null;
        SetState(LatencyBenchmarkState.Completed);
        RunCompleted?.Invoke(this, new LatencyRunCompletedEventArgs(_activeVariant, average, minimum, maximum));
    }

    private void AbortRun(string message)
    {
        CleanupRun();
        _statusMessage = message;
        SetState(LatencyBenchmarkState.NoClickDetected);
    }

    private void CleanupRun()
    {
        _cooldownTimer.Stop();
        ClearCycleMeasurement();

        if (_loopbackProbe != null)
        {
            _loopbackProbe.Detected -= OnLoopbackDetected;
            _loopbackProbe.Dispose();
            _loopbackProbe = null;
        }
    }

    private void ClearCycleMeasurement()
    {
        _timeoutTimer.Stop();
        _resultTimer.Stop();
        _mouseHook.Disarm();
        if (_armedEngine != null)
        {
            _armedEngine.LatencyMeasured -= OnLatencyMeasured;
            _armedEngine = null;
        }

        _loopbackProbe?.Stop();
        _armedClickQpc = 0;
        Interlocked.Exchange(ref _pendingOutputQpc, 0);
        Volatile.Write(ref _pendingLoopbackLatencyMs, double.NaN);
    }

    private static double CalculateAverage(List<double> values)
    {
        double total = 0;
        foreach (double value in values)
        {
            total += value;
        }

        return total / values.Count;
    }

    private void SetState(LatencyBenchmarkState state)
    {
        Volatile.Write(ref _state, (int)state);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}

/// <summary>Completed latency cycle data.</summary>
public sealed class LatencyMeasurementCompletedEventArgs : EventArgs
{
    /// <summary>Creates completed-cycle event data.</summary>
    public LatencyMeasurementCompletedEventArgs(
        Variant variant,
        double latencyMs,
        int cycleIndex = 1,
        int cycleCount = 1,
        double? runningAverageMs = null)
    {
        Variant = variant;
        LatencyMs = latencyMs;
        CycleIndex = cycleIndex;
        CycleCount = cycleCount;
        RunningAverageMs = runningAverageMs;
    }

    /// <summary>Gets the measurement variant.</summary>
    public Variant Variant { get; }

    /// <summary>Gets the elapsed latency in milliseconds.</summary>
    public double LatencyMs { get; }

    /// <summary>Gets the one-based cycle index.</summary>
    public int CycleIndex { get; }

    /// <summary>Gets the total cycle count.</summary>
    public int CycleCount { get; }

    /// <summary>Gets the average through this cycle.</summary>
    public double? RunningAverageMs { get; }
}

/// <summary>Completed multi-cycle aggregate data.</summary>
public sealed class LatencyRunCompletedEventArgs : EventArgs
{
    /// <summary>Creates completed-run event data.</summary>
    public LatencyRunCompletedEventArgs(Variant variant, double averageMs, double minimumMs, double maximumMs)
    {
        Variant = variant;
        AverageMs = averageMs;
        MinimumMs = minimumMs;
        MaximumMs = maximumMs;
    }

    /// <summary>Gets the measurement variant.</summary>
    public Variant Variant { get; }

    /// <summary>Gets the run average in milliseconds.</summary>
    public double AverageMs { get; }

    /// <summary>Gets the minimum cycle result in milliseconds.</summary>
    public double MinimumMs { get; }

    /// <summary>Gets the maximum cycle result in milliseconds.</summary>
    public double MaximumMs { get; }
}
