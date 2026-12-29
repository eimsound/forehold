using System.Runtime.InteropServices;
using Forehold.Connections;
using Forehold.Projects;
using Microsoft.Win32.SafeHandles;

namespace Forehold.Desktop.Manifests;

public sealed class ManifestConflictException() : IOException("The selected document changed. Reopen it before continuing.");
public sealed class ManifestCommitException() : IOException("Replacement completed but could not be verified. Reopen the file.");

internal static class ManifestFile
{
    // Linux statx, excluding access time (our own reads may update it).
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct Stat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(8)] internal ulong Attributes;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(24)] internal uint Group;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(96)] internal long Changed;
        [FieldOffset(104)] internal uint ChangedNs;
        [FieldOffset(112)] internal long Modified;
        [FieldOffset(120)] internal uint ModifiedNs;
        [FieldOffset(136)] internal ulong Device;
    }

    internal readonly record struct Identity(ulong Device, ulong Inode);
    internal readonly record struct Version(Identity Directory, Identity File, ushort Mode, uint Owner, uint Group,
        ulong Size, long Changed, uint ChangedNs, long Modified, uint ModifiedNs, ulong Attributes);

    const int PathOnly = 0x200000, CloseOnExec = 0x80000;
    static int NoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
    static int DirectoryFlag => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;

    [DllImport("libc")] static extern int openat(int dir, string path, int flags, uint mode);
    [DllImport("libc")] static extern int statx(int fd, string path, int flags, uint mask, out Stat stat);
    [DllImport("libc")] static extern nint flistxattr(int fd, nint buffer, nuint size);
    [DllImport("libc")] static extern int fchmod(int fd, uint mode);
    [DllImport("libc")] static extern int flock(int fd, int op);
    [DllImport("libc")] static extern int renameat(int dir, string oldName, int dest, string newName);
    [DllImport("libc")] static extern int unlinkat(int dir, string name, int flags);

    internal static int Fd(this SafeFileHandle file) => file.DangerousGetHandle().ToInt32();

    static SafeFileHandle Open(int dir, string name, int flags)
    {
        int fd = openat(dir, name, flags | CloseOnExec, 0x180 /* 0600 */);
        if (fd < 0) throw new IOException("Cannot safely open the selected local path.");
        return new SafeFileHandle(fd, true);
    }

    static Stat Inspect(SafeFileHandle file)
    {
        const uint fields = 0x3df; // type, mode, links, uid, gid, mtime, ctime, inode, size
        if (statx(file.Fd(), "", 0x1000 /* AT_EMPTY_PATH */, fields, out var stat) != 0 ||
            (stat.Mask & fields) != fields) throw new IOException("Cannot verify file metadata.");
        GC.KeepAlive(file);
        return stat;
    }

    internal static SafeFileHandle Directory(string path)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException();
        int flags = PathOnly | DirectoryFlag | NoFollow;
        var current = Open(-100, "/", flags);
        try
        {
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = Open(current.Fd(), part, flags);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    // Inspect with O_PATH before obtaining read access. A FIFO, device or symlink is never read.
    static SafeFileHandle Regular(SafeFileHandle dir, string name)
    {
        using var node = Open(dir.Fd(), name, PathOnly | NoFollow);
        if ((Inspect(node).Mode & 0xf000) != 0x8000) throw new InvalidDataException("Expected a regular local file.");
        return Open(-100, $"/proc/self/fd/{node.Fd()}", 0);
    }

    internal static SafeFileHandle Regular(string path)
    {
        using var dir = Directory(Path.GetDirectoryName(path)!);
        return Regular(dir, Path.GetFileName(path));
    }

    static Version Describe(SafeFileHandle dir, SafeFileHandle file)
    {
        var parent = Inspect(dir);
        var stat = Inspect(file);
        if (stat.Links != 1 || stat.Size > ComposeDocument.MaxBytes)
            throw new InvalidDataException("Expected a single-link file of at most 1 MiB.");
        return new(new(parent.Device, parent.Inode), new(stat.Device, stat.Inode), stat.Mode, stat.Owner, stat.Group,
            stat.Size, stat.Changed, stat.ChangedNs, stat.Modified, stat.ModifiedNs, stat.Attributes);
    }

    static byte[] Read(SafeFileHandle file, ulong size)
    {
        if (size > ComposeDocument.MaxBytes) throw new InvalidDataException("Input exceeds 1 MiB.");
        var bytes = new byte[(int)size];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int count = RandomAccess.Read(file, bytes.AsSpan(offset), offset);
            if (count == 0) throw new ManifestConflictException();
            offset += count;
        }
        if (RandomAccess.Read(file, stackalloc byte[1], offset) != 0) throw new ManifestConflictException();
        return bytes;
    }

    internal static byte[] ReadEnvironment(string path)
    {
        using var file = RegularFile.ReadChecked(path);
        return Read(file.SafeFileHandle, (ulong)file.Length);
    }

    internal static Version Load(string path, out byte[] bytes)
    {
        if (!OperatingSystem.IsLinux())
        {
            using var stream = RegularFile.ReadChecked(path);
            var before = DescribePortable(stream);
            bytes = Read(stream.SafeFileHandle, before.Size);
            if (DescribePortable(stream) != before) throw new ManifestConflictException();
            return before;
        }
        using var dir = Directory(Path.GetDirectoryName(path)!);
        using var file = Regular(dir, Path.GetFileName(path));
        var version = Describe(dir, file);
        bytes = Read(file, version.Size);
        if (Describe(dir, file) != version) throw new ManifestConflictException();
        return version;
    }

    internal static void Check(string path, Version expected, byte[] original)
    {
        try
        {
            if (Load(path, out var current) != expected || !current.AsSpan().SequenceEqual(original))
                throw new ManifestConflictException();
        }
        catch (Exception e) when (e is IOException or InvalidDataException) { throw new ManifestConflictException(); }
    }

    internal static Version Replace(string path, Version expected, byte[] original, byte[] data,
        SessionLease lease, CancellationToken ct)
    {
        const int specialBits = 0xe00, ownerWrite = (int)UnixFileMode.UserWrite;
        if (!OperatingSystem.IsWindows() && (expected.Mode & (specialBits | ownerWrite)) != ownerWrite)
            throw new UnauthorizedAccessException("Cannot preserve document permissions.");
        if (!OperatingSystem.IsLinux()) return ReplacePortable(path, expected, original, data, lease, ct);
        string name = Path.GetFileName(path);
        using var dir = Directory(Path.GetDirectoryName(path)!);
        using var file = Regular(dir, name);
        if (flock(file.Fd(), 2 | 4 /* LOCK_EX | LOCK_NB */) != 0 || Describe(dir, file) != expected)
            throw new ManifestConflictException();
        // Refuse ACLs, extended attributes and special inode flags.
        if (expected.Attributes != 0 || flistxattr(file.Fd(), 0, 0) != 0)
            throw new UnauthorizedAccessException("Cannot preserve document permissions or metadata.");

        string temp = $".forehold-{Guid.NewGuid():N}.tmp";
        using var staged = Open(dir.Fd(), temp, 2 | 0x40 | 0x80 | NoFollow); // O_RDWR | O_CREAT | O_EXCL
        bool committed = false;
        try
        {
            var initial = Describe(dir, staged);
            if (initial.Owner != expected.Owner || initial.Group != expected.Group ||
                initial.Attributes != 0 || flistxattr(staged.Fd(), 0, 0) != 0)
                throw new UnauthorizedAccessException("Cannot preserve document ownership or metadata.");
            RandomAccess.Write(staged, data, 0);
            if (fchmod(staged.Fd(), (uint)expected.Mode & 0x1ff) != 0) throw new IOException("Cannot preserve file mode.");
            RandomAccess.FlushToDisk(staged);
            var ready = Describe(dir, staged);
            if (ready.Mode != expected.Mode || ready.Owner != expected.Owner || ready.Group != expected.Group ||
                ready.Size != (ulong)data.Length || ready.Attributes != 0 || flistxattr(staged.Fd(), 0, 0) != 0)
                throw new IOException("Cannot verify the staged document.");
            Check(path, expected, original);
            using var named = Regular(dir, temp);
            if (Describe(dir, named) != ready) throw new ManifestConflictException();
            if (Describe(dir, file) != expected) throw new ManifestConflictException();
            ct.ThrowIfCancellationRequested();
            lease.ThrowIfExpired();
            if (renameat(dir.Fd(), temp, dir.Fd(), name) != 0) throw new IOException("Cannot replace document.");
            committed = true;
            // Rename changes ctime. Confirm the exact inode and bytes before returning a new baseline.
            var next = Describe(dir, staged);
            if (next != (ready with { Changed = next.Changed, ChangedNs = next.ChangedNs }))
                throw new ManifestCommitException();
            Check(path, next, data);
            return next;
        }
        catch (Exception) when (committed) { throw new ManifestCommitException(); }
        finally
        {
            if (!committed && unlinkat(dir.Fd(), temp, 0) != 0)
                throw new IOException("Could not clean up the staged document.");
        }
    }

    static Version DescribePortable(FileStream stream)
    {
        var file = stream.SafeFileHandle;
        var mode = OperatingSystem.IsWindows() ? 0 : (ushort)File.GetUnixFileMode(file);
        var (device, id) = RegularFile.Identity(stream);
        return new(default, new(device, id), (ushort)mode, 0, 0, (ulong)stream.Length,
            File.GetCreationTimeUtc(file).Ticks, 0, File.GetLastWriteTimeUtc(file).Ticks, 0, (ulong)File.GetAttributes(file));
    }

    static readonly Lock CommitGate = new();

    static Version ReplacePortable(string path, Version expected, byte[] original, byte[] data,
        SessionLease lease, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".forehold-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        bool created = false, committed = false;
        try
        {
            using (var staged = new FileStream(temp, options))
            {
                created = true;
                staged.Write(data);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staged.SafeFileHandle, (UnixFileMode)expected.Mode);
                staged.Flush(true);
            }
            lock (CommitGate)
            {
                Check(path, expected, original);
                ct.ThrowIfCancellationRequested();
                lease.ThrowIfExpired();
                File.Replace(temp, path, null);
                committed = true;
                var next = Load(path, out var saved);
                if (!saved.AsSpan().SequenceEqual(data)) throw new ManifestCommitException();
                return next;
            }
        }
        catch (Exception) when (committed) { throw new ManifestCommitException(); }
        finally
        {
            if (created && !committed) File.Delete(temp);
        }
    }
}
