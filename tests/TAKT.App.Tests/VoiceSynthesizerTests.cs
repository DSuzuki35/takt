using System;

using TAKT.App.Audio;
using TAKT.Ipc.Protocol;
using Xunit;

namespace TAKT.App.Tests;

public class VoiceSynthesizerTests
{
    [Fact]
    public void NewVoiceIdsReceiveDistinctDeterministicNonZeroPhases()
    {
        VoiceSynthesizer first = new(sampleRate: 1000, channelCount: 1);
        VoiceSynthesizer second = new(sampleRate: 1000, channelCount: 1);
        VoiceSnapshotEntry[] entries =
        {
            CreateEntry(101, 0, 1f, 0f),
            CreateEntry(202, 0, 1f, 0f),
        };
        float[] output = new float[2];

        Assert.True(first.SubmitSnapshot(entries, entries.Length));
        Assert.True(first.Render(output, sampleCount: 2));
        Assert.True(first.TryGetVoiceState(101, out VoiceState? first101));
        Assert.True(first.TryGetVoiceState(202, out VoiceState? first202));

        Assert.True(second.SubmitSnapshot(new[] { entries[0] }, 1));
        Assert.True(second.Render(output, sampleCount: 1));
        Assert.True(second.TryGetVoiceState(101, out VoiceState? second101));

        Assert.NotEqual(0d, first101!.Phase);
        Assert.NotEqual(first101.Phase, first202!.Phase);
        Assert.Equal(first101.Phase, second101!.Phase, precision: 12);
    }

