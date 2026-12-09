using System;

using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

public sealed class MixDynamicsTests
{
    [Theory]
    [InlineData(70f)]
    [InlineData(85f)]
    [InlineData(95f)]
    public void LimiterIsContinuousAndOddAtEachSupportedKnee(float kneePercent)
    {
        float knee = kneePercent / 100f;
        float below = MixDynamics.ApplyLimiter(knee - 0.00001f, kneePercent);
        float at = MixDynamics.ApplyLimiter(knee, kneePercent);
        float above = MixDynamics.ApplyLimiter(knee + 0.00001f, kneePercent);

        Assert.Equal(knee - 0.00001f, below, precision: 6);
        Assert.Equal(knee, at, precision: 6);
        Assert.InRange(MathF.Abs(above - at), 0f, 0.00002f);
        Assert.Equal(-above, MixDynamics.ApplyLimiter(-(knee + 0.00001f), kneePercent), precision: 6);
    }

    [Fact]
    public void LimiterRemainsStrictlyBoundedAndConvertsNonFiniteInputToSilence()
    {
        Assert.Equal(0f, MixDynamics.ApplyLimiter(float.NaN, 85f));
        Assert.Equal(0f, MixDynamics.ApplyLimiter(float.PositiveInfinity, 85f));
        Assert.Equal(0f, MixDynamics.ApplyLimiter(float.NegativeInfinity, 85f));

        float positive = MixDynamics.ApplyLimiter(1000f, 85f);
        float negative = MixDynamics.ApplyLimiter(-1000f, 85f);
        Assert.InRange(positive, 0f, float.BitDecrement(1f));
        Assert.InRange(negative, float.BitIncrement(-1f), 0f);
        Assert.Equal(-positive, negative, precision: 6);
    }

    [Fact]
    public void DynamicsAppliesHeadroomBeforeTheLimiter()
    {
        Assert.Equal(0.25f, MixDynamics.Apply(0.25f, 0f, 85f), precision: 6);
        Assert.Equal(0.1252968f, MixDynamics.Apply(0.25f, 6f, 85f), precision: 6);
    }
}
