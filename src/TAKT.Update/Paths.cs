namespace TAKT.Update;

public static class Paths
{
    // Managed System.IO handles extended drive paths internally; raw Win32 calls do not.
    // Validate the supplied path first so this conversion cannot admit a device namespace.
    internal static string Native(string path) => @"\\?\" + Check(path);

    public static string Check(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':')
        {
            throw new InvalidDataException("Select a local drive path.");
        }

        string[] parts = path[3..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            string stem = part.Split('.')[0].ToUpperInvariant();
            if (part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "0123456789¹²³".Contains(stem[3])))
            {
                throw new InvalidDataException("Unsupported Windows path.");
            }
        }
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (string? current = full; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Links and reparse points are unsupported: " + current);
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }
    public static string InstallRoot(string app, bool recovery = false)
    {
        app = Check(app);
        if (!string.Equals(Path.GetFileName(app), "App", StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(app) || (!recovery &&
                (!File.Exists(Check(Path.Combine(app, "TAKT.exe"))) || !File.Exists(Check(Path.Combine(app, "TAKT.dll"))))))
        {
            throw new InvalidDataException("Extract the entire TAKT package and run TAKT.exe from its App folder.");
        }

        string root = Path.GetDirectoryName(app)!;
        if (recovery && !File.Exists(Check(Path.Combine(root, InstallTransaction.JournalName))))
        {
            throw new InvalidDataException("This installation has no interrupted update journal.");
        }

        if (!Directory.Exists(Check(Path.Combine(root, "SimHubPlugin"))))
        {
            throw new InvalidDataException("Missing packaged SimHubPlugin folder.");
        }

        return root;
    }
    public static string SimHub(string directory)
    {
        string full = Check(directory);
        if (!File.Exists(Check(Path.Combine(full, "SimHubWPF.exe"))))
        {
            throw new InvalidDataException("Select the folder containing SimHubWPF.exe.");
        }

        return full;
    }
}
