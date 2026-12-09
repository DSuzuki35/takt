using System;
using System.Collections.Generic;
using System.Threading;

using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace TAKT.App.Audio;

/// <summary>
/// Immutable description of an active render endpoint.
/// </summary>
public sealed class AudioDeviceInfo
{
    /// <summary>
    /// Creates a render-endpoint description.
    /// </summary>
    /// <param name="id">Stable Windows endpoint ID.</param>
    /// <param name="name">Friendly endpoint name.</param>
    /// <param name="channelCount">Number of channels in the endpoint mix format.</param>
    public AudioDeviceInfo(string id, string name, int channelCount)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("A device endpoint ID is required.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A device name is required.", nameof(name));
        }

        if (channelCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount, "A device must expose at least one channel.");
        }

        Id = id;
        Name = name;
        ChannelCount = channelCount;
    }

    /// <summary>
    /// Stable Windows endpoint ID used for persistence.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Current friendly endpoint name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Number of channels in the endpoint mix format.
    /// </summary>
    public int ChannelCount { get; }
}

/// <summary>
/// Enumerates active Windows render endpoints for the app settings and audio layer.
/// Enumeration results are cached; the cache is invalidated by Windows endpoint
/// notifications or an explicit <see cref="Refresh" />, so callers may read cheaply
/// at any frequency without touching COM.
/// </summary>
public sealed class DeviceCatalog : IDisposable
{
    private readonly object _enumerationGate = new();
    private readonly EndpointNotificationClient _notificationClient;
    private readonly bool _notificationsRegistered;
    private MMDeviceEnumerator? _enumerator;
    private DeviceSnapshot _snapshot = DeviceSnapshot.Empty;
    private int _includeAsioDevices;
    private int _dirty = 1;
    private int _disposed;

    /// <summary>
    /// Creates a device catalog backed by the Windows Core Audio enumerator.
    /// </summary>
    public DeviceCatalog()
    {
        _enumerator = new MMDeviceEnumerator();

        // The callback instance must stay strongly rooted for the catalog's lifetime and
        // must be registered before the first enumeration so no change can slip between
        // "enumerate" and "start listening".
        _notificationClient = new EndpointNotificationClient(this);
        try
        {
            _notificationsRegistered = _enumerator.RegisterEndpointNotificationCallback(_notificationClient) == 0;
        }
        catch
        {
            _notificationsRegistered = false;
        }

        if (!_notificationsRegistered)
        {
            // Automatic device-change refresh is disabled for this session; the explicit
            // Refresh action still re-enumerates.
            System.Diagnostics.Trace.WriteLine("TAKT: endpoint notification registration failed; device changes need a manual refresh.");
        }
    }

    /// <summary>
    /// Raised (on an arbitrary COM thread) whenever Windows reports an endpoint change.
    /// Subscribers must marshal and coalesce; the catalog itself does no COM work here.
    /// </summary>
    public event EventHandler? DevicesChanged;

    /// <summary>
    /// Gets the current active render endpoints from the cache, re-enumerating only
    /// when a change notification or <see cref="Refresh" /> marked the cache dirty.
    /// </summary>
    /// <returns>Endpoint descriptions keyed by their stable endpoint IDs.</returns>
    public IReadOnlyList<AudioDeviceInfo> GetRenderDevices()
    {
        return EnsureFreshSnapshot().Devices;
    }

    /// <summary>
    /// Gets the stable ID of the current multimedia default render endpoint from the cache.
    /// </summary>
    /// <returns>The default endpoint ID, or <see langword="null"/> when Windows has no default render endpoint.</returns>
    public string? GetDefaultRenderDeviceId()
    {
        return EnsureFreshSnapshot().DefaultDeviceId;
    }

    /// <summary>
    /// Forces the next read to re-enumerate, for the explicit user-facing Refresh action.
    /// </summary>
    public void Refresh()
    {
        Volatile.Write(ref _dirty, 1);
    }

    /// <summary>
    /// Gets or sets whether installed ASIO drivers appear alongside Windows render endpoints.
    /// </summary>
    /// <remarks>
    /// Off unless the user opted in: enumerating ASIO loads third-party driver code (see
    /// <see cref="AsioDeviceCatalog" />). Changing it re-enumerates and notifies, so the
    /// device rows and engine reconciliation pick the change up through the existing path.
    /// </remarks>
    public bool IncludeAsioDevices
    {
        get => Volatile.Read(ref _includeAsioDevices) != 0;
        set
        {
            int next = value ? 1 : 0;
            if (Interlocked.Exchange(ref _includeAsioDevices, next) == next)
            {
                return;
            }

            OnEndpointsChanged();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_enumerationGate)
        {
            if (_enumerator != null)
            {
                // NAudio's Dispose() releases the COM enumerator but does not unregister
                // the callback; unregister explicitly first.
                if (_notificationsRegistered)
                {
                    try
                    {
                        if (_enumerator.UnregisterEndpointNotificationCallback(_notificationClient) != 0)
                        {
                            System.Diagnostics.Trace.WriteLine("TAKT: endpoint notification unregistration reported failure.");
                        }
                    }
                    catch
                    {
                        // The enumerator may already be torn down during shutdown.
                    }
                }

                _enumerator.Dispose();
                _enumerator = null;
            }
        }

        GC.SuppressFinalize(this);
    }

