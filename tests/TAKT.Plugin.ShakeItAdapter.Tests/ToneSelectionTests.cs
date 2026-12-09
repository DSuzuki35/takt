using TAKT.Plugin.ShakeItAdapter;
using Xunit;

namespace TAKT.Plugin.ShakeItAdapter.Tests;

public class ToneSelectionTests
{
    [Fact]
    public void SilentPreemptiveToneDoesNotSuppressPositiveNormalTone()
    {
        var candidates = new[]
        {
            new ToneCandidate(1, 0, 0f, 40f, isPreemptive: true),
            new ToneCandidate(2, 1, 0.5f, 35f, isPreemptive: false),
        };

        int count = ToneSelection.SelectPositiveAndApplyPreemption(candidates, candidates.Length);

        Assert.Equal(1, count);
        Assert.Equal(2, candidates[0].VoiceId);
    }

    [Fact]
    public void PositivePreemptiveToneSuppressesPositiveNormalTone()
    {
        var candidates = new[]
        {
            new ToneCandidate(1, 0, 0.25f, 40f, isPreemptive: true),
            new ToneCandidate(2, 1, 0.5f, 35f, isPreemptive: false),
        };

        int count = ToneSelection.SelectPositiveAndApplyPreemption(candidates, candidates.Length);

        Assert.Equal(1, count);
        Assert.Equal(1, candidates[0].VoiceId);
    }
}
