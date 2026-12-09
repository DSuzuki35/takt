using System.Runtime.InteropServices;
using TAKT.Update;

namespace TAKT.Updater;

// Keep the managed helper at the initiating user's integrity level. Explorer's file-operation
// broker can request consent for an individual protected file without elevating app code.
internal sealed class ShellFileOperations : LocalFileOperations
{
    private Dictionary<string, bool>? protectedFolders;

    internal void RestrictElevationToVerifiedRecords(string root, string? sim)
    {
        bool appProtected = RecoveryPermissions.IsProtected(Path.Combine(root, InstallTransaction.JournalName));
        protectedFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            [Paths.Check(root)] = appProtected,
            [Paths.Check(Path.Combine(root, "App"))] = appProtected,
            [Paths.Check(Path.Combine(root, "SimHubPlugin"))] = appProtected
        };
        if (sim != null)
        {
            protectedFolders[Paths.Check(sim)] = RecoveryPermissions.IsProtected(Path.Combine(sim, InstallTransaction.SimHubMarkerName));
        }
    }

    private void RequireProtectedRecord(string destination, string? replacement = null)
    {
        if (protectedFolders == null)
        {
            return;
        }

        string directory = Path.GetDirectoryName(Paths.Check(destination))!;
        if (!protectedFolders.TryGetValue(directory, out bool trusted) || !trusted || !RecoveryPermissions.DirectoryIsProtected(directory) ||
            (replacement != null && !RecoveryPermissions.IsProtected(replacement)))
        {
            throw new UnauthorizedAccessException("Windows permissions do not protect the update record or replacement file for "
                + destination + ". Keep the backups and recover this installation manually.");
        }
    }
    public override void CopyNew(string source, string destination)
    {
        try { base.CopyNew(source, destination); }
        catch (UnauthorizedAccessException) when (!File.Exists(Paths.Check(destination)))
        {
            // CopyNew creates an uncommitted candidate. Its authenticated hash is checked
            // inside the protected destination before Move may replace an installed name.
            RequireProtectedRecord(destination);
            Perform(source, destination, Operation.Copy, false);
        }
    }

    public override void Move(string source, string destination, bool replace)
    {
        try { base.Move(source, destination, replace); }
        catch (UnauthorizedAccessException) when (replace || !File.Exists(Paths.Check(destination)))
        {
            RequireProtectedRecord(destination, source);
            Perform(source, destination, Operation.Move, replace);
        }
    }

    public override void Delete(string path)
    {
        try { base.Delete(path); }
        catch (UnauthorizedAccessException) { RequireProtectedRecord(path); Perform(path, null, Operation.Delete); }
    }

    internal enum Operation { Copy, Move, Delete }
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    internal static void Perform(string source, string? destination, Operation kind, bool replace = true)
    {
        source = Paths.Check(source);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("Expected a regular file.", source);
        }

        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClass, true)!)!;
        IShellItem? sourceItem = null;
        IShellItem? folder = null;
        try
        {
            // FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_NO_CONNECTED_ELEMENTS |
            // FOF_NORECURSION | FOFX_SHOWELEVATIONPROMPT | FOFX_EARLYFAILURE
            const uint renameOnCollision = 0x8;
            const uint inheritDestinationSecurity = 0x800; // FOF_NOCOPYSECURITYATTRIBS
            operation.SetOperationFlags(0x10 | 0x400 | 0x2000 | 0x1000 | 0x40000 | 0x100000 | inheritDestinationSecurity | (replace ? 0u : renameOnCollision));
            var sink = !replace ? new ShellProgressSink() : null;
            sourceItem = Item(source);
            if (destination == null)
            {
                operation.DeleteItem(sourceItem, IntPtr.Zero);
            }
            else
            {
                destination = Paths.Check(destination);
                folder = Item(Path.GetDirectoryName(destination)!);
                if (kind == Operation.Copy)
                {
                    operation.CopyItem(sourceItem, folder, Path.GetFileName(destination), sink);
                }
                else
                {
                    operation.MoveItem(sourceItem, folder, Path.GetFileName(destination), sink);
                }
            }
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            if (aborted)
            {
                throw new OperationCanceledException("Windows canceled the file operation.");
            }

            if ((destination != null && !File.Exists(destination)) || (kind != Operation.Copy && File.Exists(source)))
            {
                throw new IOException("Windows did not complete the requested file operation.");
            }
            if (sink != null && !MatchesShellResult(sink.CreatedPath, destination))
            {
                // A completion callback returns a name which another writer can already
                // have replaced. Leave that name alone. Recovery keeps the startup gates
                // when the requested, previously absent filename is still occupied.
                throw new IOException("Windows preserved a concurrent file at " + destination
                    + ". Inspect the uninstalled candidate at " + (sink.CreatedPath ?? "the destination folder") + ".");
            }
        }
        finally
        {
            if (folder != null)
            {
                Marshal.ReleaseComObject(folder);
            }

            if (sourceItem != null)
            {
                Marshal.ReleaseComObject(sourceItem);
            }

            Marshal.ReleaseComObject(operation);
        }
    }

    private static bool MatchesShellResult(string? shellPath, string? requested)
    {
        if (shellPath == null)
        {
            return false;
        }
        // Only the Shell completion callback can supply this spelling. Even after
        // stripping its extended prefix, require a validated local drive path.
        // GetFullPath (inside Check) also expands the Shell's ordinary 8.3 aliases.
        const string prefix = @"\\?\";
        string local = shellPath.StartsWith(prefix, StringComparison.Ordinal) ? shellPath[prefix.Length..] : shellPath;
        return string.Equals(Paths.Check(local), requested, StringComparison.OrdinalIgnoreCase);
    }

    private static IShellItem Item(string path)
    {
        var id = typeof(IShellItem).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var item);
        return item;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid iid, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr window);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IShellProgressSink? sink);
        void MoveItems(IntPtr items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IShellProgressSink? sink);
        void CopyItems(IntPtr items, IShellItem folder);
        void DeleteItem(IShellItem item, IntPtr sink);
        void DeleteItems(IntPtr items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IntPtr sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
