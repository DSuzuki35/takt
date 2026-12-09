namespace TAKT.Ipc.Protocol;

/// <summary>
/// Constants shared by both sides of the TAKT IPC contract.
/// </summary>
public static class ProtocolConstants
{
    /// <summary>
    /// ASCII "TAKT", used to identify a TAKT mapping.
    /// </summary>
    public const uint Magic = 0x54414B54;

    /// <summary>
    /// Version of the fixed-layout IPC contract.
    /// </summary>
    public const int ProtocolVersion = 3;

    /// <summary>
    /// Maximum number of channels in the channel map.
    /// </summary>
    public const int MaxChannels = 32;

    /// <summary>
    /// Maximum number of voices in a voice snapshot.
    /// </summary>
    public const int MaxVoices = 256;

    /// <summary>
    /// Maximum number of UTF-16 characters in a channel name.
    /// </summary>
    public const int MaxChannelNameChars = 32;
}
