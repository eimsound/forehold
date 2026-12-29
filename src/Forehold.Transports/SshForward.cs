using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Forehold.Transports;

// One private stream-local listener per transport. Never expose the engine on TCP.
internal sealed class SshForward : IDisposable
{
    readonly Lock gate = new();
    readonly DirectoryInfo directory;
    readonly string path;
    readonly UnixDomainSocketEndPoint endpoint;
    readonly System.Diagnostics.ProcessStartInfo command;
    readonly PeerProof? proof;
    SshStream? ssh;
    bool disposed;

    internal SshForward(string host, string? user, int? port, string remoteSocket, string? identityFile,
        string executable, PeerProof? proof, SshFiles? files)
    {
        this.proof = proof;
        directory = Directory.CreateTempSubdirectory("fh-");
        try
        {
            path = Path.Combine(directory.FullName, "engine");
            endpoint = new UnixDomainSocketEndPoint(path);
            command = SshStream.Command(host, user, port, executable, path, remoteSocket, identityFile);
            if (proof != null || files != null) SshStream.RequireProof(command, files);
        }
        catch
        {
            directory.Delete();
            throw;
        }
    }

    internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext _, CancellationToken token)
    {
        // OpenSSH creates the listener only after authentication. Wait only during startup.
        for (var delay = 10; ; delay = Math.Min(200, delay * 2))
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                ssh ??= new SshStream(command, token, proof);
            }
            await ssh.Verified.WaitAsync(token).ConfigureAwait(false);
            if (ssh.HasExited) throw await ssh.FailureAsync("SSH socket forwarding ended.");
            if (File.Exists(path))
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
                    if (proof != null && (PeerPid(socket) != ssh.Pid || ssh.HasExited))
                        throw new UnauthorizedAccessException();
                    return new ForwardStream(socket, proof == null ? null : this, ssh);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    // bind() can make the path visible just before listen().
                    socket.Dispose();
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    sealed class ForwardStream(Socket socket, SshForward? tunnel, SshStream ssh) : NetworkStream(socket, ownsSocket: true)
    {
        bool received;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int count;
            try { count = await base.ReadAsync(buffer, token).ConfigureAwait(false); }
            catch (IOException e) { throw await ssh.FailureAsync("SSH forwarding failed.", e); }
            if (count > 0) received = true;
            else if (!buffer.IsEmpty && !received) throw await ssh.FailureAsync("SSH forwarding closed before response.");
            return count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            try { await base.WriteAsync(buffer, token).ConfigureAwait(false); }
            catch (IOException e) { throw await ssh.FailureAsync("SSH forwarding failed.", e); }
        }

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally { if (disposing) tunnel?.Dispose(); }
        }
    }

    [DllImport("libc", EntryPoint = "getsockopt")]
    static extern int GetPeer(SafeSocketHandle socket, int level, int option, [Out] int[] value, ref uint length);

    static int PeerPid(Socket socket)
    {
        // Linux SO_PEERCRED returns pid, uid, gid. Darwin LOCAL_PEERPID returns pid.
        bool linux = OperatingSystem.IsLinux();
        int[] values = new int[linux ? 3 : 1];
        uint size = (uint)values.Length * sizeof(int);
        if (GetPeer(socket.SafeHandle, linux ? 1 : 0, linux ? 17 : 2, values, ref size) != 0 ||
            size != values.Length * sizeof(int)) throw new UnauthorizedAccessException();
        return values[0];
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            try { ssh?.Dispose(); }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        }
    }
}
