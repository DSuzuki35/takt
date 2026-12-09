using System.Diagnostics;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class PathTests
{
    [Theory]
    [InlineData(@"\\server\share\TAKT")]
    [InlineData(@"\\?\C:\TAKT")]
    [InlineData(@"C:\TAKT\..\other")]
    [InlineData(@"C:\TAKT\file.dll:ads")]
    [InlineData(@"C:\TAKT\LPT¹.txt")]
    [InlineData(@"C:\TAKT\wrong.")]
    public void RefusesAmbiguousWindowsPaths(string path)
    {
        Assert.Throws<InvalidDataException>(() => Paths.Check(path));
        Assert.Throws<InvalidDataException>(() => new LocalFileOperations().Move(path, path, false));
        Assert.Throws<InvalidDataException>(() => FileIdentity.OpenForRemoval(path));
    }

    [Fact]
    public void RefusesExistingJunctionEvenForANewFile()
    {
        string root = Directory.CreateTempSubdirectory("TAKT-path-").FullName;
        string original = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        string junction = Path.Combine(root, "linked");
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = root };
            start.Arguments = "/d /c mklink /J linked original";
            using var child = Process.Start(start)!;
            Assert.True(child.WaitForExit(5000));
            Assert.Equal(0, child.ExitCode);
            string path = Path.Combine(junction, "unwritten.dll");
            Assert.Throws<InvalidDataException>(() => Paths.Check(path));
            Assert.Throws<InvalidDataException>(() => new LocalFileOperations().Move(path, path, false));
            Assert.Throws<InvalidDataException>(() => FileIdentity.OpenForRemoval(path));
            Assert.Empty(Directory.GetFiles(original));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }

            Directory.Delete(root, true);
        }
    }
}
