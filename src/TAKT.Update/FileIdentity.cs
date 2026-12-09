using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace TAKT.Update;

internal static class FileIdentity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Modified;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo info);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte disposition, uint size);

    internal static byte[] Read(string path)
    {
        using var file = File.OpenHandle(Paths.Check(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(file, path);
    }

    private static byte[] Read(SafeFileHandle file, string path)
    {
        if (!GetFileInformationByHandle(file, out var info))
        {
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        }

        if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || (info.IndexHigh == 0 && info.IndexLow == 0))
        {
            throw new IOException("Windows could not identify " + path);
        }

        byte[] bytes = new byte[12];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), info.Volume);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), info.IndexHigh);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), info.IndexLow);
        return bytes;
    }

    internal static SafeFileHandle OpenForRemoval(string path)
    {
        const uint genericReadAndDelete = 0x80010000;
        const uint openReparsePoint = 0x00200000;
        var handle = CreateFile(Paths.Native(path), genericReadAndDelete, FileShare.Read, IntPtr.Zero,
            FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetHRForLastWin32Error();
            handle.Dispose();
            ThrowRemovalError(error, path);
        }
        return handle;
    }

    internal static void RemoveVerified(string path, string ownershipRecord, string expectedHash)
    {
        using var owner = File.OpenRead(Paths.Check(ownershipRecord));
        if (owner.Length != 12)
        {
            throw new IOException("Invalid ownership record for " + path);
        }

        byte[] expectedId = new byte[12];
        owner.ReadExactly(expectedId);
        // The same handle supplies identity, content and disposition. It denies writes and
        // renames for its entire lifetime, including after validation. A path-based elevated
        // delete cannot substitute for this operation.
        using var handle = OpenForRemoval(path);
        if (!Read(handle, path).AsSpan().SequenceEqual(expectedId))
        {
            throw new IOException("Another file occupies " + path);
        }

        using var content = new FileStream(handle, FileAccess.Read);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(content)), expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The installed file changed at " + path);
        }

        byte delete = 1;
        const int fileDispositionInfo = 4;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, 1))
        {
            ThrowRemovalError(Marshal.GetHRForLastWin32Error(), path);
        }
    }

    private static void ThrowRemovalError(int error, string path)
    {
        if (error == unchecked((int)0x80070005))
        {
            throw new UnauthorizedAccessException("Windows denied verified deletion of " + path
                + ". Keep the backups for manual recovery; inspect the file before removing it.");
        }

        Marshal.ThrowExceptionForHR(error);
    }
}
