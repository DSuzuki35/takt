using System.Text.Json.Nodes;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class RecoveryAuthorityTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("TAKT-authority-").FullName;
    private readonly string root, sim, staged;
    private readonly Dictionary<string,string> hashes;
    public RecoveryAuthorityTests()
    {
        root = Path.Combine(workspace, "installation");
        sim = Directory.CreateDirectory(Path.Combine(workspace, "host")).FullName;
        staged = Path.Combine(workspace, "staged");
        File.WriteAllText(Path.Combine(sim, "SimHubWPF.exe"), "host");
        foreach (string name in PackageLayout.Files.Append(PackageLayout.Manifest))
        {
            foreach (string dir in new[] { root, staged })
            {
                string path = Path.Combine(dir, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, dir == root ? "old" : "new");
            }
        }
        foreach (string name in PackageLayout.Plugins)
        {
            File.WriteAllText(Path.Combine(sim, name), "old");
        }

        hashes = PackageLayout.Files.Append(PackageLayout.Manifest).ToDictionary(n => n, n => PackageLayout.Hash(Path.Combine(staged, n)));
    }
    public void Dispose() => Directory.Delete(workspace, true);

    [Theory]
    [InlineData("missing")]
    [InlineData("altered")]
    [InlineData("foreign-root")]
    [InlineData("forged-absence")]
    public void PortableJournalCannotAuthorizeDeployedRestoration(string damage)
    {
        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, hashes);
        string hostDll = Path.Combine(sim, PackageLayout.Plugins[0]);
        File.WriteAllText(hostDll, "new");
        string journal = Path.Combine(root, InstallTransaction.JournalName);
        var parsed = JsonNode.Parse(File.ReadAllText(journal))!;
        string receipt = Path.Combine(sim, ".takt-plugin-update");
        if (damage == "missing")
        {
            File.Delete(receipt);
        }

        if (damage == "altered")
        {
            File.WriteAllText(receipt, "{}");
        }

        string recoveryRoot = root;
        if (damage == "foreign-root") { recoveryRoot += "-moved"; Directory.Move(root, recoveryRoot); }
        if (damage == "forged-absence")
        {
            parsed["Entries"]!.AsArray().First(x => x!["Name"]!.GetValue<string>() == "deployed/" + PackageLayout.Plugins[0])!["Old"] = null;
            File.WriteAllText(journal, parsed.ToJsonString());
        }
        Assert.NotNull(Record.Exception(() => InstallTransaction.OpenRecovery(recoveryRoot, new LocalFileOperations()).Rollback()));
        Assert.Equal("new", File.ReadAllText(hostDll));
        Assert.True(File.Exists(Path.Combine(recoveryRoot, InstallTransaction.JournalName)));
    }

    private sealed class RacingWriter(string target) : LocalFileOperations
    {
        public override void Move(string source, string destination, bool replace)
        {
            if (string.Equals(destination, target, StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(target, "new");
            }

            base.Move(source, destination, replace);
        }
    }

    private sealed class ReadOnlyHost(string sim) : LocalFileOperations
    {
        private void RejectHost(string path) => Assert.False(path.StartsWith(sim + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        public override void CopyNew(string source, string destination) { RejectHost(destination); base.CopyNew(source, destination); }
        public override void Move(string source, string destination, bool replace) { RejectHost(source); RejectHost(destination); base.Move(source, destination, replace); }
        public override void Delete(string path) { RejectHost(path); base.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedBeforeOrAfterProtectedRecordOnlyRetiresThePortableJournal(bool completedInstall)
    {
        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, hashes);
        string marker = Path.Combine(root, InstallTransaction.JournalName);
        byte[] journal = File.ReadAllBytes(marker);
        if (completedInstall)
        {
            tx.Apply(staged);
            File.WriteAllBytes(marker, journal);
        }
        else
        {
            File.Delete(Path.Combine(sim, ".takt-plugin-update"));
        }

        var recovered = InstallTransaction.OpenRecovery(root, new ReadOnlyHost(sim)).Rollback();
        Assert.Equal(completedInstall ? InstallTransaction.RecoveryResult.CompletedInstall : InstallTransaction.RecoveryResult.PreviousVersion, recovered);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void RecoveryRemovesOnlyTheAbsentFileActuallyCreatedByTheInstaller()
    {
        string target = Path.Combine(sim, PackageLayout.Plugins[0]);
        File.Delete(target);
        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, hashes);
        using (File.Open(Path.Combine(sim, PackageLayout.Plugins[1]), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.NotNull(Record.Exception(() => tx.Apply(staged)));
        }

        Assert.True(File.Exists(target));
        InstallTransaction.OpenRecovery(root, new LocalFileOperations()).Rollback();
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void NewlyCreatedFileWithIdenticalBytesSurvivesInstallCollisionAndRollback()
    {
        string target = Path.Combine(sim, PackageLayout.Plugins[1]);
        File.Delete(target);
        var tx = new InstallTransaction(root, sim, new RacingWriter(target));
        tx.Prepare(staged, hashes);
        Assert.NotNull(Record.Exception(() => tx.Apply(staged)));
        var failure = Assert.Throws<IOException>(() => InstallTransaction.OpenRecovery(root, new LocalFileOperations()).Rollback());
        Assert.Contains(target, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(Path.Combine(root, "App/TAKT.dll")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(sim, PackageLayout.Plugins[0])));
        AssertBlockedWithBackups();
        File.Move(target, target + ".foreign"); // The owner resolves the conflict before retrying.
        Assert.Equal(InstallTransaction.RecoveryResult.PreviousVersion, InstallTransaction.OpenRecovery(root, new LocalFileOperations()).Rollback());
        Assert.False(File.Exists(Path.Combine(root, InstallTransaction.JournalName)));
        Assert.False(File.Exists(Path.Combine(sim, InstallTransaction.SimHubMarkerName)));
        Assert.Equal("new", File.ReadAllText(target + ".foreign"));
    }

    private void AssertBlockedWithBackups()
    {
        Assert.True(File.Exists(Path.Combine(root, InstallTransaction.JournalName)));
        Assert.True(File.Exists(Path.Combine(sim, InstallTransaction.SimHubMarkerName)));
        Assert.NotEmpty(Directory.GetFiles(sim, "*.bak"));
    }

    private sealed class EditRestoredPeer(string appFile, string peer) : LocalFileOperations
    {
        public override void Move(string source, string destination, bool replace)
        {
            base.Move(source, destination, replace);
            if (destination.Equals(appFile, StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(peer, "external change");
            }
        }
    }

    [Fact]
    public void FinalVerificationDetectsAFileChangedAfterItsOwnRestoration()
    {
        string peer = Path.Combine(sim, PackageLayout.Plugins[0]);
        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, hashes);
        using (File.Open(Path.Combine(sim, PackageLayout.Plugins[1]), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.NotNull(Record.Exception(() => tx.Apply(staged)));
        }

        var recovery = InstallTransaction.OpenRecovery(root, new EditRestoredPeer(Path.Combine(root, "App", "TAKT.exe"), peer));
        var failure = Assert.Throws<IOException>(() => recovery.Rollback());
        Assert.Contains(peer, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("external change", File.ReadAllText(peer));
        AssertBlockedWithBackups();
    }

    private sealed class Replacer(string target) : LocalFileOperations
    {
        public override void DeleteCreated(string path, string ownershipRecord, string expectedHash)
        {
            Assert.Equal(target, path);
            File.Move(path, path + ".displaced");
            File.WriteAllText(path, "new");
            base.DeleteCreated(path, ownershipRecord, expectedHash);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOwnershipOrReplacementAtDeletionKeepsBothGates(bool replaceAtDeletion)
    {
        string target = Path.Combine(sim, PackageLayout.Plugins[0]);
        File.Delete(target);
        var tx = new InstallTransaction(root, sim, new LocalFileOperations());
        tx.Prepare(staged, hashes);
        using (File.Open(Path.Combine(sim, PackageLayout.Plugins[1]), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.NotNull(Record.Exception(() => tx.Apply(staged)));
        }

        if (!replaceAtDeletion)
        {
            File.Delete(Directory.GetFiles(sim, Path.GetFileName(target) + "*.owner").Single());
        }

        var ops = replaceAtDeletion ? new Replacer(target) : new LocalFileOperations();
        var failure = Assert.Throws<IOException>(() => InstallTransaction.OpenRecovery(root, ops).Rollback());
        Assert.Contains(target, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(Path.Combine(root, "App/TAKT.dll")));
        AssertBlockedWithBackups();
    }
}