    private DeviceSnapshot EnsureFreshSnapshot()
    {
        if (Volatile.Read(ref _dirty) == 0)
        {
            return Volatile.Read(ref _snapshot);
        }

        lock (_enumerationGate)
        {
            MMDeviceEnumerator enumerator = _enumerator ?? throw new ObjectDisposedException(nameof(DeviceCatalog));
            if (Volatile.Read(ref _dirty) == 0)
            {
                return Volatile.Read(ref _snapshot);
            }

            // Clear the flag before enumerating so a notification arriving mid-enumeration
            // re-dirties the cache instead of being lost.
            Volatile.Write(ref _dirty, 0);
            try
            {
                Volatile.Write(ref _snapshot, Enumerate(enumerator, Volatile.Read(ref _snapshot), IncludeAsioDevices));
            }
            catch
            {
                // Enumeration can race endpoint removal; keep the last-known-good snapshot
                // and retry on the next read.
                Volatile.Write(ref _dirty, 1);
            }

            return Volatile.Read(ref _snapshot);
        }
    }

    private static DeviceSnapshot Enumerate(MMDeviceEnumerator enumerator, DeviceSnapshot previous, bool includeAsio)
    {
        var devices = new List<AudioDeviceInfo>();
        foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                // MMDevice.AudioClient activates a new COM audio client on every access;
                // dispose the temporary client instead of leaking one per enumeration.
                int channelCount;
                using (AudioClient audioClient = device.AudioClient)
                {
                    channelCount = audioClient.MixFormat.Channels;
                }

                if (channelCount > 0 && channelCount <= TAKT.Ipc.Protocol.ProtocolConstants.MaxChannels)
                {
                    devices.Add(new AudioDeviceInfo(device.ID, device.FriendlyName, channelCount));
                }
            }
        }

        // Appended after the endpoints so an ASIO driver never displaces a device the user
        // already has enabled, and never becomes the default output (it cannot be one).
        if (includeAsio)
        {
            devices.AddRange(AsioDeviceCatalog.Enumerate());
        }

        string? defaultDeviceId;
        try
        {
            using MMDevice defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultDeviceId = defaultDevice.ID;
        }
        catch
        {
            // The lookup can fail transiently during device churn; keep the last-known
            // default rather than clearing it (there may genuinely be none on first run,
            // in which case the previous value is already null).
            defaultDeviceId = previous.DefaultDeviceId;
        }

        return new DeviceSnapshot(devices, defaultDeviceId);
    }

    private void OnEndpointsChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Volatile.Write(ref _dirty, 1);
        try
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // Notification observers must never propagate into the COM callback.
        }
    }

    /// <summary>
    /// Immutable device list plus default-endpoint ID published as one atomic snapshot.
    /// </summary>
    private sealed class DeviceSnapshot
    {
        public static readonly DeviceSnapshot Empty = new(Array.Empty<AudioDeviceInfo>(), null);

        public DeviceSnapshot(IReadOnlyList<AudioDeviceInfo> devices, string? defaultDeviceId)
        {
            Devices = devices;
            DefaultDeviceId = defaultDeviceId;
        }

        public IReadOnlyList<AudioDeviceInfo> Devices { get; }

        public string? DefaultDeviceId { get; }
    }

    /// <summary>
    /// Endpoint-notification sink. Callbacks arrive on arbitrary COM threads and must be
    /// non-blocking: each one only marks the cache dirty and raises the changed event.
    /// </summary>
    private sealed class EndpointNotificationClient : IMMNotificationClient
    {
        private readonly DeviceCatalog _owner;

        public EndpointNotificationClient(DeviceCatalog owner)
        {
            _owner = owner;
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _owner.OnEndpointsChanged();

        public void OnDeviceAdded(string pwstrDeviceId) => _owner.OnEndpointsChanged();

        public void OnDeviceRemoved(string deviceId) => _owner.OnEndpointsChanged();

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render)
            {
                _owner.OnEndpointsChanged();
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // Only keys that can change what the catalog publishes. Reacting to every key
            // meant TAKT's own exclusive-stream opens — which change endpoint format
            // properties — drove refreshes, and a refresh can restart engines, which opens
            // more streams. See EndpointPropertyFilter for why the set is this narrow.
            if (EndpointPropertyFilter.IsRelevant(key))
            {
                _owner.OnEndpointsChanged();
            }
        }
    }
}
