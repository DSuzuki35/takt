using Xunit;

namespace TAKT.Update.Tests;

public sealed class TransactionTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("TAKT-transaction-").FullName;
    public void Dispose() => Directory.Delete(temp, true);

    [Fact]
    public void ExclusiveSimHubGuardPreventsStartingTheSelectedExecutable()
    {
        string app = Directory.CreateDirectory(Path.Combine(temp, "live", "App")).FullName;
        Directory.CreateDirectory(Path.Combine(temp, "live", "SimHubPlugin"));
        File.WriteAllText(Path.Combine(app, "TAKT.exe"), "old");
        File.WriteAllText(Path.Combine(app, "TAKT.dll"), "old");
        string sim = Directory.CreateDirectory(Path.Combine(temp, "sim")).FullName;
        string exe = Path.Combine(sim, "SimHubWPF.exe");
        // A system executable copied to the private fixture avoids invoking SimHub.
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), exe);
        var tx = new InstallTransaction(Path.Combine(temp, "live"), sim, new LocalFileOperations());
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using (tx.PreventSimHubLaunch())
        {
            var failure = Assert.Throws<System.ComponentModel.Win32Exception>(() => System.Diagnostics.Process.Start(start));
            Assert.Equal(32, failure.NativeErrorCode);
        }
        using var child = System.Diagnostics.Process.Start(start)!;
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(0, child.ExitCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedOrInterruptedReplacementRestoresBothRoots(bool automaticRollback)
    {
        string root = Path.Combine(temp, "live");
        string sim = Path.Combine(temp, "sim");
        string staged = Path.Combine(temp, "source");
        Directory.CreateDirectory(sim);
        File.WriteAllText(Path.Combine(sim, "SimHubWPF.exe"), "sim");
        File.WriteAllText(Path.Combine(sim, "user.txt"), "keep");
        foreach (string? name in PackageLayout.Files.Append(PackageLayout.Manifest))
        {
            foreach (var (dir, content) in new[] { (root, "old"), (staged, "new") })
            {
                string path = Path.Combine(dir, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }
        }
        foreach (string file in PackageLayout.Plugins)
        {
            File.WriteAllText(Path.Combine(sim, file), "old");
        }

        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, PackageLayout.Files.Append(PackageLayout.Manifest).ToDictionary(n => n, n => PackageLayout.Hash(Path.Combine(staged, n))));
        // Interrupt after replacing the app and one deployed plugin. An exclusive handle on the
        // next deployed DLL makes the actual Windows rename fail, just as a live consumer would.
        using (File.Open(Path.Combine(sim, PackageLayout.Plugins[1]), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.IsType<UnauthorizedAccessException>(Record.Exception(() => tx.Apply(staged)));
        }
        Assert.Equal("new", File.ReadAllText(Path.Combine(sim, PackageLayout.Plugins[0])));
        Assert.Equal("new", File.ReadAllText(Path.Combine(root, "App/TAKT.dll")));
        Assert.True(File.Exists(Path.Combine(sim, ".takt-plugin-update")));
        if (!automaticRollback)
        {
            // A shell operation may be interrupted after removing the old name. The cached
            // helper must be able to recover even when the app itself cannot launch.
            File.Delete(Path.Combine(root, "App/TAKT.dll"));
            tx = InstallTransaction.OpenRecovery(root, new LocalFileOperations());
        }
        tx.Rollback();
        Assert.False(File.Exists(Path.Combine(root, InstallTransaction.JournalName)));
        Assert.False(File.Exists(Path.Combine(sim, ".takt-plugin-update")));
        foreach (string file in PackageLayout.Plugins)
        {
            Assert.Equal("old", File.ReadAllText(Path.Combine(sim, file)));
        }

        Assert.Equal("old", File.ReadAllText(Path.Combine(root, "App/TAKT.dll")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(sim, "user.txt")));
    }
}
