using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;

using TAKT.App.Audio;

namespace TAKT.App.UI;

/// <summary>
/// Draws a cached pre-dynamics trace in amber and its immediate production-parity preview in violet.
/// </summary>
public sealed class DynamicsScopeControl : FrameworkElement
{
    private static readonly TimeSpan MinimumRefreshInterval = TimeSpan.FromMilliseconds(33);
    private static readonly Pen RawPen = CreatePen(0xfa, 0xcc, 0x15);
    private static readonly Pen PreviewPen = CreatePen(0x9d, 0x6c, 0xff);
    // 0xB0 alpha composites #9D6CFF over the #08080B graph as #6F4DB3 (3.23:1),
    // meeting non-text contrast while remaining subordinate to the solid violet trace.
    private static readonly Pen LimiterKneeGuidePen = CreateDashedPen(0x9d, 0x6c, 0xff, 0xb0);
    private static readonly Pen BaselinePen = CreatePen(0x55, 0x55, 0x5d);
    private static readonly Brush DemoTextBrush = CreateBrush(0x8f, 0x8c, 0x9c);
    private static readonly Brush LiveTextBrush = CreateBrush(0x35, 0xb9, 0xa6);
    private readonly DynamicsTraceBuffer _traceBuffer = new();
    private bool _refreshRequested = true;
    private bool _subscribed;
    private TimeSpan _lastRenderTime;

    public static readonly DependencyProperty ScopeSourceProperty = DependencyProperty.Register(
        nameof(ScopeSource), typeof(Func<string, int, float[], bool>), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata(null, OnTracePropertyChanged));
    public static readonly DependencyProperty DeviceIdProperty = DependencyProperty.Register(
        nameof(DeviceId), typeof(string), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata(string.Empty, OnTracePropertyChanged));
    public static readonly DependencyProperty LocalChannelProperty = DependencyProperty.Register(
        nameof(LocalChannel), typeof(int), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata(0, OnTracePropertyChanged));
    public static readonly DependencyProperty ChannelGainProperty = DependencyProperty.Register(
        nameof(ChannelGain), typeof(double), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata(1d, OnDynamicsPropertyChanged));
    public static readonly DependencyProperty HeadroomDecibelsProperty = DependencyProperty.Register(
        nameof(HeadroomDecibels), typeof(double), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata((double)MixDynamics.DefaultHeadroomDecibels, OnDynamicsPropertyChanged));
    public static readonly DependencyProperty LimiterKneePercentProperty = DependencyProperty.Register(
        nameof(LimiterKneePercent), typeof(double), typeof(DynamicsScopeControl),
        new FrameworkPropertyMetadata((double)MixDynamics.DefaultLimiterKneePercent, OnDynamicsPropertyChanged));

