using System;

using TAKT.App.Audio;
using TAKT.App.UI;

using Xunit;

namespace TAKT.App.Tests;

public sealed class DynamicsPreviewTests
{
    [Fact]
    public void FillDemoSignalIsDeterministicBipolarAndExercisesPeakProtection()
    {
        float[] first = new float[256];
        float[] second = new float[256];

        DynamicsPreview.FillDemoSignal(first);
        DynamicsPreview.FillDemoSignal(second);

        Assert.Equal(first, second);
        Assert.Contains(first, sample => sample > 1f);
        Assert.Contains(first, sample => sample < -0.2f);
    }

    [Fact]
    public void DemoSignalCrossesTheDefaultProductionLimiterKneeAfterDefaultHeadroom()
    {
        float[] raw = new float[480];
        float[] controlled = new float[raw.Length];

        DynamicsPreview.FillDemoSignal(raw);
        DynamicsPreview.Transform(
            raw,
            raw.Length,
            channelGain: 1f,
            headroomDecibels: MixDynamics.DefaultHeadroomDecibels,
            limiterKneePercent: MixDynamics.DefaultLimiterKneePercent,
            controlled);

        float preLimiterPeak = PeakMagnitude(raw) * MixDynamics.GetHeadroomCoefficient(MixDynamics.DefaultHeadroomDecibels);
        float controlledPeak = PeakMagnitude(controlled);

        Assert.True(
            preLimiterPeak > MixDynamics.DefaultLimiterKneePercent / 100f,
            "The visual-only demo must cross the default production limiter knee after normal headroom.");
        Assert.True(
            controlledPeak < preLimiterPeak,
            "The controlled trace must visibly differ once the demo crosses the production limiter knee.");
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0.001f, false)]
    [InlineData(0.01f, true)]
    public void HasUsableSignalRejectsSilenceButAcceptsRealEnergy(float peak, bool expected)
    {
        Assert.Equal(expected, DynamicsPreview.HasUsableSignal(new[] { 0f, peak, -peak }, 3));
    }

    [Fact]
    public void HasUsableSignalAcceptsTheExactFloorAndRejectsNonFiniteSamples()
    {
        float[] exactFloor = { 0.002f };
        float[] nonFinite = { float.NaN, float.PositiveInfinity, float.NegativeInfinity };

        Assert.True(DynamicsPreview.HasUsableSignal(exactFloor, 1));
        Assert.False(DynamicsPreview.HasUsableSignal(nonFinite, 3));
    }

    [Fact]
    public void TransformMatchesTheProductionDynamicsFunctionForALiteralRawFixture()
    {
        float[] raw = { -1.5f, -0.5f, 0f, 0.5f, 1.5f };
        float[] preview = new float[raw.Length];

        int count = DynamicsPreview.Transform(raw, raw.Length, channelGain: 0.5f, headroomDecibels: 6f, limiterKneePercent: 85f, preview);

        Assert.Equal(raw.Length, count);
        Assert.Equal(-0.1252968f, preview[1], precision: 6);
        Assert.Equal(MixDynamics.Apply(raw[0] * 0.5f, 6f, 85f), preview[0], precision: 6);
        Assert.Equal(MixDynamics.Apply(raw[4] * 0.5f, 6f, 85f), preview[4], precision: 6);
    }

    [Fact]
    public void TransformOnlyWritesTheRequestedCallerOwnedRange()
    {
        float[] raw = { 0.25f, 0.5f };
        float[] preview = { 99f, 99f, 99f };

        int count = DynamicsPreview.Transform(raw, 1, channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 85f, preview);

        Assert.Equal(1, count);
        Assert.Equal(0.25f, preview[0]);
        Assert.Equal(99f, preview[1]);
        Assert.Equal(99f, preview[2]);
    }

    private static float PeakMagnitude(float[] samples)
    {
        float peak = 0f;
        foreach (float sample in samples)
        {
            peak = Math.Max(peak, MathF.Abs(sample));
        }

        return peak;
    }
}
