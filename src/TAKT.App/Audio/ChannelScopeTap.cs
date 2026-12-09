using System;
using System.Threading;

namespace TAKT.App.Audio;

/// <summary>
/// Captures a decimated, signed peak envelope for each local output channel.
/// </summary>
public sealed class ChannelScopeTap
{
    /// <summary>Number of points retained for each channel.</summary>
    /// <remarks>
    /// PointCapacity * FramesPerPoint frames are retained, so at the 48 kHz default
    /// output rate the scope shows the last 480 * 200 / 48000 = 2.0 seconds of audio.
    /// </remarks>
    public const int PointCapacity = 480;

    private const int FramesPerPoint = 200;

    private readonly int _channelCount;
    private readonly float[] _ring;
    private readonly float[] _peakValues;
    private int _framesInPoint;
    private long _writeSequence;
    private long _publishedSequence;

    /// <summary>Creates a tap sized for the endpoint's interleaved channel count.</summary>
    /// <param name="channelCount">Number of channels in each rendered frame.</param>
    public ChannelScopeTap(int channelCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);

        _channelCount = channelCount;
        _ring = new float[channelCount * PointCapacity];
        _peakValues = new float[channelCount];
    }

    /// <summary>
    /// Appends rendered interleaved frames from the single audio writer, publishing one
    /// signed peak sample per channel for each decimation window.
    /// </summary>
    /// <param name="interleavedSamples">Rendered interleaved samples.</param>
    /// <param name="offset">First sample offset in <paramref name="interleavedSamples" />.</param>
    /// <param name="frameCount">Number of interleaved frames to append.</param>
    public void Append(float[] interleavedSamples, int offset, int frameCount)
    {
        int sampleIndex = offset;
        for (int frame = 0; frame < frameCount; frame++)
        {
            for (int channel = 0; channel < _channelCount; channel++)
            {
                float sample = interleavedSamples[sampleIndex + channel];
                if (MathF.Abs(sample) > MathF.Abs(_peakValues[channel]))
                {
                    _peakValues[channel] = sample;
                }
            }

            sampleIndex += _channelCount;
            _framesInPoint++;
            if (_framesInPoint < FramesPerPoint)
            {
                continue;
            }

            long sequence = _writeSequence;
            int slot = (int)(sequence % PointCapacity);
            for (int channel = 0; channel < _channelCount; channel++)
            {
                _ring[(channel * PointCapacity) + slot] = _peakValues[channel];
                _peakValues[channel] = 0f;
            }

            _writeSequence = sequence + 1;
            Volatile.Write(ref _publishedSequence, _writeSequence);
            _framesInPoint = 0;
        }
    }

    /// <summary>
    /// Advances the scope timeline for frames known to be pure silence without touching
    /// sample data. Peaks accumulated in a partial decimation window before the silence
    /// still publish at their normal 200-frame boundary; subsequent windows publish as
    /// zeros from the untouched (reset) peak accumulators.
    /// </summary>
    /// <param name="frameCount">Number of silent frames rendered.</param>
    public void AppendSilence(int frameCount)
    {
        for (int frame = 0; frame < frameCount; frame++)
        {
            _framesInPoint++;
            if (_framesInPoint < FramesPerPoint)
            {
                continue;
            }

            long sequence = _writeSequence;
            int slot = (int)(sequence % PointCapacity);
            for (int channel = 0; channel < _channelCount; channel++)
            {
                _ring[(channel * PointCapacity) + slot] = _peakValues[channel];
                _peakValues[channel] = 0f;
            }

            _writeSequence = sequence + 1;
            Volatile.Write(ref _publishedSequence, _writeSequence);
            _framesInPoint = 0;
        }
    }

    /// <summary>
    /// Copies the newest retained points oldest-to-newest into a caller-owned buffer.
    /// Unfilled capacity is represented by a leading flat baseline.
    /// </summary>
    /// <param name="localChannel">Zero-based channel index.</param>
    /// <param name="destination">Destination sample buffer.</param>
    /// <returns><see langword="true" /> when at least one stable point was copied.</returns>
    public bool TryCopy(int localChannel, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if ((uint)localChannel >= (uint)_channelCount || destination.Length == 0)
        {
            return false;
        }

        int destinationCapacity = Math.Min(destination.Length, PointCapacity);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long published = Volatile.Read(ref _publishedSequence);
            if (published == 0)
            {
                return false;
            }

            int pointCount = (int)Math.Min((long)destinationCapacity, published);
            int destinationStart = destination.Length - pointCount;
            Array.Clear(destination, 0, destination.Length);

            long firstSequence = published - pointCount;
            int ringOffset = localChannel * PointCapacity;
            for (int point = 0; point < pointCount; point++)
            {
                int slot = (int)((firstSequence + point) % PointCapacity);
                destination[destinationStart + point] = _ring[ringOffset + slot];
            }

            if (Volatile.Read(ref _publishedSequence) == published)
            {
                return true;
            }
        }

        return false;
    }
}
