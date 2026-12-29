using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Forehold.Transports.Tests")]

namespace Forehold.Transports;

// Optional explicit trust and client files for isolated loopback tests.
internal sealed record SshFiles(string KnownHosts, string? Identity);

internal sealed class SshStream : Stream
{
    internal static ProcessStartInfo Command(string host, string? user, int? port, string executable,
        string? localSocket = null, string? remoteSocket = null, string? identityFile = null)
    {
        static bool Safe(string value) => value is { Length: > 0 and <= 253 } && char.IsAsciiLetterOrDigit(value[0]) &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        if (host is not { Length: > 0 and <= 253 } || host[0] == '-' ||
            host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !string.IsNullOrEmpty(user) && !Safe(user) || port is < 1 or > 65535)
            throw new ArgumentException("Invalid explicit SSH target.");

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
            ArgumentList =
            {
                "-T", "-a", "-x", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes",
                "-oUpdateHostKeys=no", "-oConnectTimeout=15"
            }
        };
        void Add(params string[] args)
        {
            foreach (var arg in args) info.ArgumentList.Add(arg);
        }

        if (port.HasValue) Add("-p", port.Value.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(user)) Add("-l", user);
        if (remoteSocket == null && localSocket == null && identityFile == null)
            Add("-oClearAllForwardings=yes", "--", host, "docker", "system", "dial-stdio");
        else
        {
            if (remoteSocket is not { Length: > 1 and <= 103 } || !remoteSocket.StartsWith('/')
                || !remoteSocket[1..].Split('/').All(Safe)
                || localSocket is null || !localSocket.StartsWith('/') ||
                !localSocket.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
                throw new ArgumentException("Invalid SSH socket forwarding path.");
            if (identityFile != null)
            {
                if (!identityFile.StartsWith('/') || identityFile.StartsWith("//", StringComparison.Ordinal)
                    || identityFile.Any(char.IsControl) || identityFile.IndexOfAny(['%', '$', '\\']) >= 0)
                    throw new ArgumentException("Invalid SSH identity path.");
                Add("-oIdentitiesOnly=yes", "-oIdentityFile=none", "-i", identityFile);
            }
            Add("-N", "-oExitOnForwardFailure=yes", "-L", localSocket + ":" + remoteSocket, "--", host);
        }
        return info;
    }

    internal static void RequireProof(ProcessStartInfo start, SshFiles? files)
    {
        // This process must perform the host key exchange and own any forwarded socket.
        foreach (var option in new[] { "-oLogLevel=DEBUG1", "-oFingerprintHash=sha256", "-oPasswordAuthentication=no",
            "-oKbdInteractiveAuthentication=no", "-oControlMaster=no", "-oControlPath=none" })
            start.ArgumentList.Insert(0, option);
        if (files == null) return;
        start.ArgumentList.Insert(0, "none");
        start.ArgumentList.Insert(0, "-F");
        start.ArgumentList.Insert(0, "-oProxyCommand=none");
        start.ArgumentList.Insert(0, "-oGlobalKnownHostsFile=none");
        start.ArgumentList.Insert(0, "-oUserKnownHostsFile=" + files.KnownHosts);
        start.ArgumentList.Insert(0, "-oIdentityAgent=none");
        if (files.Identity != null)
        {
            start.ArgumentList.Insert(0, "-oIdentitiesOnly=yes");
            start.ArgumentList.Insert(0, files.Identity);
            start.ArgumentList.Insert(0, "-i");
        }
    }

    private readonly Process process;
    private readonly Stream input;
    private readonly Stream output;
    private int closed;
    private bool received;
    readonly TaskCompletionSource verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task drain;
    const int MaxDiagnostic = 8192;
    string diagnostic = "";
    internal Task Verified => verified.Task;
    internal int Pid => process.Id;
    internal bool HasExited => process.HasExited;

