using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;

using TAKT.App.Audio;
using TAKT.App.UI;

using Xunit;

namespace TAKT.App.Tests;

public sealed class DynamicsTraceBufferTests
{
    [Fact]
    public void ConstructorStartsWithANonSilentDemoTrace()
    {
        DynamicsTraceBuffer buffer = new();

        Assert.True(buffer.IsDemo);
        Assert.True(DynamicsPreview.HasUsableSignal(buffer.Raw, buffer.Raw.Length));
    }

    [Fact]
    public void RefreshUsesAUsableLiveTrace()
    {
        var buffer = new DynamicsTraceBuffer();
        float[] fixture = CreateLiveFixture(buffer.Raw.Length);

        bool modeChanged = buffer.Refresh((_, _, destination) => CopyFixture(fixture, destination), "device", 2);

        Assert.True(modeChanged);
        Assert.False(buffer.IsDemo);
        Assert.Equal(fixture, buffer.Raw);
    }

    [Fact]
    public void RefreshReturnsToDemoWhenTheLiveSourceIsSilent()
    {
        var buffer = new DynamicsTraceBuffer();
        float[] fixture = CreateLiveFixture(buffer.Raw.Length);
        buffer.Refresh((_, _, destination) => CopyFixture(fixture, destination), "device", 2);

        bool modeChanged = buffer.Refresh((_, _, destination) =>
        {
            Array.Clear(destination);
            return true;
        }, "device", 2);

        Assert.True(modeChanged);
        Assert.True(buffer.IsDemo);
        Assert.True(DynamicsPreview.HasUsableSignal(buffer.Raw, buffer.Raw.Length));
    }

    [Fact]
    public void RefreshKeepsTheExistingDemoTraceWhenNoLiveSignalArrives()
    {
        DynamicsTraceBuffer buffer = new();

        bool modeChanged = buffer.Refresh(source: null, "device", 2);

        Assert.False(modeChanged);
        Assert.False(buffer.TraceChanged);
    }

    [Fact]
    public void RefreshKeepsTheExistingLiveTraceWhenCopiedSamplesAreUnchanged()
    {
        DynamicsTraceBuffer buffer = new();
        float[] fixture = CreateLiveFixture(buffer.Raw.Length);
        buffer.Refresh((_, _, destination) => CopyFixture(fixture, destination), "device", 2);

        bool modeChanged = buffer.Refresh((_, _, destination) => CopyFixture(fixture, destination), "device", 2);

        Assert.False(modeChanged);
        Assert.False(buffer.TraceChanged);
    }

