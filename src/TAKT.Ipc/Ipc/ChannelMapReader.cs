using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Reads the newest complete app-published channel map.
/// </summary>
public sealed unsafe class ChannelMapReader : IDisposable
{
    private readonly MappedViewPointer _view;
    private long _lastSequence;
    private bool _disposed;

    /// <summary>
    /// Creates a channel-map reader over a complete TAKT mapping view.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    public ChannelMapReader(MemoryMappedViewAccessor accessor)
    {
        _view = new MappedViewPointer(accessor, MappedFileLayout.TotalSize);
    }

    /// <summary>
    /// Copies the newest complete channel map into a caller-owned buffer.
    /// </summary>
    /// <param name="destination">Preallocated destination buffer for channel entries.</param>
    /// <param name="count">Receives the number of copied channels.</param>
    /// <param name="version">Receives the published channel-map version.</param>
    /// <returns><see langword="true"/> for a new, internally consistent map; otherwise <see langword="false"/>.</returns>
    public bool TryRead(ChannelMapEntry[] destination, out int count, out long version)
    {
        ThrowIfDisposed();

        if (destination == null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        count = 0;
        version = 0;

        long firstSequence = Volatile.Read(ref *(long*)(_view.Pointer + MappedFileLayout.ChannelMapSequenceOffset));
        if ((firstSequence & 1) != 0 || firstSequence == _lastSequence)
        {
            return false;
        }

        int publishedCount = Volatile.Read(ref *(int*)(_view.Pointer + MappedFileLayout.ChannelMapCountOffset));
        if ((uint)publishedCount > ProtocolConstants.MaxChannels || publishedCount > destination.Length)
        {
            return false;
        }

        byte* source = _view.Pointer + MappedFileLayout.ChannelMapEntriesOffset;
        for (int index = 0; index < publishedCount; index++)
        {
            destination[index] = *(ChannelMapEntry*)(source + (index * MappedFileLayout.ChannelMapEntrySize));
        }

        long publishedVersion = Volatile.Read(ref *(long*)(_view.Pointer + IpcHeader.ChannelMapVersionOffset));
        long secondSequence = Volatile.Read(ref *(long*)(_view.Pointer + MappedFileLayout.ChannelMapSequenceOffset));
        if (firstSequence != secondSequence || (secondSequence & 1) != 0)
        {
            return false;
        }

        _lastSequence = secondSequence;
        count = publishedCount;
        version = publishedVersion;
        return true;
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
            throw new ObjectDisposedException(nameof(ChannelMapReader));
        }
    }
}
