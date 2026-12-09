using System.Security.AccessControl;
using System.Security.Principal;
using TAKT.Updater;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class RecoveryPermissionsTests
{
    [Theory]
    [InlineData(FileSystemRights.Delete)]
    [InlineData(FileSystemRights.DeleteSubdirectoriesAndFiles)]
    [InlineData(FileSystemRights.ChangePermissions)]
    [InlineData(FileSystemRights.TakeOwnership)]
    [InlineData(FileSystemRights.CreateFiles)]
    [InlineData(FileSystemRights.WriteAttributes)]
    public void OneUnsafePermissionRejectsRecoveryAuthority(FileSystemRights individual)
    {
        var acl = new DirectorySecurity();
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        acl.SetOwner(admins);
        acl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.True(RecoveryPermissions.Trusted(acl, individual));
        acl.AddAccessRule(new FileSystemAccessRule(users, individual, AccessControlType.Allow));
        Assert.False(RecoveryPermissions.Trusted(acl, individual));
    }

    [Fact]
    public void MixedPermissionHostCannotTriggerBrokeredDeletionFromAUserWritableRecord()
    {
        string root = Directory.CreateTempSubdirectory("TAKT-mixed-acl-").FullName;
        string host = Directory.CreateDirectory(Path.Combine(root, "fixture-host")).FullName;
        string deployed = Path.Combine(host, "TAKT.Plugin.dll");
        try
        {
            File.WriteAllText(Path.Combine(host, InstallTransaction.SimHubMarkerName), "ordinary user can create this");
            File.WriteAllText(deployed, "keep");
            File.SetAttributes(deployed, FileAttributes.ReadOnly);
            var ops = new ShellFileOperations();
            ops.RestrictElevationToVerifiedRecords(root, host);
            var denied = Assert.Throws<UnauthorizedAccessException>(() => ops.Delete(deployed));
            Assert.Contains("permissions do not protect", denied.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("keep", File.ReadAllText(deployed));
        }
        finally
        {
            File.SetAttributes(deployed, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }
}
