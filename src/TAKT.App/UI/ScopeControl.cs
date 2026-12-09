using System;
using System.Windows;
using System.Windows.Media;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Lightweight, self-refreshing waveform display for one rendered output channel.
/// </summary>
public sealed class ScopeControl : FrameworkElement
{
    private static readonly Pen ScopePen = CreateScopePen();

    /// <summary>
    /// Minimum interval between scope refreshes. CompositionTarget.Rendering fires at the
    /// monitor refresh rate (60-144+ Hz); the scope is legible at ~30 Hz, so intermediate
    /// frames are skipped before any sample copying happens.
    /// </summary>
    private static readonly TimeSpan MinimumRefreshInterval = TimeSpan.FromMilliseconds(33);

    private readonly float[] _samples = new float[ChannelScopeTap.PointCapacity];
    private bool _hasSamples;
    private bool _isSubscribed;
    private TimeSpan _lastRenderingTime;
    private int _lastContentHash;
    private bool _lastHasSamples;

    /// <summary>Identifies the scope-copy delegate dependency property.</summary>
    public static readonly DependencyProperty ScopeSourceProperty =
        DependencyProperty.Register(
            nameof(ScopeSource),
            typeof(Func<string, int, float[], bool>),
            typeof(ScopeControl),
            new FrameworkPropertyMetadata(null, OnScopePropertyChanged));

    /// <summary>Identifies the endpoint ID dependency property.</summary>
    public static readonly DependencyProperty DeviceIdProperty =
        DependencyProperty.Register(
            nameof(DeviceId),
            typeof(string),
            typeof(ScopeControl),
            new FrameworkPropertyMetadata(string.Empty, OnScopePropertyChanged));

    /// <summary>Identifies the local channel dependency property.</summary>
    public static readonly DependencyProperty LocalChannelProperty =
        DependencyProperty.Register(
            nameof(LocalChannel),
            typeof(int),
            typeof(ScopeControl),
            new FrameworkPropertyMetadata(0, OnScopePropertyChanged));

    /// <summary>Creates a scope control and hooks its visual lifecycle.</summary>
    public ScopeControl()
    {
        Focusable = false;
        IsHitTestVisible = false;
        Loaded += OnLifecycleChanged;
        Unloaded += OnLifecycleChanged;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    /// <summary>Gets or sets the source used to copy endpoint/channel samples.</summary>
    public Func<string, int, float[], bool>? ScopeSource
    {
        get => (Func<string, int, float[], bool>?)GetValue(ScopeSourceProperty);
        set => SetValue(ScopeSourceProperty, value);
    }

    /// <summary>Gets or sets the stable endpoint ID.</summary>
    public string DeviceId
    {
        get => (string)GetValue(DeviceIdProperty);
        set => SetValue(DeviceIdProperty, value);
    }

    /// <summary>Gets or sets the zero-based local channel index.</summary>
    public int LocalChannel
    {
        get => (int)GetValue(LocalChannelProperty);
        set => SetValue(LocalChannelProperty, value);
    }

    /// <inheritdoc />
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double baseline = height / 2;
        StreamGeometry geometry = new();
        using (StreamGeometryContext context = geometry.Open())
        {
            if (!_hasSamples)
            {
                context.BeginFigure(new Point(0, baseline), isFilled: false, isClosed: false);
                context.LineTo(new Point(width, baseline), isStroked: true, isSmoothJoin: false);
            }
            else
            {
                int lastSample = _samples.Length - 1;
                for (int index = 0; index < _samples.Length; index++)
                {
                    double x = lastSample == 0 ? 0 : width * index / lastSample;
                    double amplitude = Math.Clamp(_samples[index], -1f, 1f);
                    double y = baseline - (amplitude * height * 0.45);
                    if (index == 0)
                    {
                        context.BeginFigure(new Point(x, y), isFilled: false, isClosed: false);
                    }
                    else
                    {
                        context.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: false);
                    }
                }
            }
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(brush: null, ScopePen, geometry);
    }

    private static void OnScopePropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        ((ScopeControl)dependencyObject).InvalidateVisual();
    }

    private static Pen CreateScopePen()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x9D, 0x6C, 0xFF));
        brush.Freeze();
        var pen = new Pen(brush, 1.25);
        pen.Freeze();
        return pen;
    }

    private void OnLifecycleChanged(object sender, RoutedEventArgs e)
    {
        UpdateRenderingSubscription();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRenderingSubscription();
    }

    /// <summary>
    /// Subscribes to the per-frame rendering event only while the control is loaded and
    /// actually visible. A window hidden to the tray keeps its visual tree loaded, so
    /// without the visibility gate every scope keeps polling and redrawing at the monitor
    /// refresh rate while the app is invisible.
    /// </summary>
    private void UpdateRenderingSubscription()
    {
        bool shouldSubscribe = IsLoaded && IsVisible;
        if (shouldSubscribe == _isSubscribed)
        {
            return;
        }

        if (shouldSubscribe)
        {
            CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            _hasSamples = false;
            _lastHasSamples = false;
            _lastContentHash = 0;
        }

        _isSubscribed = shouldSubscribe;
        InvalidateVisual();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        // Skip intermediate frames: the same RenderingTime can also fire more than once.
        if (e is RenderingEventArgs renderingArgs)
        {
            if (renderingArgs.RenderingTime - _lastRenderingTime < MinimumRefreshInterval)
            {
                return;
            }

            _lastRenderingTime = renderingArgs.RenderingTime;
        }

        Func<string, int, float[], bool>? source = ScopeSource;
        bool hasSamples = source != null && source(DeviceId, LocalChannel, _samples);

        // Rebuilding a 480-segment geometry is the expensive part; an idle scope is a
        // constant flat line, so redraw only when the visible content actually changed.
        int contentHash = 0;
        if (hasSamples)
        {
            for (int index = 0; index < _samples.Length; index++)
            {
                contentHash = unchecked((contentHash * 31) + BitConverter.SingleToInt32Bits(_samples[index]));
            }
        }

        if (hasSamples == _lastHasSamples && contentHash == _lastContentHash)
        {
            return;
        }

        _lastHasSamples = hasSamples;
        _lastContentHash = contentHash;
        _hasSamples = hasSamples;
        InvalidateVisual();
    }
}
