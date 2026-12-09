using System;

namespace TAKT.App.Audio;

/// <summary>
/// Sample-count configuration for causal asymmetric gain ramps.
/// </summary>
public readonly struct GainRamp
{
    /// <summary>
    /// Default attack duration in milliseconds.
    /// </summary>
    public const double DefaultAttackMilliseconds = 1.0;

    /// <summary>
    /// Default release duration in milliseconds.
    /// </summary>
    public const double DefaultReleaseMilliseconds = 3.0;

    /// <summary>
    /// Creates a ramp configuration for a sample rate.
    /// </summary>
    /// <param name="sampleRate">Samples per second.</param>
    /// <param name="attackMilliseconds">Attack duration in milliseconds.</param>
    /// <param name="releaseMilliseconds">Release duration in milliseconds.</param>
    public GainRamp(
        int sampleRate,
        double attackMilliseconds = DefaultAttackMilliseconds,
        double releaseMilliseconds = DefaultReleaseMilliseconds)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        }

        if (attackMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attackMilliseconds), attackMilliseconds, "Attack duration must be positive.");
        }

        if (releaseMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(releaseMilliseconds), releaseMilliseconds, "Release duration must be positive.");
        }

        AttackSamples = ToSampleCount(sampleRate, attackMilliseconds);
        ReleaseSamples = ToSampleCount(sampleRate, releaseMilliseconds);
    }

    /// <summary>
    /// Attack duration in samples.
    /// </summary>
    public int AttackSamples { get; }

    /// <summary>
    /// Release duration in samples.
    /// </summary>
    public int ReleaseSamples { get; }

    /// <summary>
    /// Gets the causal ramp length for a target transition.
    /// </summary>
    /// <param name="current">Current gain.</param>
    /// <param name="target">Target gain.</param>
    /// <returns>Attack or release sample count.</returns>
    public int GetSampleCount(float current, float target)
    {
        return target >= current ? AttackSamples : ReleaseSamples;
    }

    /// <summary>
    /// Gets the fixed per-sample step for a transition.
    /// </summary>
    /// <param name="current">Current gain.</param>
    /// <param name="target">Target gain.</param>
    /// <returns>Per-sample gain step.</returns>
    public float GetStep(float current, float target)
    {
        int sampleCount = GetSampleCount(current, target);
        return (target - current) / sampleCount;
    }

    private static int ToSampleCount(int sampleRate, double milliseconds)
    {
        return Math.Max(1, (int)Math.Round(sampleRate * milliseconds / 1000.0, MidpointRounding.AwayFromZero));
    }
}
