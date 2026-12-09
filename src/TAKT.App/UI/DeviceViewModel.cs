using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Bindable state for one catalogued render endpoint.
/// </summary>
public sealed class DeviceViewModel : INotifyPropertyChanged
{
    /// <summary>Below this the Windows slider is low enough to be worth flagging.</summary>
    private const int LowVolumePercent = 20;

    // Requested buffer durations in milliseconds. 100 exists for interfaces that cannot hold
    // an exclusive stream at anything tighter: NAudio's exclusive event loop waits only
    // 3 × this for the driver's buffer event before writing regardless, so the setting is a
    // dropout-tolerance dial as much as a latency one. Nothing below 3 is offered — the
    // 9 ms window it produces is already the edge of what jittery USB interfaces survive.
    private static readonly IReadOnlyList<int> BufferOptions = new[] { 3, 5, 10, 20, 50, 100 };
    private readonly IReadOnlyList<int> _availableBuffers = BufferOptions;
    private readonly Action<DeviceViewModel> _settingsChanged;
    private readonly Action<DeviceViewModel> _fullVolumeChanged;
    private readonly Action<string> _testToneRequested;
    private bool _isEnabled;
    private bool _holdFullVolume;
    private int _bufferMilliseconds;
    private AudioEngineState _state = AudioEngineState.Disabled;
    private string? _failureReason;
    private long _underrunCount;
    private EndpointVolumeState? _systemVolume;
    private string _actualBuffer = "Actual: not opened";

    /// <summary>
    /// Creates a device view model.
    /// </summary>
    public DeviceViewModel(
        AudioDeviceInfo device,
        bool isEnabled,
        int bufferMilliseconds,
        bool holdFullVolume,
        bool isDefaultOutput,
        Action<DeviceViewModel> settingsChanged,
        Action<DeviceViewModel> fullVolumeChanged,
        Action<string> testToneRequested)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(settingsChanged);
        ArgumentNullException.ThrowIfNull(fullVolumeChanged);
        ArgumentNullException.ThrowIfNull(testToneRequested);

