using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Forehold.Projects.Tests")]

namespace Forehold.Projects;

public static class RegularFile
{
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fstat")]
    static extern int Stat(int fd, out StatBuffer buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    static extern int MacStat(int fd, out StatBuffer buffer);

    // Native struct stat offsets for supported 64-bit Unix ABIs.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct StatBuffer
    {
        [FieldOffset(0)] public ulong Device;
        [FieldOffset(4)] public ushort DarwinMode;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public uint ArmMode;
        [FieldOffset(24)] public uint X64Mode;
    }

    // BY_HANDLE_FILE_INFORMATION, including the volume serial and 64-bit file index.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    struct WindowsInfo
    {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;
    }

    [DllImport("kernel32.dll")]
    static extern int GetFileInformationByHandle(SafeFileHandle handle, out WindowsInfo info);

    static StatBuffer Inspect(SafeFileHandle handle)
    {
        var fd = handle.DangerousGetHandle().ToInt32();
        var mac = OperatingSystem.IsMacOS();
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        int status = mac && !arm ? MacStat(fd, out var stat) : Stat(fd, out stat);
        GC.KeepAlive(handle);
        if (status != 0) throw new IOException("Cannot verify the file handle.");
        uint mode = mac ? stat.DarwinMode : arm ? stat.ArmMode : stat.X64Mode;
        if ((mode & 0xf000) != 0x8000) throw new InvalidDataException("Expected a regular file.");
        return stat;
    }

    public static (ulong Device, ulong FileId) Identity(FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        if (OperatingSystem.IsWindows())
        {
            if (GetFileInformationByHandle(handle, out var info) == 0)
                throw new IOException("Cannot verify the file handle.");
            return (info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
        }
        var stat = Inspect(handle);
        return (OperatingSystem.IsMacOS() ? (uint)stat.Device : stat.Device, stat.Inode);
    }

    // O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC | O_NOCTTY
    internal static int OpenFlags(bool mac, bool arm)
    {
        if (mac) return 0x4 | 0x100 | 0x1000000 | 0x20000;
        int noFollow = arm ? 0x8000 : 0x20000;
        return 0x800 | noFollow | 0x80000 | 0x100;
    }

    public static FileStream ReadChecked(string path)
    {
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Expected a canonical path without symbolic links.");
        return Read(path);
    }

    internal static FileStream Read(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Expected a regular file.");
            var stream = File.OpenRead(path);
            if (!stream.CanSeek)
            {
                stream.Dispose();
                throw new InvalidDataException("Expected a seekable file.");
            }
            return stream;
        }
        bool mac = OperatingSystem.IsMacOS();
        bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if ((!mac && !OperatingSystem.IsLinux()) || (!arm && RuntimeInformation.ProcessArchitecture != Architecture.X64))
            throw new PlatformNotSupportedException();
        int fd = Open(path, OpenFlags(mac, arm));
        if (fd < 0) throw new IOException();
        var handle = new SafeFileHandle((IntPtr)fd, true);
        try
        {
            Inspect(handle);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
