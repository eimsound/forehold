using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Forehold.Projects;

public sealed partial class Projects
{
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(96)] public long Changed;
        [FieldOffset(104)] public uint Nanos;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
        public readonly string Identity => FormattableString.Invariant($"unix/{Major}/{Minor}/{Inode}");
    }

    [DllImport("libc", EntryPoint = "statx")]
    static extern int Statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
        uint mask, out LinuxStat stat);

    static LinuxStat InspectLinux(string path, int type)
    {
        const uint required = 0x181; // type, ctime, inode
        Require(Statx(-100, path, 0, required, out var stat) == 0 &&
            (stat.Mask & required) == required && (stat.Mode & 0xf000) == type, State.Stale);
        return stat;
    }

    static string Version(string path, FileStream stream)
    {
        if (OperatingSystem.IsLinux())
        {
            var stat = InspectLinux(path, 0x8000);
            return $"{stat.Identity}/{stat.Changed}/{stat.Nanos}";
        }
        var handle = stream.SafeFileHandle;
        return $"{RegularFile.Identity(stream)}/{File.GetCreationTimeUtc(handle).Ticks}/{File.GetLastWriteTimeUtc(handle).Ticks}/{stream.Length}";
    }

    // Hash the original ordered inputs. The CLI alone interprets their contents.
    static string Inputs(Binding b, CancellationToken ct, bool replicasOnly = false, string? toolDigest = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));
        foreach (var arg in b.Compose([])) Add(arg);
        Add(b.EngineId);
        foreach (var path in b.InputPaths(replicasOnly))
        {
            ct.ThrowIfCancellationRequested();
            Add(path);
            using var stream = RegularFile.ReadChecked(path);
            var version = Version(path, stream);
            var digest = Convert.ToHexString(SHA256.HashData(stream));
            using var current = RegularFile.ReadChecked(path);
            Require(version == Version(path, current) && RegularFile.Identity(stream) == RegularFile.Identity(current),
                State.Stale);
            var expected = path == b.Docker ? toolDigest : path == b.Files.FirstOrDefault() ? b.ConfigSha256 : null;
            Require(expected == null || digest.Equals(expected, StringComparison.OrdinalIgnoreCase), State.Stale);
            Add(version);
            Add(digest);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
