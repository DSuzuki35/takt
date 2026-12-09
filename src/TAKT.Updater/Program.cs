using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using TAKT.Update;

namespace TAKT.Updater;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool ready = false;
        string? extraction = null;
        string? root = null;
        string? completion = null;
        int exitCode = 0;
        using var mutex = new Mutex(false, UpdateHost.MutexName);
        if (!UpdateHost.TryEnter(mutex))
        {
            return Error("Another TAKT update is running.", false);
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                throw new InvalidOperationException("Run the TAKT updater as a standard user. Windows will request permission for protected files.");
            }

            bool standalone = args.Length == 2 && args[0] == "recover";
            bool recover = standalone || (args.Length == 4 && args[0] == "recover");
            if (!recover && (args.Length != 6 || args[0] != "install"))
            {
                throw new ArgumentException("Launch updates from TAKT Settings.");
            }

            string app = Paths.Check(args[1]);
            root = Paths.InstallRoot(app, recover);
            using var parent = standalone ? null : Process.GetProcessById(int.Parse(args[2], CultureInfo.InvariantCulture));
            if (parent != null && !string.Equals(parent.MainModule?.FileName, Path.Combine(app, "TAKT.exe"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update must be launched by the installed TAKT application.");
            }

            UpdateHost.CheckProcesses(parent?.Id ?? -1);
            var ops = new ShellFileOperations();
            InstallTransaction tx;
            IReadOnlyDictionary<string,string>? hashes = null;
            if (recover)
            {
                tx = InstallTransaction.OpenRecovery(root, ops);
                if (!standalone && !string.Equals(args[3], tx.SimHubDirectory ?? "-", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The recovery destination changed. Review the installation scope again.");
                }
            }
            else
            {
                if (UpdateHost.Pending(app))
                {
                    throw new IOException("Recover the interrupted update before installing.");
                }

                string? sim = args[3] == "-" ? null : Paths.SimHub(args[3]);
                tx = new InstallTransaction(root, sim, ops);
                var installed = FileVersionInfo.GetVersionInfo(Path.Combine(app, "TAKT.dll"));
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                var latest = new ReleaseFeed().LatestAsync(new Version(installed.FileMajorPart, installed.FileMinorPart, installed.FileBuildPart), timeout.Token).GetAwaiter().GetResult()
                    ?? throw new InvalidDataException("A newer public stable release could not be verified.");
                extraction = Path.Combine(UpdateHost.Cache(app), Guid.NewGuid().ToString("N"));
                if (args[5] != latest.Version.ToString())
                {
                    throw new InvalidDataException("The latest release changed. Check for updates again.");
                }

                hashes = PackageLayout.Extract(Paths.Check(args[4]), latest, extraction);
            }

            // Handshake before changing any installed file. Closing stdin or a parent failure
            // leaves the running app and SimHub installation intact.
            if (standalone)
            {
                string destination = tx.SimHubDirectory is { } folder ? "including the three deployed TAKT plugins in " + folder : "app only";
                if (MessageBox.Show("Recover TAKT in " + root + ", " + destination + "?",
                    "TAKT recovery", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                {
                    return 2;
                }
            }
            else
            {
                if (!AcceptHandoffAsync(Console.In, Console.Out).GetAwaiter().GetResult())
                {
                    return 2;
                }
            }
            ready = true;
            if (parent != null && !parent.WaitForExit(30000))
            {
                throw new IOException("TAKT did not close. The installation was left intact.");
            }

            UpdateHost.CheckAfterHandoff(app);
            using var simLaunchGuard = tx.PreventSimHubLaunch();
            if (recover)
            {
                ops.RestrictElevationToVerifiedRecords(root, tx.SimHubDirectory);
                completion = tx.Rollback() == InstallTransaction.RecoveryResult.CompletedInstall
                    ? "The completed TAKT installation was verified." : "The previous TAKT installation was restored.";
            }
            else
            {
                try
                {
                    tx.Prepare(extraction!, hashes!);
                    ops.RestrictElevationToVerifiedRecords(root, tx.SimHubDirectory);
                    UpdateHost.CheckAfterHandoff(app);
                    tx.Apply(extraction!);
                }
                catch (Exception installFailure)
                {
                    ops.RestrictElevationToVerifiedRecords(root, tx.SimHubDirectory);
                    if (!UpdateHost.Pending(app))
                    {
                        throw;
                    }

                    InstallTransaction.RecoveryResult result;
                    try { result = tx.Rollback(); }
                    catch (Exception recoveryFailure)
                    {
                        throw new IOException("Installation stopped. " + installFailure.Message + Environment.NewLine
                            + recoveryFailure.Message, recoveryFailure);
                    }
                    if (result != InstallTransaction.RecoveryResult.CompletedInstall)
                    {
                        throw;
                    }
                }
                completion = args[3] == "-" ? "App-only update completed." : "TAKT and all three deployed SimHub plugins were updated.";
            }
        }
        catch (Exception ex)
        {
            string recovery = root != null && File.Exists(Path.Combine(root, InstallTransaction.JournalName))
                ? " Keep the backups. Reopen TAKT to recover before using SimHub." : "";
            if (ready && root != null && recovery.Length == 0 && !UpdateHost.IsRunning("TAKT"))
            {
                completion = "The update did not complete. " + ex.Message;
                exitCode = 1;
            }
            else
            {
                return Error(ex.Message + recovery, ready || (args.Length == 2 && args[0] == "recover"));
            }
        }
        finally
        {
            if (extraction != null)
            {
                try { Staging.Remove(extraction); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            mutex.ReleaseMutex();
        }
        // All file locks and the cross-process update gate have been released. Only this
        // original standard-user process can restart the audio application.
        if (MessageBox.Show(completion + " Reopen TAKT now?", "TAKT update", MessageBoxButtons.YesNo,
            MessageBoxIcon.Information) == DialogResult.Yes)
        {
            try
            {
                string app = Paths.Check(args[1]);
                if (!UpdateHost.Pending(app) && !UpdateHost.Busy())
                {
                    Process.Start(new ProcessStartInfo(Paths.Check(Path.Combine(app, "TAKT.exe"))) { UseShellExecute = false, WorkingDirectory = app })?.Dispose();
                }
            }
            catch (Exception ex) { return Error("Reopen TAKT manually. " + ex.Message, true); }
        }
        return exitCode;
    }

    private static int Error(string message, bool dialog)
    {
        if (dialog)
        {
            MessageBox.Show(message, "TAKT update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else { Console.WriteLine("ERROR " + message.ReplaceLineEndings(" ")); Console.Out.Flush(); }
        return 1;
    }

    internal static async Task<bool> AcceptHandoffAsync(TextReader input, TextWriter output)
    {
        await output.WriteLineAsync("READY").ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
        // Console.In is a synchronized TextReader: even ReadLineAsync can block the caller
        // before returning its Task. Apply the deadline on a separate worker.
        return await Task.Run(input.ReadLine).WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false) == "INSTALL";
    }
}
