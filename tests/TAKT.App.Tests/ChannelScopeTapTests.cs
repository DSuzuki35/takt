using TAKT.App.Audio;
using TAKT.Ipc.Protocol;

using Xunit;

namespace TAKT.App.Tests;

public class ChannelScopeTapTests
{
    [Fact]
    public void SeparateTapsCaptureTheAdditiveMixBeforeDynamicsAndTheLimitedOutputAfterward()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1);
        synthesizer.SetMixHeadroomDecibels(6f);
        synthesizer.SetLimiterKneePercent(85f);
        synthesizer.SetChannelGain(0, 0.5f);
        VoiceSnapshotEntry[] entries = { new() { VoiceId = 77, TargetChannel = 0, Gain = 1f, Frequency = 0f } };
        float[] block = new float[200];
        var rawTap = new ChannelScopeTap(channelCount: 1);
        var outputTap = new ChannelScopeTap(channelCount: 1);

        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        Assert.True(synthesizer.RenderAdditive(block, 0, 200));
        rawTap.Append(block, 0, 200);
        synthesizer.ApplyMixDynamics(block, 0, 200);
        synthesizer.CompleteRender();
        outputTap.Append(block, 0, 200);

        float[] raw = new float[1];
        float[] output = new float[1];
        Assert.True(rawTap.TryCopy(0, raw));
        Assert.True(outputTap.TryCopy(0, output));
        Assert.Equal(MixDynamics.Apply(raw[0] * 0.5f, 6f, 85f), output[0], precision: 5);
    }

    [Fact]
    public void AppendSilencePublishesPartialWindowPeakThenZeros()
    {
        var tap = new ChannelScopeTap(channelCount: 1);

        // Half a 200-frame decimation window of real audio with a 0.5 peak...
        float[] frames = new float[100];
        frames[10] = 0.5f;
        tap.Append(frames, 0, 100);

        // ...then silence. The pre-silence peak must still publish at the window
        // boundary; the following complete window publishes as zero.
        tap.AppendSilence(300);

        float[] destination = new float[2];
        Assert.True(tap.TryCopy(0, destination));
        Assert.Equal(0.5f, destination[0]);
        Assert.Equal(0f, destination[1]);
    }

    [Fact]
    public void AppendSilenceAloneAdvancesTimelineWithZeroPoints()
    {
        var tap = new ChannelScopeTap(channelCount: 2);

        // Nothing published until the first full decimation window elapses.
        tap.AppendSilence(199);
        Assert.False(tap.TryCopy(0, new float[4]));

        tap.AppendSilence(201);
        float[] destination = new float[4];
        Assert.True(tap.TryCopy(1, destination));
        Assert.All(destination, sample => Assert.Equal(0f, sample));
    }
}