    public DynamicsScopeControl()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, "Mix comparison, demo signal");
        Loaded += OnLifecycleChanged;
        Unloaded += OnLifecycleChanged;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public Func<string, int, float[], bool>? ScopeSource { get => (Func<string, int, float[], bool>?)GetValue(ScopeSourceProperty); set => SetValue(ScopeSourceProperty, value); }
    public string DeviceId { get => (string)GetValue(DeviceIdProperty); set => SetValue(DeviceIdProperty, value); }
    public int LocalChannel { get => (int)GetValue(LocalChannelProperty); set => SetValue(LocalChannelProperty, value); }
    public double ChannelGain { get => (double)GetValue(ChannelGainProperty); set => SetValue(ChannelGainProperty, value); }
    public double HeadroomDecibels { get => (double)GetValue(HeadroomDecibelsProperty); set => SetValue(HeadroomDecibelsProperty, value); }
    public double LimiterKneePercent { get => (double)GetValue(LimiterKneePercentProperty); set => SetValue(LimiterKneePercentProperty, value); }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        bool isDemo = _traceBuffer.IsDemo;
        var label = new FormattedText(
            isDemo ? "Demo signal" : "Live signal",
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Inter"),
            11,
            isDemo ? DemoTextBrush : LiveTextBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        drawingContext.DrawText(label, new Point(8, 2));

        var limiterLabel = new FormattedText(
            $"Limiter {LimiterKneePercent:F0}%",
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Inter"),
            10,
            DemoTextBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        drawingContext.DrawText(limiterLabel, new Point(Math.Max(8, width - limiterLabel.Width - 8), 3));

        double traceTop = label.Height + 5;
        if (isDemo)
        {
            var help = new FormattedText(
                "Playback replaces this automatically",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Inter"),
                10,
                DemoTextBrush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawingContext.DrawText(help, new Point(8, traceTop));
            traceTop += help.Height + 4;
        }

        double traceHeight = Math.Max(1, height - traceTop);
        double baseline = traceTop + (traceHeight / 2d);
        drawingContext.DrawLine(BaselinePen, new Point(0, baseline), new Point(width, baseline));
        DrawLimiterKneeGuides(drawingContext, width, baseline, traceHeight, (float)LimiterKneePercent);
        DrawTrace(drawingContext, _traceBuffer.Raw, width, traceTop, traceHeight, RawPen);
        DrawTrace(drawingContext, _traceBuffer.Preview, width, traceTop, traceHeight, PreviewPen);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    private static void DrawTrace(DrawingContext drawingContext, float[] samples, double width, double top, double height, Pen pen)
    {
        var geometry = new StreamGeometry();
        using StreamGeometryContext context = geometry.Open();
        int last = samples.Length - 1;
        for (int index = 0; index < samples.Length; index++)
        {
            double x = last == 0 ? 0 : width * index / last;
            double y = top + (height / 2d) - (Math.Clamp(samples[index], -1f, 1f) * height * 0.45);
            if (index == 0)
            {
                context.BeginFigure(new Point(x, y), false, false);
            }
            else
            {
                context.LineTo(new Point(x, y), true, false);
            }
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private static void DrawLimiterKneeGuides(DrawingContext drawingContext, double width, double baseline, double height, float kneePercent)
    {
        double knee = Math.Clamp(kneePercent, MixDynamics.MinimumLimiterKneePercent, MixDynamics.MaximumLimiterKneePercent) / 100d;
        double offset = knee * height * 0.45d;
        drawingContext.DrawLine(LimiterKneeGuidePen, new Point(0, baseline - offset), new Point(width, baseline - offset));
        drawingContext.DrawLine(LimiterKneeGuidePen, new Point(0, baseline + offset), new Point(width, baseline + offset));
    }

    private static Pen CreatePen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        var pen = new Pen(brush, 1.25);
        pen.Freeze();
        return pen;
    }

    private static Pen CreateDashedPen(byte red, byte green, byte blue, byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        var pen = new Pen(brush, 1d)
        {
            DashStyle = DashStyles.Dash,
        };
        pen.Freeze();
        return pen;
    }

    private static SolidColorBrush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static void OnTracePropertyChanged(DependencyObject source, DependencyPropertyChangedEventArgs e)
    {
        var control = (DynamicsScopeControl)source;
        control._refreshRequested = true;
    }

    private static void OnDynamicsPropertyChanged(DependencyObject source, DependencyPropertyChangedEventArgs e)
    {
        var control = (DynamicsScopeControl)source;
        control.RecomputePreview();
        control.InvalidateVisual();
    }

    private void OnLifecycleChanged(object sender, RoutedEventArgs e) => UpdateSubscription();
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateSubscription();

    private void UpdateSubscription()
    {
        bool shouldSubscribe = IsLoaded && IsVisible;
        if (shouldSubscribe == _subscribed)
        {
            return;
        }

        if (shouldSubscribe)
        {
            _refreshRequested = true;
            CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
        }
        _subscribed = shouldSubscribe;
    }

    private void OnRendering(object? sender, EventArgs eventArgs)
    {
        if (eventArgs is RenderingEventArgs rendering
            && !_refreshRequested
            && rendering.RenderingTime - _lastRenderTime < MinimumRefreshInterval)
        {
            return;
        }

        if (eventArgs is RenderingEventArgs timed)
        {
            _lastRenderTime = timed.RenderingTime;
        }

        _refreshRequested = false;
        if (RefreshTrace(ScopeSource))
        {
            InvalidateVisual();
        }
    }

    private bool RefreshTrace(Func<string, int, float[], bool>? source)
    {
        bool modeChanged = _traceBuffer.Refresh(source, DeviceId, LocalChannel);
        if (!_traceBuffer.TraceChanged)
        {
            return false;
        }

        RecomputePreview();
        if (modeChanged)
        {
            AutomationProperties.SetName(this, _traceBuffer.IsDemo
                ? "Mix comparison, demo signal"
                : "Mix comparison, live signal");
        }

        return true;
    }

    private void RecomputePreview()
    {
        _traceBuffer.Recompute((float)ChannelGain, (float)HeadroomDecibels, (float)LimiterKneePercent);
    }
}
