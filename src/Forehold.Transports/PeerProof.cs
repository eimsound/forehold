using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Forehold.Application")]

namespace Forehold.Transports;

// Shared only by the original handshake and its dedicated connections. A later
// connection can compare the original proof but can never replace it.
internal sealed class PeerProof
{
    readonly string destination;
    readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    string? peer;

    internal PeerProof(string endpoint, params string?[] paths)
    {
        foreach (var path in paths)
            if (path != null) files[path] = Digest(path);
        destination = endpoint + string.Concat(paths.Select(path => path == null ? "\0" : $"\0{path}\0{files[path]}"));
    }

    static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal void CheckFiles()
    {
        foreach (var (path, hash) in files)
            if (Digest(path) != hash) throw new UnauthorizedAccessException();
    }

    // Parse exactly the bytes checked, even across a concurrent file replacement.
    internal char[] Pem(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(bytes)) != files[path]) throw new UnauthorizedAccessException();
            return Encoding.UTF8.GetChars(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal string Fingerprint()
    {
        var observed = Volatile.Read(ref peer) ?? throw new UnauthorizedAccessException();
        CheckFiles();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(destination + "\0" + observed));
        return observed + "/" + Convert.ToHexString(digest);
    }

    internal void Observe(string value)
    {
        if (Interlocked.CompareExchange(ref peer, value, null) is { } previous && previous != value)
            throw new UnauthorizedAccessException();
    }

    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    internal void CheckPipe(SafePipeHandle pipe)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!GetNamedPipeServerProcessId(pipe, out var pid) || pid == 0) throw new UnauthorizedAccessException();
        const uint queryLimitedInformation = 0x1000;
        using var process = OpenProcess(queryLimitedInformation, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out var exit, out _, out _) ||
            created <= 0 || exit != 0) throw new UnauthorizedAccessException();
        Observe(FormattableString.Invariant($"npipe/{pid}/{created}"));
    }
}
