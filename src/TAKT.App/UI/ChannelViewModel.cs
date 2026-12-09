using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Bindable state for one flattened output channel.
/// </summary>
public sealed class ChannelViewModel : INotifyPropertyChanged
{
    /// <summary>Largest linear gain the slider can dial in (200%).</summary>
    public const double MaxGain = 2.0;

    private static readonly Func<string, int, float[], bool> EmptyScopeSource = static (_, _, _) => false;
    private static readonly Action<string, int> EmptyChannelTest = static (_, _) => { };
    private static readonly Action<ChannelViewModel, float> EmptyGainChanged = static (_, _) => { };
    private readonly Action<ChannelViewModel, string> _displayNameChanged;
    private readonly Action<ChannelViewModel, float> _gainChanged;
    private readonly Action<string, int> _channelTestRequested;
    private readonly Func<string, int, float[], bool> _scopeSource;
    private readonly Func<string, int, float[], bool> _preDynamicsScopeSource;
    private AudioEngineState _engineState = AudioEngineState.Disabled;
    private string _displayName;
    private double _gain;
    private bool _isVoiceActive;

    /// <summary>Creates a flattened channel view model.</summary>
    public ChannelViewModel(
        AudioChannelInfo channel,
        Action<ChannelViewModel, string> displayNameChanged,
        Func<string, int, float[], bool>? scopeSource = null,
        Action<string, int>? channelTestRequested = null,
        Action<ChannelViewModel, float>? gainChanged = null,
        Func<string, int, float[], bool>? preDynamicsScopeSource = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(displayNameChanged);

        Channel = channel;
        _displayName = channel.DisplayName;
        _gain = channel.Gain;
        _displayNameChanged = displayNameChanged;
        _gainChanged = gainChanged ?? EmptyGainChanged;
        _scopeSource = scopeSource ?? EmptyScopeSource;
        _preDynamicsScopeSource = preDynamicsScopeSource ?? EmptyScopeSource;
        _channelTestRequested = channelTestRequested ?? EmptyChannelTest;
        TestCommand = new RelayCommand(
            _ => _channelTestRequested(DeviceId, LocalChannelIndex),
            _ => _engineState == AudioEngineState.Running);
    }

    /// <summary>Raised when a bindable property changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the source channel description.</summary>
    public AudioChannelInfo Channel { get; }

    /// <summary>Gets the stable A.1-style pool label.</summary>
    public string StableLabel => Channel.StableLabel;

    /// <summary>Gets the stable owning endpoint ID.</summary>
    public string DeviceId => Channel.DeviceId;

    /// <summary>Gets the zero-based local channel index.</summary>
    public int LocalChannelIndex => Channel.LocalChannelIndex;

    /// <summary>Gets the controller delegate used by the waveform scope.</summary>
    public Func<string, int, float[], bool> ScopeSource => _scopeSource;

    /// <summary>Gets the source scope before global headroom, trim, and limiting.</summary>
    public Func<string, int, float[], bool> PreDynamicsScopeSource => _preDynamicsScopeSource;

    /// <summary>Command that injects a short test tone into this channel.</summary>
    public ICommand TestCommand { get; }

    /// <summary>Gets or sets the persisted display name.</summary>
    public string DisplayName
    {
        get => _displayName;
        set
        {
            string normalized = value ?? string.Empty;
            if (string.Equals(_displayName, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _displayName = normalized;
            OnPropertyChanged();
            _displayNameChanged(this, normalized);
        }
    }

    /// <summary>Gets or sets the linear output gain (1.0 = unity, 2.0 = +100%).</summary>
    public double Gain
    {
        get => _gain;
        set
        {
            double clamped = double.IsNaN(value) ? 1.0 : Math.Clamp(value, 0.0, MaxGain);
            if (Math.Abs(_gain - clamped) < 1e-6)
            {
                return;
            }

            _gain = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GainPercentText));
            _gainChanged(this, (float)clamped);
        }
    }

    /// <summary>
    /// Gets or sets the gain as a whole-number percentage string (e.g. "100"), for the
    /// editable gain field. Unparseable input is rejected and the field snaps back to the
    /// current value; parsed values are clamped to the supported 0–200% range.
    /// </summary>
    public string GainPercentText
    {
        get => Math.Round(_gain * 100.0).ToString("0", System.Globalization.CultureInfo.CurrentCulture);
        set
        {
            string trimmed = (value ?? string.Empty).Trim().TrimEnd('%').Trim();
            if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out double percent)
                || double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out percent))
            {
                // Route through Gain so the slider, engine, and settings all stay in sync.
                Gain = percent / 100.0;
            }

            // Always re-publish: a rejected or clamped entry must snap the field back to the
            // authoritative value (the Gain setter no-ops when the value is unchanged).
            OnPropertyChanged(nameof(GainPercentText));
        }
    }

    /// <summary>Gets whether a voice currently contributes to this channel.</summary>
    public bool IsVoiceActive => _isVoiceActive;

    /// <summary>Updates the live activity indicator from the 4 Hz UI poll.</summary>
    public void RefreshVoiceActive(bool isActive)
    {
        if (_isVoiceActive == isActive)
        {
            return;
        }

        _isVoiceActive = isActive;
        OnPropertyChanged(nameof(IsVoiceActive));
    }

    /// <summary>Updates the owning engine state and re-queries the test command.</summary>
    public void RefreshEngineState(AudioEngineState state)
    {
        if (_engineState == state)
        {
            return;
        }

        _engineState = state;
        ((RelayCommand)TestCommand).RaiseCanExecuteChanged();
    }

    /// <summary>Updates a display name after a channel-map refresh without writing it again.</summary>
    public void RefreshDisplayName(string displayName)
    {
        if (string.Equals(_displayName, displayName, StringComparison.Ordinal))
        {
            return;
        }

        _displayName = displayName;
        OnPropertyChanged(nameof(DisplayName));
    }

    /// <summary>Updates the gain after a channel-map refresh without writing it back to the engine.</summary>
    public void RefreshGain(float gain)
    {
        double clamped = double.IsNaN(gain) ? 1.0 : Math.Clamp(gain, 0.0, MaxGain);
        if (Math.Abs(_gain - clamped) < 1e-6)
        {
            return;
        }

        _gain = clamped;
        OnPropertyChanged(nameof(Gain));
        OnPropertyChanged(nameof(GainPercentText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
