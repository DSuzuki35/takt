using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Publishes the app-owned channel map through its seqlock and version counter.
/// </summary>
public sealed unsafe class ChannelMapWriter : IDisposable
{
    private readonly MappedViewPointer _view;
    private bool _disposed;

    /// <summary>
    /// Creates a channel-map writer over a complete TAKT mapping view.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    public ChannelMapWriter(MemoryMappedViewAccessor accessor)
    {
        _view = new MappedViewPointer(accessor, MappedFileLayout.TotalSize);
    }

    /// <summary>
    /// Publishes a bounded channel map and increments the header map version.
    /// </summary>
    /// <param name="entries">Preallocated source entries. The first <paramref name="count"/> entries are published.</param>
    /// <param name="count">Number of channels to publish.</param>
    /// <returns>The new channel-map version.</returns>
    public long Publish(ChannelMapEntry[] entries, int count)
    {
        ThrowIfDisposed();

        if (entries == null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        if ((uint)count > ProtocolConstants.MaxChannels || count > entries.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Channel-map count exceeds the fixed channel capacity.");
        }

        long sequence = Volatile.Read(ref *(long*)(_view.Pointer + MappedFileLayout.ChannelMapSequenceOffset));
        if ((sequence & 1) != 0)
        {
            sequence++;
        }

        long writingSequence = sequence + 1;
        Volatile.Write(ref *(long*)(_view.Pointer + MappedFileLayout.ChannelMapSequenceOffset), writingSequence);

        Volatile.Write(ref *(int*)(_view.Pointer + MappedFileLayout.ChannelMapCountOffset), count);
        byte* destination = _view.Pointer + MappedFileLayout.ChannelMapEntriesOffset;
        for (int index = 0; index < count; index++)
        {
            *(ChannelMapEntry*)(destination + (index * MappedFileLayout.ChannelMapEntrySize)) = entries[index];
        }

        long version = Volatile.Read(ref *(long*)(_view.Pointer + IpcHeader.ChannelMapVersionOffset)) + 1;
        Volatile.Write(ref *(long*)(_view.Pointer + IpcHeader.ChannelMapVersionOffset), version);
        Volatile.Write(ref *(long*)(_view.Pointer + MappedFileLayout.ChannelMapSequenceOffset), writingSequence + 1);
        return version;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _view.Dispose();
        GC.SuppressFinalize(this);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ChannelMapWriter));
        }
    }
}