    [Fact]
    public void FrequencyChangePreservesPhaseContinuity()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 2);
        synthesizer.SetMixHeadroomDecibels(0f);
        synthesizer.SetLimiterKneePercent(95f);
        VoiceSnapshotEntry[] entries = new[] { CreateEntry(7, 0, 1f, 100f) };
        float[] output = new float[4];

        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        synthesizer.Render(output, sampleCount: 2);
        Assert.True(synthesizer.TryGetVoiceState(7, out VoiceState? state));
        Assert.NotNull(state);

        double phaseBeforeFrequencyChange = state!.Phase;
        entries[0].Frequency = 200f;
        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        synthesizer.Render(output, sampleCount: 1);

        float expectedSample = MixDynamics.Apply((float)Math.Sin(phaseBeforeFrequencyChange), 0f, 95f);
        Assert.Equal(expectedSample, output[0], precision: 5);
        Assert.Equal(phaseBeforeFrequencyChange + (Math.PI * 2.0 * 200.0 / 1000.0), state.Phase, precision: 10);
    }

    [Fact]
    public void IdleFastPathRendersFreshSnapshotOnNextCallback()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1);
        float[] output = new float[64];

        // No voices assigned: the render reports pure silence.
        Assert.False(synthesizer.Render(output, sampleCount: 64));

        // A snapshot published between callbacks must produce audible output on the very
        // next render; the idle decision runs after target consumption, so a fresh voice
        // can never be starved by the silence fast path.
        VoiceSnapshotEntry[] entries = new[] { CreateEntry(1, 0, 1f, 100f) };
        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        Assert.True(synthesizer.Render(output, sampleCount: 64));
        Assert.Contains(output, sample => sample != 0f);
    }

    [Fact]
    public void RenderReportsSilenceAgainAfterReleaseCompletes()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1, attackMilliseconds: 2, releaseMilliseconds: 2);
        VoiceSnapshotEntry[] active = new[] { CreateEntry(1, 0, 1f, 100f) };
        float[] output = new float[64];

        Assert.True(synthesizer.SubmitSnapshot(active, active.Length));
        Assert.True(synthesizer.Render(output, sampleCount: 8));

        // An empty snapshot starts the causal release; the voice must keep rendering its
        // ramp (not report silence) until the tail completes, then return to silence.
        Assert.True(synthesizer.SubmitSnapshot(Array.Empty<VoiceSnapshotEntry>(), 0));
        Assert.True(synthesizer.Render(output, sampleCount: 8));
        Assert.False(synthesizer.Render(output, sampleCount: 8));
    }

    [Fact]
    public void GainRampIsCausalAndUsesConfiguredAttackAndReleaseLengths()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1, attackMilliseconds: 4, releaseMilliseconds: 3);
        VoiceSnapshotEntry[] active = new[] { CreateEntry(1, 0, 1f, 0f) };
        VoiceSnapshotEntry[] empty = Array.Empty<VoiceSnapshotEntry>();
        float[] output = new float[1];

        Assert.Equal(4, synthesizer.GainRamp.AttackSamples);
        Assert.Equal(3, synthesizer.GainRamp.ReleaseSamples);
        Assert.True(synthesizer.SubmitSnapshot(active, active.Length));

        for (int sample = 1; sample <= 4; sample++)
        {
            synthesizer.Render(output, sampleCount: 1);
            Assert.True(synthesizer.TryGetVoiceState(1, out VoiceState? state));
            Assert.Equal(sample / 4f, state!.CurrentGain, precision: 5);
        }

        Assert.True(synthesizer.SubmitSnapshot(empty, 0));
        synthesizer.Render(output, sampleCount: 1);
        Assert.True(synthesizer.TryGetVoiceState(1, out VoiceState? releasing));
        Assert.Equal(2f / 3f, releasing!.CurrentGain, precision: 5);
        synthesizer.Render(output, sampleCount: 1);
        Assert.True(synthesizer.TryGetVoiceState(1, out releasing));
        Assert.Equal(1f / 3f, releasing!.CurrentGain, precision: 5);
        synthesizer.Render(output, sampleCount: 1);
        Assert.False(synthesizer.TryGetVoiceState(1, out _));
    }

    [Fact]
    public void AbsentVoiceReleasesToSilence()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1, releaseMilliseconds: 3);
        VoiceSnapshotEntry[] active = new[] { CreateEntry(3, 0, 1f, 125f) };
        VoiceSnapshotEntry[] empty = Array.Empty<VoiceSnapshotEntry>();
        float[] output = new float[1];

        Assert.True(synthesizer.SubmitSnapshot(active, active.Length));
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(1, synthesizer.ActiveVoiceCount);

        Assert.True(synthesizer.SubmitSnapshot(empty, 0));
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(2f / 3f, synthesizer.GetCurrentGain(3), precision: 5);
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(1f / 3f, synthesizer.GetCurrentGain(3), precision: 5);
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(0, synthesizer.ActiveVoiceCount);
    }

    [Fact]
    public void HeartbeatFadeReleasesAllVoices()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 2, releaseMilliseconds: 3);
        VoiceSnapshotEntry[] entries = new[]
        {
            CreateEntry(1, 0, 1f, 125f),
            CreateEntry(2, 1, 1f, 125f),
        };
        float[] output = new float[2];

        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(2, synthesizer.ActiveVoiceCount);

        synthesizer.FadeAllVoices();
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(2f / 3f, synthesizer.GetCurrentGain(1), precision: 5);
        synthesizer.Render(output, sampleCount: 1);
        synthesizer.Render(output, sampleCount: 1);
        Assert.Equal(0, synthesizer.ActiveVoiceCount);
        Assert.All(output, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void HeadroomIsAppliedBeforeChannelGainAndPeaksUseSoftLimiting()
    {
        VoiceSynthesizer untrimmed = new(sampleRate: 1000, channelCount: 1);
        VoiceSynthesizer trimmed = new(sampleRate: 1000, channelCount: 1);
        VoiceSnapshotEntry[] entries = new[]
        {
            CreateEntry(1, 0, 0.2f, 250f),
        };
        float[] raw = new float[4];
        float[] output = new float[4];

        untrimmed.SetMixHeadroomDecibels(0f);
        untrimmed.SetLimiterKneePercent(95f);
        trimmed.SetMixHeadroomDecibels(6f);
        trimmed.SetLimiterKneePercent(95f);
        trimmed.SetChannelGain(0, 0.5f);
        Assert.True(untrimmed.SubmitSnapshot(entries, entries.Length));
        Assert.True(trimmed.SubmitSnapshot(entries, entries.Length));
        untrimmed.Render(raw, sampleCount: 4);
        trimmed.Render(output, sampleCount: 4);

        float coefficient = (float)Math.Pow(10d, -6d / 20d);
        Assert.Equal(raw[1] * coefficient * 0.5f, output[1], precision: 5);

        VoiceSynthesizer overlapping = new(sampleRate: 1000, channelCount: 1);
        VoiceSnapshotEntry[] peaks =
        {
            CreateEntry(1, 0, 4f, 250f),
            CreateEntry(2, 0, 4f, 250f),
        };
        Assert.True(overlapping.SubmitSnapshot(peaks, peaks.Length));
        overlapping.Render(output, sampleCount: 4);

        Assert.All(output, sample => Assert.InRange(sample, -1f, 1f));
        Assert.DoesNotContain(output, sample => sample == 1f || sample == -1f);
    }

    [Fact]
    public void OneVoiceSharesPhaseAcrossItsTargetChannels()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 2);
        VoiceSnapshotEntry[] entries = new[]
        {
            CreateEntry(9, 0, 0.5f, 250f),
            CreateEntry(9, 1, 0.25f, 250f),
        };
        float[] output = new float[4];

        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        synthesizer.Render(output, sampleCount: 2);

        Assert.Equal(output[2] * 0.5f, output[3], precision: 5);
        Assert.Equal(1, synthesizer.ActiveVoiceCount);
        Assert.True(synthesizer.TryGetVoiceState(9, out VoiceState? state));
        Assert.NotEqual(0d, state!.Phase);
        Assert.Equal(1u << 0 | 1u << 1, state.ChannelMask);
    }

    [Fact]
    public void ChannelGainScalesRenderedOutput()
    {
        VoiceSynthesizer reference = new(sampleRate: 1000, channelCount: 1);
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1);
        VoiceSnapshotEntry[] entries = new[] { CreateEntry(1, 0, 1f, 250f) };
        float[] referenceOutput = new float[2];
        float[] output = new float[2];

        reference.SetMixHeadroomDecibels(0f);
        reference.SetLimiterKneePercent(95f);
        synthesizer.SetMixHeadroomDecibels(0f);
        synthesizer.SetLimiterKneePercent(95f);
        synthesizer.SetChannelGain(0, 0.5f);
        Assert.True(reference.SubmitSnapshot(entries, entries.Length));
        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        reference.Render(referenceOutput, sampleCount: 2);
        synthesizer.Render(output, sampleCount: 2);

        Assert.Equal(referenceOutput[1] * 0.5f, output[1], precision: 5);
        Assert.Equal(0.5f, synthesizer.GetChannelGain(0));
    }

    [Fact]
    public void ChannelGainAppliesPerChannelIndependently()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 2);
        VoiceSnapshotEntry[] entries = new[]
        {
            CreateEntry(9, 0, 1f, 250f),
            CreateEntry(9, 1, 1f, 250f),
        };
        float[] output = new float[4];

        synthesizer.SetChannelGain(0, 0.25f);
        synthesizer.SetChannelGain(1, 0f);
        Assert.True(synthesizer.SubmitSnapshot(entries, entries.Length));
        synthesizer.Render(output, sampleCount: 2);

        Assert.NotEqual(0f, output[2]);
        Assert.Equal(0f, output[3], precision: 5);
    }

    [Fact]
    public void ChannelGainDefaultsToUnityAndRejectsInvalidValues()
    {
        VoiceSynthesizer synthesizer = new(sampleRate: 1000, channelCount: 1);
        Assert.Equal(1f, synthesizer.GetChannelGain(0));

        // Non-finite requests are ignored; the previous value survives.
        synthesizer.SetChannelGain(0, float.NaN);
        Assert.Equal(1f, synthesizer.GetChannelGain(0));

        // Excessive requests are clamped to the supported ceiling, never propagated raw.
        synthesizer.SetChannelGain(0, 100f);
        Assert.Equal(VoiceSynthesizer.MaxChannelGain, synthesizer.GetChannelGain(0));
    }

    private static VoiceSnapshotEntry CreateEntry(int voiceId, int targetChannel, float gain, float frequency)
    {
        return new VoiceSnapshotEntry
        {
            VoiceId = voiceId,
            TargetChannel = targetChannel,
            Gain = gain,
            Frequency = frequency,
        };
    }
}
