using System;

namespace TAKT.App.Audio;

/// <summary>
/// Stateless global mix headroom and soft-limiter functions shared by audio and preview paths.
/// </summary>
public static class MixDynamics
{
    public const float MinimumHeadroomDecibels = 0f;
    public const float MaximumHeadroomDecibels = 12f;
    public const float DefaultHeadroomDecibels = 6f;
    public const float MinimumLimiterKneePercent = 70f;
    public const float MaximumLimiterKneePercent = 95f;
    public const float DefaultLimiterKneePercent = 85f;

    /// <summary>Returns a finite supported global headroom value.</summary>
    public static float SanitizeHeadroomDecibels(float decibels)
    {
        return float.IsNaN(decibels) || float.IsInfinity(decibels)
            ? DefaultHeadroomDecibels
            : Math.Clamp(decibels, MinimumHeadroomDecibels, MaximumHeadroomDecibels);
    }

    /// <summary>Returns a finite supported limiter knee percentage.</summary>
    public static float SanitizeLimiterKneePercent(float percent)
    {
        return float.IsNaN(percent) || float.IsInfinity(percent)
            ? DefaultLimiterKneePercent
            : Math.Clamp(percent, MinimumLimiterKneePercent, MaximumLimiterKneePercent);
    }

    /// <summary>Converts supported headroom in decibels to its linear coefficient.</summary>
    public static float GetHeadroomCoefficient(float decibels)
    {
        return (float)Math.Pow(10d, -SanitizeHeadroomDecibels(decibels) / 20d);
    }

    /// <summary>Applies global headroom followed by the memoryless limiter.</summary>
    public static float Apply(float sample, float headroomDecibels, float limiterKneePercent)
    {
        return ApplyLimiter(sample * GetHeadroomCoefficient(headroomDecibels), limiterKneePercent);
    }

    /// <summary>
    /// Soft-limits an already gain-staged sample. The direct path is transparent at and below
    /// the configured knee; non-finite input is converted to silence before device conversion.
    /// </summary>
    public static float ApplyLimiter(float sample, float limiterKneePercent)
    {
        if (float.IsNaN(sample) || float.IsInfinity(sample))
        {
            return 0f;
        }

        float knee = SanitizeLimiterKneePercent(limiterKneePercent) / 100f;
        float magnitude = MathF.Abs(sample);
        if (magnitude <= knee)
        {
            return sample;
        }

        float limitedMagnitude = knee + ((1f - knee) * (1f - MathF.Exp(-(magnitude - knee) / (1f - knee))));
        // Float precision can round the exponential asymptote to exactly one. Keep peaks
        // distinguishable from a hard clamp while retaining the intended mathematical bound.
        limitedMagnitude = Math.Min(limitedMagnitude, float.BitDecrement(1f));
        return MathF.CopySign(limitedMagnitude, sample);
    }
}
