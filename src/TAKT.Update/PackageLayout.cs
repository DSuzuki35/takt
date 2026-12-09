using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TAKT.Update;

public static class PackageLayout
{
    public const string Manifest = "update-manifest.json";
    public static IReadOnlyList<string> Plugins { get; } = Array.AsReadOnly(new[]
    {
        "TAKT.Plugin.dll", "TAKT.Ipc.dll", "TAKT.Plugin.ShakeItAdapter.dll"
    });
    public static IReadOnlyList<string> HelperFiles { get; } = Array.AsReadOnly(new[]
    {
        "TAKT.Updater.exe", "TAKT.Updater.dll", "TAKT.Updater.deps.json",
        "TAKT.Updater.runtimeconfig.json", "TAKT.Update.dll"
    });
    public static IReadOnlyList<string> Files { get; } = Array.AsReadOnly(new[]
    {
        "MANUAL.txt", "LICENSE", "THIRD-PARTY-NOTICES.md", "App/TAKT.exe", "App/TAKT.dll",
        "App/TAKT.runtimeconfig.json", "App/TAKT.deps.json", "App/TAKT.Ipc.dll",
        "App/NAudio.dll", "App/NAudio.Asio.dll", "App/NAudio.Core.dll", "App/NAudio.Midi.dll",
        "App/NAudio.Wasapi.dll", "App/NAudio.WinForms.dll", "App/NAudio.WinMM.dll"
    }.Concat(HelperFiles.Select(f => "App/" + f)).Concat(Plugins.Select(f => "SimHubPlugin/" + f)).ToArray());

    public static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    public static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    internal static void CheckDigest(Stream stream, Release release)
    {
        stream.Position = 0;
        if (stream.Length != release.Size || !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Release ZIP failed SHA-256 verification.");
        }

        stream.Position = 0;
    }

    public static IReadOnlyDictionary<string, string> Extract(string zip, Release release, string outputDirectory)
    {
        Paths.Check(outputDirectory);
        if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
        {
            throw new IOException("Staging destination exists.");
        }

        Directory.CreateDirectory(outputDirectory);
        using var stream = File.OpenRead(zip);
        CheckDigest(stream, release);
        CheckDirectoryBounds(stream);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        string prefix = $"TAKT-{release.Version}/";
        var remaining = Files.Append(Manifest).ToHashSet(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal) { prefix, prefix + "App/", prefix + "SimHubPlugin/" };
        var archiveHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        if (archive.Entries.Count > remaining.Count + directories.Count)
        {
            throw new InvalidDataException("Unexpected file count.");
        }

        foreach (var entry in archive.Entries)
        {
            int type = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || type is not (0 or 0x8000 or 0x4000))
            {
                throw new InvalidDataException("Unsupported archive entry.");
            }

            if (directories.Remove(entry.FullName) && entry.Length == 0)
            {
                continue;
            }

            if (type == 0x4000 || !entry.FullName.StartsWith(prefix, StringComparison.Ordinal)
                || !remaining.Remove(entry.FullName[prefix.Length..]))
            {
                throw new InvalidDataException("Unexpected or duplicate archive path.");
            }

            string name = entry.FullName[prefix.Length..];
            long limit = name == Manifest ? 32 * 1024 : 32 * 1024 * 1024;
            if (entry.Length > limit || (total += entry.Length) > 160L * 1024 * 1024)
            {
                throw new InvalidDataException("Unpacked release exceeds size limit.");
            }

            string path = Path.Combine(outputDirectory, name);
            Paths.Check(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                if (output.Length + count > entry.Length)
                {
                    throw new InvalidDataException("Decompressed size mismatch.");
                }

                output.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
            }
            if (output.Length != entry.Length)
            {
                throw new InvalidDataException("Incomplete archive entry.");
            }

            archiveHashes.Add(name, Convert.ToHexString(hash.GetHashAndReset()));
        }
        if (remaining.Count != 0)
        {
            throw new InvalidDataException("Release is missing required files.");
        }

        Verify(outputDirectory, release.Version);
        return archiveHashes;
    }

    // ZipArchive materializes its central directory when Entries is requested. Bound that
    // metadata first, so a ZIP containing millions of empty entries cannot exhaust memory.
    // Release packages use a classic single-volume ZIP and may include a normal ZIP comment.
    private static void CheckDirectoryBounds(Stream stream)
    {
        int size = (int)Math.Min(stream.Length, ushort.MaxValue + 22L);
        byte[] end = new byte[size];
        stream.Seek(-size, SeekOrigin.End);
        stream.ReadExactly(end);
        stream.Position = 0;
        for (int i = size - 22; i >= 0; i--)
        {
            ReadOnlySpan<byte> record = end.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06054B50
                || BinaryPrimitives.ReadUInt16LittleEndian(record[20..]) != size - i - 22)
            {
                continue;
            }

            uint directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            int entries = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) != 0
                || BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) != entries
                || entries > Files.Count + 4 || directorySize > 65536
                || (long)offset + directorySize != stream.Length - size + i)
            {
                throw new InvalidDataException("Unsupported or oversized ZIP directory.");
            }

            return;
        }
        throw new InvalidDataException("Missing standard ZIP directory.");
    }
    private sealed record Index(int Schema, string Version, Dictionary<string, string> Files);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    public static void Verify(string directory, Version version)
    {
        var index = JsonSerializer.Deserialize<Index>(File.ReadAllBytes(Path.Combine(directory, Manifest)), Json);
        if (index?.Schema != 1 || index.Version != version.ToString() || index.Files?.Count != Files.Count)
        {
            throw new InvalidDataException("Invalid package manifest or release version.");
        }

        foreach (string name in Files)
        {
            string path = Path.Combine(directory, name);
            Paths.Check(path);
            if (!index.Files.TryGetValue(name, out string? hash) || !IsHash(hash)
                || !string.Equals(hash, Hash(path), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"File verification failed for {name}.");
            }

            if (Path.GetFileName(name).StartsWith("TAKT", StringComparison.Ordinal) && Path.GetExtension(name) is ".exe" or ".dll")
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (info.FileMajorPart != version.Major || info.FileMinorPart != version.Minor
                    || info.FileBuildPart != version.Build || info.FilePrivatePart != 0)
                {
                    throw new InvalidDataException($"Binary version mismatch for {name}.");
                }
            }
        }
    }
}
