using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Automation;

using TAKT.App;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Starts the real TAKT executable and inspects the window it actually puts on screen.
/// </summary>
/// <remarks>
/// <para>
/// Every other test in this suite exercises pure logic, which is why a window that launched
/// but never rendered — fully black, permanently — passed a green suite. Reaching a
/// lifecycle event is not evidence of a frame: <c>ContentRendered</c> fires in the broken
/// case too. Only the on-screen result distinguishes them, so these tests read the window
/// back through Win32 exactly as a person would see it.
/// </para>
/// <para>
/// Isolation comes from redirecting APPDATA, which moves the settings file and with it the
/// single-instance scope, so these runs never collide with a TAKT the developer has open.
/// Settings start empty, so no device is enabled and no endpoint is opened in exclusive
/// mode — the test cannot interrupt audio on the machine running it.
/// </para>
/// </remarks>
public sealed class StartupRenderSmokeTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
    private const double ButtonCornerRadiusDips = 10d;
    private const int ButtonBorderInsetPixels = 4;
    private const int MinimumDarkSurfacePixels = 64;
    private const int MinimumLightLabelPixels = 12;
    private static readonly IntPtr PerMonitorDpiAwarenessContext = new(-3);
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr destinationDeviceContext,
        int destinationX,
        int destinationY,
        int width,
        int height,
        IntPtr sourceDeviceContext,
        int sourceX,
        int sourceY,
        int rasterOperation);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr window,
        int attribute,
        out int value,
        int valueSize);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [Fact]
    public void BusyLaunchExitsAndReleasesItsInstalledImageWithoutADialog()
    {
        string root = Directory.CreateTempSubdirectory("TAKT-busy-").FullName;
        string app = Directory.CreateDirectory(Path.Combine(root, "App")).FullName;
        foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(SelfTestRun.ResolveExecutable())!))
            File.Copy(file, Path.Combine(app, Path.GetFileName(file)));
        string exe = Path.Combine(app, "TAKT.exe");
        string replacement = Path.Combine(app, ".candidate");
        File.Copy(exe, replacement);
        using var gate = new Mutex(false, TAKT.Update.UpdateHost.MutexName);
        Assert.True(TAKT.Update.UpdateHost.TryEnter(gate));
        try
        {
            using var run = SelfTestRun.Start(false, updateOnly: true, executableOverride: exe);
            new TAKT.Update.LocalFileOperations().Move(replacement, exe, true);
            Assert.True(run.ExitsWithin(4000), "A busy launch pinned its installed files.");
            Assert.False(File.Exists(replacement));
        }
        finally { gate.ReleaseMutex(); Directory.Delete(root, true); }
    }

    [Fact]
    public void UpdateOnlyStartupRendersTheOfflineUpdateControls()
    {
        using var run = SelfTestRun.Start(false, updateOnly: true);
        var window = AutomationElement.FromHandle(run.WaitForMainWindow());
        Assert.Equal("TAKT updates", window.Current.Name);
        Assert.Contains(App.RenderSelfTestMarker + ":Updates", run.Output, StringComparison.Ordinal);
        var check = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Check for updates"));
        Assert.NotNull(check);
        Assert.False(check.Current.IsEnabled);
    }

    [Fact]
    public void App_PaintsItsWindow_OnNormalStartup()
    {
        using var run = SelfTestRun.Start(startMinimized: false);

        IntPtr window = run.WaitForMainWindow();
        Assert.True(window != IntPtr.Zero, "TAKT never presented a main window. " + run.Output);
        Assert.True(IsWindowVisible(window), "TAKT's window is not visible. " + run.Output);
        Assert.True(
            WindowHasPaintedContent(window),
            "TAKT's window is on screen but painted nothing — the black-window failure. " + run.Output);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [Fact]
    public void DeviceTestActionPixelContractRejectsAWhiteTextlessRectangleDespiteDarkCornerPixels()
    {
        using var bitmap = new Bitmap(72, 36);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.FillRectangle(Brushes.Black, 0, 0, 8, 8);
        graphics.FillRectangle(Brushes.Black, 64, 0, 8, 8);
        graphics.FillRectangle(Brushes.Black, 0, 28, 8, 8);
        graphics.FillRectangle(Brushes.Black, 64, 28, 8, 8);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(
            () => AssertButtonHasReadableDarkSurfaceAndLightLabel(bitmap, new Rectangle(0, 0, 72, 36), 11, "synthetic white button"));
    }

    [Fact]
    public void DeviceTestActionPixelContractAcceptsADarkButtonWithAReadableLightLabel()
    {
        using var bitmap = new Bitmap(72, 36);
        using var graphics = Graphics.FromImage(bitmap);
        using var lightLabelBrush = new SolidBrush(Color.FromArgb(180, 180, 180));
        graphics.Clear(Color.FromArgb(28, 28, 28));
        graphics.FillRectangle(lightLabelBrush, 29, 12, 14, 12);

        AssertButtonHasReadableDarkSurfaceAndLightLabel(bitmap, new Rectangle(0, 0, 72, 36), 11, "synthetic readable button");
    }

    [Fact]
    public void PerMonitorDpiAwarenessScopeUsesPhysicalCoordinatesAndRestoresNestedContexts()
    {
        IntPtr before = GetThreadDpiAwarenessContext();
        Assert.NotEqual(IntPtr.Zero, before);

        using (PerMonitorDpiAwarenessScope.Enter())
        {
            Assert.True(
                AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), PerMonitorDpiAwarenessContext),
                "The pixel assertion must use a physical-coordinate DPI context.");

            IntPtr outerContext = GetThreadDpiAwarenessContext();
            using (PerMonitorDpiAwarenessScope.Enter())
            {
                Assert.True(
                    AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), PerMonitorDpiAwarenessContext),
                    "A nested pixel assertion must retain the physical-coordinate DPI context.");
            }

            Assert.True(
                AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), outerContext),
                "A nested pixel assertion must restore the outer DPI context.");
        }

        Assert.True(
            AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), before),
            "The pixel assertion must restore the calling thread's prior DPI context.");
    }

    [Theory]
    [InlineData("Overview")]
    [InlineData("OutputDevices")]
    [InlineData("ChannelsAndDynamics")]
    [InlineData("Diagnostics")]
    [InlineData("Settings")]
    public void App_RendersEachAtlasPageAtTheMinimumWindowSize(string page)
    {
        using var run = SelfTestRun.Start(startMinimized: false, page);

        IntPtr window = run.WaitForMainWindow();
        Assert.True(window != IntPtr.Zero && IsWindowVisible(window), "TAKT never presented the requested page. " + run.Output);
        Assert.True(WindowHasPaintedContent(window), "TAKT did not paint the requested page. " + run.Output);
        AssertAutomationIdFitsInsideWindow(window, "PluginConnectionStatus");
        AssertAutomationIdFitsInsideWindow(window, "OutputTopologyStatus");
        AssertAutomationIdMaximumDipHeight(window, "PluginConnectionStatus", 44d);
        AssertAutomationIdMaximumDipHeight(window, "OutputTopologyStatus", 44d);
        AssertNamedElementFitsInsideWindow(window, "Save settings");
        AssertNamedElementMaximumDipHeight(window, "Save settings", 44d);
        AssertNamedElementHasVisibleInkPixels(window, "Save settings");
        AssertNamedElementFitsInsideWindow(window, "Close");
        if (string.Equals(page, "OutputDevices", StringComparison.Ordinal))
        {
            AssertNamedElementFitsInsideWindow(window, "Refresh audio devices");
            AssertNamedElementMaximumDipHeight(window, "Refresh audio devices", 44d);
            AssertNamedElementIsDisabled(window, "Play test tone on Disabled output preview");
            AssertDeviceTestActionPaintsVisibleLabel(window, "Play test tone on Disabled output preview");
            AssertAutomationIdMaximumDipHeight(window, "DeviceRow-render-fixture", 120d);
            AssertAutomationIdMinimumDipSize(window, "BackendChannelsMetadata-render-fixture", 160d, 0d);
            AssertNamedElementMinimumDipSize(window, "Buffer size for Disabled output preview in milliseconds", 0d, 32d);
        }
        if (string.Equals(page, "ChannelsAndDynamics", StringComparison.Ordinal))
        {
            AssertNamedElementFitsInsideWindow(window, "Mix headroom in decibels");
            AssertNamedSliderMinimumDipSize(window, "Mix headroom in decibels", 24d, 24d);
            AssertNamedElementFitsInsideWindow(window, "Mix comparison, demo signal");
            AssertNamedElementFitsInsideWindow(window, "Reset recommended");
            AssertNamedElementMaximumDipHeight(window, "Reset recommended", 44d);
            AssertNamedElementMinimumDipSize(window, "Render channel gain percent", 24d, 24d);
            AssertResponsiveChannelWorkspace(window);
            ExpandNamedElement(window, "Advanced peak protection");
            AssertNamedSliderMinimumDipSize(window, "Limiter start percentage", 24d, 24d);
        }
        if (string.Equals(page, "Diagnostics", StringComparison.Ordinal))
        {
            AssertNamedElementFitsInsideWindow(window, "Open log folder");
            AssertNamedElementMaximumDipHeight(window, "Open log folder", 44d);
            AssertAutomationIdFitsInsideWindow(window, "DiagnosticsStatusHeader");
            AssertNamedElementMinimumDipSize(window, "Latency path", 0d, 32d);
        }
        if (string.Equals(page, "Overview", StringComparison.Ordinal))
        {
            AssertAutomationIdFitsInsideWindow(window, "OverviewLiveStatus");
            AssertAutomationIdMaximumDipHeight(window, "OverviewLiveStatus", 44d);
            AssertAutomationIdMaximumDipWidth(window, "OverviewLiveStatus", 100d);
        }
        if (string.Equals(page, "Settings", StringComparison.Ordinal))
        {
            string[] settingNames =
            {
                "Start with SimHub",
                "Close with SimHub",
                "Start minimized",
                "ASIO devices experimental",
            };
            AssertNamedElementsShareRightEdge(window, settingNames, tolerance: 2d);
            foreach (string settingName in settingNames)
            {
                AssertCheckboxMinimumDipSize(window, settingName, 24d, 24d);
            }
        }
        Assert.Contains("TAKT-RENDER-OK:" + page, run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void App_ShowsSaveSuccessAndFailureBesideSaveButton()
    {
        using (var success = SelfTestRun.Start(startMinimized: false, page: "Overview"))
        {
            IntPtr window = success.WaitForMainWindow();
            InvokeSaveAndAssertFirstAnnouncement(window, "Saved");
            SaveWindowEvidence(window, "save-success");
        }

        using (var failure = SelfTestRun.Start(startMinimized: false, page: "Overview", useDirectoryAsSettingsPath: true))
        {
            IntPtr window = failure.WaitForMainWindow();
            InvokeSaveAndAssertFirstAnnouncement(window, "Save failed");
            SaveWindowEvidence(window, "save-failure");
        }
    }

    [Fact]
    public void App_HidesToTrayWithoutLeavingAnUnpaintedWindow_WhenStartingMinimized()
    {
        // The exact regression: hiding to the tray before the first frame left a window
        // that Windows reported as visible while it painted nothing, forever.
        using var run = SelfTestRun.Start(startMinimized: true);

        run.WaitForStartupMarker();

        // Give the post-render hide a moment to land before sampling.
        Thread.Sleep(1500);

        IntPtr window = run.FindMainWindow();
        bool hidden = window == IntPtr.Zero || !IsWindowVisible(window);
        Assert.True(
            hidden,
            "Start-minimized left a visible window instead of hiding to the tray; "
                + "if it is also unpainted this is the black-window regression. " + run.Output);
    }

    /// <summary>
    /// Captures the window and reports whether it contains more than one colour.
    /// </summary>
    /// <remarks>
    /// A window that failed to compose captures as a uniform black rectangle, which is how
    /// the original fault was identified.
    /// </remarks>
    /// <param name="window">Window handle to sample.</param>
    /// <returns><see langword="true"/> when the capture contains varied pixels.</returns>
    private static bool WindowHasPaintedContent(IntPtr window)
    {
        using Bitmap? bitmap = CaptureWindow(window, out _);
        if (bitmap == null)
        {
            return false;
        }

        Color first = bitmap.GetPixel(0, 0);
        for (int y = 0; y < bitmap.Height; y += 8)
        {
            for (int x = 0; x < bitmap.Width; x += 8)
            {
                if (bitmap.GetPixel(x, y) != first)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Bitmap? CaptureWindow(IntPtr window, out NativeRect rect)
    {
        rect = default;
        PerMonitorDpiAwarenessScope? dpiAwareness = null;
        Bitmap? bitmap = null;
        Graphics? graphics = null;
        IntPtr destinationDeviceContext = IntPtr.Zero;
        IntPtr sourceDeviceContext = IntPtr.Zero;
        TemporaryTopmostLease? topmostLease = null;
        bool captured = false;
        Exception? primaryFailure = null;
        Exception? cleanupFailure = null;
        try
        {
            dpiAwareness = PerMonitorDpiAwarenessScope.Enter();
            topmostLease = TemporaryTopmostLease.Acquire(window);
            _ = DwmFlush();
            Thread.Sleep(100);
            if (!GetClientRect(window, out NativeRect clientRect))
            {
                return null;
            }

            int width = clientRect.Right - clientRect.Left;
            int height = clientRect.Bottom - clientRect.Top;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            var clientOrigin = new NativePoint();
            if (!ClientToScreen(window, ref clientOrigin))
            {
                return null;
            }

            rect = new NativeRect
            {
                Left = clientOrigin.X,
                Top = clientOrigin.Y,
                Right = clientOrigin.X + width,
                Bottom = clientOrigin.Y + height,
            };

            bitmap = new Bitmap(width, height);
            graphics = Graphics.FromImage(bitmap);
            destinationDeviceContext = graphics.GetHdc();
            sourceDeviceContext = GetDC(window);
            if (sourceDeviceContext == IntPtr.Zero)
            {
                return null;
            }

            if (!BitBlt(destinationDeviceContext, 0, 0, width, height, sourceDeviceContext, 0, 0, 0x00CC0020))
            {
                return null;
            }

            captured = true;
            return bitmap;
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
            throw;
        }
        finally
        {
            if (sourceDeviceContext != IntPtr.Zero)
            {
                try
                {
                    if (ReleaseDC(window, sourceDeviceContext) == 0)
                    {
                        cleanupFailure = new InvalidOperationException("Could not release the source window device context.");
                    }
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (destinationDeviceContext != IntPtr.Zero)
            {
                try
                {
                    graphics!.ReleaseHdc(destinationDeviceContext);
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (graphics != null)
            {
                try
                {
                    graphics.Dispose();
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (dpiAwareness != null)
            {
                try
                {
                    dpiAwareness.Dispose();
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (topmostLease != null)
            {
                try
                {
                    topmostLease.Dispose();
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (bitmap != null && (!captured || cleanupFailure != null))
            {
                try
                {
                    bitmap.Dispose();
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
                }
            }

            if (primaryFailure == null && cleanupFailure != null)
            {
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static void AssertNamedElementFitsInsideWindow(IntPtr window, string name)
    {
        var root = AutomationElement.FromHandle(window);
        var windowBounds = root.Current.BoundingRectangle;
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        AssertElementFitsInsideWindow(element, windowBounds, name);
    }

    private static void AssertAutomationIdFitsInsideWindow(IntPtr window, string automationId)
    {
        var root = AutomationElement.FromHandle(window);
        var windowBounds = root.Current.BoundingRectangle;
        var element = FindElementByAutomationId(root, automationId);

        Assert.NotNull(element);
        AssertElementFitsInsideWindow(element, windowBounds, automationId);
    }

    private static void AssertAutomationIdMaximumDipHeight(IntPtr window, string automationId, double maximumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByAutomationId(root, automationId);

        Assert.NotNull(element);
        AssertElementMaximumDipHeight(window, element, automationId, maximumHeight);
    }

    private static void AssertAutomationIdMinimumDipSize(IntPtr window, string automationId, double minimumWidth, double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByAutomationId(root, automationId);

        Assert.NotNull(element);
        AssertElementMinimumDipSize(window, element, automationId, minimumWidth, minimumHeight);
    }

    private static void AssertAutomationIdMaximumDipWidth(IntPtr window, string automationId, double maximumWidth)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByAutomationId(root, automationId);

        Assert.NotNull(element);
        AssertElementMaximumDipWidth(window, element, automationId, maximumWidth);
    }

    private static void AssertNamedElementMaximumDipHeight(IntPtr window, string name, double maximumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        AssertElementMaximumDipHeight(window, element, name, maximumHeight);
    }

    private static void AssertNamedElementMinimumDipSize(IntPtr window, string name, double minimumWidth, double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        AssertElementMinimumDipSize(window, element, name, minimumWidth, minimumHeight);
    }

    private static void AssertNamedSliderMinimumDipSize(IntPtr window, string name, double minimumWidth, double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var slider = FindSliderByName(root, name);

        Assert.NotNull(slider);
        AssertElementMinimumDipSize(window, slider, name, minimumWidth, minimumHeight);
    }

    private static void AssertNamedButtonFitsInsideWindowWithMinimumDipSize(
        IntPtr window,
        string name,
        double minimumWidth,
        double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var windowBounds = root.Current.BoundingRectangle;
        var button = FindButtonByName(root, name);

        Assert.NotNull(button);
        AssertElementFitsInsideWindow(button, windowBounds, name);
        AssertElementMinimumDipSize(window, button, name, minimumWidth, minimumHeight);
    }

    private static void AssertNamedButtonFitsInsideChannelListWithRightInset(IntPtr window, string name, double minimumRightInset)
    {
        var root = AutomationElement.FromHandle(window);
        var list = FindListByName(root, "Channel gain list");
        var button = FindButtonByName(root, name);

        Assert.NotNull(list);
        Assert.NotNull(button);
        AssertElementFitsInsideContainerWithRightInset(window, button, list, name, minimumRightInset);
    }

    private static void AssertNamedEditFitsInsideChannelListWithMinimumDipSize(
        IntPtr window,
        string name,
        double minimumWidth,
        double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var list = FindListByName(root, "Channel gain list");
        var edit = FindEditByName(root, name);

        Assert.NotNull(list);
        Assert.NotNull(edit);
        AssertElementFitsInsideWindow(edit, list.Current.BoundingRectangle, name);
        AssertElementMinimumDipSize(window, edit, name, minimumWidth, minimumHeight);
    }

    private static void ExpandNamedElement(IntPtr window, string name)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        var pattern = element.GetCurrentPattern(ExpandCollapsePattern.Pattern) as ExpandCollapsePattern;
        Assert.NotNull(pattern);
        pattern.Expand();
    }

    private static void AssertCheckboxMinimumDipSize(IntPtr window, string name, double minimumWidth, double minimumHeight)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindCheckboxByName(root, name);

        Assert.NotNull(element);
        AssertElementMinimumDipSize(window, element, name, minimumWidth, minimumHeight);
    }

    private static void AssertNamedElementsShareRightEdge(IntPtr window, string[] names, double tolerance)
    {
        var root = AutomationElement.FromHandle(window);
        double smallestRightEdge = double.MaxValue;
        double largestRightEdge = double.MinValue;
        foreach (string name in names)
        {
            var element = FindCheckboxByName(root, name);
            Assert.NotNull(element);

            double rightEdge = element.Current.BoundingRectangle.Right;
            smallestRightEdge = Math.Min(smallestRightEdge, rightEdge);
            largestRightEdge = Math.Max(largestRightEdge, rightEdge);
        }

        double variation = largestRightEdge - smallestRightEdge;
        Assert.True(
            variation <= tolerance,
            $"Settings checkbox right edges differ by {variation:F1} pixels, exceeding the {tolerance:F1} pixel tolerance.");
    }

    private static void AssertNamedElementHasVisibleInkPixels(IntPtr window, string name)
    {
        using var dpiAwareness = PerMonitorDpiAwarenessScope.Enter();

        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);
        Assert.NotNull(element);
        using Bitmap? bitmap = CaptureWindow(window, out NativeRect clientRect);
        Assert.NotNull(bitmap);
        string screenshotPath = SaveEvidenceScreenshot(bitmap, name);

        var bounds = element.Current.BoundingRectangle;
        int minimumDarkPixels = 4;
        int darkPixels = 0;
        int left = Math.Max(0, (int)Math.Ceiling(bounds.Left - clientRect.Left + (bounds.Width * 0.25)));
        int right = Math.Min(bitmap.Width, (int)Math.Floor(bounds.Right - clientRect.Left - (bounds.Width * 0.25)));
        int top = Math.Max(0, (int)Math.Ceiling(bounds.Top - clientRect.Top + (bounds.Height * 0.25)));
        int bottom = Math.Min(bitmap.Height, (int)Math.Floor(bounds.Bottom - clientRect.Top - (bounds.Height * 0.25)));
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (pixel.R <= 40 && pixel.G <= 40 && pixel.B <= 40)
                {
                    darkPixels++;
                }
            }
        }

        Assert.True(
            darkPixels >= minimumDarkPixels,
            $"{name} did not render enough dark foreground pixels over its light background; found {darkPixels}. Screenshot: {screenshotPath}");
    }

    private static void AssertNamedElementIsDisabled(IntPtr window, string name)
    {
        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        Assert.Equal(ControlType.Button, element.Current.ControlType);
        Assert.False(element.Current.IsEnabled, $"{name} must be disabled for the deterministic render fixture.");
    }

    private static void AssertDeviceTestActionPaintsVisibleLabel(IntPtr window, string name)
    {
        using var dpiAwareness = PerMonitorDpiAwarenessScope.Enter();

        var root = AutomationElement.FromHandle(window);
        var element = FindElementByName(root, name);

        Assert.NotNull(element);
        using Bitmap? bitmap = CaptureWindow(window, out NativeRect clientRect);
        Assert.NotNull(bitmap);
        string screenshotPath = SaveEvidenceScreenshot(bitmap, name);

        var bounds = element.Current.BoundingRectangle;
        int left = (int)Math.Ceiling(bounds.Left - clientRect.Left);
        int right = (int)Math.Floor(bounds.Right - clientRect.Left);
        int top = (int)Math.Ceiling(bounds.Top - clientRect.Top);
        int bottom = (int)Math.Floor(bounds.Bottom - clientRect.Top);

        uint dpi = GetDpiForWindow(window);
        Assert.True(dpi > 0, $"Could not resolve the DPI for window {window}.");
        int inset = (int)Math.Ceiling(ButtonCornerRadiusDips * (dpi / 96d)) + ButtonBorderInsetPixels;
        try
        {
            AssertButtonHasReadableDarkSurfaceAndLightLabel(bitmap, Rectangle.FromLTRB(left, top, right, bottom), inset, name);
        }
        catch (Xunit.Sdk.XunitException exception)
        {
            throw new Xunit.Sdk.XunitException(exception.Message + " Screenshot: " + screenshotPath);
        }
    }

    private static void AssertResponsiveChannelWorkspace(IntPtr window)
    {
        SaveWindowEvidence(window, "channels-1000x700");
        var root = AutomationElement.FromHandle(window);
        var windowBounds = root.Current.BoundingRectangle;
        var dynamics = FindElementByName(root, "Mix comparison, demo signal");
        var channels = FindListByName(root, "Channel gain list");
        var outerScroll = FindElementByAutomationId(root, "WorkspaceContentScroll");

        Assert.NotNull(dynamics);
        Assert.NotNull(channels);
        Assert.NotNull(outerScroll);
        Assert.True(dynamics.Current.BoundingRectangle.Top < channels.Current.BoundingRectangle.Top, "Narrow layout must place Dynamics above the channel card.");
        AssertElementFitsInsideWindow(dynamics, windowBounds, "Dynamics card heading");
        AssertLegendFitsScope(root, dynamics, "minimum-width comparison legend");

        var outerPattern = outerScroll.GetCurrentPattern(ScrollPattern.Pattern) as ScrollPattern;
        Assert.NotNull(outerPattern);
        outerPattern.SetScrollPercent(ScrollPattern.NoScroll, 100d);
        Thread.Sleep(150);
        SaveWindowEvidence(window, "channels-1000x700-scrolled");

        root = AutomationElement.FromHandle(window);
        channels = FindListByName(root, "Channel gain list");
        var list = FindListByName(root, "Channel gain list");
        Assert.NotNull(channels);
        Assert.NotNull(list);
        AssertElementFitsInsideWindow(channels, windowBounds, "Channel card heading after outer scroll");
        AssertElementMaximumDipHeight(window, list, "Channel gain list", 420d);

        var listPattern = list.GetCurrentPattern(ScrollPattern.Pattern) as ScrollPattern;
        Assert.NotNull(listPattern);
        AssertNamedEditFitsInsideChannelListWithMinimumDipSize(window, "Channel A.1 name", 100d, 24d);
        AssertNamedSliderMinimumDipSize(window, "Render channel gain slider", 88d, 24d);
        AssertNamedButtonFitsInsideWindowWithMinimumDipSize(window, "Test Render channel", 24d, 24d);
        AssertNamedButtonFitsInsideChannelListWithRightInset(window, "Test Render channel", 8d);

        listPattern.SetScrollPercent(ScrollPattern.NoScroll, 100d);
        Thread.Sleep(150);
        root = AutomationElement.FromHandle(window);
        Assert.NotNull(FindEditByName(root, "Channel A.32 name"));
    }

    [Theory]
    // The normal 1320-DIP outer width leaves approximately 990 DIPs after the fixed
    // navigation rail, workspace margins, and non-client area.
    [InlineData(1320d)]
    public void App_KeepsChannelControlsReachableAtAndAboveResponsiveBreakpoint(double windowWidth)
    {
        using var run = SelfTestRun.Start(startMinimized: false, page: "ChannelsAndDynamics", windowWidth: windowWidth);
        IntPtr window = run.WaitForMainWindow();
        SaveWindowEvidence(window, "channels-default-1320x700");
        var root = AutomationElement.FromHandle(window);
        var dynamics = FindElementByName(root, "Mix comparison, demo signal");
        var list = FindListByName(root, "Channel gain list");

        Assert.NotNull(dynamics);
        Assert.NotNull(list);
        Assert.True(
            Math.Abs(dynamics.Current.BoundingRectangle.Top - list.Current.BoundingRectangle.Top) < 120d,
            $"Expected side-by-side cards at window width {windowWidth}; scope bounds {dynamics.Current.BoundingRectangle}, list bounds {list.Current.BoundingRectangle}.");
        AssertLegendFitsScope(root, dynamics, "default-width comparison legend");
        AssertElementMinimumDipSize(window, list, "Channel gain list", 460d, 1d);
        AssertNamedEditFitsInsideChannelListWithMinimumDipSize(window, "Channel A.1 name", 100d, 24d);
        AssertNamedSliderMinimumDipSize(window, "Render channel gain slider", 88d, 24d);
        AssertNamedButtonFitsInsideWindowWithMinimumDipSize(window, "Test Render channel", 24d, 24d);
        AssertNamedButtonFitsInsideChannelListWithRightInset(window, "Test Render channel", 8d);
    }

    private static void InvokeNamedButton(IntPtr window, string name)
    {
        var root = AutomationElement.FromHandle(window);
        var button = FindButtonByName(root, name);
        Assert.NotNull(button);
        var pattern = button.GetCurrentPattern(InvokePattern.Pattern) as InvokePattern;
        Assert.NotNull(pattern);
        pattern.Invoke();
    }

    private static void InvokeSaveAndAssertFirstAnnouncement(IntPtr window, string expectedPrefix)
    {
        var root = AutomationElement.FromHandle(window);
        int announcements = 0;
        AutomationEventHandler handler = (sender, _) =>
        {
            if (sender is AutomationElement element
                && string.Equals(element.Current.AutomationId, "SaveStatusMessage", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref announcements);
            }
        };

        Automation.AddAutomationEventHandler(
            AutomationElementIdentifiers.LiveRegionChangedEvent,
            root,
            TreeScope.Subtree,
            handler);
        try
        {
            InvokeNamedButton(window, "Save settings");
            Assert.True(
                WaitUntil(() => Volatile.Read(ref announcements) == 1, TimeSpan.FromSeconds(2)),
                $"The first {expectedPrefix} save status did not raise a live-region event.");
            Assert.Equal(1, Volatile.Read(ref announcements));
            AssertSaveStatus(window, expectedPrefix);
        }
        finally
        {
            Automation.RemoveAutomationEventHandler(
                AutomationElementIdentifiers.LiveRegionChangedEvent,
                root,
                handler);
        }
    }

    private static void AssertSaveStatus(IntPtr window, string expectedPrefix)
    {
        Thread.Sleep(150);
        var root = AutomationElement.FromHandle(window);
        var status = FindElementByAutomationId(root, "SaveStatusMessage");
        Assert.NotNull(status);
        Assert.StartsWith(expectedPrefix, status.Current.Name, StringComparison.Ordinal);
        AssertElementFitsInsideWindow(status, root.Current.BoundingRectangle, "Save status");
    }

    private static void AssertLegendFitsScope(AutomationElement root, AutomationElement scope, string description)
    {
        var legend = FindElementByAutomationId(root, "ComparisonLegend");
        Assert.NotNull(legend);
        var legendBounds = legend.Current.BoundingRectangle;
        var scopeBounds = scope.Current.BoundingRectangle;
        Assert.True(
            legendBounds.Left >= scopeBounds.Left && legendBounds.Right <= scopeBounds.Right,
            $"{description} escaped its scope bounds: legend {legendBounds}, scope {scopeBounds}.");
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return condition();
    }

    private static string SaveEvidenceScreenshot(Bitmap bitmap, string label)
    {
        string safeLabel = string.Concat(label.Select(character => char.IsLetterOrDigit(character) ? character : '-'));
        string path = Path.Combine(Path.GetTempPath(), "takt-task3-" + safeLabel + ".png");
        bitmap.Save(path);
        return path;
    }

    private static void SaveWindowEvidence(IntPtr window, string label)
    {
        using Bitmap? bitmap = CaptureWindow(window, out _);
        Assert.NotNull(bitmap);
        _ = SaveEvidenceScreenshot(bitmap, label);
    }

    private sealed class PerMonitorDpiAwarenessScope : IDisposable
    {
        private readonly IntPtr _previousContext;
        private bool _disposed;

        private PerMonitorDpiAwarenessScope(IntPtr previousContext)
        {
            _previousContext = previousContext;
        }

        public static PerMonitorDpiAwarenessScope Enter()
        {
            IntPtr previousContext = SetThreadDpiAwarenessContext(PerMonitorDpiAwarenessContext);
            if (previousContext == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"Could not set Per-Monitor DPI awareness for pixel assertions. Win32 error: {Marshal.GetLastWin32Error()}.");
            }

            return new PerMonitorDpiAwarenessScope(previousContext);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (SetThreadDpiAwarenessContext(_previousContext) == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"Could not restore the calling thread DPI awareness after pixel assertions. Win32 error: {Marshal.GetLastWin32Error()}.");
            }
        }
    }

    /// <summary>
    /// Makes only the isolated child window topmost while the desktop compositor is sampled,
    /// then restores its former topmost state without activating or moving it.
    /// </summary>
    private sealed class TemporaryTopmostLease : IDisposable
    {
        private readonly IntPtr _window;
        private readonly bool _wasTopmost;
        private bool _disposed;

        private TemporaryTopmostLease(IntPtr window, bool wasTopmost)
        {
            _window = window;
            _wasTopmost = wasTopmost;
        }

        public static TemporaryTopmostLease Acquire(IntPtr window)
        {
            const int DwmwaCloaked = 14;
            int cloaked;
            if (DwmGetWindowAttribute(window, DwmwaCloaked, out cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                throw new InvalidOperationException("The isolated TAKT test window is cloaked, so its desktop surface cannot be captured.");
            }

            bool wasTopmost = (GetWindowLongPtr(window, GwlExStyle).ToInt64() & WsExTopmost) != 0;
            bool promoted = false;
            // Normalize an existing non-topmost WPF window before its first temporary
            // promotion. Without this, Windows can acknowledge the call but leave it behind
            // other windows. Keep the style and pixel checks below as the evidence.
            if (!wasTopmost && !SetWindowPos(window, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate))
            {
                throw new InvalidOperationException("Could not normalize the TAKT test window z-order.");
            }
            if (!wasTopmost
                && !SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate))
            {
                throw new InvalidOperationException("Could not temporarily expose the TAKT test window for capture.");
            }
            promoted = !wasTopmost;

            if ((GetWindowLongPtr(window, GwlExStyle).ToInt64() & WsExTopmost) == 0)
            {
                if (promoted)
                {
                    _ = SetWindowPos(window, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                }

                throw new InvalidOperationException("The isolated TAKT test window did not receive the requested temporary topmost state.");
            }

            return new TemporaryTopmostLease(window, wasTopmost);
        }

        public void Dispose()
        {
            if (_disposed || _wasTopmost)
            {
                return;
            }

            _disposed = true;
            if (!SetWindowPos(_window, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate))
            {
                throw new InvalidOperationException("Could not restore the TAKT test window topmost state.");
            }
        }
    }

    private static void AssertButtonHasReadableDarkSurfaceAndLightLabel(
        Bitmap bitmap,
        Rectangle buttonBounds,
        int inset,
        string buttonDescription)
    {
        PixelContrastCounts pixels = CountCentralButtonPixels(bitmap, buttonBounds, inset);
        Assert.True(pixels.SampleCount > 0, $"{buttonDescription} has no central pixels to inspect.");
        Assert.True(
            pixels.DarkPixels >= MinimumDarkSurfacePixels,
            $"{buttonDescription} did not paint enough dark central surface pixels; found {pixels.DarkPixels}.");
        Assert.True(
            pixels.LightPixels >= MinimumLightLabelPixels,
            $"{buttonDescription} did not paint enough readable light label pixels; found {pixels.LightPixels}.");
    }

    private static PixelContrastCounts CountCentralButtonPixels(Bitmap bitmap, Rectangle buttonBounds, int inset)
    {
        int left = Math.Max(0, buttonBounds.Left + inset);
        int right = Math.Min(bitmap.Width, buttonBounds.Right - inset);
        int top = Math.Max(0, buttonBounds.Top + inset);
        int bottom = Math.Min(bitmap.Height, buttonBounds.Bottom - inset);
        int darkPixels = 0;
        int lightPixels = 0;

        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                double luminance = (0.2126d * pixel.R) + (0.7152d * pixel.G) + (0.0722d * pixel.B);
                if (luminance < 50d)
                {
                    darkPixels++;
                }

                if (luminance > 90d)
                {
                    lightPixels++;
                }
            }
        }

        return new PixelContrastCounts(darkPixels, lightPixels, Math.Max(0, right - left) * Math.Max(0, bottom - top));
    }

    private readonly record struct PixelContrastCounts(int DarkPixels, int LightPixels, int SampleCount);

    private static AutomationElement? FindElementByAutomationId(AutomationElement root, string automationId)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
    }

    private static AutomationElement? FindElementByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name));
    }

    private static AutomationElement? FindCheckboxByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                new PropertyCondition(AutomationElement.NameProperty, name)));
    }

    private static AutomationElement? FindSliderByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Slider),
                new PropertyCondition(AutomationElement.NameProperty, name)));
    }

    private static AutomationElement? FindButtonByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, name)));
    }

    private static AutomationElement? FindEditByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.NameProperty, name)));
    }

    private static AutomationElement? FindListByName(AutomationElement root, string name)
    {
        return root.FindFirst(
            TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
                new PropertyCondition(AutomationElement.NameProperty, name)));
    }

    private static void AssertElementFitsInsideWindow(AutomationElement element, System.Windows.Rect windowBounds, string elementDescription)
    {
        var elementBounds = element.Current.BoundingRectangle;
        Assert.True(
            elementBounds.Left >= windowBounds.Left
                && elementBounds.Top >= windowBounds.Top
                && elementBounds.Right <= windowBounds.Right
                && elementBounds.Bottom <= windowBounds.Bottom,
            $"{elementDescription} bounds {elementBounds} are outside window {windowBounds}.");
    }

    private static void AssertElementFitsInsideContainerWithRightInset(
        IntPtr window,
        AutomationElement element,
        AutomationElement container,
        string elementDescription,
        double minimumRightInset)
    {
        uint dpi = GetDpiForWindow(window);
        Assert.True(dpi > 0, $"Could not resolve the DPI for window {window}.");

        var elementBounds = element.Current.BoundingRectangle;
        var containerBounds = container.Current.BoundingRectangle;
        double rightInsetPixels = minimumRightInset * (dpi / 96d);
        Assert.True(
            elementBounds.Left >= containerBounds.Left
                && elementBounds.Top >= containerBounds.Top
                && elementBounds.Right <= containerBounds.Right - rightInsetPixels
                && elementBounds.Bottom <= containerBounds.Bottom,
            $"{elementDescription} bounds {elementBounds} are not contained within list bounds {containerBounds} with a {minimumRightInset:F1} DIP right inset.");
    }

    private static void AssertElementMaximumDipHeight(
        IntPtr window,
        AutomationElement element,
        string elementDescription,
        double maximumHeight)
    {
        uint dpi = GetDpiForWindow(window);
        Assert.True(dpi > 0, $"Could not resolve the DPI for window {window}.");

        double heightInDips = element.Current.BoundingRectangle.Height / (dpi / 96d);
        Assert.True(
            heightInDips <= maximumHeight,
            $"{elementDescription} height {heightInDips:F1} DIPs exceeds the {maximumHeight:F1} DIP maximum.");
    }

    private static void AssertElementMaximumDipWidth(
        IntPtr window,
        AutomationElement element,
        string elementDescription,
        double maximumWidth)
    {
        uint dpi = GetDpiForWindow(window);
        Assert.True(dpi > 0, $"Could not resolve the DPI for window {window}.");

        double widthInDips = element.Current.BoundingRectangle.Width / (dpi / 96d);
        Assert.True(
            widthInDips <= maximumWidth,
            $"{elementDescription} width {widthInDips:F1} DIPs exceeds the {maximumWidth:F1} DIP maximum.");
    }

    private static void AssertElementMinimumDipSize(
        IntPtr window,
        AutomationElement element,
        string elementDescription,
        double minimumWidth,
        double minimumHeight)
    {
        uint dpi = GetDpiForWindow(window);
        Assert.True(dpi > 0, $"Could not resolve the DPI for window {window}.");

        double scale = dpi / 96d;
        double widthInDips = element.Current.BoundingRectangle.Width / scale;
        double heightInDips = element.Current.BoundingRectangle.Height / scale;
        Assert.True(
            widthInDips >= minimumWidth && heightInDips >= minimumHeight,
            $"{elementDescription} bounds {widthInDips:F1} x {heightInDips:F1} DIPs are below the {minimumWidth:F1} x {minimumHeight:F1} DIP minimum.");
    }

    /// <summary>
    /// One isolated TAKT self-test process and its temporary settings profile.
    /// </summary>
    private sealed class SelfTestRun : IDisposable
    {
        private readonly Process _process;
        private readonly string _appDataRoot;
        private readonly StringBuilder _output = new();

        private SelfTestRun(Process process, string appDataRoot)
        {
            _process = process;
            _appDataRoot = appDataRoot;
        }

        public string Output => "Process output: " + _output;
        public bool ExitsWithin(int milliseconds) => _process.WaitForExit(milliseconds);

        public static SelfTestRun Start(
            bool startMinimized,
            string? page = null,
            bool useDirectoryAsSettingsPath = false,
            double? windowWidth = null,
            bool updateOnly = false,
            string? executableOverride = null)
        {
            string executable = executableOverride ?? ResolveExecutable();
            string appDataRoot = Path.Combine(Path.GetTempPath(), "takt-smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(appDataRoot);
            string settingsPath = useDirectoryAsSettingsPath
                ? Path.Combine(appDataRoot, "save-denied")
                : Path.Combine(appDataRoot, "settings.json");

            // Always written, so the run never silently falls back to the developer's real
            // profile — which would make these assertions meaningless.
            if (useDirectoryAsSettingsPath)
            {
                // Save writes a sibling temporary file then atomically moves it into this
                // path. An existing directory makes that final move fail without ACL or
                // profile access, exercising the visible failure state deterministically.
                Directory.CreateDirectory(settingsPath);
            }
            else
            {
                File.WriteAllText(settingsPath, JsonSerializer.Serialize(new { StartMinimized = startMinimized }));
            }

            string arguments = page == null
                ? App.RenderSelfTestSwitch
                : App.RenderSelfTestSwitch + " --render-selftest-page=" + page;
            if (updateOnly)
            {
                arguments += " --update-only";
            }
            if (windowWidth.HasValue)
            {
                arguments += " " + App.RenderSelfTestWidthSwitchPrefix + windowWidth.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var startInfo = new ProcessStartInfo(executable, arguments)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.Environment[TAKT.App.Settings.SettingsStore.SettingsPathVariable] = settingsPath;

            Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("TAKT did not start.");

            var run = new SelfTestRun(process, appDataRoot);
            process.OutputDataReceived += (_, args) =>
            {
                if (args.Data != null)
                {
                    lock (run._output)
                    {
                        run._output.AppendLine(args.Data);
                    }
                }
            };
            process.BeginOutputReadLine();
            return run;
        }

        public void WaitForStartupMarker()
        {
            DateTime deadline = DateTime.UtcNow + StartupTimeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (_output)
                {
                    if (_output.ToString().Contains(App.RenderSelfTestMarker, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                if (_process.HasExited)
                {
                    break;
                }

                Thread.Sleep(100);
            }

            Assert.Fail($"TAKT did not report startup within {StartupTimeout.TotalSeconds:N0}s. {Output}");
        }

        public IntPtr WaitForMainWindow()
        {
            WaitForStartupMarker();

            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                IntPtr window = FindMainWindow();
                if (window != IntPtr.Zero && IsWindowVisible(window))
                {
                    _ = GetWindowThreadProcessId(window, out uint windowProcessId);
                    Assert.Equal((uint)_process.Id, windowProcessId);
                    // Let the first frame settle before sampling pixels.
                    Thread.Sleep(750);
                    return window;
                }

                Thread.Sleep(100);
            }

            return FindMainWindow();
        }

        public IntPtr FindMainWindow()
        {
            if (_process.HasExited)
            {
                return IntPtr.Zero;
            }

            _process.Refresh();
            return _process.MainWindowHandle;
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            _process.Dispose();

            try
            {
                Directory.Delete(_appDataRoot, recursive: true);
            }
            catch (IOException)
            {
                // A leaked temp profile must not fail the run.
            }
        }

        /// <summary>
        /// Locates the built TAKT executable from the test assembly's output location.
        /// </summary>
        /// <returns>Full path to TAKT.exe.</returns>
        public static string ResolveExecutable()
        {
            string testDirectory = AppContext.BaseDirectory;
            var current = new DirectoryInfo(testDirectory);
            while (current != null && !string.Equals(current.Name, "tests", StringComparison.OrdinalIgnoreCase))
            {
                current = current.Parent;
            }

            DirectoryInfo repositoryRoot = current?.Parent
                ?? throw new InvalidOperationException("Could not locate the repository root from " + testDirectory);

            string configuration = testDirectory.Contains(
                Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
                ? "Release"
                : "Debug";

            string executable = Path.Combine(
                repositoryRoot.FullName,
                "src",
                "TAKT.App",
                "bin",
                configuration,
                "net10.0-windows",
                "TAKT.exe");

            Assert.True(File.Exists(executable), "Built TAKT.exe not found at " + executable);
            return executable;
        }
    }
}
