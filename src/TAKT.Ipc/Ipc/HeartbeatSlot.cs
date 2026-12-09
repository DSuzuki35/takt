using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

using Microsoft.Win32.SafeHandles;

namespace TAKT.Ipc.Ipc;

/// <summary>
/// Atomic heartbeat access to one 64-bit counter in the IPC header.
/// </summary>
public sealed unsafe class HeartbeatSlot : IDisposable
{
    private readonly MappedViewPointer _view;
    private readonly int _offset;
    private bool _disposed;

    /// <summary>
    /// Creates a heartbeat slot over an aligned header heartbeat offset.
    /// </summary>
    /// <param name="accessor">Accessor for the complete memory-mapped view.</param>
    /// <param name="offset">Byte offset of the heartbeat counter.</param>
    public HeartbeatSlot(MemoryMappedViewAccessor accessor, int offset)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Heartbeat offsets cannot be negative.");
        }

        if ((offset & (sizeof(long) - 1)) != 0)
        {
            throw new ArgumentException("Heartbeat offsets must be 8-byte aligned.", nameof(offset));
        }

        _view = new MappedViewPointer(accessor, offset + sizeof(long));
        _offset = offset;
    }

    /// <summary>
    /// Byte offset of this heartbeat counter in the mapping.
    /// </summary>
    public int Offset => _offset;

    /// <summary>
    /// Increments and returns this heartbeat counter.
    /// </summary>
    /// <returns>The counter value after the increment.</returns>
    public long Beat()
    {
        ThrowIfDisposed();
        return Interlocked.Increment(ref *(long*)(_view.Pointer + _offset));
    }

    /// <summary>
    /// Reads this heartbeat counter with acquire semantics.
    /// </summary>
    /// <returns>The current heartbeat value.</returns>
    public long Read()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref *(long*)(_view.Pointer + _offset));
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
            throw new ObjectDisposedException(nameof(HeartbeatSlot));
        }
    }
}

internal sealed unsafe class MappedViewPointer : IDisposable
{
    private readonly SafeMemoryMappedViewHandle _handle;
    private byte* _pointer;
    private bool _disposed;

    public MappedViewPointer(MemoryMappedViewAccessor accessor, long requiredBytes)
    {
        if (accessor == null)
        {
            throw new ArgumentNullException(nameof(accessor));
        }

        if (requiredBytes < 0 || accessor.Capacity < requiredBytes)
        {
            throw new ArgumentException("The memory-mapped view is smaller than the required IPC layout.", nameof(accessor));
        }

        _handle = accessor.SafeMemoryMappedViewHandle;
        byte* pointer = null;
        _handle.AcquirePointer(ref pointer);
        _pointer = pointer + accessor.PointerOffset;
    }

    public byte* Pointer
    {
        get
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(MappedViewPointer));
            }

            return _pointer;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.ReleasePointer();
        _pointer = null;
    }
}
