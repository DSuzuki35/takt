using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class PackageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("TAKT-package-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private (string Zip, Release Release) Build(string? damage = null)
    {
        string zip = Path.Combine(root, "fixture.zip");
        var version = new Version(1, 0, 2);
        const string prefix = "TAKT-1.0.2/";
        byte[] binary = File.ReadAllBytes(typeof(PackageTests).Assembly.Location);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (string name in PackageLayout.Files)
            {
                if (damage == "missing" && name == "SimHubPlugin/TAKT.Plugin.dll")
                {
                    continue;
                }

                byte[] content = Path.GetExtension(name) is ".dll" or ".exe" ? binary : Encoding.UTF8.GetBytes(name);
                hashes.Add(name, Convert.ToHexString(SHA256.HashData(content)));
                if (damage == "hash" && name == "MANUAL.txt")
                {
                    hashes[name] = new string('F', 64);
                }

                if (damage == "binary" && name == "App/TAKT.exe")
                {
                    content = File.ReadAllBytes(typeof(object).Assembly.Location);
                    hashes[name] = Convert.ToHexString(SHA256.HashData(content));
                }
                var entry = archive.CreateEntry(prefix + name);
                using var output = entry.Open();
                output.Write(content);
            }
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, version = version.ToString(), files = hashes });
            using (var output = archive.CreateEntry(prefix + PackageLayout.Manifest).Open())
            {
                output.Write(json);
            }

            if (damage is "App/../escape" or "App/TAKT.exe:ads" or "App/extra.exe" or "App/TAKT.dll" or "App/takt.dll")
            {
                archive.CreateEntry(prefix + damage);
            }

            if (damage == "link")
            {
                archive.CreateEntry(prefix + "App/").ExternalAttributes = unchecked((int)0xA0000000);
            }
        }
        var release = new Release(version, new Uri("https://github.com"), PackageLayout.Hash(zip), new FileInfo(zip).Length);
        return (zip, release);
    }

    [Fact]
    public void CompleteVerifiedPackageInstallsAllCopies()
    {
        var (zip, release) = Build();
        string source = Path.Combine(root, "staged");
        var hashes = PackageLayout.Extract(zip, release, source);
        string live = Path.Combine(root, "installed");
        Directory.CreateDirectory(Path.Combine(live, "App"));
        Directory.CreateDirectory(Path.Combine(live, "SimHubPlugin"));
        File.WriteAllText(Path.Combine(live, "App/TAKT.exe"), "old");
        File.WriteAllText(Path.Combine(live, "App/TAKT.dll"), "old");
        string sim = Directory.CreateDirectory(Path.Combine(root, "sim")).FullName;
        File.WriteAllText(Path.Combine(sim, "SimHubWPF.exe"), "SimHub fixture");
        var tx = new InstallTransaction(live, sim, new LocalFileOperations());
        tx.Prepare(source, hashes);
        tx.Apply(source);
        foreach (string name in PackageLayout.Files)
        {
            Assert.Equal(hashes[name], PackageLayout.Hash(Path.Combine(live, name)));
        }

        foreach (string name in PackageLayout.Plugins)
        {
            Assert.Equal(hashes["SimHubPlugin/" + name], PackageLayout.Hash(Path.Combine(sim, name)));
        }

        Assert.False(File.Exists(Path.Combine(live, InstallTransaction.JournalName)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("hash")]
    [InlineData("binary")]
    [InlineData("link")]
    [InlineData("App/../escape")]
    [InlineData("App/extra.exe")]
    [InlineData("App/TAKT.exe:ads")]
    [InlineData("App/TAKT.dll")]
    [InlineData("App/takt.dll")]
    public void RejectsDamagedOrUnexpectedContent(string damage)
    {
        var (zip, release) = Build(damage);
        Assert.Throws<InvalidDataException>(() => PackageLayout.Extract(zip, release, Path.Combine(root, "staged")));
    }

    [Fact]
    public void RejectsChangedArchiveBeforeExtraction()
    {
        var (zip, release) = Build();
        using (var stream = new FileStream(zip, FileMode.Open, FileAccess.Write))
        {
            stream.WriteByte(0);
        }

        string output = Path.Combine(root, "staged");
        Assert.Throws<InvalidDataException>(() => PackageLayout.Extract(zip, release, output));
        Assert.Empty(Directory.GetFileSystemEntries(output));
    }
}
