using System;
using System.Collections.Generic;

namespace TAKT.App.Audio;

/// <summary>
/// Preallocated state for one coalesced voice and its per-channel gain targets.
/// </summary>
public sealed class VoiceState
{
    private const double TwoPi = Math.PI * 2.0;

    private readonly int _channelCount;
    private readonly int _sampleRate;
    private readonly GainRamp _gainRamp;
    private readonly float[] _currentGains;
    private readonly float[] _targetGains;
    private readonly float[] _rampSteps;
    private readonly int[] _rampRemaining;
    private bool _isAssigned;
    private int _voiceId;
    private uint _channelMask;
    private double _phase;
    private float _frequency;
    private long _lastSeenSnapshot;

    /// <summary>
    /// Creates a voice state with preallocated per-channel ramp storage.
    /// </summary>
    /// <param name="sampleRate">Samples per second used by the phase accumulator.</param>
    /// <param name="channelCount">Number of channels this synthesizer renders.</param>
    /// <param name="gainRamp">Attack and release ramp configuration.</param>
    public VoiceState(int sampleRate, int channelCount, GainRamp gainRamp)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        }

        if (channelCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount, "Channel count must be positive.");
        }

        _sampleRate = sampleRate;
        _channelCount = channelCount;
        _gainRamp = gainRamp;
        _currentGains = new float[channelCount];
        _targetGains = new float[channelCount];
        _rampSteps = new float[channelCount];
        _rampRemaining = new int[channelCount];
    }

    /// <summary>
    /// Gets whether this pool slot currently owns a voice ID.
    /// </summary>
    public bool IsAssigned => _isAssigned;

    /// <summary>
    /// Gets the stable voice identity.
    /// </summary>
    public int VoiceId => _voiceId;

    /// <summary>
    /// Gets the target channel bitmask for this voice.
    /// </summary>
    public uint ChannelMask => _channelMask;

    /// <summary>
    /// Gets the phase accumulator in radians.
    /// </summary>
    public double Phase => _phase;

    /// <summary>
    /// Gets the current oscillator frequency in hertz.
    /// </summary>
    public float Frequency => _frequency;

    /// <summary>
    /// Gets the latest snapshot generation in which this voice appeared.
    /// </summary>
    public long LastSeenSnapshot => _lastSeenSnapshot;

    /// <summary>
    /// Gets the greatest current gain across this voice's channels.
    /// </summary>
    public float CurrentGain => GetMaximum(_currentGains);

    /// <summary>
    /// Gets the greatest target gain across this voice's channels.
    /// </summary>
    public float TargetGain => GetMaximum(_targetGains);

    /// <summary>
    /// Gets the per-channel target gains without allocating a copy.
    /// </summary>
    public IReadOnlyList<float> PerChannelGains => _targetGains;

    /// <summary>
    /// Gets the current gain for one channel.
    /// </summary>
    /// <param name="channel">Zero-based channel index.</param>
    /// <returns>The current causally-ramped gain.</returns>
    public float GetCurrentGain(int channel)
    {
        ValidateChannel(channel);
        return _currentGains[channel];
    }

    /// <summary>
    /// Gets the target gain for one channel.
    /// </summary>
    /// <param name="channel">Zero-based channel index.</param>
    /// <returns>The target gain.</returns>
    public float GetTargetGain(int channel)
    {
        ValidateChannel(channel);
        return _targetGains[channel];
    }

    internal void Assign(int voiceId)
    {
        Clear();
        _isAssigned = true;
        _voiceId = voiceId;
        _phase = GetInitialPhase(voiceId);
    }

    internal void ApplySnapshot(long snapshotId, uint channelMask, float[] targetGains, int targetOffset, float frequency)
    {
        _channelMask = channelMask;
        _frequency = frequency;
        _lastSeenSnapshot = snapshotId;

        for (int channel = 0; channel < _channelCount; channel++)
        {
            float target = (channelMask & (1u << channel)) != 0 ? targetGains[targetOffset + channel] : 0f;
            SetTarget(channel, target);
        }
    }

    internal void Release(long snapshotId)
    {
        _channelMask = 0;
        _lastSeenSnapshot = snapshotId;

        for (int channel = 0; channel < _channelCount; channel++)
        {
            SetTarget(channel, 0f);
        }
    }

    internal void RenderAdditive(float[] destination, int destinationOffset, int sampleCount, int outputChannelCount)
    {
        if (!_isAssigned || IsSilent)
        {
            return;
        }

        double phaseIncrement = TwoPi * _frequency / _sampleRate;
        for (int sample = 0; sample < sampleCount; sample++)
        {
            float oscillator = (float)Math.Sin(_phase);
            int outputOffset = destinationOffset + (sample * outputChannelCount);
            for (int channel = 0; channel < _channelCount; channel++)
            {
                float gain = AdvanceGain(channel);
                destination[outputOffset + channel] += oscillator * gain;
            }

            _phase += phaseIncrement;
            if (_phase >= TwoPi || _phase <= -TwoPi)
            {
                _phase %= TwoPi;
            }
        }
    }

    internal bool IsSilent
    {
        get
        {
            for (int channel = 0; channel < _channelCount; channel++)
            {
                if (_currentGains[channel] != 0f || _targetGains[channel] != 0f)
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal void Clear()
    {
        Array.Clear(_currentGains, 0, _currentGains.Length);
        Array.Clear(_targetGains, 0, _targetGains.Length);
        Array.Clear(_rampSteps, 0, _rampSteps.Length);
        Array.Clear(_rampRemaining, 0, _rampRemaining.Length);
        _isAssigned = false;
        _voiceId = 0;
        _channelMask = 0;
        _phase = 0;
        _frequency = 0;
        _lastSeenSnapshot = 0;
    }

    private float AdvanceGain(int channel)
    {
        int remaining = _rampRemaining[channel];
        if (remaining == 0)
        {
            return _currentGains[channel];
        }

        float next = _currentGains[channel] + _rampSteps[channel];
        remaining--;
        if (remaining == 0)
        {
            next = _targetGains[channel];
        }

        _rampRemaining[channel] = remaining;
        _currentGains[channel] = next;
        return next;
    }

    private void SetTarget(int channel, float target)
    {
        if (_targetGains[channel] == target)
        {
            return;
        }

        int sampleCount = _gainRamp.GetSampleCount(_currentGains[channel], target);
        _targetGains[channel] = target;
        _rampRemaining[channel] = sampleCount;
        _rampSteps[channel] = _gainRamp.GetStep(_currentGains[channel], target);
    }

    private void ValidateChannel(int channel)
    {
        if ((uint)channel >= _channelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel is outside this voice state.");
        }
    }

    private static float GetMaximum(float[] values)
    {
        float maximum = 0f;
        for (int index = 0; index < values.Length; index++)
        {
            maximum = Math.Max(maximum, values[index]);
        }

        return maximum;
    }

    private static double GetInitialPhase(int voiceId)
    {
        // SplitMix-style integer finalizer: stable across processes and allocation-free, so
        // one voice ID always starts at one decorrelated oscillator position.
        uint hash = unchecked((uint)voiceId);
        hash ^= hash >> 16;
        hash *= 0x7feb352dU;
        hash ^= hash >> 15;
        hash *= 0x846ca68bU;
        hash ^= hash >> 16;

        // The half-step avoids mapping any voice to exactly zero while remaining in [0, 2π).
        return ((hash + 0.5d) / 4294967296d) * TwoPi;
    }
}
