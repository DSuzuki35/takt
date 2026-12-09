using TAKT.Updater;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class FileIdentityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("TAKT-file-id-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void RemovalHandleExcludesRenameAndWriteAndRequiresVerifiedContents()
    {
        string target = Path.Combine(root, "new.dll");
        string owner = Path.Combine(root, "owner");
        File.WriteAllText(target, "new");
        File.WriteAllBytes(owner, FileIdentity.Read(target));
        using (FileIdentity.OpenForRemoval(target))
        {
            Assert.ThrowsAny<IOException>(() => File.Move(target, target + ".other"));
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(target, "other"));
        }
        Assert.Throws<IOException>(() => FileIdentity.RemoveVerified(target, owner, new string('0', 64)));
        Assert.Equal("new", File.ReadAllText(target));
        FileIdentity.RemoveVerified(target, owner, PackageLayout.Hash(target));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void ShellFallbackCannotDeleteAReadOnlyFileByItsPath()
    {
        string target = Path.Combine(root, "new.dll");
        string owner = Path.Combine(root, "owner");
        File.WriteAllText(target, "new");
        File.WriteAllBytes(owner, FileIdentity.Read(target));
        File.SetAttributes(target, FileAttributes.ReadOnly);
        try
        {
            var ops = new ShellFileOperations();
            var error = Assert.Throws<UnauthorizedAccessException>(() => ops.DeleteCreated(target, owner, PackageLayout.Hash(target)));
            Assert.Contains("manual recovery", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("new", File.ReadAllText(target));
        }
        finally { File.SetAttributes(target, FileAttributes.Normal); }
    }
}
