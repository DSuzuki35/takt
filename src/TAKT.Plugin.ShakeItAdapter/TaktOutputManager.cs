using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using Newtonsoft.Json;
using TAKT.Ipc.Protocol;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency.UI;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.Outputs;
using SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.Audio.Renderers;

namespace TAKT.Plugin.ShakeItAdapter;

/// <summary>
/// ShakeIt output manager that forwards uncollapsed tone voices to TAKT IPC.
/// </summary>
public sealed class TaktOutputManager : MotorsWithFrequencyOutputManagerBase, IDisposable
{
    private readonly ConditionalWeakTable<IToneRenderer, RendererIdentity> _rendererIdentities = new();
    private readonly ConditionalWeakTable<IToneRenderer, RendererIdentity>.CreateValueCallback _rendererIdentityFactory;
    private readonly PluginIpcService _ipcService;
    private readonly TaktChannelsInfoProvider _channelsInfoProvider;
    private readonly ToneCandidate[] _candidateBuffer = new ToneCandidate[ProtocolConstants.MaxVoices];
    private readonly VoiceSnapshotEntry[] _snapshotBuffer = new VoiceSnapshotEntry[ProtocolConstants.MaxVoices];
    private readonly Dictionary<EffectsContainerBase, MotorsWithFrequencyOutputManagerEffectsChannelsModel> _effectChannelModels =
        new Dictionary<EffectsContainerBase, MotorsWithFrequencyOutputManagerEffectsChannelsModel>();
    private readonly List<LiveEffectsEditor> _liveEffectsEditors = new List<LiveEffectsEditor>();
    private Dispatcher? _effectsUiDispatcher;
    private int _channelMapRefreshPending;
    private int _channelMapSubscriptionActive = 1;
    private int _nextRendererId;
    private long _captureErrors;

    /// <summary>
    /// Creates a production output manager and starts its attach poller.
    /// </summary>
    public TaktOutputManager()
    {
        _ipcService = new PluginIpcService();
        _channelsInfoProvider = new TaktChannelsInfoProvider(_ipcService);
        _rendererIdentityFactory = CreateRendererIdentity;
        ShakeItChannelsInfoProvider = _channelsInfoProvider;
        _channelsInfoProvider.ChannelMapChanged += OnChannelMapChanged;
        _ipcService.Start();
    }

    /// <summary>
    /// Gets the number of renderer failures contained on the SimHub data thread.
    /// </summary>
    [JsonIgnore]
    public long CaptureErrorCount => Interlocked.Read(ref _captureErrors);

    /// <summary>
    /// Gets the plugin IPC service used by this output manager.
    /// </summary>
    [JsonIgnore]
    public PluginIpcService IpcService => _ipcService;

    internal void ConfigureAdapterSettings(AdapterSettings settings, Action<string>? log = null)
    {
        _channelsInfoProvider.ConfigurePersistence(settings);
        _ipcService.SetLogger(log);
    }

