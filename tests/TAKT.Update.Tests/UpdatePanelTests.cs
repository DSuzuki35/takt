using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TAKT.App.Settings;
using TAKT.App.Updates;
using Xunit;

namespace TAKT.Update.Tests;

[CollectionDefinition("Update panel dispatcher", DisableParallelization = true)]
public sealed class UpdatePanelCollection { }

[Collection("Update panel dispatcher")]
public sealed class UpdatePanelTests(UpdateDispatcher fixture) : IClassFixture<UpdateDispatcher>
{
    [Fact]
    public void UnsupportedCachedAssetKeepsTheUpdateWindowUsable()
    {
        fixture.Run(() =>
        {
            var panel = new UpdatePanel(() => Path.Combine(Path.GetTempPath(), "unsupported:cache"));
            var store = new SettingsStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"));
            panel.Initialize(store, new AppSettings { StagedUpdateVersion = "1.0.3", SimHubDirectory = "isolated" }, () => { }, false);
            Assert.Contains("cache", panel.Status.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Visibility.Collapsed, panel.Install.Visibility);
            Assert.True(panel.Check.IsEnabled);
            Assert.False(panel.Install.IsEnabled);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void MissingStagedZipClearsPersistedMetadataAndRunsOverdueAutomaticCheck()
    {
        fixture.Run(async () =>
        {
            string dir = Directory.CreateTempSubdirectory("TAKT-missing-cache-").FullName;
            try
            {
                var store = new SettingsStore(Path.Combine(dir, "settings.json"));
                store.Save(new AppSettings { AutomaticUpdates = true, StagedUpdateVersion = "1.0.3", LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-2), SimHubDirectory = dir });
                int requests = 0;
                var panel = new UpdatePanel(() => Path.Combine(dir, "missing-cache"), _ =>
                {
                    requests++;
                    return Task.FromResult<Version?>(null);
                });
                panel.Initialize(store, store.Load(), () => { }, false);
                Assert.Null(store.Load().StagedUpdateVersion);
                Assert.False(panel.Install.IsEnabled);
                await panel.StartupAsync();
                Assert.Equal(1, requests);
                await panel.StartupAsync();
                Assert.Equal(1, requests);
            }
            finally { Directory.Delete(dir, true); }
        });
    }

    [Fact]
    public void AutomaticManualAndFailedChecksUpdateTheControlsAndPersistPreferences()
    {
        fixture.Run(async () =>
        {
            string dir = Directory.CreateTempSubdirectory("TAKT-update-ui-").FullName;
            try
            {
                var store = new SettingsStore(Path.Combine(dir, "settings.json"));
                var settings = new AppSettings { AutomaticUpdates = false, SimHubDirectory = dir };
                int requests = 0;
                bool fail = false, available = false;
                Version? next = new Version(1, 0, 3);
                var panel = new UpdatePanel(() => dir, _ =>
                {
                    requests++;
                    if (fail)
                    {
                        throw new IOException("offline fixture");
                    }

                    return Task.FromResult<Version?>(next);
                });
                panel.Initialize(store, settings, () => { }, false, value => available = value);
                await panel.StartupAsync();
                Assert.Equal(0, requests);
                await panel.CheckAsync();
                Assert.True(available);
                Assert.Equal("1.0.3", store.Load().StagedUpdateVersion);
                Assert.True(panel.Install.IsEnabled);
                Assert.Equal(Visibility.Visible, panel.Install.Visibility);
                Assert.Contains("ready to install", panel.Status.Text, StringComparison.OrdinalIgnoreCase);
                panel.Automatic.IsChecked = true;
                panel.Automatic.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.True(store.Load().AutomaticUpdates);
                await panel.StartupAsync();
                Assert.Equal(1, requests);
                settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-2);
                fail = true;
                await panel.StartupAsync();
                Assert.Equal(2, requests);
                Assert.Contains("offline fixture", panel.Status.Text, StringComparison.Ordinal);
                Assert.True(available);
                Assert.True(panel.Install.IsEnabled);
                await panel.StartupAsync();
                Assert.Equal(2, requests);
                next = null;
                fail = false;
                await panel.CheckAsync();
                Assert.Equal(3, requests);
                Assert.False(available);
                Assert.Null(store.Load().StagedUpdateVersion);
                Assert.Equal(Visibility.Collapsed, panel.Install.Visibility);
                Assert.Contains("No newer", panel.Status.Text, StringComparison.Ordinal);
            }
            finally { Directory.Delete(dir, true); }
        });
    }

    [Fact]
    public void CanceledPreparationAndFailedSettingsSaveNeverCommitOrClose()
    {
        fixture.Run(async () =>
        {
            string dir = Directory.CreateTempSubdirectory("TAKT-handoff-ui-").FullName;
            try
            {
                bool closed = false, allowSave = false;
                var store = new SettingsStore(Path.Combine(dir, "settings.json"));
                var settings = new AppSettings { SimHubDirectory = dir };
                var panel = new UpdatePanel(() => dir);
                panel.Initialize(store, settings, () => closed = true, false, saveBeforeInstall: () =>
                {
                    if (!allowSave)
                    {
                        throw new IOException("save failed");
                    }

                    store.Save(settings);
                });
                using var sink = new StringWriter();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => panel.CompleteHandoffAsync(new StringReader("READY"), sink, new CancellationToken(true)));
                await Assert.ThrowsAsync<IOException>(() => panel.CompleteHandoffAsync(new StringReader("ERROR denied"), sink, default));
                await Assert.ThrowsAsync<IOException>(() => panel.CompleteHandoffAsync(new StringReader("READY"), sink, default));
                Assert.False(closed);
                Assert.Empty(sink.ToString());
                allowSave = true;
                await panel.CompleteHandoffAsync(new StringReader("READY"), sink, default);
                Assert.True(closed);
                Assert.Equal("INSTALL" + Environment.NewLine, sink.ToString());
            }
            finally { Directory.Delete(dir, true); }
        });
    }

}

public sealed class UpdateDispatcher : IDisposable
{
    private readonly Thread worker;
    private readonly Dispatcher dispatcher;

    public UpdateDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        worker = new Thread(() =>
        {
            var application = new Application();
            application.Resources["TraceBrush"] = Brushes.White;
            application.Resources["MutedTextBrush"] = Brushes.Gray;
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        });
        worker.IsBackground = true;
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        dispatcher = ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    public void Run(Func<Task> action) =>
        dispatcher.InvokeAsync(action).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

    public void Dispose()
    {
        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
    }
}
