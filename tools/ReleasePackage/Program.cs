using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using TAKT.Update;

// Build-time tool. The distribution and its extractor share the same file list.
try
{
    if (args is ["stage", var source, var app, var helper, var plugin, var stage])
    {
        Stage(source, app, helper, plugin, stage);
        return 0;
    }
    if (args is ["pack", var versionText, var payload, var work]
        && ReleaseFeed.NewerVersion("v" + versionText, new Version(0, 0, 0)) is { } version)
    {
        Pack(version, payload, work);
        return 0;
    }

    Console.Error.WriteLine("Use tools/publish-release.ps1 to build the release.");
    return 2;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Stage(string source, string app, string helper, string plugin, string stage)
{
    Directory.CreateDirectory(Path.Combine(stage, "App"));
    Directory.CreateDirectory(Path.Combine(stage, "SimHubPlugin"));
    foreach (string name in PackageLayout.Files)
    {
        string file = Path.GetFileName(name);
        string directory = name.StartsWith("SimHubPlugin/", StringComparison.Ordinal) ? plugin
            : PackageLayout.HelperFiles.Contains(file) ? helper
            : name.StartsWith("App/", StringComparison.Ordinal) ? app
            : source;
        string input = Path.Combine(directory, file);
        if (Path.GetExtension(file) is ".dll" or ".exe")
        {
            // SDK apphosts inherit the managed entry assembly's Win32 version resource.
            string identity = FileVersionInfo.GetVersionInfo(input).OriginalFilename ?? "";
            if (!string.Equals(identity, Path.ChangeExtension(file, ".dll"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Binary identity mismatch for {name}: {identity}.");
            }
            using var stream = File.OpenRead(input);
            using var image = new PEReader(stream);
            if (Path.GetExtension(file) == ".exe")
            {
                if (image.HasMetadata || image.PEHeaders.CoffHeader.Machine != Machine.Amd64)
                {
                    throw new InvalidDataException($"Expected an x64 app host for {name}.");
                }
            }
            else
            {
                string expectedName = Path.GetFileNameWithoutExtension(file);
                var metadata = image.HasMetadata ? image.GetMetadataReader() : null;
                if (metadata is not { IsAssembly: true } ||
                    !metadata.StringComparer.Equals(metadata.GetAssemblyDefinition().Name, expectedName))
                {
                    throw new InvalidDataException($"Expected a managed assembly named {expectedName} for {name}.");
                }
            }
        }
        File.Copy(input, Path.Combine(stage, name));
    }
}

static void Pack(Version version, string payload, string work)
{
    string versionText = version.ToString();
    var hashes = PackageLayout.Files.ToDictionary(name => name, name => PackageLayout.Hash(Path.Combine(payload, name)));
    var manifest = new { schema = 1, version = versionText, files = hashes };
    File.WriteAllBytes(Path.Combine(payload, PackageLayout.Manifest), JsonSerializer.SerializeToUtf8Bytes(manifest));
    PackageLayout.Verify(payload, version);

    string root = "TAKT-" + version;
    string zipPath = Path.Combine(work, root + ".zip");
    using (var stream = new FileStream(zipPath, FileMode.CreateNew))
    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
    {
        foreach (string name in PackageLayout.Files.Append(PackageLayout.Manifest))
        {
            var entry = archive.CreateEntry(root + "/" + name, CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var input = File.OpenRead(Path.Combine(payload, name));
            using var output = entry.Open();
            input.CopyTo(output);
        }
    }

    long length = new FileInfo(zipPath).Length;
    if (length > ReleaseFeed.MaxArchive)
    {
        throw new InvalidDataException("Release ZIP exceeds the updater's download limit.");
    }
    string digest = PackageLayout.Hash(zipPath);
    var release = new Release(version, new Uri(zipPath), digest, length);
    PackageLayout.Extract(zipPath, release, Path.Combine(work, "verified"));
    File.WriteAllText(zipPath + ".sha256", $"{digest}  {root}.zip\n");
    Console.WriteLine($"Verified {hashes.Count + 1} entries, {length} bytes, SHA-256 {digest}");
}