    /// <inheritdoc />
    protected override void UpdateOutput(
        bool gameinrace,
        double globalGain,
        IList<EffectOutput> effectOutputs,
        List<IAudioRenderer> renderers)
    {
        int publishedCount = 0;
        long channelMapVersion = 0;

        try
        {
            List<ChannelInformation> channels = _channelsInfoProvider.GetChannelsForSnapshot(this, out channelMapVersion);
            DateTime referenceTime = DateTime.UtcNow;
            int candidateCount = 0;

            for (int index = 0; index < renderers.Count; index++)
            {
                IAudioRenderer audioRenderer = renderers[index];
                try
                {
                    audioRenderer.Update(referenceTime);

                    if (!(audioRenderer is IToneRenderer toneRenderer))
                    {
                        continue;
                    }

                    DeviceChannelActivationSettings settings =
                        audioRenderer.Container.SettingsStore.GetSettings<DeviceChannelActivationSettings>();
                    PlacementChannelsActivation? placementSettings = null;
                    if (settings.Channels.TryGetValue(audioRenderer.Effect.Placement, out PlacementChannelsActivation configuredPlacement))
                    {
                        placementSettings = configuredPlacement;
                    }

                    RendererIdentity identity = _rendererIdentities.GetValue(toneRenderer, _rendererIdentityFactory);
                    double gain = globalGain / 100.0 * toneRenderer.GetCurrentGain() *
                        (double)(float)toneRenderer.Container.GetEffectiveGain() / 100.0;
                    if (!(gain > 0.0))
                    {
                        continue;
                    }

                    float frequency = toneRenderer.GetCurrentFrequency();
                    for (int channelIndex = 0; channelIndex < channels.Count; channelIndex++)
                    {
                        if (placementSettings != null &&
                            placementSettings.Channels.TryGetValue(channelIndex, out ChannelActivation activation) &&
                            !activation.IsEnabled)
                        {
                            continue;
                        }

                        if (candidateCount == _candidateBuffer.Length)
                        {
                            break;
                        }

                        _candidateBuffer[candidateCount++] = new ToneCandidate(
                            identity.Id,
                            channelIndex,
                            (float)gain,
                            frequency,
                            toneRenderer.IsPreemptive);
                    }
                }
                catch (Exception exception)
                {
                    _ = exception;
                    Interlocked.Increment(ref _captureErrors);
                }

                if (candidateCount == _candidateBuffer.Length)
                {
                    break;
                }
            }

            int selectedCount = ToneSelection.SelectPositiveAndApplyPreemption(_candidateBuffer, candidateCount);
            for (int index = 0; index < selectedCount; index++)
            {
                ToneCandidate candidate = _candidateBuffer[index];
                _snapshotBuffer[publishedCount++] = new VoiceSnapshotEntry
                {
                    VoiceId = candidate.VoiceId,
                    TargetChannel = candidate.TargetChannel,
                    Gain = candidate.Gain,
                    Frequency = candidate.Frequency,
                };
            }
        }
        catch (Exception exception)
        {
            _ = exception;
            publishedCount = 0;
            Interlocked.Increment(ref _captureErrors);
        }

        _ipcService.PublishSnapshot(channelMapVersion, Stopwatch.GetTimestamp(), _snapshotBuffer, publishedCount);
    }

    /// <inheritdoc />
    public override void End()
    {
        UnsubscribeFromChannelMapChanges();
        _ipcService.Stop();
        base.End();
    }

