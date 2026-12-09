using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Publishes complete voice snapshots through the shared-memory seqlock.
/// </summary>
public sealed unsafe class SnapshotWriter : IDisposable
{
    private readonly MappedViewPointer _view;
    private readonly EventWaitHandle? _snapshotSignal;
    private bool _disposed;

    /// <summary>
    /// Creates a snapshot writer over a complete TAKT mapping view.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    public SnapshotWriter(MemoryMappedViewAccessor accessor)
        : this(accessor, null)
    {
    }

    /// <summary>
    /// Creates a snapshot writer over a complete mapping and an optional wake event.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    /// <param name="snapshotSignal">Event to signal after each complete publication.</param>
    public SnapshotWriter(MemoryMappedViewAccessor accessor, EventWaitHandle? snapshotSignal)
    {
        _view = new MappedViewPointer(accessor, MappedFileLayout.TotalSize);
        _snapshotSignal = snapshotSignal;
    }

    /// <summary>
    /// Publishes a timestamped, bounded voice snapshot.
    /// </summary>
    /// <param name="channelMapVersion">Generation of the channel map used to index this snapshot.</param>
    /// <param name="qpcTimestamp">Query-performance-counter timestamp for the snapshot.</param>
    /// <param name="entries">Preallocated source entries. The first <paramref name="count"/> entries are published.</param>
    /// <param name="count">Number of entries to publish.</param>
    public void Publish(long channelMapVersion, long qpcTimestamp, VoiceSnapshotEntry[] entries, int count)
    {
        ThrowIfDisposed();

        if (entries == null)
        {
            throw new ArgumentNullException(nameof(entries));
        }

        if ((uint)count > ProtocolConstants.MaxVoices || count > entries.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Snapshot count exceeds the fixed voice capacity.");
        }

        long sequence = Volatile.Read(ref *(long*)(_view.Pointer + IpcHeader.SnapshotSequenceOffset));
        if ((sequence & 1) != 0)
        {
            sequence++;
        }

        long writingSequence = sequence + 1;
        Volatile.Write(ref *(long*)(_view.Pointer + IpcHeader.SnapshotSequenceOffset), writingSequence);

        Volatile.Write(ref *(long*)(_view.Pointer + MappedFileLayout.VoiceSnapshotChannelMapVersionOffset), channelMapVersion);
        Volatile.Write(ref *(long*)(_view.Pointer + MappedFileLayout.VoiceSnapshotTimestampOffset), qpcTimestamp);
        Volatile.Write(ref *(int*)(_view.Pointer + MappedFileLayout.VoiceSnapshotCountOffset), count);

        byte* destination = _view.Pointer + MappedFileLayout.VoiceSnapshotEntriesOffset;
        for (int index = 0; index < count; index++)
        {
            *(VoiceSnapshotEntry*)(destination + (index * MappedFileLayout.VoiceSnapshotEntrySize)) = entries[index];
        }

        Volatile.Write(ref *(long*)(_view.Pointer + IpcHeader.SnapshotSequenceOffset), writingSequence + 1);
        _snapshotSignal?.Set();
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
            throw new ObjectDisposedException(nameof(SnapshotWriter));
        }
    }
}