        Device = device;
        _isEnabled = isEnabled;
        _bufferMilliseconds = NormalizeBuffer(bufferMilliseconds);
        _holdFullVolume = holdFullVolume;
        IsDefaultOutput = isDefaultOutput;
        _settingsChanged = settingsChanged;
        _fullVolumeChanged = fullVolumeChanged;
        _testToneRequested = testToneRequested;
        TestToneCommand = new RelayCommand(_ => _testToneRequested(Device.Id), _ => IsEnabled && State == AudioEngineState.Running);
    }

    /// <summary>Raised when a bindable property changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the immutable catalog entry.</summary>
    public AudioDeviceInfo Device { get; }

    /// <summary>Gets the stable endpoint ID.</summary>
    public string Id => Device.Id;

    /// <summary>Gets the current friendly endpoint name.</summary>
    public string Name => Device.Name;

    /// <summary>Gets the output backend inferred from the stable device ID.</summary>
    public string Backend => AudioBackends.Resolve(Device.Id) == AudioBackend.Asio ? "ASIO" : "WASAPI exclusive";

    /// <summary>Gets the physical channel count reported by the endpoint catalog.</summary>
    public int ChannelCount => Device.ChannelCount;

    /// <summary>Gets the buffer the opened driver actually reported, or an honest unopened state.</summary>
    public string ActualBuffer => _actualBuffer;

    /// <summary>Gets whether this endpoint is currently rendering audio.</summary>
    public bool IsRunning => State == AudioEngineState.Running;

    /// <summary>Gets the available latency choices in milliseconds.</summary>
    public IReadOnlyList<int> AvailableBuffers => _availableBuffers;

    /// <summary>Gets whether this endpoint participates in the channel pool.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            OnPropertyChanged();
            // The volume advisory is only relevant for a device that is actually driven.
            OnPropertyChanged(nameof(SystemVolumeNote));
            ((RelayCommand)TestToneCommand).RaiseCanExecuteChanged();
            _settingsChanged(this);
        }
    }

    /// <summary>Gets or sets the requested exclusive latency in milliseconds.</summary>
    public int BufferMilliseconds
    {
        get => _bufferMilliseconds;
        set
        {
            int normalized = NormalizeBuffer(value);
            if (_bufferMilliseconds == normalized)
            {
                return;
            }

            _bufferMilliseconds = normalized;
            OnPropertyChanged();
            _settingsChanged(this);
        }
    }

    /// <summary>
    /// Gets or sets whether TAKT holds this endpoint's Windows volume at 100%.
    /// </summary>
    /// <remarks>
    /// Held rather than set once, because the hardware this exists for resets its own level
    /// whenever the exclusive stream is reopened — a one-shot write at startup would be
    /// undone by the next device reconfiguration and the user would be back where they
    /// started. Only enforced while the device is enabled: TAKT has no business pinning the
    /// volume of an endpoint it is not driving.
    /// </remarks>
    public bool HoldFullVolume
    {
        get => _holdFullVolume;
        set
        {
            if (_holdFullVolume == value)
            {
                return;
            }

            _holdFullVolume = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShouldHoldFullVolume));
            _fullVolumeChanged(this);
        }
    }

    /// <summary>Gets whether this endpoint is Windows' multimedia default output.</summary>
    public bool IsDefaultOutput { get; }

    /// <summary>Gets the current per-device engine state.</summary>
    public AudioEngineState State => _state;

    /// <summary>Gets the current failure or invalidation reason.</summary>
    public string? FailureReason => _failureReason;

    /// <summary>Gets the current endpoint underrun count.</summary>
    public long UnderrunCount => _underrunCount;

    /// <summary>Command that injects a two-second diagnostic tone.</summary>
    public ICommand TestToneCommand { get; }

    /// <summary>
    /// Gets whether the Windows volume is worth showing for this endpoint.
    /// </summary>
    /// <remarks>
    /// Only when the slider actually attenuates the exclusive-mode stream. On an endpoint
    /// that attenuates in software the reading is real but inert, and showing it would
    /// send anyone troubleshooting silence straight to a control that cannot cause it.
    /// </remarks>
    public bool HasSystemVolume => _systemVolume is { VolumeReachesOutput: true };

    /// <summary>
    /// Gets whether the hold-at-100% toggle is worth offering for this endpoint.
    /// </summary>
    /// <remarks>
    /// Offered wherever Windows reports a volume at all, unlike the readout above. The
    /// readout is a diagnostic and is hidden where it cannot explain anything; the hold is an
    /// instruction, and stopping a level from resetting is worth something even on an
    /// endpoint whose slider never reaches the exclusive stream — that resetting is what the
    /// user has to keep undoing by hand.
    /// <para>
    /// Never on the Windows default output. The hold writes the endpoint's master volume, and
    /// on the default device that is the volume for everything the machine plays — a checkbox
    /// in a device row has no business reaching that far. Deliberately <em>availability only</em>:
    /// this drives the checkbox's visibility, so folding the opt-in into it would hide every
    /// unticked box and leave the feature impossible to switch on.
    /// </para>
    /// </remarks>
    public bool CanHoldFullVolume => _systemVolume is not null && !IsDefaultOutput;

    /// <summary>
    /// Gets whether the hold should actually run for this endpoint.
    /// </summary>
    /// <remarks>
    /// Derived rather than read straight off <see cref="HoldFullVolume" />, because the
    /// persisted opt-in outlives the conditions that made it offerable: an endpoint the user
    /// ticked before it became the Windows default — or ticked under v0.6.6, where every
    /// endpoint qualified — would otherwise keep a hold running with no checkbox left to
    /// untick it with. Settings are never pruned for this (an absent device is indistinguishable
    /// from a switched-off one), so eligibility has to be evaluated, not assumed.
    /// </remarks>
    public bool ShouldHoldFullVolume => HoldFullVolume && CanHoldFullVolume;

    /// <summary>
    /// Gets the tooltip for the hold toggle, which differs in kind by endpoint: on a
    /// software-volume device it must not imply the haptics will get stronger.
    /// </summary>
    public string HoldFullVolumeHint =>
        HasSystemVolume
            ? "Restore this endpoint's Windows volume to 100% when TAKT takes the device — for hardware that drops to 50% on its own. A change you make yourself afterwards is left alone"
            : "Restore this endpoint's Windows volume when TAKT takes the device, for hardware that resets its own level. Exclusive mode bypasses this slider here, so it will not change haptic strength — and a change you make yourself afterwards is left alone";

    /// <summary>Gets the Windows master volume as a whole percentage.</summary>
    public int SystemVolumePercent =>
        _systemVolume is { } volume ? (int)Math.Round(volume.Scalar * 100f) : 0;

    /// <summary>Gets the Windows master volume as display text.</summary>
    public string SystemVolumeText =>
        _systemVolume is { IsMuted: true, MuteReachesOutput: true } ? "muted" : SystemVolumePercent + "%";

    /// <summary>
    /// Gets the advisory about the Windows audio controls, or <see langword="null"/> when
    /// they are not holding this device back.
    /// </summary>
    public string? SystemVolumeNote
    {
        get
        {
            if (_systemVolume is not { } volume || !IsEnabled)
            {
                return null;
            }

            // Mute is checked first and independently of the slider: an endpoint that mutes
            // in hardware but attenuates in software is silenced by the mute alone, and its
            // slider position is irrelevant either way.
            if (volume.IsMuted && volume.MuteReachesOutput)
            {
                return "⚠ Muted in Windows — this endpoint mutes in hardware, so no output reaches it";
            }

            return volume.VolumeReachesOutput && SystemVolumePercent < LowVolumePercent
                ? $"⚠ Windows volume is only {SystemVolumePercent}% — output will be weak"
                : null;
        }
    }

    /// <summary>
    /// Applies a polled engine status without changing persisted settings.
    /// </summary>
    /// <param name="status">The latest engine status, when the device has an engine.</param>
    /// <param name="systemVolume">The latest Windows endpoint volume, when known.</param>
    public void Refresh(AudioEngineStatus? status, EndpointVolumeState? systemVolume)
    {
        if (!VolumeEquals(_systemVolume, systemVolume))
        {
            _systemVolume = systemVolume;
            OnPropertyChanged(nameof(HasSystemVolume));
            OnPropertyChanged(nameof(CanHoldFullVolume));
            OnPropertyChanged(nameof(ShouldHoldFullVolume));
            OnPropertyChanged(nameof(HoldFullVolumeHint));
            OnPropertyChanged(nameof(SystemVolumePercent));
            OnPropertyChanged(nameof(SystemVolumeText));
            OnPropertyChanged(nameof(SystemVolumeNote));
        }

        AudioEngineState nextState = IsEnabled ? status?.State ?? AudioEngineState.Stopped : AudioEngineState.Disabled;
        string? nextFailure = status?.FailureReason;
        long nextUnderruns = status?.UnderrunCount ?? 0;
        string nextActualBuffer = status?.BufferText is { Length: > 0 } measured
            ? measured
            : "Actual: not opened";
        if (_state != nextState)
        {
            _state = nextState;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(IsRunning));
            ((RelayCommand)TestToneCommand).RaiseCanExecuteChanged();
        }

        if (!string.Equals(_actualBuffer, nextActualBuffer, StringComparison.Ordinal))
        {
            _actualBuffer = nextActualBuffer;
            OnPropertyChanged(nameof(ActualBuffer));
        }

        if (!string.Equals(_failureReason, nextFailure, StringComparison.Ordinal))
        {
            _failureReason = nextFailure;
            OnPropertyChanged(nameof(FailureReason));
        }

        if (_underrunCount != nextUnderruns)
        {
            _underrunCount = nextUnderruns;
            OnPropertyChanged(nameof(UnderrunCount));
        }
    }

    /// <summary>
    /// Compares two volume readings, treating a sub-percent slider move as unchanged so a
    /// 4 Hz poll does not raise change notifications for invisible differences.
    /// </summary>
    /// <param name="left">The previous reading.</param>
    /// <param name="right">The latest reading.</param>
    /// <returns><see langword="true"/> when the readings display identically.</returns>
    private static bool VolumeEquals(EndpointVolumeState? left, EndpointVolumeState? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Value.IsMuted == right.Value.IsMuted
            && left.Value.VolumeReachesOutput == right.Value.VolumeReachesOutput
            && left.Value.MuteReachesOutput == right.Value.MuteReachesOutput
            && Math.Abs(left.Value.Scalar - right.Value.Scalar) < 0.005f;
    }

    private static int NormalizeBuffer(int value)
    {
        return BufferOptions.Contains(value) ? value : RenderEngine.DefaultLatencyMilliseconds;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
