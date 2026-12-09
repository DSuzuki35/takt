using System;
using System.Threading;

using TAKT.Ipc.Protocol;

namespace TAKT.App.Audio;

/// <summary>
/// Pure phase-continuous additive voice synthesizer with preallocated state and targets.
/// </summary>
public sealed class VoiceSynthesizer
{
    /// <summary>
    /// Default synthesis sample rate in hertz.
    /// </summary>
    public const int DefaultSampleRate = 48000;

    /// <summary>Largest linear channel-gain multiplier the synthesizer will honor.</summary>
    public const float MaxChannelGain = 4f;

    private readonly int _channelCount;
    private readonly GainRamp _gainRamp;
    private readonly VoiceState[] _voicePool;
    private readonly SnapshotTargets[] _targetBuffers;
    private readonly float[] _channelGains;
    private float _mixHeadroomDecibels = MixDynamics.DefaultHeadroomDecibels;
    private float _headroomCoefficient = MixDynamics.GetHeadroomCoefficient(MixDynamics.DefaultHeadroomDecibels);
    private float _limiterKneePercent = MixDynamics.DefaultLimiterKneePercent;
    private int _publishedBufferIndex;
    private int _readingBufferIndex = -1;
    private int _consumedBufferIndex = -1;
    private long _nextSnapshotId;
    private int _heartbeatStale;

