using Forehold.Connections;
using System.Runtime.InteropServices;
using Forehold.Runtime;
using Microsoft.Win32.SafeHandles;

namespace Forehold.Service;

// Keep the approved inode alive for the whole channel lifetime. Each gRPC
// reconnect uses the held descriptor, even if the configured path is replaced.
internal sealed class NodeSocket : IDisposable
{
    [DllImport("libc", EntryPoint = "open")]
    static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    readonly SafeFileHandle file;
    readonly string fingerprint;
    public readonly string Endpoint;

    public NodeSocket(Profile target)
    {
        const int pathOnly = 0x200000, closeOnExec = 0x80000;
        int fd = Open(target.LocalPath, pathOnly | closeOnExec);
        if (fd < 0) throw new Failure(403);
        file = new(fd, true);
        try
        {
            Endpoint = $"/proc/self/fd/{fd}";
            fingerprint = Fingerprint(Endpoint);
            Check(target);
        }
        catch { file.Dispose(); throw; }
    }

    static string Fingerprint(string path)
    {
        try { return RuntimeClient.SocketFingerprint(path); }
        catch (IOException) { throw new Failure(403); }
    }

    public void Check(Profile target)
    {
        if (file.IsClosed || Fingerprint(target.LocalPath) != fingerprint) throw new Failure(403);
    }

    public void Dispose() => file.Dispose();
}
