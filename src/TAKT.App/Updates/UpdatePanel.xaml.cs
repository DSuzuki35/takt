using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TAKT.App.Settings;
using TAKT.Update;

namespace TAKT.App.Updates;

public partial class UpdatePanel : UserControl
{
    private AppSettings settings = null!;
    private SettingsStore store = null!;
    private Action closeForInstall = null!;
    private Action saveBeforeInstall = null!;
    private Action<bool>? reportAvailable;
    private readonly string app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private CancellationTokenSource? active;
    private bool recovery;
    private Version? staged;
    private readonly Func<string> cache;
    private readonly Func<CancellationToken, Task<Version?>> checkRelease;
    private bool cacheUnavailable;
    private string Cache => cache();
    private string Zip => Paths.Check(Path.Combine(Cache, "release.zip"));

    public UpdatePanel() : this(() => UpdateHost.Cache(AppContext.BaseDirectory)) { }
    internal UpdatePanel(Func<string> cache, Func<CancellationToken, Task<Version?>>? checkRelease = null)
    {
        this.cache = cache;
        this.checkRelease = checkRelease ?? DownloadStageAsync;
        InitializeComponent();
    }

    internal void Initialize(SettingsStore store, AppSettings settings, Action closeForInstall, bool recovery,
        Action<bool>? reportAvailable = null, Action? saveBeforeInstall = null)
    {
        this.store = store;
        this.settings = settings;
        this.closeForInstall = closeForInstall;
        this.saveBeforeInstall = saveBeforeInstall ?? (() => store.Save(settings));
        this.reportAvailable = reportAvailable;
        this.recovery = recovery;
        Automatic.IsChecked = settings.AutomaticUpdates;
        Status.Text = recovery ? "An update was interrupted. Restore the previous installation before starting TAKT or SimHub." : "Installed version " + BuildExpiration.Version;
        if (!recovery && !App.IsRenderSelfTest)
        {
            try
            {
                string path = Zip;
                if (ReleaseFeed.NewerVersion("v" + settings.StagedUpdateVersion, Version.Parse(BuildExpiration.Version)) is { } cached)
                {
                    using var readable = File.OpenRead(path);
                    ShowAvailable(cached);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                settings.StagedUpdateVersion = null;
                Status.Text = "The staged download was removed. TAKT can check for it again.";
                Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                cacheUnavailable = true;
                Status.Text = "The update cache is unavailable. Use a readable local installation and check again. " + ex.Message;
            }

            settings.SimHubDirectory ??= DetectSimHub();
        }
        RefreshControls();
    }

    private static string? DetectSimHub()
    {
        foreach (var process in Process.GetProcessesByName("SimHubWPF"))
        {
            using (process)
            {
                try { if (process.MainModule?.FileName is { } path)
                    {
                        return Paths.SimHub(Path.GetDirectoryName(path)!);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            string path = Path.Combine(Environment.GetFolderPath(folder), "SimHub");
            if (File.Exists(Path.Combine(path, "SimHubWPF.exe")))
            {
                return path;
            }
        }
        return null;
    }

    internal async Task StartupAsync()
    {
        if (App.IsRenderSelfTest || recovery || cacheUnavailable || !settings.AutomaticUpdates)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (settings.LastUpdateCheckUtc <= now && now - settings.LastUpdateCheckUtc < TimeSpan.FromDays(1))
        {
            return;
        }

        await CheckAsync();
    }

    private void RefreshControls()
    {
        bool idle = active == null;
        Automatic.IsEnabled = Browse.IsEnabled = Check.IsEnabled = idle && !recovery && !App.IsRenderSelfTest;
        CancelCheck.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        Install.Visibility = staged != null || recovery ? Visibility.Visible : Visibility.Collapsed;
        Install.IsEnabled = idle && !App.IsRenderSelfTest && (recovery || staged != null);
        Install.Content = recovery ? "Restore previous version" : "Install " + staged;
        Notes.Visibility = staged != null ? Visibility.Visible : Visibility.Collapsed;
        Forget.Visibility = idle && !recovery && settings.SimHubDirectory is { } configured
            && !File.Exists(Path.Combine(configured, "SimHubWPF.exe")) ? Visibility.Visible : Visibility.Collapsed;
        Destination.Text = recovery ? "The recovery confirmation shows the verified installation folders."
            : settings.SimHubDirectory is { } path ? "SimHub folder: " + path
            : "No SimHub installation selected. An app-only update also refreshes the packaged plugin copies.";
    }

    private void ChangeAutomatic(object sender, RoutedEventArgs e)
    {
        settings.AutomaticUpdates = Automatic.IsChecked == true;
        Save();
    }

    private void Save()
    {
        try { store.Save(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Could not save update preferences. " + ex.Message; }
    }

    private async void CheckClick(object sender, RoutedEventArgs e) => await CheckAsync();
    internal async Task CheckAsync()
    {
        if (active != null || App.IsRenderSelfTest)
        {
            return;
        }

        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        active = cancel;
        try
        {
            RefreshControls();
            Status.Text = "Checking GitHub for a stable release…";
            settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            store.Save(settings);
            _ = Zip;
            cacheUnavailable = false;
            var version = await checkRelease(cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (version == null)
            {
                staged = null;
                reportAvailable?.Invoke(false);
                settings.StagedUpdateVersion = null;
                store.Save(settings);
                Status.Text = "No newer stable release is available.";
                return;
            }
            settings.StagedUpdateVersion = version.ToString();
            store.Save(settings);
            ShowAvailable(version);
        }
        catch (OperationCanceledException) { Status.Text = "Update check canceled or timed out."; }
        catch (Exception ex) { Status.Text = "Could not check or download the update. " + ex.Message; }
        finally
        {
            active = null;
            RefreshControls();
        }
    }

    private async Task<Version?> DownloadStageAsync(CancellationToken token)
    {
        var feed = new ReleaseFeed();
        var release = await feed.LatestAsync(Version.Parse(BuildExpiration.Version), token);
        if (release == null)
        {
            return null;
        }

        Status.Text = $"Downloading and verifying TAKT {release.Version}…";
        Directory.CreateDirectory(Cache);
        string download = Paths.Check(Path.Combine(Cache, Guid.NewGuid().ToString("N") + ".zip"));
        string extraction = Paths.Check(Path.Combine(Cache, Guid.NewGuid().ToString("N")));
        try
        {
            await feed.DownloadAsync(release, download, token);
            await Task.Run(() => PackageLayout.Extract(download, release, extraction), token);
            token.ThrowIfCancellationRequested();
            File.Move(download, Zip, true);
            return release.Version;
        }
        finally
        {
            try
            {
                File.Delete(Paths.Check(download));
                await Task.Run(() => Staging.Remove(extraction), CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
    }

    private void ShowAvailable(Version version)
    {
        staged = version;
        Status.Text = $"TAKT {version} is ready to install. Close SimHub before continuing.";
        reportAvailable?.Invoke(true);
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the folder containing SimHubWPF.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try { settings.SimHubDirectory = Paths.SimHub(dialog.FolderName); Save(); RefreshControls(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private void NotesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (staged != null)
            {
                Process.Start(new ProcessStartInfo($"https://github.com/DSuzuki35/takt/releases/tag/v{staged}") { UseShellExecute = true })?.Dispose();
            }
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        settings.SimHubDirectory = DetectSimHub();
        Save();
        RefreshControls();
    }
    private void CancelClick(object sender, RoutedEventArgs e) => active?.Cancel();
    internal void Stop() => active?.Cancel();

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (active != null || App.IsRenderSelfTest)
        {
            return;
        }

        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        active = cancel;
        try
        {
            RefreshControls();
            string root = Paths.InstallRoot(app, recovery);
            UpdateHost.CheckProcesses(Environment.ProcessId);
            string? sim = recovery ? InstallTransaction.OpenRecovery(root, new LocalFileOperations()).SimHubDirectory : settings.SimHubDirectory ?? DetectSimHub();
            if (sim != null)
            {
                sim = Paths.SimHub(sim);
            }

            string scope = sim == null ? "App only, including the packaged plugin copies. No deployed SimHub plugins will change."
                : "This updates the app and the three deployed plugin DLLs in " + sim + ".";
            string prompt = recovery ? $"Close TAKT and recover {root}? " + (sim == null ? "App only." : "This includes the deployed TAKT plugins in " + sim + ".")
                : $"Install TAKT {staged}? {scope}\n\nTAKT will save your settings and close. Windows may request permission for protected files.";
            if (MessageBox.Show(Window.GetWindow(this), prompt, "TAKT updates", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                return;
            }

            Status.Text = "Preparing the update helper…";
            string helper = Paths.Check(Path.Combine(Cache, "helper"));
            if (!recovery)
            {
                Directory.CreateDirectory(helper);
                foreach (string file in PackageLayout.HelperFiles)
                {
                    string target = Paths.Check(Path.Combine(helper, file));
                    string temporary = Paths.Check(target + "." + Guid.NewGuid().ToString("N"));
                    File.Copy(Paths.Check(Path.Combine(app, file)), temporary);
                    File.Move(temporary, target, true);
                }
            }
            var start = new ProcessStartInfo(Paths.Check(Path.Combine(helper, "TAKT.Updater.exe")))
            {
                WorkingDirectory = helper, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
            };
            start.ArgumentList.Add(recovery ? "recover" : "install");
            start.ArgumentList.Add(app);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(sim ?? "-");
            if (!recovery)
            {
                start.ArgumentList.Add(Zip);
                start.ArgumentList.Add(staged!.ToString());
            }
            using var process = Process.Start(start) ?? throw new IOException("Could not start the TAKT updater.");
            using var input = process.StandardInput;
            await CompleteHandoffAsync(process.StandardOutput, input, cancel.Token);
        }
        catch (OperationCanceledException) { Status.Text = "Update preparation canceled or timed out."; }
        catch (Exception ex) { Status.Text = "Could not start the update. " + ex.Message; }
        finally { active = null; RefreshControls(); }
    }

    internal async Task CompleteHandoffAsync(TextReader output, TextWriter input, CancellationToken token)
    {
        string? response = await output.ReadLineAsync(token);
        if (response != "READY")
        {
            throw new IOException(response ?? "The helper exited before it was ready.");
        }

        token.ThrowIfCancellationRequested();
        saveBeforeInstall();
        await input.WriteLineAsync("INSTALL");
        await input.FlushAsync(CancellationToken.None);
        active = null;
        closeForInstall();
    }
}