    /// <summary>
    /// Creates a device-independent synthesizer.
    /// </summary>
    /// <param name="sampleRate">Output sample rate in hertz.</param>
    /// <param name="channelCount">Number of output channels.</param>
    /// <param name="attackMilliseconds">Causal attack duration.</param>
    /// <param name="releaseMilliseconds">Causal release duration.</param>
    public VoiceSynthesizer(
        int sampleRate = DefaultSampleRate,
        int channelCount = 2,
        double attackMilliseconds = GainRamp.DefaultAttackMilliseconds,
        double releaseMilliseconds = GainRamp.DefaultReleaseMilliseconds)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        }

        if (channelCount <= 0 || channelCount > ProtocolConstants.MaxChannels)
        {
            throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount, "Channel count exceeds the fixed protocol capacity.");
        }

        _channelCount = channelCount;
        SampleRate = sampleRate;
        _channelGains = new float[channelCount];
        Array.Fill(_channelGains, 1f);
        _gainRamp = new GainRamp(sampleRate, attackMilliseconds, releaseMilliseconds);
        _voicePool = new VoiceState[ProtocolConstants.MaxVoices];
        for (int index = 0; index < _voicePool.Length; index++)
        {
            _voicePool[index] = new VoiceState(sampleRate, channelCount, _gainRamp);
        }

        _targetBuffers = new[]
        {
            new SnapshotTargets(),
            new SnapshotTargets(),
        };
    }

    /// <summary>
    /// Gets the fixed sample rate used by this synthesizer.
    /// </summary>
    public int SampleRate { get; }

    /// <summary>
    /// Gets the number of interleaved output channels.
    /// </summary>
    public int ChannelCount => _channelCount;

    /// <summary>
    /// Gets the configured attack/release sample counts.
    /// </summary>
    public GainRamp GainRamp => _gainRamp;

    /// <summary>
    /// Sets the linear output gain for one channel. The render path multiplies every
    /// rendered sample on that channel by this value before the final clamp, so it acts as a
    /// per-channel output trim. Non-finite values are ignored; the value is clamped to
    /// <c>[0, <see cref="MaxChannelGain"/>]</c>. Thread-safe with the render thread: a single
    /// aligned float write is atomic and only affects subsequent samples.
    /// </summary>
    /// <param name="channel">Zero-based output channel.</param>
    /// <param name="gain">Linear gain multiplier (1.0 = unity).</param>
    public void SetChannelGain(int channel, float gain)
    {
        if ((uint)channel >= (uint)_channelCount || float.IsNaN(gain) || float.IsInfinity(gain))
        {
            return;
        }

        Volatile.Write(ref _channelGains[channel], Math.Clamp(gain, 0f, MaxChannelGain));
    }

    /// <summary>
    /// Gets the linear output gain currently applied to one channel.
    /// </summary>
    /// <param name="channel">Zero-based output channel.</param>
    /// <returns>The channel's linear gain multiplier, or 1.0 when out of range.</returns>
    public float GetChannelGain(int channel)
    {
        return (uint)channel < (uint)_channelCount ? Volatile.Read(ref _channelGains[channel]) : 1f;
    }

    /// <summary>Sets global mix headroom without interrupting the audio callback.</summary>
    public void SetMixHeadroomDecibels(float decibels)
    {
        float sanitized = MixDynamics.SanitizeHeadroomDecibels(decibels);
        Volatile.Write(ref _mixHeadroomDecibels, sanitized);
        Volatile.Write(ref _headroomCoefficient, MixDynamics.GetHeadroomCoefficient(sanitized));
    }

    /// <summary>Gets the currently active global mix headroom in decibels.</summary>
    public float GetMixHeadroomDecibels() => Volatile.Read(ref _mixHeadroomDecibels);

    /// <summary>Sets the memoryless limiter knee without interrupting the audio callback.</summary>
    public void SetLimiterKneePercent(float percent)
    {
        Volatile.Write(ref _limiterKneePercent, MixDynamics.SanitizeLimiterKneePercent(percent));
    }

    /// <summary>Gets the currently active limiter knee percentage.</summary>
    public float GetLimiterKneePercent() => Volatile.Read(ref _limiterKneePercent);

    /// <summary>
    /// Gets the number of assigned voices, including voices in release.
    /// </summary>
    public int ActiveVoiceCount
    {
        get
        {
            int count = 0;
            for (int index = 0; index < _voicePool.Length; index++)
            {
                if (_voicePool[index].IsAssigned)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>
    /// Gets whether any assigned voice currently contributes to one output channel.
    /// </summary>
    /// <param name="channel">Zero-based output channel.</param>
    /// <returns><see langword="true"/> when the channel has audible voice gain.</returns>
    public bool IsChannelActive(int channel)
    {
        if ((uint)channel >= _channelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel is outside this synthesizer.");
        }

        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned && _voicePool[index].GetCurrentGain(channel) > 0f)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Coalesces and publishes a caller-owned snapshot into the inactive target buffer.
    /// </summary>
    /// <param name="entries">Source snapshot entries.</param>
    /// <param name="count">Number of source entries.</param>
    /// <returns><see langword="false"/> only when the inactive buffer is being consumed.</returns>
    public bool SubmitSnapshot(VoiceSnapshotEntry[] entries, int count)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if ((uint)count > ProtocolConstants.MaxVoices || count > entries.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Snapshot count exceeds the fixed voice capacity.");
        }

        int publishedIndex = Volatile.Read(ref _publishedBufferIndex);
        int writeIndex = publishedIndex == 0 ? 1 : 0;
        if (Volatile.Read(ref _readingBufferIndex) == writeIndex)
        {
            return false;
        }

        SnapshotTargets targets = _targetBuffers[writeIndex];
        targets.Reset();
        for (int index = 0; index < count; index++)
        {
            VoiceSnapshotEntry entry = entries[index];
            if ((uint)entry.TargetChannel >= _channelCount || float.IsNaN(entry.Gain) || float.IsInfinity(entry.Gain))
            {
                continue;
            }

            int targetIndex = targets.FindOrAdd(entry.VoiceId);
            if (targetIndex < 0)
            {
                continue;
            }

            int gainOffset = targetIndex * ProtocolConstants.MaxChannels;
            float gain = Math.Max(0f, entry.Gain);
            int channel = entry.TargetChannel;
            targets.ChannelMasks[targetIndex] |= 1u << channel;
            if (gain > targets.ChannelGains[gainOffset + channel])
            {
                targets.ChannelGains[gainOffset + channel] = gain;
            }

            targets.Frequencies[targetIndex] = float.IsNaN(entry.Frequency) || float.IsInfinity(entry.Frequency)
                ? 0f
                : Math.Max(0f, entry.Frequency);
        }

        targets.SnapshotId = Interlocked.Increment(ref _nextSnapshotId);
        Volatile.Write(ref _heartbeatStale, 0);
        Volatile.Write(ref _publishedBufferIndex, writeIndex);
        return true;
    }

    /// <summary>
    /// Renders additive interleaved float samples into a caller-provided buffer.
    /// </summary>
    /// <param name="destination">Interleaved output buffer.</param>
    /// <param name="sampleCount">Number of frames to render.</param>
    /// <returns><see langword="true"/> when any voice rendered; <see langword="false"/> for pure silence.</returns>
    public bool Render(float[] destination, int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (sampleCount < 0 || (long)sampleCount * _channelCount > destination.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount, "Output buffer is too small for the requested frame count.");
        }

        return Render(destination, 0, sampleCount);
    }

    /// <summary>
    /// Renders interleaved float samples into a caller-provided buffer segment.
    /// </summary>
    /// <param name="destination">Interleaved output buffer.</param>
    /// <param name="destinationOffset">Starting sample offset in <paramref name="destination"/>.</param>
    /// <param name="sampleCount">Number of frames to render.</param>
    /// <returns><see langword="true"/> when any voice rendered; <see langword="false"/> for pure silence.</returns>
    public bool Render(float[] destination, int destinationOffset, int sampleCount)
    {
        bool rendered = RenderAdditive(destination, destinationOffset, sampleCount);
        if (rendered)
        {
            ApplyMixDynamics(destination, destinationOffset, sampleCount);
        }

        CompleteRender();
        return rendered;
    }

    /// <summary>
    /// Renders the raw additive mix into a caller-owned buffer. Call <see cref="ApplyMixDynamics"/>
    /// and <see cref="CompleteRender"/> after an optional lock-free pre-dynamics observer.
    /// </summary>
    public bool RenderAdditive(float[] destination, int destinationOffset, int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (destinationOffset < 0 || sampleCount < 0 || (long)destinationOffset + ((long)sampleCount * _channelCount) > destination.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount, "Output buffer is too small for the requested frame count.");
        }

        int outputLength = sampleCount * _channelCount;
        Array.Clear(destination, destinationOffset, outputLength);
        if (Volatile.Read(ref _heartbeatStale) != 0)
        {
            ReleaseAllVoices(Volatile.Read(ref _nextSnapshotId));
        }

        ApplyPublishedTargets();

        // The idle decision must come AFTER consuming published targets: a freshly
        // published snapshot may assign a voice this very callback. Release tails count
        // as assigned and keep rendering until their causal ramp completes.
        bool anyAssigned = false;
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned)
            {
                anyAssigned = true;
                break;
            }
        }

        if (!anyAssigned)
        {
            // Destination is already zeroed; skip the per-sample render work.
            return false;
        }

        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned)
            {
                _voicePool[index].RenderAdditive(destination, destinationOffset, sampleCount, _channelCount);
            }
        }

        return true;
    }

    /// <summary>Applies global headroom, channel trim, and soft limiting to an additive buffer.</summary>
    public void ApplyMixDynamics(float[] destination, int destinationOffset, int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destinationOffset < 0 || sampleCount < 0 || (long)destinationOffset + ((long)sampleCount * _channelCount) > destination.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount, "Output buffer is too small for the requested frame count.");
        }

        int outputLength = sampleCount * _channelCount;
        float headroomCoefficient = _headroomCoefficient;
        float limiterKneePercent = _limiterKneePercent;
        // The channel cursor tracks the interleaved position so each sample is scaled by its
        // own channel. Plain reads retain the callback's existing lock-free, allocation-free
        // behavior; concurrent scalar updates become audible at a buffer boundary at worst.
        int channelCursor = 0;
        for (int index = destinationOffset; index < destinationOffset + outputLength; index++)
        {
            float headroomAdjusted = destination[index] * headroomCoefficient;
            float channelAdjusted = headroomAdjusted * _channelGains[channelCursor];
            destination[index] = MixDynamics.ApplyLimiter(channelAdjusted, limiterKneePercent);
            if (++channelCursor == _channelCount)
            {
                channelCursor = 0;
            }
        }
    }

    /// <summary>Releases pool slots whose causal tails completed during the current buffer.</summary>
    public void CompleteRender()
    {
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned && _voicePool[index].IsSilent)
            {
                _voicePool[index].Clear();
            }
        }

    }

    /// <summary>
    /// Marks the producer heartbeat stale and causally releases every voice.
    /// </summary>
    public void FadeAllVoices()
    {
        Volatile.Write(ref _heartbeatStale, 1);
    }

    /// <summary>
    /// Finds a currently assigned voice state without allocating.
    /// </summary>
    /// <param name="voiceId">Stable voice identity.</param>
    /// <param name="voiceState">The assigned state, when present.</param>
    /// <returns><see langword="true"/> when the voice is assigned.</returns>
    public bool TryGetVoiceState(int voiceId, out VoiceState? voiceState)
    {
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned && _voicePool[index].VoiceId == voiceId)
            {
                voiceState = _voicePool[index];
                return true;
            }
        }

        voiceState = null;
        return false;
    }

    private void ReleaseAllVoices(long snapshotId)
    {
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned)
            {
                _voicePool[index].Release(snapshotId);
            }
        }
    }

    /// <summary>
    /// Gets a voice's current maximum channel gain, or zero when it is not assigned.
    /// </summary>
    /// <param name="voiceId">Stable voice identity.</param>
    /// <returns>The current gain.</returns>
    public float GetCurrentGain(int voiceId)
    {
        return TryGetVoiceState(voiceId, out VoiceState? voiceState) ? voiceState!.CurrentGain : 0f;
    }

    private void ApplyPublishedTargets()
    {
        int publishedIndex = Volatile.Read(ref _publishedBufferIndex);
        if (publishedIndex == _consumedBufferIndex)
        {
            return;
        }

        Volatile.Write(ref _readingBufferIndex, publishedIndex);
        SnapshotTargets targets = _targetBuffers[publishedIndex];
        long snapshotId = targets.SnapshotId;

        if (Volatile.Read(ref _heartbeatStale) != 0)
        {
            ReleaseAllVoices(snapshotId);
        }
        else
        {
            for (int index = 0; index < targets.Count; index++)
            {
                VoiceState? voice = FindVoice(targets.VoiceIds[index]);
                if (voice == null)
                {
                    voice = AllocateVoice(targets.VoiceIds[index]);
                }

                if (voice != null)
                {
                    voice.ApplySnapshot(
                        snapshotId,
                        targets.ChannelMasks[index],
                        targets.ChannelGains,
                        index * ProtocolConstants.MaxChannels,
                        targets.Frequencies[index]);
                }
            }

            for (int index = 0; index < _voicePool.Length; index++)
            {
                if (_voicePool[index].IsAssigned && _voicePool[index].LastSeenSnapshot != snapshotId)
                {
                    _voicePool[index].Release(snapshotId);
                }
            }
        }

        _consumedBufferIndex = publishedIndex;
        Volatile.Write(ref _readingBufferIndex, -1);
    }

    private VoiceState? FindVoice(int voiceId)
    {
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (_voicePool[index].IsAssigned && _voicePool[index].VoiceId == voiceId)
            {
                return _voicePool[index];
            }
        }

        return null;
    }

    private VoiceState? AllocateVoice(int voiceId)
    {
        for (int index = 0; index < _voicePool.Length; index++)
        {
            if (!_voicePool[index].IsAssigned)
            {
                _voicePool[index].Assign(voiceId);
                return _voicePool[index];
            }
        }

        return null;
    }

    private sealed class SnapshotTargets
    {
        public readonly int[] VoiceIds = new int[ProtocolConstants.MaxVoices];
        public readonly uint[] ChannelMasks = new uint[ProtocolConstants.MaxVoices];
        public readonly float[] Frequencies = new float[ProtocolConstants.MaxVoices];
        public readonly float[] ChannelGains = new float[ProtocolConstants.MaxVoices * ProtocolConstants.MaxChannels];
        public int Count;
        public long SnapshotId;

        public void Reset()
        {
            Array.Clear(ChannelMasks, 0, ChannelMasks.Length);
            Array.Clear(Frequencies, 0, Frequencies.Length);
            Array.Clear(ChannelGains, 0, ChannelGains.Length);
            Count = 0;
        }

        public int FindOrAdd(int voiceId)
        {
            for (int index = 0; index < Count; index++)
            {
                if (VoiceIds[index] == voiceId)
                {
                    return index;
                }
            }

            if (Count == VoiceIds.Length)
            {
                return -1;
            }

            int newIndex = Count++;
            VoiceIds[newIndex] = voiceId;
            return newIndex;
        }
    }
}
