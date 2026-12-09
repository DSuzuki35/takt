using System;
using System.Collections.Generic;

namespace TAKT.App.Audio;

/// <summary>
/// What one engine is configured for, free of the engine itself.
/// </summary>
/// <remarks>
/// Descriptors rather than engines so the whole decision is testable without a device.
/// </remarks>
public sealed class EngineDescriptor
{
    /// <summary>Creates an engine descriptor.</summary>
    /// <param name="deviceId">Stable endpoint ID.</param>
    /// <param name="channelCount">Channels the engine drives.</param>
    /// <param name="latencyMilliseconds">Configured exclusive buffer latency.</param>
    public EngineDescriptor(string deviceId, int channelCount, int latencyMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        DeviceId = deviceId;
        ChannelCount = channelCount;
        LatencyMilliseconds = latencyMilliseconds;
    }

    /// <summary>Gets the stable endpoint ID.</summary>
    public string DeviceId { get; }

    /// <summary>Gets the channel count.</summary>
    public int ChannelCount { get; }

    /// <summary>Gets the configured exclusive buffer latency in milliseconds.</summary>
    public int LatencyMilliseconds { get; }

    /// <summary>Gets whether another descriptor configures the same engine.</summary>
    /// <param name="other">The descriptor to compare against.</param>
    /// <returns><see langword="true" /> when nothing about the engine would change.</returns>
    public bool Matches(EngineDescriptor other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(DeviceId, other.DeviceId, StringComparison.Ordinal)
            && ChannelCount == other.ChannelCount
            && LatencyMilliseconds == other.LatencyMilliseconds;
    }
}

/// <summary>
/// Which engines to keep, build, and tear down.
/// </summary>
public sealed class EngineReconciliationResult
{
    /// <summary>Creates a reconciliation result.</summary>
    /// <param name="retain">Endpoint IDs whose engines keep running untouched.</param>
    /// <param name="create">Descriptors for engines that must be built.</param>
    /// <param name="dispose">Endpoint IDs whose engines must be torn down.</param>
    public EngineReconciliationResult(
        IReadOnlyList<string> retain,
        IReadOnlyList<EngineDescriptor> create,
        IReadOnlyList<string> dispose)
    {
        Retain = retain;
        Create = create;
        Dispose = dispose;
    }

    /// <summary>Gets endpoint IDs whose engines keep running untouched.</summary>
    public IReadOnlyList<string> Retain { get; }

    /// <summary>Gets descriptors for engines that must be built.</summary>
    public IReadOnlyList<EngineDescriptor> Create { get; }

    /// <summary>Gets endpoint IDs whose engines must be torn down.</summary>
    public IReadOnlyList<string> Dispose { get; }

    /// <summary>Gets whether anything about the engine set changes.</summary>
    public bool HasChanges => Create.Count > 0 || Dispose.Count > 0;
}

/// <summary>
/// Decides the smallest set of engine changes that reaches a desired configuration.
/// </summary>
/// <remarks>
/// v0.6.6 disposed and recreated <em>every</em> engine on any change, which reopens every
/// exclusive stream — and a stream reopen is the event that makes the hardware this feature
/// exists for drop to 50%. So a rename, a buffer-size edit on one device, or a transiently
/// short enumeration would reset the volume on devices that had not changed at all, and each
/// reopen generates the endpoint property notifications that trigger the next refresh.
/// Reconciling instead of restarting keeps untouched devices playing and takes that loop away.
/// </remarks>
public static class EngineReconciliation
{
    /// <summary>
    /// Plans the change from the current engine set to the desired one.
    /// </summary>
    /// <param name="current">Descriptors of the engines that exist now.</param>
    /// <param name="desired">Descriptors of the engines that should exist, in pool order.</param>
    /// <returns>Disjoint retain, create, and dispose sets.</returns>
    public static EngineReconciliationResult Plan(
        IReadOnlyList<EngineDescriptor> current,
        IReadOnlyList<EngineDescriptor> desired)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(desired);

        var retain = new List<string>();
        var create = new List<EngineDescriptor>();
        var dispose = new List<string>();

        var desiredById = new Dictionary<string, EngineDescriptor>(StringComparer.Ordinal);
        foreach (EngineDescriptor descriptor in desired)
        {
            desiredById[descriptor.DeviceId] = descriptor;
        }

        var currentById = new Dictionary<string, EngineDescriptor>(StringComparer.Ordinal);
        foreach (EngineDescriptor descriptor in current)
        {
            currentById[descriptor.DeviceId] = descriptor;

            // Gone from the desired set, or configured differently: either way this engine
            // cannot be carried over. A changed channel count or latency needs a new stream.
            if (!desiredById.TryGetValue(descriptor.DeviceId, out EngineDescriptor? target)
                || !descriptor.Matches(target))
            {
                dispose.Add(descriptor.DeviceId);
            }
        }

        // Walk the desired set in order so the created engines and the retained ones can be
        // reassembled in pool order — device ordinal drives the A.1/B.2 labels published to
        // SimHub, so a reordering here would silently rename every channel.
        foreach (EngineDescriptor descriptor in desired)
        {
            if (currentById.TryGetValue(descriptor.DeviceId, out EngineDescriptor? existing)
                && existing.Matches(descriptor))
            {
                retain.Add(descriptor.DeviceId);
            }
            else
            {
                create.Add(descriptor);
            }
        }

        return new EngineReconciliationResult(retain, create, dispose);
    }
}
