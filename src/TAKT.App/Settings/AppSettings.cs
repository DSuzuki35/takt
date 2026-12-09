using System;
using System.Collections.Generic;

using TAKT.App.Audio;

namespace TAKT.App.Settings;

/// <summary>
/// Persisted app configuration independent of live audio-engine objects.
/// </summary>
public sealed class AppSettings
{
    public bool AutomaticUpdates { get; set; } = true;
    public DateTimeOffset LastUpdateCheckUtc { get; set; }
    public string? SimHubDirectory { get; set; }
    public string? StagedUpdateVersion { get; set; }
    private float _mixHeadroomDecibels = MixDynamics.DefaultHeadroomDecibels;
    private float _limiterKneePercent = MixDynamics.DefaultLimiterKneePercent;

    /// <summary>Global mix headroom in decibels, sanitized to the supported 0–12 dB range.</summary>
    public float MixHeadroomDecibels
    {
        get => _mixHeadroomDecibels;
        set => _mixHeadroomDecibels = MixDynamics.SanitizeHeadroomDecibels(value);
    }

    /// <summary>Soft-limiter knee percentage, sanitized to the supported 70–95% range.</summary>
    public float LimiterKneePercent
    {
        get => _limiterKneePercent;
        set => _limiterKneePercent = MixDynamics.SanitizeLimiterKneePercent(value);
    }

    /// <summary>
    /// Stable endpoint IDs enabled for haptics output.
    /// </summary>
    public List<string> EnabledDeviceIds { get; set; } = new();

    /// <summary>
    /// Per-device exclusive render buffer latencies in milliseconds, keyed by endpoint ID.
    /// </summary>
    public Dictionary<string, int> BufferSizes { get; set; } = new();

    /// <summary>
    /// Endpoint IDs whose Windows master volume TAKT holds at 100% while it drives them.
    /// </summary>
    /// <remarks>
    /// For hardware that resets its own level when an exclusive stream opens — some USB
    /// amplifiers drop to their midpoint on every format change — which otherwise shows up
    /// as haptics that are quietly half strength for no visible reason.
    /// </remarks>
    public List<string> FullVolumeDeviceIds { get; set; } = new();

    /// <summary>
    /// Last known friendly name of each endpoint ID, used to re-attach settings when
    /// Windows mints a new ID for the same hardware.
    /// </summary>
    public Dictionary<string, string> DeviceNames { get; set; } = new();

    /// <summary>
    /// User-editable channel display names keyed by channel identity.
    /// </summary>
    public Dictionary<string, string> ChannelDisplayNames { get; set; } = new();

    /// <summary>
    /// Per-channel linear output gain multipliers keyed by channel identity. A missing entry
    /// means unity gain (1.0). Values are clamped to a sane range by the audio engine.
    /// </summary>
    public Dictionary<string, float> ChannelGains { get; set; } = new();

    /// <summary>
    /// Last persisted window position and size.
    /// </summary>
    public WindowPosition WindowPosition { get; set; } = new();

    /// <summary>
    /// When <see langword="true" />, the TAKT SimHub plugin launches TAKT on SimHub start.
    /// </summary>
    public bool StartWithSimHub { get; set; }

    /// <summary>
    /// When <see langword="true" />, TAKT exits once the SimHub plugin heartbeat disappears
    /// (i.e. SimHub was connected and then closed). Only ever triggers after the plugin has
    /// connected at least once in the session, so standalone use is unaffected. Defaults on.
    /// </summary>
    public bool CloseWithSimHub { get; set; } = true;

    /// <summary>
    /// Whether TAKT starts hidden in the notification area instead of showing its window.
    /// </summary>
    public bool StartMinimized { get; set; }

    /// <summary>
    /// Full path to the TAKT executable, recorded by the app so the SimHub plugin can
    /// launch it for <see cref="StartWithSimHub" />.
    /// </summary>
    public string? AppExecutablePath { get; set; }

    /// <summary>
    /// Whether the "closing minimizes to tray" hint balloon has already been shown once.
    /// </summary>
    public bool TrayHintShown { get; set; }

    /// <summary>
    /// Whether installed ASIO drivers are offered alongside Windows render endpoints.
    /// </summary>
    /// <remarks>
    /// Experimental, and off by default deliberately. Listing ASIO drivers means loading
    /// third-party driver code to ask how many outputs it has, and such a driver may hang,
    /// throw, or open a modal control panel — none of which is acceptable to inflict on a user
    /// who never asked for ASIO. Turning this on is that consent.
    /// </remarks>
    public bool EnableAsio { get; set; }

    /// <summary>
    /// Creates an independent copy, deep for every collection.
    /// </summary>
    /// <remarks>
    /// Lives here rather than beside a consumer so the property list has one home. The
    /// audio controller previously kept its own copy routine that reproduced five of these
    /// twelve properties and silently dropped the rest — harmless only because nothing read
    /// them back off the controller, and a trap for whoever first did.
    /// </remarks>
    /// <returns>A copy sharing no mutable state with this instance.</returns>
    public AppSettings Clone()
    {
        return new AppSettings
        {
            AutomaticUpdates = AutomaticUpdates,
            LastUpdateCheckUtc = LastUpdateCheckUtc,
            SimHubDirectory = SimHubDirectory,
            StagedUpdateVersion = StagedUpdateVersion,
            MixHeadroomDecibels = MixHeadroomDecibels,
            LimiterKneePercent = LimiterKneePercent,
            EnabledDeviceIds = new List<string>(EnabledDeviceIds),
            BufferSizes = new Dictionary<string, int>(BufferSizes, StringComparer.Ordinal),
            FullVolumeDeviceIds = new List<string>(FullVolumeDeviceIds),
            DeviceNames = new Dictionary<string, string>(DeviceNames, StringComparer.Ordinal),
            ChannelDisplayNames = new Dictionary<string, string>(ChannelDisplayNames, StringComparer.Ordinal),
            ChannelGains = new Dictionary<string, float>(ChannelGains, StringComparer.Ordinal),
            WindowPosition = new WindowPosition
            {
                Left = WindowPosition.Left,
                Top = WindowPosition.Top,
                Width = WindowPosition.Width,
                Height = WindowPosition.Height,
            },
            StartWithSimHub = StartWithSimHub,
            CloseWithSimHub = CloseWithSimHub,
            StartMinimized = StartMinimized,
            AppExecutablePath = AppExecutablePath,
            TrayHintShown = TrayHintShown,
            EnableAsio = EnableAsio,
        };
    }
}

/// <summary>
/// Persisted WPF window bounds.
/// </summary>
public sealed class WindowPosition
{
    /// <summary>
    /// Left screen coordinate, when previously captured.
    /// </summary>
    public double? Left { get; set; }

    /// <summary>
    /// Top screen coordinate, when previously captured.
    /// </summary>
    public double? Top { get; set; }

    /// <summary>
    /// Window width, when previously captured.
    /// </summary>
    public double? Width { get; set; }

    /// <summary>
    /// Window height, when previously captured.
    /// </summary>
    public double? Height { get; set; }
}
