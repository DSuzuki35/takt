using System.Runtime.ExceptionServices;
using TAKT.Updater;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class LongPathTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("TAKT-length-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private string DeepFile(string name, int length)
    {
        string dir = root;
        while (length - dir.Length - name.Length > 90)
        {
            dir = Path.Combine(dir, new string('d', 64));
        }

        dir = Path.Combine(dir, new string('p', length - dir.Length - name.Length - 2));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    [Theory]
    [InlineData(259, true)]
    [InlineData(260, true)]
    [InlineData(266, true)]
    [InlineData(259, false)]
    [InlineData(260, false)]
    [InlineData(266, false)]
    public void NativeRenameAcceptsLongSourceOrDestination(int length, bool longSource)
    {
        string path = DeepFile("deep", length);
        string other = Path.Combine(root, "short");
        string source = longSource ? path : other;
        string target = longSource ? other : path;
        File.WriteAllText(source, "verified");
        new LocalFileOperations().Move(source, target, false);
        Assert.False(File.Exists(source));
        Assert.Equal("verified", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(259)]
    [InlineData(260)]
    [InlineData(266)]
    public void VerifiedRemovalAcceptsLongTarget(int length)
    {
        string target = DeepFile("owned", length);
        string owner = Path.Combine(root, "owner");
        File.WriteAllText(target, "new");
        File.WriteAllBytes(owner, FileIdentity.Read(target));
        new LocalFileOperations().DeleteCreated(target, owner, PackageLayout.Hash(target));
        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsShellSupportsLongCopyMoveAndDeleteInAUserOwnedFixture(bool longEvenWithShortNames)
    {
        string source = DeepFile("source.dll", 316);
        string copy = DeepFile("copy.dll", 318);
        string moved = DeepFile("moved.dll", 321);
        if (longEvenWithShortNames)
        {
            string directory = root;
            while (directory.Length < 350)
            {
                directory = Path.Combine(directory, "abcdefgh");
            }

            Directory.CreateDirectory(directory);
            source = Path.Combine(directory, "source.dll");
            copy = Path.Combine(directory, "copy.dll");
            moved = Path.Combine(directory, "moved.dll");
        }
        File.WriteAllText(source, "new");
        File.WriteAllText(moved, "old");
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                ShellFileOperations.Perform(source, copy, ShellFileOperations.Operation.Copy, false);
                var collision = Assert.Throws<IOException>(() => ShellFileOperations.Perform(source, moved, ShellFileOperations.Operation.Copy, false));
                Assert.Contains("concurrent file", collision.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("old", File.ReadAllText(moved));
                ShellFileOperations.Perform(copy, moved, ShellFileOperations.Operation.Move);
                Assert.Equal("new", File.ReadAllText(moved));
                ShellFileOperations.Perform(moved, null, ShellFileOperations.Operation.Delete);
                Assert.False(File.Exists(moved));
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeepPortableAndPluginInstallOrRecoverAsACompleteSet(bool interrupt)
    {
        string live = DeepFile("installation", 265);
        string host = DeepFile("host", 268);
        string stage = Path.Combine(root, "release");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "SimHubWPF.exe"), "fixture");
        File.WriteAllText(Path.Combine(host, "preserve.txt"), "unrelated");
        string[] names = PackageLayout.Files.Append(PackageLayout.Manifest).ToArray();
        string newAppFile = "App/TAKT.Updater.runtimeconfig.json";
        foreach (string name in names)
        {
            string staged = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllText(staged, "new " + name);
            string installed = Path.Combine(live, name);
            Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            if (name != newAppFile)
            {
                File.WriteAllText(installed, "old " + name);
            }
        }
        foreach (string name in PackageLayout.Plugins)
        {
            File.WriteAllText(Path.Combine(host, name), "old host " + name);
        }

        var tx = new InstallTransaction(live, host, new LocalFileOperations());
        tx.Prepare(stage, names.ToDictionary(n => n, n => PackageLayout.Hash(Path.Combine(stage, n))));
        if (interrupt)
        {
            using (File.OpenRead(Path.Combine(host, PackageLayout.Plugins[1])))
            {
                Assert.Throws<UnauthorizedAccessException>(() => tx.Apply(stage));
            }

            Assert.Equal("new " + newAppFile, File.ReadAllText(Path.Combine(live, newAppFile)));
            Assert.Equal("new SimHubPlugin/" + PackageLayout.Plugins[0], File.ReadAllText(Path.Combine(host, PackageLayout.Plugins[0])));
            InstallTransaction.OpenRecovery(live, new LocalFileOperations()).Rollback();
        }
        else
        {
            tx.Apply(stage);
        }

        foreach (string name in names)
        {
            string installed = Path.Combine(live, name);
            if (interrupt && name == newAppFile)
            {
                Assert.False(File.Exists(installed));
            }
            else
            {
                Assert.Equal((interrupt ? "old " : "new ") + name, File.ReadAllText(installed));
            }
        }
        foreach (string name in PackageLayout.Plugins)
        {
            Assert.Equal((interrupt ? "old host " : "new SimHubPlugin/") + name, File.ReadAllText(Path.Combine(host, name)));
        }

        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(host, "preserve.txt")));
        Assert.Equal(names.Length - (interrupt ? 1 : 0), Directory.GetFiles(live, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(5, Directory.GetFiles(host).Length);
    }
}
