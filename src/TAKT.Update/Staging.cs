namespace TAKT.Update;

public static class Staging
{
    // Never use recursive deletion on directories which may have changed since validation.
    public static void Remove(string directory)
    {
        Paths.Check(directory);
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(directory))
        {
            File.Delete(Paths.Check(path));
        }

        foreach (string path in Directory.EnumerateDirectories(directory))
        {
            Remove(Paths.Check(path));
        }

        Directory.Delete(directory);
    }
}
