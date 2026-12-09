using TAKT.Ipc.Protocol;

namespace TAKT.Plugin.ShakeItAdapter;

internal static unsafe class ChannelMapChangeClassifier
{
    internal static ChannelMapChangeKind Classify(
        ChannelMapEntry[] previous,
        int previousCount,
        ChannelMapEntry[] current,
        int currentCount)
    {
        if (previousCount != currentCount)
        {
            return ChannelMapChangeKind.Structural;
        }

        bool namesChanged = false;
        for (int index = 0; index < currentCount; index++)
        {
            if (previous[index].DeviceOrdinal != current[index].DeviceOrdinal ||
                previous[index].ChannelIndex != current[index].ChannelIndex)
            {
                return ChannelMapChangeKind.Structural;
            }

            if (!NamesEqual(previous[index], current[index]))
            {
                namesChanged = true;
            }
        }

        return namesChanged ? ChannelMapChangeKind.NamesOnly : ChannelMapChangeKind.Unchanged;
    }

    private static bool NamesEqual(ChannelMapEntry left, ChannelMapEntry right)
    {
        for (int index = 0; index < ProtocolConstants.MaxChannelNameChars; index++)
        {
            if (left.Name[index] != right.Name[index])
            {
                return false;
            }
        }

        return true;
    }
}
