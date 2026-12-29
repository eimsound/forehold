using Forehold.Connections;
using Microsoft.Win32.SafeHandles;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

[assembly: InternalsVisibleTo("Forehold.Runtime.Tests")]
[assembly: InternalsVisibleTo("Forehold.Application")]

namespace Forehold.Runtime;

public sealed partial class RuntimeClient
{
    // A zero pool lifetime alone still permits retries of bodyless requests on EOF.
    static readonly ConditionalWeakTable<HttpRequestMessage, object> Attempts = new();
    static ValueTask<Stream> Once(SocketsHttpPlaintextStreamFilterContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Attempts.TryAdd(context.InitialRequestMessage, Attempts))
            throw new IOException("Engine request already attempted.");
        return ValueTask.FromResult(context.PlaintextStream);
    }

    public static Task<Writer> OpenWriterAsync(SessionLease lease, EngineKind kind, Uri address,
        TimeProvider? clock = null)
    {
        CheckLease(lease, address.AbsoluteUri, lease.Fingerprint);
        if (lease.Profile.Target != null || address.Scheme != Uri.UriSchemeHttps) throw new UnauthorizedAccessException();
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            PlaintextStreamFilter = Once,
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            SslOptions = new()
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    errors == SslPolicyErrors.None && certificate != null &&
                    certificate.GetCertHashString(HashAlgorithmName.SHA256) == lease.Fingerprint
            }
        };
        return OpenWithTransportAsync(lease, kind, handler, address, lease.Fingerprint, clock);
    }

    // Linux statx ABI. Hold O_PATH through connect so even a rename during dial
    // cannot redirect the connection after checking the device and inode.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct SocketStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Stat(int fd, string path, int flags, uint mask, out SocketStat stat);

    private static string DescriptorPath(SafeFileHandle file) => $"/proc/self/fd/{file.DangerousGetHandle()}";

    // Darwin 64-bit struct stat. Follow symlinks (including Desktop's socket
    // alias) and include birth/change timestamps to reduce inode reuse risk.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(64)] public long Changed;
        [FieldOffset(72)] public long ChangedNs;
        [FieldOffset(80)] public long Birth;
        [FieldOffset(88)] public long BirthNs;
    }

    [DllImport("libc", EntryPoint = "stat$INODE64")]
    private static extern int DarwinStatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);

    [DllImport("libc", EntryPoint = "stat")]
    private static extern int DarwinStatArm64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);

    public static string SocketFingerprint(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            ValidateSocketPath(path);
            DarwinStat stat;
            var result = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => DarwinStatX64(path, out stat),
                Architecture.Arm64 => DarwinStatArm64(path, out stat),
                _ => throw new PlatformNotSupportedException()
            };
            if (result != 0 || (stat.Mode & 0xf000) != 0xc000)
                throw new IOException("Cannot verify socket");
            return FormattableString.Invariant($"unix/{stat.Device}/{stat.Inode}/{stat.Birth}/{stat.BirthNs}/{stat.Changed}/{stat.ChangedNs}");
        }

        using var file = OpenSocketFile(path, out var fingerprint);
        return fingerprint;
    }

    private static SafeFileHandle PinSocket(string path, string expected)
    {
        var file = OpenSocketFile(path, out var fingerprint);
        if (fingerprint == expected) return file;
        file.Dispose();
        throw new UnauthorizedAccessException();
    }

    private static void ValidateSocketPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0')) throw new ArgumentException(nameof(path));
    }

    private static SafeFileHandle OpenSocketFile(string path, out string fingerprint)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        ValidateSocketPath(path);
        const int pathOnly = 0x200000, closeOnExec = 0x80000, emptyPath = 0x1000;
        const uint typeAndInode = 0x101;
        int fd = OpenPath(path, pathOnly | closeOnExec);
        if (fd < 0) throw new IOException("Cannot open socket path");
        var file = new SafeFileHandle(fd, true);
        if (Stat(fd, "", emptyPath, typeAndInode, out var stat) != 0 ||
            (stat.Mask & typeAndInode) != typeAndInode || (stat.Mode & 0xf000) != 0xc000)
        {
            file.Dispose();
            throw new IOException("Cannot verify socket");
        }
        fingerprint = FormattableString.Invariant($"unix/{stat.Major}/{stat.Minor}/{stat.Inode}");
        return file;
    }
}
