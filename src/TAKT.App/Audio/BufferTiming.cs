using System;
using System.Globalization;

namespace TAKT.App.Audio;

/// <summary>
/// What the driver actually gave an engine, as opposed to what was asked for.
/// </summary>
/// <remarks>
/// The per-device setting is a <em>request</em>. WASAPI exclusive mode negotiates in time, not
/// in frames, and the driver is free to round the requested duration up to a multiple of its
/// own device period — NAudio even re-initialises with a driver-chosen buffer when the first
/// attempt returns <c>AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED</c>. Until v0.7.1 the UI showed only
/// the request and called it "latency", so a user who picked 3 ms on hardware with a 10 ms
/// floor was told they had 3 ms forever. This carries the measured truth alongside the
/// request so the two can be shown side by side.
/// <para>
/// Everything is optional: a backend that will not report its buffer leaves
/// <see cref="IsMeasured" /> false rather than inventing a number.
/// </para>
/// </remarks>
public readonly struct BufferTiming : IEquatable<BufferTiming>
{
    /// <summary>
    /// Creates a timing snapshot.
    /// </summary>
    /// <param name="requestedMilliseconds">The per-device buffer request.</param>
    /// <param name="bufferFrames">Measured buffer in frames, or zero when unknown.</param>
    /// <param name="sampleRate">Measured stream sample rate, or zero when unknown.</param>
    /// <param name="minimumDevicePeriodMs">The endpoint's minimum device period, or zero when unknown.</param>
    public BufferTiming(int requestedMilliseconds, int bufferFrames, int sampleRate, double minimumDevicePeriodMs)
    {
        RequestedMilliseconds = requestedMilliseconds;
        BufferFrames = bufferFrames > 0 ? bufferFrames : 0;
        SampleRate = sampleRate > 0 ? sampleRate : 0;
        MinimumDevicePeriodMs = minimumDevicePeriodMs > 0 && !double.IsNaN(minimumDevicePeriodMs)
            ? minimumDevicePeriodMs
            : 0;
    }

    /// <summary>Gets the buffer duration the device was asked for, in milliseconds.</summary>
    public int RequestedMilliseconds { get; }

    /// <summary>Gets the measured buffer in frames, or zero when the backend did not report one.</summary>
    public int BufferFrames { get; }

    /// <summary>Gets the measured stream sample rate, or zero when unknown.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the endpoint's minimum device period in milliseconds, or zero when unknown.</summary>
    public double MinimumDevicePeriodMs { get; }

    /// <summary>Gets whether a real buffer was read back from the running stream.</summary>
    public bool IsMeasured => BufferFrames > 0 && SampleRate > 0;

    /// <summary>
    /// Gets the actual one-buffer latency in milliseconds, or zero when unmeasured.
    /// </summary>
    public double LatencyMilliseconds => IsMeasured ? BufferFrames * 1000.0 / SampleRate : 0;

    /// <summary>
    /// Gets whether the driver settled on something materially different from the request.
    /// </summary>
    /// <remarks>
    /// Half a millisecond, because the request is a whole number of milliseconds and a buffer
    /// aligned to the device period will essentially never land on one exactly — 144 frames at
    /// 48 kHz is 3.0 ms and must not be reported as a mismatch.
    /// </remarks>
    public bool DiffersFromRequest =>
        IsMeasured && Math.Abs(LatencyMilliseconds - RequestedMilliseconds) >= 0.5;

    /// <summary>
    /// Gets the compact readout, for example <c>144 fr @ 48 kHz = 3.0 ms</c>.
    /// </summary>
    /// <returns>The readout, or an empty string when nothing was measured.</returns>
    public string ToDisplayString()
    {
        if (!IsMeasured)
        {
            return string.Empty;
        }

        // Invariant, not current culture: this is a technical readout in a mono font that
        // sits beside the identically formatted diagnostics log, and a buffer figure is
        // written with a dot everywhere audio people write them.
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} fr @ {1:0.###} kHz = {2:0.0} ms",
            BufferFrames,
            SampleRate / 1000.0,
            LatencyMilliseconds);
    }

    /// <summary>
    /// Gets a note explaining a request the driver did not honour, for display beside the readout.
    /// </summary>
    /// <returns>The note, or <see langword="null"/> when the request was met.</returns>
    public string? ToMismatchNote()
    {
        if (!DiffersFromRequest)
        {
            return null;
        }

        string note = string.Format(
            CultureInfo.InvariantCulture,
            "requested {0} ms",
            RequestedMilliseconds);

        // The device floor is the reason often enough to be worth naming, and it tells the
        // user the smaller setting they are reaching for does not exist on this hardware.
        if (MinimumDevicePeriodMs > 0 && LatencyMilliseconds > RequestedMilliseconds)
        {
            note += string.Format(
                CultureInfo.InvariantCulture,
                ", device floor {0:0.0} ms",
                MinimumDevicePeriodMs);
        }

        return note;
    }

    /// <inheritdoc />
    public bool Equals(BufferTiming other)
    {
        return RequestedMilliseconds == other.RequestedMilliseconds
            && BufferFrames == other.BufferFrames
            && SampleRate == other.SampleRate
            && Math.Abs(MinimumDevicePeriodMs - other.MinimumDevicePeriodMs) < 1e-6;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is BufferTiming other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(RequestedMilliseconds, BufferFrames, SampleRate);

    /// <summary>Compares two timings for equality.</summary>
    public static bool operator ==(BufferTiming left, BufferTiming right) => left.Equals(right);

    /// <summary>Compares two timings for inequality.</summary>
    public static bool operator !=(BufferTiming left, BufferTiming right) => !left.Equals(right);
}
