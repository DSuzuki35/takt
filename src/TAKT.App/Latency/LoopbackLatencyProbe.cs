using System;
using System.Diagnostics;
using System.Threading;

using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TAKT.App.Latency;

/// <summary>
/// Detects the first non-silent buffer captured from one endpoint's shared-mode loopback.
/// </summary>
public sealed class LoopbackLatencyProbe : IDisposable
{
    private const float NonSilentThreshold = 0.001f;

    private readonly MMDeviceEnumerator _deviceEnumerator;
    private readonly MMDevice _device;
    private WasapiLoopbackCapture? _capture;
    private long _clickQpc;
    private int _armed;
    private int _disposed;

    /// <summary>Creates a probe for the specified render endpoint.</summary>
    /// <param name="deviceId">Stable Windows endpoint ID.</param>
    public LoopbackLatencyProbe(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("A device endpoint ID is required.", nameof(deviceId));
        }

        _deviceEnumerator = new MMDeviceEnumerator();
        try
        {
            _device = _deviceEnumerator.GetDevice(deviceId);
        }
        catch
        {
            _deviceEnumerator.Dispose();
            throw;
        }
    }

    /// <summary>Raised from the capture callback when output is detected.</summary>
    public event Action<double>? Detected;

    /// <summary>
    /// Starts a fresh loopback capture and waits for non-silent audio after the supplied click.
    /// </summary>
    /// <param name="clickQpc">Click timestamp in the Stopwatch clock domain.</param>
    public void Start(long clickQpc)
    {
        ThrowIfDisposed();
        if (clickQpc <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clickQpc), clickQpc, "A positive Stopwatch timestamp is required.");
        }

        Stop();
        Volatile.Write(ref _clickQpc, clickQpc);
        Volatile.Write(ref _armed, 1);

        try
        {
            var capture = new WasapiLoopbackCapture(_device);
            capture.DataAvailable += OnDataAvailable;
            _capture = capture;
            capture.StartRecording();
        }
        catch
        {
            WasapiLoopbackCapture? capture = _capture;
            _capture = null;
            if (capture != null)
            {
                capture.DataAvailable -= OnDataAvailable;
                try
                {
                    capture.Dispose();
                }
                catch
                {
                    // Startup cleanup is best effort after a capture failure.
                }
            }

            Volatile.Write(ref _armed, 0);
            throw;
        }
    }

    /// <summary>Stops the current capture and disarms detection.</summary>
    public void Stop()
    {
        Volatile.Write(ref _armed, 0);
        WasapiLoopbackCapture? capture = _capture;
        _capture = null;
        if (capture == null)
        {
            return;
        }

        capture.DataAvailable -= OnDataAvailable;
        try
        {
            capture.StopRecording();
        }
        catch
        {
            // A capture that has already stopped is safe to dispose.
        }

        try
        {
            capture.Dispose();
        }
        catch
        {
            // Disposal is best effort after a device invalidation.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _device.Dispose();
        _deviceEnumerator.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        try
        {
            if (Volatile.Read(ref _armed) == 0
                || args.BytesRecorded <= 0
                || !HasNonSilentSample(args.Buffer, args.BytesRecorded, ((WasapiLoopbackCapture)sender!).WaveFormat))
            {
                return;
            }

            long captureQpc = Stopwatch.GetTimestamp();
            long clickQpc = Volatile.Read(ref _clickQpc);
            if (captureQpc < clickQpc || Interlocked.Exchange(ref _armed, 0) == 0)
            {
                return;
            }

            double latencyMs = (captureQpc - clickQpc) * 1000.0 / Stopwatch.Frequency;
            try
            {
                Detected?.Invoke(latencyMs);
            }
            catch
            {
                // Observers must never break NAudio's capture thread.
            }
        }
        catch
        {
            // Device/callback failures are reported as a timeout by the coordinator.
        }
    }

    private static bool HasNonSilentSample(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format is WaveFormatExtensible extensible
                && extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));

        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            return false;
        }

        int sampleCount = bytesRecorded / bytesPerSample;
        for (int sample = 0; sample < sampleCount; sample++)
        {
            int offset = sample * bytesPerSample;
            float magnitude = isFloat
                ? Math.Abs(BitConverter.ToSingle(buffer, offset))
                : ReadPcmMagnitude(buffer, offset, bytesPerSample);
            if (magnitude > NonSilentThreshold)
            {
                return true;
            }
        }

        return false;
    }

    private static float ReadPcmMagnitude(byte[] buffer, int offset, int bytesPerSample)
    {
        return bytesPerSample switch
        {
            1 => Math.Abs((buffer[offset] - 128) / 128f),
            2 => Math.Abs(BitConverter.ToInt16(buffer, offset) / 32768f),
            3 => Math.Abs(Read24BitSample(buffer, offset) / 8388608f),
            4 => Math.Abs(BitConverter.ToInt32(buffer, offset) / 2147483648f),
            _ => 0f,
        };
    }

    private static int Read24BitSample(byte[] buffer, int offset)
    {
        int sample = buffer[offset]
            | (buffer[offset + 1] << 8)
            | (buffer[offset + 2] << 16);
        return (sample & 0x00800000) != 0 ? sample | unchecked((int)0xFF000000) : sample;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
