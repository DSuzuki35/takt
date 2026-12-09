using System;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Owns the preallocated live, fallback, and dynamics-preview traces for a scope control.
/// </summary>
internal sealed class DynamicsTraceBuffer
{
    internal float[] Raw { get; } = new float[ChannelScopeTap.PointCapacity];
    internal float[] Live { get; } = new float[ChannelScopeTap.PointCapacity];
    internal float[] Preview { get; } = new float[ChannelScopeTap.PointCapacity];

    internal bool IsDemo { get; private set; } = true;

    /// <summary>Gets whether the selected trace changed during the most recent refresh.</summary>
    internal bool TraceChanged { get; private set; }

    internal DynamicsTraceBuffer()
    {
        DynamicsPreview.FillDemoSignal(Raw);
        Recompute(1f, MixDynamics.DefaultHeadroomDecibels, MixDynamics.DefaultLimiterKneePercent);
    }

    /// <summary>
    /// Refreshes the live buffer and selects it only when it contains usable, finite signal.
    /// </summary>
    /// <returns><see langword="true" /> when the selected mode changed.</returns>
    internal bool Refresh(Func<string, int, float[], bool>? source, string deviceId, int localChannel)
    {
        bool wasDemo = IsDemo;
        Array.Clear(Live);
        bool hasLiveSignal = source != null
            && source(deviceId, localChannel, Live)
            && DynamicsPreview.HasUsableSignal(Live, Live.Length);
        if (hasLiveSignal)
        {
            TraceChanged = wasDemo || !SamplesEqual(Raw, Live);
            if (TraceChanged)
            {
                Array.Copy(Live, Raw, Raw.Length);
            }
            IsDemo = false;
        }
        else
        {
            TraceChanged = !wasDemo;
            if (TraceChanged)
            {
                DynamicsPreview.FillDemoSignal(Raw);
            }
            IsDemo = true;
        }

        return wasDemo != IsDemo;
    }

    /// <summary>Applies the production dynamics transform to the selected raw trace.</summary>
    internal void Recompute(float channelGain, float headroomDecibels, float limiterKneePercent)
    {
        DynamicsPreview.Transform(
            Raw,
            Raw.Length,
            channelGain,
            headroomDecibels,
            limiterKneePercent,
            Preview);
    }

    private static bool SamplesEqual(float[] first, float[] second)
    {
        for (int index = 0; index < first.Length; index++)
        {
            if (BitConverter.SingleToInt32Bits(first[index]) != BitConverter.SingleToInt32Bits(second[index]))
            {
                return false;
            }
        }

        return true;
    }
}
