using System.Security.AccessControl;
using System.Security.Principal;
using TAKT.Update;

namespace TAKT.Updater;

internal static class RecoveryPermissions
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private const FileSystemRights ChangeObject = FileSystemRights.Delete | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
    private const FileSystemRights GenericAllOrWrite = (FileSystemRights)0x50000000;

    internal static bool IsProtected(string path)
    {
        try
        {
            var file = new FileInfo(Paths.Check(path));
            if (!Trusted(file.GetAccessControl(), ChangeObject | FileSystemRights.WriteData | FileSystemRights.AppendData))
            {
                return false;
            }

            return DirectoryIsProtected(file.DirectoryName!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    internal static bool DirectoryIsProtected(string path)
    {
        var parent = new DirectoryInfo(Paths.Check(path));
        for (var directory = parent; directory != null; directory = directory.Parent)
        {
            var forbidden = ChangeObject | FileSystemRights.DeleteSubdirectoriesAndFiles;
            if (directory == parent)
            {
                forbidden |= FileSystemRights.CreateFiles;
            }

            if (!Trusted(directory.GetAccessControl(), forbidden))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Privileged(IdentityReference? sid) =>
        LocalSystem.Equals(sid) || Administrators.Equals(sid) || TrustedInstaller.Equals(sid);

    internal static bool Trusted(FileSystemSecurity acl, FileSystemRights forbidden)
    {
        if (!Privileged(acl.GetOwner(typeof(SecurityIdentifier))))
        {
            return false;
        }

        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        // Missing DACL grants all access. Unknown or conditional allow ACEs are unsupported;
        // a deny rule never relaxes this conservative test.
        if (raw.DiscretionaryAcl == null)
        {
            return false;
        }

        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0)
            {
                continue;
            }

            if (ace is not QualifiedAce entry)
            {
                return false;
            }

            if (entry.AceQualifier == AceQualifier.AccessDenied)
            {
                continue;
            }

            if (entry.AceQualifier != AceQualifier.AccessAllowed || entry.IsCallback)
            {
                return false;
            }

            if (!Privileged(entry.SecurityIdentifier) && ((FileSystemRights)entry.AccessMask & (forbidden | GenericAllOrWrite)) != 0)
            {
                return false;
            }
        }
        return true;
    }
}
