using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TAKT.Update;

public static class UpdateHost
{
    public const string MutexName = @"Global\TAKT.PublicReleaseUpdate";
    public static bool Busy()
    {
        try { return Busy(MutexName); }
        catch (UnauthorizedAccessException) { return true; } // A helper in another session owns the gate.
    }

    internal static bool Busy(string mutexName)
    {
        using var mutex = new Mutex(false, mutexName);
        if (!TryEnter(mutex))
        {
            return true;
        }

        mutex.ReleaseMutex();
        return false;
    }

    public static bool TryEnter(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public static string Cache(string app)
    {
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.Check(app).ToUpperInvariant())));
        return Paths.Check(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAKT", "Updates", id));
    }

    public static bool IsRunning(string name, int except = -1)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Any(p => p.Id != except && !p.HasExited); }
        finally { foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    public static void CheckProcesses(int allowedApp = -1)
    {
        if (IsRunning("SimHubWPF"))
        {
            throw new IOException("Close SimHub before installing the update.");
        }

        if (IsRunning("TAKT", allowedApp))
        {
            throw new IOException("Close other TAKT instances before installing the update.");
        }
    }

    internal static bool BusyAppImage(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory == null || !Path.GetFileName(directory).Equals("App", StringComparison.OrdinalIgnoreCase)
            || !PackageLayout.Files.Contains("App/" + Path.GetFileName(path)))
        {
            return false;
        }

        var processes = Process.GetProcessesByName("TAKT");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, Path.Combine(directory, "TAKT.exe"), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return false;
        }
        finally { foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    public static void CheckAfterHandoff(string app)
    {
        for (int attempt = 0; attempt < 30 && BusyAppImage(Path.Combine(app, "TAKT.exe")); attempt++)
        {
            Thread.Sleep(100);
        }

        CheckProcesses();
    }

    public static bool Pending(string app)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app));
        if (!Path.GetFileName(directory).Equals("App", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string root = Path.GetDirectoryName(directory)!;
        string marker = Path.Combine(root, InstallTransaction.JournalName);
        try { _ = File.GetAttributes(marker); return true; }
        catch (FileNotFoundException) { return false; }
    }
}
