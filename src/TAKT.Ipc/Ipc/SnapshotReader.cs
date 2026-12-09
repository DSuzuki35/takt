using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Reads the newest complete voice snapshot from the shared-memory seqlock.
/// </summary>
public sealed unsafe class SnapshotReader : IDisposable
{
    private readonly MappedViewPointer _view;
    private long _lastSequence;
    private bool _disposed;

    /// <summary>
    /// Creates a snapshot reader over a complete TAKT mapping view.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    public SnapshotReader(MemoryMappedViewAccessor accessor)
    {
        _view = new MappedViewPointer(accessor, MappedFileLayout.TotalSize);
    }

    /// <summary>
    /// Copies the newest complete snapshot into a caller-owned buffer.
    /// </summary>
    /// <param name="destination">Preallocated destination buffer for the snapshot entries.</param>
    /// <param name="channelMapVersion">Receives the generation of the map used to index this snapshot.</param>
    /// <param name="qpcTimestamp">Receives the published QPC timestamp.</param>
    /// <param name="count">Receives the number of copied entries.</param>
    /// <returns><see langword="true"/> for a new, internally consistent snapshot; otherwise <see langword="false"/>.</returns>
    public bool TryRead(VoiceSnapshotEntry[] destination, out long channelMapVersion, out long qpcTimestamp, out int count)
    {
        ThrowIfDisposed();

        if (destination == null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        channelMapVersion = 0;
        qpcTimestamp = 0;
        count = 0;

        long firstSequence = Volatile.Read(ref *(long*)(_view.Pointer + IpcHeader.SnapshotSequenceOffset));
        if ((firstSequence & 1) != 0 || firstSequence == _lastSequence)
        {
            return false;
        }

        int publishedCount = Volatile.Read(ref *(int*)(_view.Pointer + MappedFileLayout.VoiceSnapshotCountOffset));
        if ((uint)publishedCount > ProtocolConstants.MaxVoices || publishedCount > destination.Length)
        {
            return false;
        }

        long publishedChannelMapVersion = Volatile.Read(ref *(long*)(_view.Pointer + MappedFileLayout.VoiceSnapshotChannelMapVersionOffset));
        long publishedTimestamp = Volatile.Read(ref *(long*)(_view.Pointer + MappedFileLayout.VoiceSnapshotTimestampOffset));
        byte* source = _view.Pointer + MappedFileLayout.VoiceSnapshotEntriesOffset;
        for (int index = 0; index < publishedCount; index++)
        {
            destination[index] = *(VoiceSnapshotEntry*)(source + (index * MappedFileLayout.VoiceSnapshotEntrySize));
        }

        long secondSequence = Volatile.Read(ref *(long*)(_view.Pointer + IpcHeader.SnapshotSequenceOffset));
        if (firstSequence != secondSequence || (secondSequence & 1) != 0)
        {
            return false;
        }

        _lastSequence = secondSequence;
        channelMapVersion = publishedChannelMapVersion;
        qpcTimestamp = publishedTimestamp;
        count = publishedCount;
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
            throw new ObjectDisposedException(nameof(SnapshotReader));
        }
    }
}
