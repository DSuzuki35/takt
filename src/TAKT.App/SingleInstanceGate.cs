using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TAKT.App;

/// <summary>
/// Admits one TAKT instance per settings profile and lets later launches raise the
/// window of the instance already running.
/// </summary>
/// <remarks>
/// Without this, "Start with SimHub" plus a manual launch (or a second SimHub start) puts
/// two instances on the same hardware. They fight over the same endpoints in WASAPI
/// exclusive mode — the loser's devices simply fail to open — and both write the same
/// settings file last-writer-wins, so whichever exits last silently overwrites the other's
/// device selection and gains.
/// </remarks>
public sealed class SingleInstanceGate : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activationEvent;
    private RegisteredWaitHandle? _activationRegistration;
    private int _disposed;

    private SingleInstanceGate(Mutex mutex, EventWaitHandle activationEvent)
    {
        _mutex = mutex;
        _activationEvent = activationEvent;
    }

    /// <summary>
    /// Raised on a thread-pool thread when another launch asks for the window. Handlers
    /// must marshal to the UI thread themselves.
    /// </summary>
    public event EventHandler? ActivationRequested;

    /// <summary>
    /// Claims the single-instance slot for a settings profile.
    /// </summary>
    /// <remarks>
    /// Scoped by settings path rather than globally so that an instance pointed at an
    /// isolated profile — which is how the render self-test runs — never collides with the
    /// user's running app.
    /// </remarks>
    /// <param name="settingsPath">Path identifying the profile this instance would use.</param>
    /// <param name="gate">The claimed gate, when this call won.</param>
    /// <returns><see langword="true"/> when this process may continue starting.</returns>
    public static bool TryAcquire(string settingsPath, out SingleInstanceGate? gate)
    {
        ArgumentNullException.ThrowIfNull(settingsPath);

        string scope = BuildScope(settingsPath);
        var mutex = new Mutex(initiallyOwned: true, @"Local\TAKT.Instance." + scope, out bool createdNew);
        var activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TAKT.Activate." + scope);

        if (!createdNew)
        {
            // Ask the running instance to show itself, then stand down.
            try
            {
                activationEvent.Set();
            }
            catch (Exception exception) when (exception is ObjectDisposedException or UnauthorizedAccessException)
            {
                // The other instance is exiting; nothing useful left to signal.
            }

            activationEvent.Dispose();
            mutex.Dispose();
            gate = null;
            return false;
        }

        gate = new SingleInstanceGate(mutex, activationEvent);
        gate.BeginListening();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _activationRegistration?.Unregister(null);
        _activationRegistration = null;
        _activationEvent.Dispose();

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not the owning thread during an abnormal shutdown; disposing still frees it.
        }

        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Derives a filesystem-safe, collision-resistant scope name from the settings path.
    /// </summary>
    /// <param name="settingsPath">Path identifying the profile.</param>
    /// <returns>A hex scope suffix for the kernel object names.</returns>
    private static string BuildScope(string settingsPath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(settingsPath.ToUpperInvariant()));
        var builder = new StringBuilder(16);
        for (int index = 0; index < 8; index++)
        {
            builder.Append(hash[index].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private void BeginListening()
    {
        _activationRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            (_, timedOut) =>
            {
                if (timedOut || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                try
                {
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                }
                catch
                {
                    // A failed activation must never take down the running instance.
                }
            },
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }
}
