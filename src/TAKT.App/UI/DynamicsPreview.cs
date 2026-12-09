using System;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Applies the production mix dynamics to a caller-owned copy of a pre-dynamics trace.
/// </summary>
public static class DynamicsPreview
{
    /// <summary>Writes the fixed visual-only trace used before a usable live signal arrives.</summary>
    public static void FillDemoSignal(float[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        int impactStart = (int)(destination.Length * 0.28f);
        for (int index = 0; index < destination.Length; index++)
        {
            float road = (0.34f * MathF.Sin(index * 0.31f))
                + (0.22f * MathF.Sin((index * 0.73f) + 0.8f));
            int impactAge = index - impactStart;
            float impact = impactAge < 0
                ? 0f
                : 2.3f * MathF.Exp(-impactAge / 34f) * MathF.Sin(impactAge * 0.58f);
            destination[index] = road + impact;
        }
    }

    /// <summary>Reports whether the copied scope samples contain meaningful finite energy.</summary>
    public static bool HasUsableSignal(float[] samples, int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(samples);

        int count = Math.Clamp(sampleCount, 0, samples.Length);
        for (int index = 0; index < count; index++)
        {
            float sample = samples[index];
            if (float.IsFinite(sample) && MathF.Abs(sample) >= 0.002f)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Transforms up to <paramref name="sampleCount"/> raw samples in place into the supplied
    /// output buffer. Neither the source nor destination is resized or allocated by this method.
    /// </summary>
    /// <returns>The number of transformed samples.</returns>
    public static int Transform(
        float[] rawSamples,
        int sampleCount,
        float channelGain,
        float headroomDecibels,
        float limiterKneePercent,
        float[] destination)
    {
        ArgumentNullException.ThrowIfNull(rawSamples);
        ArgumentNullException.ThrowIfNull(destination);

        int count = Math.Clamp(sampleCount, 0, Math.Min(rawSamples.Length, destination.Length));
        float sanitizedGain = float.IsNaN(channelGain) || float.IsInfinity(channelGain)
            ? 1f
            : Math.Clamp(channelGain, 0f, VoiceSynthesizer.MaxChannelGain);
        for (int index = 0; index < count; index++)
        {
            destination[index] = MixDynamics.Apply(
                rawSamples[index] * sanitizedGain,
                headroomDecibels,
                limiterKneePercent);
        }

        return count;
    }
}
