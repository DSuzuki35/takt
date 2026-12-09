using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using TAKT.App.UI;
using Xunit;

namespace TAKT.App.Tests;

public sealed class StatusLiveRegionTests
{
    [Fact]
    public void AnnounceOnNameChange_RaisesOneLiveRegionEventForOneDisplayedStatusChange()
    {
        RunOnSta(() =>
        {
            var label = new Label();
            AutomationProperties.SetAutomationId(label, "StatusUnderTest");
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            AutomationProperties.SetName(label, "Plugin disconnected");
            StatusLiveRegion.SetAnnounceOnNameChange(label, true);

            var window = new Window
            {
                Content = label,
                ShowInTaskbar = false,
                Width = 200,
                Height = 100,
            };

            AutomationEventHandler? handler = null;
            AutomationElement? status = null;
            try
            {
                window.Show();
                var root = AutomationElement.FromHandle(new WindowInteropHelper(window).Handle);
                status = root.FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusUnderTest"));
                Assert.NotNull(status);

                int eventsRaised = 0;
                handler = (_, _) => Interlocked.Increment(ref eventsRaised);
                Automation.AddAutomationEventHandler(
                    AutomationElementIdentifiers.LiveRegionChangedEvent,
                    status,
                    TreeScope.Element,
                    handler);

                AutomationProperties.SetName(label, "Plugin connected");
                Assert.True(
                    PumpDispatcherUntil(() => Volatile.Read(ref eventsRaised) == 1, TimeSpan.FromSeconds(2)),
                    "The changed status did not raise a live-region event.");
                Assert.Equal(1, Volatile.Read(ref eventsRaised));

                AutomationProperties.SetName(label, "Plugin connected");
                Assert.Equal(1, Volatile.Read(ref eventsRaised));
            }
            finally
            {
                if (handler != null && status != null)
                {
                    Automation.RemoveAutomationEventHandler(
                        AutomationElementIdentifiers.LiveRegionChangedEvent,
                        status,
                        handler);
                }

                window.Close();
            }
        });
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The STA live-region test did not complete.");

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
