using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;
using TAKT.Updater;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class WindowsBoundaryTests
{
    [Fact]
    public void ShellCopiesReplacesAndDeletesExactRegularFilesInASandbox()
    {
        string directory = Directory.CreateTempSubdirectory("TAKT-shell-").FullName;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try
            {
                string original = Path.Combine(directory, "original.dll");
                string temporary = Path.Combine(directory, "temporary");
                string final = Path.Combine(directory, "final.dll");
                File.WriteAllText(original, "verified");
                var source = new FileInfo(original);
                var sourceAcl = source.GetAccessControl();
                var anonymous = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);
                sourceAcl.AddAccessRule(new FileSystemAccessRule(anonymous, FileSystemRights.ReadData, AccessControlType.Deny));
                source.SetAccessControl(sourceAcl);
                File.WriteAllText(final, "old");
                ShellFileOperations.Perform(original, temporary, ShellFileOperations.Operation.Copy, false);
                var copiedRules = new FileInfo(temporary).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier));
                Assert.DoesNotContain(copiedRules.Cast<FileSystemAccessRule>(), rule => rule.IdentityReference.Equals(anonymous));
                var collision = Assert.Throws<IOException>(() => ShellFileOperations.Perform(original, final, ShellFileOperations.Operation.Copy, false));
                Assert.Contains("concurrent file", collision.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("old", File.ReadAllText(final));
                string copyAlternate = Directory.GetFiles(directory).Single(p => p != original && p != temporary && p != final);
                Assert.Contains(copyAlternate, collision.Message, StringComparison.OrdinalIgnoreCase);
                File.Delete(copyAlternate); // Only the fixture owner removes the preserved alternate.
                Assert.Throws<IOException>(() => ShellFileOperations.Perform(temporary, final, ShellFileOperations.Operation.Move, false));
                Assert.Equal("old", File.ReadAllText(final));
                string moveAlternate = Directory.GetFiles(directory).Single(p => p != original && p != final);
                File.Delete(moveAlternate);
                ShellFileOperations.Perform(original, temporary, ShellFileOperations.Operation.Copy, false);
                ShellFileOperations.Perform(temporary, final, ShellFileOperations.Operation.Move);
                Assert.False(File.Exists(temporary));
                Assert.Equal("verified", File.ReadAllText(final));
                ShellFileOperations.Perform(final, null, ShellFileOperations.Operation.Delete);
                Assert.Equal([original], Directory.GetFiles(directory));
            }
            catch (Exception ex) { error = ex; }
        });
        try
        {
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
            if (error != null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ConcurrentHelperIsDetectedByAnIndependentThread()
    {
        string name = "TAKT-test-" + Guid.NewGuid().ToString("N");
        using var mutex = new Mutex(false, name);
        Assert.True(UpdateHost.TryEnter(mutex));
        bool busy = false;
        var thread = new Thread(() => busy = UpdateHost.Busy(name));
        try { thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(5))); Assert.True(busy); }
        finally { mutex.ReleaseMutex(); }
    }

    [Fact]
    public void LiveProcessScanHonorsOnlyTheIdentifiedParent()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.True(UpdateHost.IsRunning(process.ProcessName));
        Assert.False(UpdateHost.IsRunning("TAKT-nonexistent-fixture"));
    }
}
