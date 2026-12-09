namespace TAKT.App.Audio;

/// <summary>
/// One entry in the flattened app-to-plugin channel pool.
/// </summary>
public sealed class AudioChannelInfo
{
    /// <summary>Creates a flattened channel description.</summary>
    public AudioChannelInfo(int poolIndex, string deviceId, int deviceOrdinal, int localChannelIndex, string stableLabel, string displayName, float gain = 1f)
    {
        PoolIndex = poolIndex;
        DeviceId = deviceId;
        DeviceOrdinal = deviceOrdinal;
        LocalChannelIndex = localChannelIndex;
        StableLabel = stableLabel;
        DisplayName = displayName;
        Gain = gain;
    }

    /// <summary>Zero-based channel index in the IPC pool.</summary>
    public int PoolIndex { get; }

    /// <summary>Stable owning endpoint ID.</summary>
    public string DeviceId { get; }

    /// <summary>Zero-based ordinal of the owning enabled device.</summary>
    public int DeviceOrdinal { get; }

    /// <summary>Zero-based channel index on the owning device.</summary>
    public int LocalChannelIndex { get; }

    /// <summary>Stable pool label independent of the editable display name.</summary>
    public string StableLabel { get; }

    /// <summary>User-visible channel name.</summary>
    public string DisplayName { get; }

    /// <summary>Linear output gain multiplier applied to this channel (1.0 = unity).</summary>
    public float Gain { get; }
}