    /// <inheritdoc />
    public override void Stop()
    {
        UnsubscribeFromChannelMapChanges();
        _ipcService.Stop();
        base.Stop();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        End();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public override Control GetEmbeddedSettingsControlFor(EffectsContainerBase effectsContainerBase)
    {
        if (effectsContainerBase.IsGroup)
        {
            return null!;
        }

        var control = new MotorsEffectsToChannelsUI
        {
            Model = GetEffectChannelModel(effectsContainerBase),
            EffectsContainerBase = effectsContainerBase,
        };
        RememberLiveEditor(effectsContainerBase, control, null);
        return control;
    }

    /// <inheritdoc />
    public override Control GetEmbeddedSettingsTitleControlFor(EffectsContainerBase effectsContainerBase)
    {
        if (effectsContainerBase.IsGroup)
        {
            return null!;
        }

        var control = new MotorsEffectsToChannelsTitleUI
        {
            Model = GetEffectChannelModel(effectsContainerBase),
        };
        RememberLiveEditor(effectsContainerBase, null, control);
        return control;
    }

    private MotorsWithFrequencyOutputManagerEffectsChannelsModel GetEffectChannelModel(EffectsContainerBase effectsContainerBase)
    {
        lock (_effectChannelModels)
        {
            if (!_effectChannelModels.TryGetValue(effectsContainerBase, out MotorsWithFrequencyOutputManagerEffectsChannelsModel? model))
            {
                model = new MotorsWithFrequencyOutputManagerEffectsChannelsModel(effectsContainerBase, this);
                _effectChannelModels.Add(effectsContainerBase, model);
            }

            return model;
        }
    }

    private void RememberLiveEditor(
        EffectsContainerBase effectsContainerBase,
        MotorsEffectsToChannelsUI? control,
        MotorsEffectsToChannelsTitleUI? titleControl)
    {
        Dispatcher dispatcher = (control?.Dispatcher ?? titleControl!.Dispatcher);
        _effectsUiDispatcher = dispatcher;
        lock (_effectChannelModels)
        {
            for (int index = 0; index < _liveEffectsEditors.Count; index++)
            {
                if (_liveEffectsEditors[index].Matches(control, titleControl))
                {
                    return;
                }
            }

            _liveEffectsEditors.Add(new LiveEffectsEditor(effectsContainerBase, control, titleControl));
        }
    }

    private void OnChannelMapChanged()
    {
        if (Volatile.Read(ref _channelMapSubscriptionActive) == 0)
        {
            return;
        }

        _ipcService.LogInfo("TAKT channel map changed; refreshing effects channel editors.");

        if (Interlocked.Exchange(ref _channelMapRefreshPending, 1) != 0)
        {
            return;
        }

        Dispatcher? dispatcher = _effectsUiDispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            ClearEffectChannelModels();
            Volatile.Write(ref _channelMapRefreshPending, 0);
            return;
        }

        try
        {
            if (dispatcher.CheckAccess())
            {
                RefreshLiveEditors();
            }
            else
            {
                _ = dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(RefreshLiveEditors));
            }
        }
        catch
        {
            ClearEffectChannelModels();
            Volatile.Write(ref _channelMapRefreshPending, 0);
        }
    }

    private void RefreshLiveEditors()
    {
        try
        {
            List<LiveEffectsEditor> editors;
            lock (_effectChannelModels)
            {
                _effectChannelModels.Clear();
                editors = new List<LiveEffectsEditor>(_liveEffectsEditors.Count);
                for (int index = 0; index < _liveEffectsEditors.Count; index++)
                {
                    LiveEffectsEditor editor = _liveEffectsEditors[index];
                    if (editor.HasLiveControl)
                    {
                        editors.Add(editor);
                    }
                }

                _liveEffectsEditors.Clear();
                _liveEffectsEditors.AddRange(editors);
            }

            for (int index = 0; index < editors.Count; index++)
            {
                LiveEffectsEditor editor = editors[index];
                editor.Refresh(GetEffectChannelModel(editor.EffectsContainerBase));
            }
        }
        catch (Exception exception)
        {
            ClearEffectChannelModels();
            _ipcService.LogInfo("TAKT channel-map editor refresh failed: " + exception.Message);
        }
        finally
        {
            Volatile.Write(ref _channelMapRefreshPending, 0);
        }
    }

    private void ClearEffectChannelModels()
    {
        lock (_effectChannelModels)
        {
            _effectChannelModels.Clear();
        }
    }

    private void UnsubscribeFromChannelMapChanges()
    {
        if (Interlocked.Exchange(ref _channelMapSubscriptionActive, 0) != 0)
        {
            _channelsInfoProvider.ChannelMapChanged -= OnChannelMapChanged;
        }
    }

    private RendererIdentity CreateRendererIdentity(IToneRenderer renderer)
    {
        _ = renderer;
        return new RendererIdentity(Interlocked.Increment(ref _nextRendererId));
    }

    private sealed class RendererIdentity
    {
        internal RendererIdentity(int id)
        {
            Id = id;
        }

        internal int Id { get; }
    }

    private sealed class LiveEffectsEditor
    {
        private readonly WeakReference<EffectsContainerBase> _effectsContainer;
        private readonly WeakReference<MotorsEffectsToChannelsUI>? _control;
        private readonly WeakReference<MotorsEffectsToChannelsTitleUI>? _titleControl;

        internal LiveEffectsEditor(
            EffectsContainerBase effectsContainer,
            MotorsEffectsToChannelsUI? control,
            MotorsEffectsToChannelsTitleUI? titleControl)
        {
            _effectsContainer = new WeakReference<EffectsContainerBase>(effectsContainer);
            _control = control == null ? null : new WeakReference<MotorsEffectsToChannelsUI>(control);
            _titleControl = titleControl == null ? null : new WeakReference<MotorsEffectsToChannelsTitleUI>(titleControl);
        }

        internal EffectsContainerBase EffectsContainerBase =>
            _effectsContainer.TryGetTarget(out EffectsContainerBase? effectsContainer)
                ? effectsContainer
                : throw new InvalidOperationException("The effects container was collected before the editor refresh.");

        internal bool HasLiveControl => (_control?.TryGetTarget(out _) ?? false) || (_titleControl?.TryGetTarget(out _) ?? false);

        internal bool Matches(MotorsEffectsToChannelsUI? control, MotorsEffectsToChannelsTitleUI? titleControl)
        {
            return (control != null && _control?.TryGetTarget(out MotorsEffectsToChannelsUI? existingControl) == true && ReferenceEquals(control, existingControl))
                || (titleControl != null && _titleControl?.TryGetTarget(out MotorsEffectsToChannelsTitleUI? existingTitle) == true && ReferenceEquals(titleControl, existingTitle));
        }

        internal void Refresh(MotorsWithFrequencyOutputManagerEffectsChannelsModel model)
        {
            if (_control?.TryGetTarget(out MotorsEffectsToChannelsUI? control) == true)
            {
                control.Model = model;
            }

            if (_titleControl?.TryGetTarget(out MotorsEffectsToChannelsTitleUI? titleControl) == true)
            {
                titleControl.Model = model;
            }
        }
    }
}
