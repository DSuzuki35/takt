using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers the gap between the buffer a device is asked for and the one it opens.
/// </summary>
/// <remarks>
/// Until v0.7.1 the UI showed the request and labelled it "latency", so a user on hardware
/// with a 10 ms floor who selected 3 ms was told they had 3 ms indefinitely. These tests pin
/// the two rules that make the readout trustworthy: never invent a number that was not
/// measured, and never call an aligned buffer a mismatch just because it is not a round
/// number of milliseconds.
/// </remarks>
public sealed class BufferTimingTests
{
    [Fact]
    public void Timing_ReportsNothing_WhenTheBackendDidNotMeasure()
    {
        var timing = new BufferTiming(requestedMilliseconds: 3, bufferFrames: 0, sampleRate: 48000, minimumDevicePeriodMs: 3);

        Assert.False(timing.IsMeasured);
        Assert.Equal(0, timing.LatencyMilliseconds);
        Assert.Equal(string.Empty, timing.ToDisplayString());
        Assert.Null(timing.ToMismatchNote());
    }

    [Fact]
    public void Timing_ReportsNothing_WhenTheSampleRateIsUnknown()
    {
        var timing = new BufferTiming(3, bufferFrames: 144, sampleRate: 0, minimumDevicePeriodMs: 0);

        Assert.False(timing.IsMeasured);
        Assert.Equal(string.Empty, timing.ToDisplayString());
    }

    [Fact]
    public void Timing_ConvertsFramesToMilliseconds()
    {
        var timing = new BufferTiming(3, bufferFrames: 144, sampleRate: 48000, minimumDevicePeriodMs: 3);

        Assert.True(timing.IsMeasured);
        Assert.Equal(3.0, timing.LatencyMilliseconds, 3);
        Assert.Contains("144 fr", timing.ToDisplayString(), System.StringComparison.Ordinal);
        Assert.Contains("3.0 ms", timing.ToDisplayString(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Timing_IsNotAMismatch_WhenTheAlignedBufferMatchesTheRequest()
    {
        // 144 frames at 48 kHz is exactly 3 ms. A driver that aligns to its period will
        // essentially never land on a whole millisecond, and flagging that as a mismatch
        // would put a permanent warning next to a device that is doing what it was told.
        var timing = new BufferTiming(3, 144, 48000, 3);

        Assert.False(timing.DiffersFromRequest);
        Assert.Null(timing.ToMismatchNote());
    }

    [Fact]
    public void Timing_Tolerates_ASubMillisecondAlignmentDrift()
    {
        // 148 frames at 48 kHz is 3.083 ms — aligned up, still the requested buffer.
        var timing = new BufferTiming(3, 148, 48000, 3);

        Assert.False(timing.DiffersFromRequest);
    }

    [Fact]
    public void Timing_FlagsAMismatch_AndNamesTheDeviceFloor()
    {
        // The case this exists for: 3 ms requested on hardware whose minimum period is 10 ms.
        var timing = new BufferTiming(requestedMilliseconds: 3, bufferFrames: 480, sampleRate: 48000, minimumDevicePeriodMs: 10);

        Assert.True(timing.DiffersFromRequest);
        Assert.Equal(10.0, timing.LatencyMilliseconds, 3);

        string? note = timing.ToMismatchNote();
        Assert.NotNull(note);
        Assert.Contains("requested 3 ms", note, System.StringComparison.Ordinal);
        Assert.Contains("device floor", note, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Timing_OmitsTheFloor_WhenTheDriverCameInUnderTheRequest()
    {
        // A smaller-than-requested buffer is not explained by the floor, so naming it would
        // be noise at best and misleading at worst.
        var timing = new BufferTiming(requestedMilliseconds: 50, bufferFrames: 480, sampleRate: 48000, minimumDevicePeriodMs: 10);

        Assert.True(timing.DiffersFromRequest);
        string? note = timing.ToMismatchNote();
        Assert.NotNull(note);
        Assert.DoesNotContain("device floor", note, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Timing_ComparesByValue_SoTheStatusPollDoesNotChurnTheBinding()
    {
        var left = new BufferTiming(3, 144, 48000, 3);
        var right = new BufferTiming(3, 144, 48000, 3);
        var different = new BufferTiming(3, 480, 48000, 3);

        Assert.True(left == right);
        Assert.False(left == different);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }
}
