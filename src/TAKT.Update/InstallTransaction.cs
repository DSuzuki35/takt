using System.Runtime.InteropServices;
using System.Text.Json;

namespace TAKT.Update;

public class LocalFileOperations
{
    public virtual void CopyNew(string source, string destination)
    {
        using var input = File.OpenRead(Paths.Check(source));
        using var output = new FileStream(Paths.Check(destination), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    public virtual void Move(string source, string destination, bool replace)
    {
        const uint writeThrough = 8;
        const uint replaceExisting = 1;
        string nativeSource = Paths.Native(source);
        string nativeDestination = Paths.Native(destination);
        for (int attempt = 0; ; attempt++)
        {
            if (MoveFileEx(nativeSource, nativeDestination, writeThrough | (replace ? replaceExisting : 0)))
            {
                return;
            }

            int error = Marshal.GetLastWin32Error();
            // A just-created app process already maps its executable before managed startup
            // sees the update gate. Windows reports either access denied or a sharing
            // violation for mapped images. Retry only live owned App files for a short time.
            if (attempt >= 30 || error is not (5 or 32) || !UpdateHost.BusyAppImage(Paths.Check(destination)))
            {
                Marshal.ThrowExceptionForHR(unchecked((int)(0x80070000u | (uint)error)));
            }

            Thread.Sleep(100);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    public virtual void Delete(string path) => File.Delete(Paths.Check(path));
    public virtual void DeleteCreated(string path, string ownershipRecord, string expectedHash) =>
        FileIdentity.RemoveVerified(path, ownershipRecord, expectedHash);
}

public sealed class InstallTransaction
{
    public enum RecoveryResult { PreviousVersion, CompletedInstall }
    public const string JournalName = ".takt-update.json";
    public const string SimHubMarkerName = UpdateMarkers.SimHub;
    private readonly string root;
    private readonly string? sim;
    private readonly LocalFileOperations files;
    private Journal? prepared;
    private sealed record Entry(string Name, string? Old, string Next);
    private sealed record Journal(Guid Id, string? SimHub, Entry[] Entries);
    private sealed record RecoveryRecord(string InstallRoot, Journal Transaction);
    private string Marker => Path.Combine(root, JournalName);
    public InstallTransaction(string root, string? simHub, LocalFileOperations files) : this(root, simHub, files, false) { }
    private InstallTransaction(string root, string? simHub, LocalFileOperations files, bool recovery)
    {
        this.root = Paths.InstallRoot(Path.Combine(root, "App"), recovery);
        this.files = files;
        sim = simHub == null ? null : Paths.SimHub(simHub);
        if (sim != null && (Inside(sim, root) || Inside(root, sim)))
        {
            throw new InvalidDataException("TAKT and SimHub require separate installation directories.");
        }
    }

    private static bool Inside(string path, string directory) =>
        path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> Names => PackageLayout.Files.Append(PackageLayout.Manifest)
        .Concat(sim == null ? [] : PackageLayout.Plugins.Select(p => "deployed/" + p));
    private static bool Deployed(string name) => name.StartsWith("deployed/", StringComparison.Ordinal);
    private string Target(string name) => Paths.Check(Deployed(name)
        ? Path.Combine(sim!, Path.GetFileName(name)) : Path.Combine(root, name));
    private static string Source(string staged, string name) => Paths.Check(Path.Combine(staged,
        Deployed(name) ? "SimHubPlugin/" + Path.GetFileName(name) : name));
    private static string? DigestIfExists(string path)
    {
        try { return PackageLayout.Hash(Paths.Check(path)); }
        catch (FileNotFoundException) { return null; }
    }
    private static string Backup(string target, Guid id) => target + ".takt-" + id.ToString("N") + ".bak";
    private static string Temp(string target, Guid id) => target + ".takt-" + id.ToString("N") + ".tmp";
    private static Journal Read(string root)
    {
        string path = Paths.Check(Path.Combine(root, JournalName));
        using var input = File.OpenRead(path);
        if (input.Length > 16384)
        {
            throw new InvalidDataException("Damaged TAKT update journal.");
        }

        return JsonSerializer.Deserialize<Journal>(input) ?? throw new InvalidDataException("Missing TAKT update journal.");
    }
    public static InstallTransaction OpenRecovery(string root, LocalFileOperations files)
    {
        var transaction = new InstallTransaction(root, Read(root).SimHub, files, true);
        transaction.ValidateAuthority(transaction.Load());
        return transaction;
    }

    public string? SimHubDirectory => sim;

    public FileStream? PreventSimHubLaunch() => sim == null ? null : new FileStream(
        Paths.Check(Path.Combine(sim, "SimHubWPF.exe")), FileMode.Open, FileAccess.Read, FileShare.None);

    private string? SimMarker => sim == null ? null : Paths.Check(Path.Combine(sim, UpdateMarkers.SimHub));

    private byte[] Record(Journal journal) => JsonSerializer.SerializeToUtf8Bytes(new RecoveryRecord(root.ToUpperInvariant(), journal));

    private static bool ContentEquals(string path, byte[] bytes)
    {
        using var stream = File.OpenRead(Paths.Check(path));
        if (stream.Length != bytes.Length)
        {
            return false;
        }

        byte[] actual = new byte[bytes.Length];
        stream.ReadExactly(actual);
        return actual.AsSpan().SequenceEqual(bytes);
    }

    private bool ValidateAuthority(Journal journal)
    {
        if (SimMarker is not { } gate)
        {
            return true;
        }

        try
        {
            if (!ContentEquals(gate, Record(journal)))
            {
                throw new InvalidDataException("The SimHub recovery record does not match this TAKT installation and its journal.");
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            // Before the protected record is published, or after it is retired at commit,
            // no deployed write is permitted. Only a wholly old or wholly new set may close
            // the portable journal, without even cleaning up files in SimHub.
            if (journal.Entries.All(e => DigestIfExists(Target(e.Name)) == e.Old)
                || journal.Entries.All(e => DigestIfExists(Target(e.Name)) == e.Next))
            {
                return false;
            }

            throw new InvalidDataException("The independent SimHub recovery record is missing. Preserve both installations and their backups.");
        }
    }

    private void WriteRecord(byte[] bytes, string destination, Guid id)
    {
        string scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string temporary = Temp(destination, id);
        try
        {
            using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            using var keepSourceStable = File.OpenRead(scratch);
            files.CopyNew(scratch, temporary);
            if (!ContentEquals(temporary, bytes))
            {
                throw new IOException("Could not verify recovery metadata.");
            }

            files.Move(temporary, destination, false);
        }
        finally { File.Delete(scratch); }
    }

    private Journal Load()
    {
        var journal = Read(root);
        if (journal.Id == Guid.Empty || !string.Equals(journal.SimHub, sim, StringComparison.OrdinalIgnoreCase)
            || journal.Entries == null || journal.Entries.Any(e => e == null || !PackageLayout.IsHash(e.Next)
                || (e.Old != null && !PackageLayout.IsHash(e.Old)))
            || !Names.SequenceEqual(journal.Entries.Select(e => e.Name), StringComparer.Ordinal))
        {
            throw new InvalidDataException("Invalid update journal. Preserve the installation and backups for recovery.");
        }

        return journal;
    }

    public void Prepare(string staged, IReadOnlyDictionary<string, string> archiveHashes)
    {
        if (SimMarker is { } gate && File.Exists(gate))
        {
            throw new IOException("Resolve the pending SimHub plugin update first.");
        }

        var entries = Names.Select(name => new Entry(name, DigestIfExists(Target(name)),
            archiveHashes[Deployed(name) ? "SimHubPlugin/" + Path.GetFileName(name) : name])).ToArray();
        var journal = new Journal(Guid.NewGuid(), sim, entries);
        // Publish the journal atomically before making any change. Every backup sits beside
        // its original, under the same directory permissions, including protected SimHub DLLs.
        WriteRecord(JsonSerializer.SerializeToUtf8Bytes(journal), Marker, journal.Id);
        if (SimMarker is { } protectedGate)
        {
            WriteRecord(Record(journal), protectedGate, journal.Id);
        }

        foreach (var e in entries.Where(e => e.Old != null && e.Old != e.Next))
        {
            string target = Target(e.Name);
            string backup = Backup(target, journal.Id);
            files.CopyNew(target, backup);
            if (DigestIfExists(backup) != e.Old)
            {
                throw new IOException("Backup verification failed for " + target);
            }
        }
        prepared = journal;
    }

    public void Apply(string staged)
    {
        // Only the hashes captured from the independently authenticated ZIP can authorize
        // forward installation. Disk journals are read solely by the rollback path.
        var journal = prepared ?? throw new InvalidOperationException("Prepare the transaction before applying it.");
        foreach (var e in journal.Entries)
        {
            string target = Target(e.Name);
            if (DigestIfExists(target) != e.Old)
            {
                throw new IOException("Installed file changed: " + target);
            }

            if (e.Old != e.Next)
            {
                Replace(Source(staged, e.Name), target, e.Next, journal.Id, e.Old != null, e.Old == null);
            }
        }
        foreach (var e in journal.Entries)
        {
            if (DigestIfExists(Target(e.Name)) != e.Next)
            {
                throw new IOException("Installed file verification failed: " + e.Name);
            }
        }
        Finish(journal);
    }

    private static string Owner(string target, Guid id) => target + ".takt-" + id.ToString("N") + ".owner";
    private void Replace(string source, string target, string hash, Guid id, bool replace, bool recordOwner = false)
    {
        string temp = Temp(target, id);
        files.CopyNew(source, temp);
        if (DigestIfExists(temp) != hash)
        {
            throw new IOException("Temporary file verification failed for " + target);
        }

        if (recordOwner)
        {
            WriteRecord(FileIdentity.Read(temp), Owner(target, id), id);
        }

        files.Move(temp, target, replace);
    }

    public RecoveryResult Rollback()
    {
        var journal = Load();
        if (!ValidateAuthority(journal))
        {
            bool previous = journal.Entries.All(e => DigestIfExists(Target(e.Name)) == e.Old);
            if (!previous && !journal.Entries.All(e => DigestIfExists(Target(e.Name)) == e.Next))
            {
                throw new IOException("The installation changed during recovery verification. Keep the journal and backups.");
            }

            files.Delete(Marker);
            return previous ? RecoveryResult.PreviousVersion : RecoveryResult.CompletedInstall;
        }

        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in journal.Entries.Reverse())
        {
            string target = Target(e.Name);
            try { Restore(e, target, journal.Id); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or COMException or OperationCanceledException)
            {
                failures[target] = ex.Message;
            }
        }

        // An unowned collision can never authorize a deletion. Its very presence also
        // means the previous set is incomplete, so keep both gates even after other files
        // have been restored. Recheck every target before retiring either marker.
        foreach (var e in journal.Entries)
        {
            string target = Target(e.Name);
            try
            {
                if (DigestIfExists(target) != e.Old)
                {
                    failures.TryAdd(target, "Does not match the previous installation.");
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                failures.TryAdd(target, ex.Message);
            }
        }
        if (failures.Count != 0)
        {
            throw new IOException("Recovery is incomplete. Keep the backups and both startup gates. Resolve these files before retrying: "
                + string.Join(Environment.NewLine, failures.Select(f => f.Key + " (" + f.Value + ")")));
        }

        Finish(journal);
        return RecoveryResult.PreviousVersion;
    }

    private void Restore(Entry e, string target, Guid id)
    {
        string? existing = DigestIfExists(target);
        if (existing == e.Old)
        {
            return;
        }

        if (existing != null && existing != e.Next)
        {
            throw new IOException("The installed file changed outside this update.");
        }

        if (e.Old == null)
        {
            files.DeleteCreated(target, Owner(target, id), e.Next);
            return;
        }

        string backup = Backup(target, id);
        if (DigestIfExists(backup) != e.Old)
        {
            throw new IOException("The previous backup is missing or damaged.");
        }

        string temp = Temp(target, id);
        if (File.Exists(Paths.Check(temp)))
        {
            files.Delete(temp);
        }

        Replace(backup, target, e.Old, id, existing != null);
    }

    private void Finish(Journal journal)
    {
        // Removing the journal commits the complete verified set. Backups are disposable only
        // after that point. Cleanup failure must never cause a rollback of the committed set.
        if (SimMarker is { } gate)
        {
            if (!ValidateAuthority(journal))
            {
                // A verified, already retired host record authorizes no protected cleanup.
                files.Delete(Marker);
                return;
            }

            files.Delete(gate);
        }
        files.Delete(Marker);
        foreach (var e in journal.Entries)
        {
            string target = Target(e.Name);
            foreach (string? path in new[] { Backup(target, journal.Id), Temp(target, journal.Id), Owner(target, journal.Id) })
            {
                try { if (File.Exists(Paths.Check(path)))
                    {
                        files.Delete(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OperationCanceledException) { }
            }
        }
    }
}
