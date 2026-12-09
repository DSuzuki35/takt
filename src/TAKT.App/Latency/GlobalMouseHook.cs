using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace TAKT.App.Latency;

/// <summary>
/// Captures the next left-button click anywhere in the interactive desktop.
/// </summary>
public sealed class GlobalMouseHook : IDisposable
{
    private const int WhMouseLl = 14;
    // Time from button-UP: SimHub's Test button (WPF) fires its Click on release, not press,
    // so arming on button-down would fold the user's click-hold time (~50 ms) into every result.
    private const int WmLButtonUp = 0x0202;

    private readonly Dispatcher _dispatcher;
    private readonly LowLevelMouseProc _hookProc;
    private readonly Action _raiseClickCaptured;
    private IntPtr _hookHandle;
    private long _capturedQpc;
    private int _armed;
    private int _disposed;

    /// <summary>
    /// Prepares the hook for the supplied WPF dispatcher thread. The low-level hook is
    /// installed only while armed (see <see cref="Arm" />) so it never processes
    /// system-wide mouse input during normal use.
    /// </summary>
    public GlobalMouseHook(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();

        _dispatcher = dispatcher;
        _hookProc = OnHookMessage;
        _raiseClickCaptured = RaiseClickCaptured;
    }

    /// <summary>Raised on the installing WPF dispatcher after a click is captured.</summary>
    public event EventHandler<ClickCapturedEventArgs>? ClickCaptured;

    /// <summary>Gets whether the next left-button click is currently armed.</summary>
    public bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>Installs the hook and arms the next left-button click.</summary>
    public void Arm()
    {
        ThrowIfDisposed();
        _dispatcher.VerifyAccess();
        Volatile.Write(ref _capturedQpc, 0);
        if (_hookHandle == IntPtr.Zero)
        {
            _hookHandle = SetWindowsHookEx(WhMouseLl, _hookProc, GetModuleHandle(null), 0);
            if (_hookHandle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The global mouse hook could not be installed.");
            }
        }

        Volatile.Write(ref _armed, 1);
    }

    /// <summary>Disarms and uninstalls the hook so it stops processing mouse input.</summary>
    public void Disarm()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _dispatcher.VerifyAccess();
        Volatile.Write(ref _armed, 0);
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _armed, 0);
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }

        GC.SuppressFinalize(this);
    }

    private IntPtr OnHookMessage(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0
            && wParam == (IntPtr)WmLButtonUp
            && Interlocked.Exchange(ref _armed, 0) != 0)
        {
            Volatile.Write(ref _capturedQpc, Stopwatch.GetTimestamp());
            try
            {
                if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                {
                    _dispatcher.BeginInvoke(_raiseClickCaptured, DispatcherPriority.Input);
                }
            }
            catch
            {
                // The dispatcher can be shutting down while the system delivers a hook message.
            }
        }

        return CallNextHookEx(_hookHandle, code, wParam, lParam);
    }

    private void RaiseClickCaptured()
    {
        long clickQpc = Volatile.Read(ref _capturedQpc);
        if (clickQpc != 0)
        {
            ClickCaptured?.Invoke(this, new ClickCapturedEventArgs(clickQpc));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int hookId,
        LowLevelMouseProc callback,
        IntPtr moduleHandle,
        uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hookHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hookHandle, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}

/// <summary>QPC timestamp captured by <see cref="GlobalMouseHook" />.</summary>
public sealed class ClickCapturedEventArgs : EventArgs
{
    /// <summary>Creates click-capture event data.</summary>
    public ClickCapturedEventArgs(long clickQpc)
    {
        ClickQpc = clickQpc;
    }

    /// <summary>Gets the click timestamp in the Stopwatch clock domain.</summary>
    public long ClickQpc { get; }
}
