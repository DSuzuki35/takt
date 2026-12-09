using System.Runtime.InteropServices;

namespace TAKT.Ipc.Protocol;

/// <summary>
/// One voice in the latest-state snapshot exchanged between SimHub and the app.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct VoiceSnapshotEntry
{
    /// <summary>
    /// Byte offset of <see cref="VoiceId"/>.
    /// </summary>
    public const int VoiceIdOffset = 0;

    /// <summary>
    /// Byte offset of <see cref="TargetChannel"/>.
    /// </summary>
    public const int TargetChannelOffset = 4;

    /// <summary>
    /// Byte offset of <see cref="Gain"/>.
    /// </summary>
    public const int GainOffset = 8;

    /// <summary>
    /// Byte offset of <see cref="Frequency"/>.
    /// </summary>
    public const int FrequencyOffset = 12;

    /// <summary>
    /// Stable identity of the voice, independent of snapshot list order.
    /// </summary>
    [FieldOffset(VoiceIdOffset)]
    public int VoiceId;

    /// <summary>
    /// Channel-pool index targeted by this voice.
    /// </summary>
    [FieldOffset(TargetChannelOffset)]
    public int TargetChannel;

    /// <summary>
    /// Target tone gain.
    /// </summary>
    [FieldOffset(GainOffset)]
    public float Gain;

    /// <summary>
    /// Target tone frequency in hertz.
    /// </summary>
    [FieldOffset(FrequencyOffset)]
    public float Frequency;
}
