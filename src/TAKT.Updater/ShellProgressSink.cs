using System.Runtime.InteropServices;

namespace TAKT.Updater;

// IFileOperation can rename a candidate to avoid a collision. Its completion callback
// identifies the item actually created, including when a second writer won the requested name.
[ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellProgressSink
{
    void StartOperations();
    void FinishOperations(int result);
    void PreRenameItem(uint flags, IntPtr item, IntPtr name);
    void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
    void PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
    void PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
    void PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
    void PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
    void PreDeleteItem(uint flags, IntPtr item);
    void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
    void PreNewItem(uint flags, IntPtr folder, IntPtr name);
    void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created);
    void UpdateProgress(uint total, uint completed);
    void ResetTimer();
    void PauseTimer();
    void ResumeTimer();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ShellProgressSink : IShellProgressSink
{
    internal string? CreatedPath { get; private set; }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetIDListFromObject(IntPtr item, out IntPtr pidl);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetNameFromIDList(IntPtr pidl, uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);

    private void Capture(int result, IntPtr created)
    {
        if (result < 0 || created == IntPtr.Zero)
        {
            return;
        }

        SHGetIDListFromObject(created, out nint pidl);
        try
        {
            const uint fileSystemPath = 0x80058000;
            SHGetNameFromIDList(pidl, fileSystemPath, out string name);
            CreatedPath = name;
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    public void StartOperations() { }
    public void FinishOperations(int result) { }
    public void PreRenameItem(uint flags, IntPtr item, IntPtr name) { }
    public void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) { }
    public void PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) { }
    public void PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => Capture(result, created);
    public void PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) { }
    public void PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => Capture(result, created);
    public void PreDeleteItem(uint flags, IntPtr item) { }
    public void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created) { }
    public void PreNewItem(uint flags, IntPtr folder, IntPtr name) { }
    public void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created) { }
    public void UpdateProgress(uint total, uint completed) { }
    public void ResetTimer() { }
    public void PauseTimer() { }
    public void ResumeTimer() { }
}
