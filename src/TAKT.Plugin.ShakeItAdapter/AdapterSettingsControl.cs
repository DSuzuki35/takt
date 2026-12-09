using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TAKT.Plugin.ShakeItAdapter;

internal sealed class AdapterSettingsControl : UserControl, IDisposable
{
    /// <summary>
    /// Ticks a selector may go unmatched before it is reported. SimHub rebuilds these
    /// visuals lazily, so a handful of empty ticks right after load is normal.
    /// </summary>
    private const int UnmatchedTicksBeforeReporting = 8;

    private readonly Func<AdapterStatusSnapshot> _statusProvider;
    private readonly Action<string> _log;
    private readonly TextBlock _statusText;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _stripPatchTimer;
    private readonly Dictionary<string, int> _unmatchedTicks = new();
    private readonly HashSet<string> _reportedSelectors = new();

    internal AdapterSettingsControl(
        Func<AdapterStatusSnapshot> statusProvider,
        Control? nativeSettingsControl,
        Action<string> log)
    {
        _statusProvider = statusProvider ?? throw new ArgumentNullException(nameof(statusProvider));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _statusText = new TextBlock { TextWrapping = System.Windows.TextWrapping.Wrap };

        var header = new StackPanel { Margin = new System.Windows.Thickness(12, 12, 12, 8) };
        header.Children.Add(new TextBlock
        {
            FontSize = 15,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Text = "TAKT output"
        });
        header.Children.Add(_statusText);

        var nativeHost = new ContentControl
        {
            Margin = new System.Windows.Thickness(12, 0, 12, 12),
            // Stretch the native editor to fill the bounded star row (default is Top,
            // which lets it size to full content and defeats its own scroll).
            VerticalContentAlignment = System.Windows.VerticalAlignment.Stretch,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch
        };
        nativeHost.Content = nativeSettingsControl != null
            ? (object)nativeSettingsControl
            : new TextBlock
            {
                Text = "Native ShakeIt settings are unavailable.",
                TextWrapping = System.Windows.TextWrapping.Wrap
            };

        // Host the native ShakeIt editor directly in a height-bounded star row so its
        // OWN internal scroll engages. Do NOT wrap it in a ScrollViewer — that hands it
        // infinite height and defeats the native effects-list scroll entirely.
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = System.Windows.GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(nativeHost, 1);
        grid.Children.Add(header);
        grid.Children.Add(nativeHost);
        Content = grid;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _refreshTimer.Tick += RefreshTimer_Tick;
        RefreshStatus();
        _refreshTimer.Start();

        // SimHub rebuilds the effect visuals as the user expands/collapses rows and
        // switches profiles, so the channel-strip relayout is reapplied on a 1 Hz tick
        // rather than once at load.
        _stripPatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stripPatchTimer.Tick += (_, _) =>
        {
            PatchChannelStrips();
            HideOutputTab();
        };

        // Only while the page is on screen. The previous always-on timer walked SimHub's
        // visual tree once a second for the whole SimHub session, including the vast
        // majority of it spent on other pages — the same idle cost that v0.6.2 removed
        // from the app, just relocated into SimHub's process.
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnIsVisibleChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _stripPatchTimer.Start();
        }
        else
        {
            _stripPatchTimer.Stop();
        }
    }

    /// <summary>
    /// Records whether a visual-tree selector matched this tick, and reports once when one
    /// stops matching.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every patch below keys on SimHub's own internal type names and header text inside a
    /// silent catch. That is fine until a SimHub update renames something, at which point
    /// the layout quietly degrades with no clue as to why. One log line makes it
    /// diagnosable from a user's log instead of only from a screenshot.
    /// </para>
    /// <para>
    /// Only selectors whose target exists whenever this page is visible may be tracked.
    /// The effect-channel strips are <b>not</b>: they appear only while an effect row is
    /// expanded (and not at all on the Controls tab), so "no match" is their normal resting
    /// state and reporting it cried wolf on the very first run. The tab selector is the
    /// honest canary — the tab is part of the settings control itself.
    /// </para>
    /// </remarks>
    /// <param name="selector">Name of the selector being tracked.</param>
    /// <param name="matched">Whether it matched anything this tick.</param>
    private void TrackSelector(string selector, bool matched)
    {
        if (matched)
        {
            _unmatchedTicks[selector] = 0;
            return;
        }

        _unmatchedTicks.TryGetValue(selector, out int misses);
        misses++;
        _unmatchedTicks[selector] = misses;

        if (misses == UnmatchedTicksBeforeReporting && _reportedSelectors.Add(selector))
        {
            _log($"SimHub UI element '{selector}' no longer matches; the TAKT settings layout " +
                 "patch is inactive for it (likely a SimHub UI change). Functionality is unaffected.");
        }
    }

    /// <summary>
    /// Collapses the engine's "Sound Output" tab, which SimHub titles with the engine's
    /// channels-control name ("TAKT Embedded").
    /// </summary>
    /// <remarks>
    /// That tab is where stock ShakeIt lets you pick and configure the output engine. TAKT
    /// hard-wires the output to <see cref="TaktOutputManager"/> and contributes no
    /// device settings controls, so the tab holds nothing actionable — and anything the
    /// user did change there would only break the link to the app. The tab lives in
    /// SimHub's own ShakeItV3Settings.xaml with no API to suppress it, so it is collapsed
    /// in the visual tree on the same tick as the channel-strip patch, and selection is
    /// bounced back to the profile tab if SimHub selects it programmatically (it does when
    /// a profile reports no active output).
    /// </remarks>
    private void HideOutputTab()
    {
        try
        {
            var tabControls = new List<TabControl>();
            CollectByType(this, tabControls);
            bool matched = false;
            foreach (TabControl tabControl in tabControls)
            {
                foreach (object item in tabControl.Items)
                {
                    if (item is not TabItem tab || !IsOutputTabHeader(tab.Header))
                    {
                        continue;
                    }

                    matched = true;

                    if (tab.Visibility != System.Windows.Visibility.Collapsed)
                    {
                        tab.Visibility = System.Windows.Visibility.Collapsed;
                    }

                    if (tabControl.SelectedItem == tab && tabControl.Items.Count > 0)
                    {
                        tabControl.SelectedIndex = 0;
                    }
                }
            }

            TrackSelector("ShakeIt output tab", matched);
        }
        catch
        {
            // Cosmetic-only patch of SimHub-owned visuals; never disturb the editor.
        }
    }

    /// <summary>
    /// Identifies the output tab by its header text, which the engine sets from its
    /// channels-control title.
    /// </summary>
    /// <param name="header">The tab header content.</param>
    /// <returns><see langword="true"/> when the header names the embedded output tab.</returns>
    private static bool IsOutputTabHeader(object? header)
    {
        return header is string text
            && string.Equals(text, EmbeddedEngineHost.ChannelsControlTitle, StringComparison.Ordinal);
    }

    /// <summary>
    /// Relayouts SimHub's native channels-assignment strips: full effect-box width and
    /// 8 chips per row (wrapping beyond), instead of the stock half-width single row
    /// that clips longer channel names. Identifies panels by type name and no-ops
    /// silently if a SimHub update changes the tree.
    /// </summary>
    private void PatchChannelStrips()
    {
        try
        {
            // Expanded editor: "Channels assignement" strip.
            var strips = new List<System.Windows.DependencyObject>();
            // Not tracked: present only while an effect row is expanded.
            CollectByTypeName(this, "MotorsEffectsToChannelsUI", strips);
            foreach (System.Windows.DependencyObject strip in strips)
            {
                var grids = new List<System.Windows.Controls.Primitives.UniformGrid>();
                CollectUniformGrids(strip, grids);
                foreach (System.Windows.Controls.Primitives.UniformGrid grid in grids)
                {
                    bool isChipsPanel = HasDescendantOfTypeName(grid, "SHToggleCheckbox", 4);
                    int wantedColumns = isChipsPanel ? 8 : 1;
                    if (grid.Columns != wantedColumns)
                    {
                        grid.Columns = wantedColumns;
                    }

                    if (grid.Rows != 0)
                    {
                        grid.Rows = 0;
                    }
                }
            }

            // Effect-header channel summary: its WrapPanel forces a fixed row width
            // (ItemWidth), squeezing the chip cells below the checkbox+label width so
            // long names paint over their neighbors. Auto-size the rows and wrap the
            // chips at 8 per row like the editor strip.
            strips.Clear();
            // Not tracked: absent on the Controls tab and on an effect-less profile.
            CollectByTypeName(this, "MotorsEffectsToChannelsTitleUI", strips);
            foreach (System.Windows.DependencyObject strip in strips)
            {
                var wrapPanels = new List<WrapPanel>();
                CollectByType(strip, wrapPanels);
                foreach (WrapPanel wrapPanel in wrapPanels)
                {
                    if (!double.IsNaN(wrapPanel.ItemWidth))
                    {
                        wrapPanel.ItemWidth = double.NaN;
                    }
                }

                var grids = new List<System.Windows.Controls.Primitives.UniformGrid>();
                CollectUniformGrids(strip, grids);
                foreach (System.Windows.Controls.Primitives.UniformGrid grid in grids)
                {
                    if (grid.Columns != 8)
                    {
                        grid.Columns = 8;
                    }

                    if (grid.Rows != 0)
                    {
                        grid.Rows = 0;
                    }

                    // The stock summary row is 19px tall; after cell margins the
                    // 18px checkbox glyph clips at the bottom. Give each row full height.
                    int chipRows = Math.Max(1, (System.Windows.Media.VisualTreeHelper.GetChildrenCount(grid) + 7) / 8);
                    double wantedMinHeight = 26.0 * chipRows;
                    if (grid.MinHeight != wantedMinHeight)
                    {
                        grid.MinHeight = wantedMinHeight;
                    }
                }
            }
        }
        catch
        {
            // Cosmetic-only patch of SimHub-owned visuals; never disturb the editor.
        }
    }

    private static void CollectByType<T>(System.Windows.DependencyObject node, List<T> results)
        where T : System.Windows.DependencyObject
    {
        if (node is T match)
        {
            results.Add(match);
        }

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            CollectByType(System.Windows.Media.VisualTreeHelper.GetChild(node, i), results);
        }
    }

    private static void CollectUniformGrids(System.Windows.DependencyObject node, List<System.Windows.Controls.Primitives.UniformGrid> results)
    {
        if (node is System.Windows.Controls.Primitives.UniformGrid grid)
        {
            results.Add(grid);
        }

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            CollectUniformGrids(System.Windows.Media.VisualTreeHelper.GetChild(node, i), results);
        }
    }

    private static bool HasDescendantOfTypeName(System.Windows.DependencyObject node, string typeName, int maxDepth)
    {
        if (node.GetType().Name == typeName)
        {
            return true;
        }

        if (maxDepth <= 0)
        {
            return false;
        }

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            if (HasDescendantOfTypeName(System.Windows.Media.VisualTreeHelper.GetChild(node, i), typeName, maxDepth - 1))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectByTypeName(System.Windows.DependencyObject node, string typeName, List<System.Windows.DependencyObject> results)
    {
        if (node.GetType().Name == typeName)
        {
            results.Add(node);
            return;
        }

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            CollectByTypeName(System.Windows.Media.VisualTreeHelper.GetChild(node, i), typeName, results);
        }
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _refreshTimer.Tick -= RefreshTimer_Tick;
        _stripPatchTimer.Stop();
        IsVisibleChanged -= OnIsVisibleChanged;
    }

    private void RefreshTimer_Tick(object? sender, EventArgs e)
    {
        _ = sender;
        _ = e;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        try
        {
            AdapterStatusSnapshot status = _statusProvider();
            _statusText.Text = string.Format(
                CultureInfo.InvariantCulture,
                "App: {0}    Channels: {1}    Published voices: {2}    Capture errors: {3}",
                status.IsConnected ? "Connected" : "Disconnected",
                status.ChannelCount,
                status.PublishedVoiceCount,
                status.CaptureErrorCount);
        }
        catch (Exception exception)
        {
            _statusText.Text = "Adapter status unavailable: " + exception.Message;
        }
    }
}

internal readonly struct AdapterStatusSnapshot
{
    internal AdapterStatusSnapshot(bool isConnected, int channelCount, int publishedVoiceCount, long captureErrorCount)
    {
        IsConnected = isConnected;
        ChannelCount = channelCount;
        PublishedVoiceCount = publishedVoiceCount;
        CaptureErrorCount = captureErrorCount;
    }

    internal bool IsConnected { get; }

    internal int ChannelCount { get; }

    internal int PublishedVoiceCount { get; }

    internal long CaptureErrorCount { get; }
}
