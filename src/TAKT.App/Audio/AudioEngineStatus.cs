namespace TAKT.App.Audio;

/// <summary>
/// Operational state of one per-device audio engine.
/// </summary>
public enum AudioEngineState
{
    /// <summary>Device is not enabled in the current settings.</summary>
    Disabled,

    /// <summary>Engine has been constructed but not started.</summary>
    Stopped,

    /// <summary>Engine is opening the endpoint.</summary>
    Starting,

    /// <summary>Engine is rendering audio.</summary>
    Running,

    /// <summary>Engine could not be started or rendered.</summary>
    Failed,

    /// <summary>Endpoint disappeared or was invalidated while running.</summary>
    Invalidated,
}

/// <summary>
/// Immutable status snapshot for one audio engine.
/// </summary>
public sealed class AudioEngineStatus
{
    /// <summary>Creates an engine status snapshot.</summary>
    public AudioEngineStatus(
        string deviceId,
        string deviceName,
        int channelCount,
        AudioEngineState state,
        long underrunCount,
        string? failureReason,
        BufferTiming timing = default)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        ChannelCount = channelCount;
        State = state;
        UnderrunCount = underrunCount;
        FailureReason = failureReason;
        Timing = timing;
    }

    /// <summary>Stable device endpoint ID.</summary>
    public string DeviceId { get; }

    /// <summary>Friendly device name.</summary>
    public string DeviceName { get; }

    /// <summary>Number of local device channels.</summary>
    public int ChannelCount { get; }

    /// <summary>Current engine state.</summary>
    public AudioEngineState State { get; }

    /// <summary>Number of render failures or underruns.</summary>
    public long UnderrunCount { get; }

    /// <summary>Failure reason suitable for a caller to log.</summary>
    public string? FailureReason { get; }

    /// <summary>Gets the buffer the driver actually opened, when it is running and reported one.</summary>
    public BufferTiming Timing { get; }

    /// <summary>
    /// Gets the buffer readout for display, for example <c>144 fr @ 48 kHz = 3.0 ms</c>, or an
    /// empty string when the engine is not running or the backend reported nothing.
    /// </summary>
    public string BufferText => Timing.ToDisplayString();

    /// <summary>
    /// Gets the note shown when the driver did not honour the requested buffer, or
    /// <see langword="null"/> when it did.
    /// </summary>
    public string? BufferNote => Timing.ToMismatchNote();
}
