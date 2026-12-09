namespace TAKT.Plugin.ShakeItAdapter;

internal readonly struct ToneCandidate
{
    internal ToneCandidate(int voiceId, int targetChannel, float gain, float frequency, bool isPreemptive)
    {
        VoiceId = voiceId;
        TargetChannel = targetChannel;
        Gain = gain;
        Frequency = frequency;
        IsPreemptive = isPreemptive;
    }

    internal int VoiceId { get; }

    internal int TargetChannel { get; }

    internal float Gain { get; }

    internal float Frequency { get; }

    internal bool IsPreemptive { get; }
}

internal static class ToneSelection
{
    internal static int SelectPositiveAndApplyPreemption(ToneCandidate[] candidates, int count)
    {
        int positiveCount = 0;
        bool hasPreemptiveTone = false;
        for (int index = 0; index < count; index++)
        {
            ToneCandidate candidate = candidates[index];
            if (!(candidate.Gain > 0f))
            {
                continue;
            }

            candidates[positiveCount++] = candidate;
            hasPreemptiveTone |= candidate.IsPreemptive;
        }

        if (!hasPreemptiveTone)
        {
            return positiveCount;
        }

        int selectedCount = 0;
        for (int index = 0; index < positiveCount; index++)
        {
            ToneCandidate candidate = candidates[index];
            if (candidate.IsPreemptive)
            {
                candidates[selectedCount++] = candidate;
            }
        }

        return selectedCount;
    }
}