    [Fact]
    public void RecomputeRespondsToChannelGainWithoutChangingRaw()
    {
        var buffer = CreateLiveBuffer();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 0.5f, headroomDecibels: 0f, limiterKneePercent: 95f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void RecomputeRespondsToHeadroomWithoutChangingRaw()
    {
        var buffer = CreateLiveBuffer();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 1f, headroomDecibels: 9f, limiterKneePercent: 95f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void RecomputeRespondsToLimiterKneeWithoutChangingRaw()
    {
        var buffer = CreateLiveBuffer();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 70f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void DemoPreviewRespondsToChannelGainWithoutChangingRaw()
    {
        DynamicsTraceBuffer buffer = new();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 0.5f, headroomDecibels: 0f, limiterKneePercent: 95f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void DemoPreviewRespondsToHeadroomWithoutChangingRaw()
    {
        DynamicsTraceBuffer buffer = new();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 1f, headroomDecibels: 9f, limiterKneePercent: 95f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void DemoPreviewRespondsToLimiterKneeWithoutChangingRaw()
    {
        DynamicsTraceBuffer buffer = new();
        float[] raw = buffer.Raw.ToArray();
        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 95f);
        float[] firstPreview = buffer.Preview.ToArray();

        buffer.Recompute(channelGain: 1f, headroomDecibels: 0f, limiterKneePercent: 70f);

        Assert.Equal(raw, buffer.Raw);
        Assert.NotEqual(firstPreview, buffer.Preview);
    }

    [Fact]
    public void DemoAtDefaultHeadroomShowsAMaterialLowerLimiterKneePeakReductionWithoutChangingRaw()
    {
        DynamicsTraceBuffer buffer = new();
        float[] raw = buffer.Raw.ToArray();

        buffer.Recompute(
            channelGain: 1f,
            headroomDecibels: MixDynamics.DefaultHeadroomDecibels,
            limiterKneePercent: MixDynamics.MaximumLimiterKneePercent);
        float highKneePeak = PeakMagnitude(buffer.Preview);

        buffer.Recompute(
            channelGain: 1f,
            headroomDecibels: MixDynamics.DefaultHeadroomDecibels,
            limiterKneePercent: MixDynamics.MinimumLimiterKneePercent);
        float lowKneePeak = PeakMagnitude(buffer.Preview);

        Assert.Equal(raw, buffer.Raw);
        Assert.True(
            highKneePeak - lowKneePeak >= 0.05f,
            $"Expected the 70% knee to reduce the controlled peak by at least 0.05, but it reduced it by {highKneePeak - lowKneePeak:F3}.");
    }

    [Fact]
    public void TracePropertyUpdatesDoNotPublishDemoWhileAUsableLiveTraceIsDisplayed()
    {
        RunOnSta(() =>
        {
            float[] fixture = CreateLiveFixture(480);
            Func<string, int, float[], bool> initialSource = (_, _, destination) => CopyFixture(fixture, destination);
            Func<string, int, float[], bool> replacementSource = (_, _, destination) => CopyFixture(fixture, destination);
            var control = new DynamicsScopeControl
            {
                Width = 300,
                Height = 118,
                DeviceId = "initial-device",
                LocalChannel = 1,
                ScopeSource = initialSource,
            };
            var window = new Window
            {
                Content = control,
                ShowInTaskbar = false,
                Width = 320,
                Height = 160,
            };

            try
            {
                window.Show();
                Assert.True(
                    PumpDispatcherUntil(
                        () => AutomationProperties.GetName(control) == "Mix comparison, live signal",
                        TimeSpan.FromSeconds(2)),
                    "The usable fixture did not switch the scope to its Live automation name.");

                control.DeviceId = "replacement-device";
                Assert.Equal("Mix comparison, live signal", AutomationProperties.GetName(control));
                control.LocalChannel = 2;
                Assert.Equal("Mix comparison, live signal", AutomationProperties.GetName(control));
                control.ScopeSource = replacementSource;
                Assert.Equal("Mix comparison, live signal", AutomationProperties.GetName(control));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static DynamicsTraceBuffer CreateLiveBuffer()
    {
        DynamicsTraceBuffer buffer = new();
        float[] fixture = CreateLiveFixture(buffer.Raw.Length);
        buffer.Refresh((_, _, destination) => CopyFixture(fixture, destination), "device", 2);
        return buffer;
    }

    private static float[] CreateLiveFixture(int length)
    {
        float[] fixture = new float[length];
        fixture[4] = 0.4f;
        fixture[8] = -0.7f;
        fixture[12] = 1.2f;
        return fixture;
    }

    private static bool CopyFixture(float[] fixture, float[] destination)
    {
        Array.Copy(fixture, destination, fixture.Length);
        return true;
    }

    private static float PeakMagnitude(float[] samples)
    {
        float peak = 0f;
        foreach (float sample in samples)
        {
            peak = Math.Max(peak, MathF.Abs(sample));
        }

        return peak;
    }

    private static bool PumpDispatcherUntil(Func<bool> condition, TimeSpan timeout)
    {
        if (condition())
        {
            return true;
        }

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = timeout,
        };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return condition();
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The STA dynamics scope test did not complete.");

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