    internal SshStream(ProcessStartInfo start, CancellationToken token, PeerProof? proof = null)
    {
        token.ThrowIfCancellationRequested();
        process = Process.Start(start) ?? throw new IOException("Cannot start OpenSSH.");
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        if (proof == null) verified.SetResult();
        drain = DrainAsync(process.StandardError, proof);
        if (token.IsCancellationRequested)
        {
            Dispose();
            token.ThrowIfCancellationRequested();
        }
    }

    // Drain through exit, including failures after key exchange. Bound both the
    // diagnostic tail and the candidate proof line, even without a newline.
    async Task DrainAsync(StreamReader error, PeerProof? proof)
    {
        char[] buffer = new char[2048];
        var pending = new System.Text.StringBuilder();
        try
        {
            int count;
            while ((count = await error.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
            {
                var tail = diagnostic + new string(buffer, 0, count);
                Volatile.Write(ref diagnostic, tail.Length <= MaxDiagnostic ? tail : tail[^MaxDiagnostic..]);
                if (proof == null || Verified.IsCompleted) continue;
                for (int i = 0; i < count && !Verified.IsCompleted; i++)
                {
                    if (buffer[i] != '\n')
                    {
                        if (pending.Length <= MaxDiagnostic) pending.Append(buffer[i]);
                        continue;
                    }
                    var line = pending.ToString().TrimEnd('\r');
                    pending.Clear();
                    if (line.StartsWith("debug1: SSH2_MSG_NEWKEYS", StringComparison.Ordinal) ||
                        line.StartsWith("Authenticated to ", StringComparison.Ordinal))
                        throw new UnauthorizedAccessException();
                    const string plain = "debug1: Server host key: ";
                    const string cert = "debug1: Server host certificate: ";
                    bool certificate = line.StartsWith(cert, StringComparison.Ordinal);
                    if (!certificate && !line.StartsWith(plain, StringComparison.Ordinal)) continue;
                    var fields = line[(certificate ? cert.Length : plain.Length)..].Split(' ', 3);
                    if (fields.Length < 2 || !certificate && fields.Length != 2)
                        throw new UnauthorizedAccessException();
                    var key = certificate ? fields[1].TrimEnd(',') : fields[1];
                    if (!key.StartsWith("SHA256:", StringComparison.Ordinal) || key.Length != 50 ||
                        key.AsSpan(7).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/") >= 0)
                        throw new UnauthorizedAccessException();
                    proof.Observe("ssh/" + key);
                    verified.SetResult();
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            verified.TrySetException(new UnauthorizedAccessException("SSH verification failed. " + diagnostic, e));
        }
        finally
        {
            if (!Verified.IsCompleted)
                verified.TrySetException(new UnauthorizedAccessException("SSH verification failed. " + diagnostic));
        }
    }

    internal async Task<IOException> FailureAsync(string message, Exception? cause = null)
    {
        // The stderr pipe can finish just after stdout. A forward may stay alive.
        await Task.WhenAny(drain, Task.Delay(150)).ConfigureAwait(false);
        return new IOException(message + " " + Volatile.Read(ref diagnostic), cause);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref closed, 1) == 0)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(1000);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally
            {
                input.Dispose();
                output.Dispose();
                process.StandardError.Dispose();
                process.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => output.CanRead;
    public override bool CanWrite => input.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => input.Flush();
    public override Task FlushAsync(CancellationToken token) => input.FlushAsync(token);
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int count;
        try { count = await output.ReadAsync(buffer, token).ConfigureAwait(false); }
        catch (IOException e) { throw await FailureAsync("SSH read failed.", e).ConfigureAwait(false); }
        if (count > 0) received = true;
        else if (!buffer.IsEmpty)
        {
            var error = await FailureAsync("SSH connection ended.").ConfigureAwait(false);
            if (!received) throw error;
            try
            {
                if (Volatile.Read(ref closed) == 0 && process.HasExited && process.ExitCode != 0) throw error;
            }
            catch (InvalidOperationException) when (Volatile.Read(ref closed) != 0) { }
        }
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        try { await input.WriteAsync(buffer, token).ConfigureAwait(false); }
        catch (IOException e) { throw await FailureAsync("SSH write failed.", e).ConfigureAwait(false); }
    }
}
