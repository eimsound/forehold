using System.IO.Pipes;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Forehold.Transports;

public sealed class EngineTransport : HttpMessageHandler
{
    private readonly HttpMessageInvoker invoker;
    private readonly IDisposable[] owned;
    private readonly SocketsHttpHandler sockets;
    private Action? authorize;
    public Uri BaseAddress { get; }
    public HttpMessageHandler Handler => this;

    private EngineTransport(Uri address, SocketsHttpHandler sockets, params IDisposable[] owned)
    {
        this.sockets = sockets;
        invoker = new(sockets);
        BaseAddress = address;
        this.owned = owned;
        sockets.UseProxy = false;
        sockets.AllowAutoRedirect = false;
        sockets.UseCookies = false;
        sockets.ActivityHeadersPropagator = null;
        sockets.ConnectTimeout = TimeSpan.FromSeconds(20);
    }

    internal EngineTransport Restrict(Action check, bool dedicated)
    {
        authorize = check;
        if (dedicated)
        {
            sockets.PooledConnectionLifetime = TimeSpan.Zero;
            sockets.MaxResponseDrainSize = 0;
        }
        // SocketsHttpHandler may retry even a fresh bodyless POST after EOF.
        // Refuse any second connection for the same HTTP message before sending.
        var sent = new System.Runtime.CompilerServices.ConditionalWeakTable<HttpRequestMessage, object>();
        sockets.PlaintextStreamFilter = (context, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (dedicated && !sent.TryAdd(context.InitialRequestMessage, this))
                throw new IOException("Engine request already attempted.");
            if (BaseAddress.Scheme == "https" && context.PlaintextStream is not SslStream { IsMutuallyAuthenticated: true })
                throw new UnauthorizedAccessException();
            check();
            return ValueTask.FromResult(context.PlaintextStream);
        };
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Check(request);
        return invoker.SendAsync(request, cancellationToken);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Check(request);
        return invoker.Send(request, cancellationToken);
    }

    private void Check(HttpRequestMessage request)
    {
        authorize?.Invoke();
        if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
            uri.Scheme != BaseAddress.Scheme || uri.IdnHost != BaseAddress.IdnHost || uri.Port != BaseAddress.Port ||
            uri.UserInfo != "" || request.Headers.Host != null || request.Method == HttpMethod.Connect ||
            request.Version != System.Net.HttpVersion.Version11 || request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher)
            throw new InvalidOperationException("Expected HTTP/1.1 to the selected engine.");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            invoker.Dispose();
            foreach (var resource in owned) resource.Dispose();
        }
    }

    public static EngineTransport MutualTls(Uri origin, string caFile, string certificateFile, string keyFile) =>
        MutualTls(origin, caFile, certificateFile, keyFile, null);

    internal static EngineTransport MutualTls(Uri origin, string caFile, string certificateFile, string keyFile,
        PeerProof? proof)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme != "https" || origin.PathAndQuery != "/" ||
            origin.Fragment != "" || origin.UserInfo != "" || origin.OriginalString.Contains('%'))
            throw new ArgumentException("Expected an HTTPS origin.", nameof(origin));
        var ca = proof == null ? X509Certificate2.CreateFromPem(File.ReadAllText(caFile))
            : X509Certificate2.CreateFromPem(proof.Pem(caFile));
        X509Certificate2? client = null;
        try
        {
            if (proof == null) client = X509Certificate2.CreateFromPemFile(certificateFile, keyFile);
            else
            {
                var key = proof.Pem(keyFile);
                try { client = X509Certificate2.CreateFromPem(proof.Pem(certificateFile), key); }
                finally { Array.Clear(key); }
            }
            return new(origin, new()
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    AllowTlsResume = false,
                    AllowRenegotiation = false,
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    {
                        if (errors != SslPolicyErrors.None || certificate == null) return false;
                        proof?.Observe("mtls/" + certificate.GetCertHashString(HashAlgorithmName.SHA256));
                        return true;
                    },
                    ClientCertificates = new X509CertificateCollection { client },
                    CertificateChainPolicy = new()
                    {
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        CustomTrustStore = { ca },
                        ApplicationPolicy = { new("1.3.6.1.5.5.7.3.1") },
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck
                    }
                }
            }, ca, client);
        }
        catch
        {
            ca.Dispose();
            client?.Dispose();
            throw;
        }
    }

    public static EngineTransport NamedPipe(string endpoint) => NamedPipe(endpoint, null);

    internal static EngineTransport NamedPipe(string endpoint, PeerProof? proof)
    {
        const string prefix = "npipe:////./pipe/";
        if (!endpoint.StartsWith(prefix, StringComparison.Ordinal) ||
            endpoint[prefix.Length..] is not { Length: > 0 and <= 200 } name ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') || name is "." or "..")
            throw new ArgumentException("Expected a local pipe endpoint.", nameof(endpoint));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Local(async (_, token) =>
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(token).ConfigureAwait(false);
                proof?.CheckPipe(pipe.SafePipeHandle);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        });
    }

    internal static string OpenSsh
    {
        get
        {
            var path = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe") : "/usr/bin/ssh";
            return File.Exists(path) ? path : Path.GetFileName(path);
        }
    }

    public static EngineTransport PodmanSsh(string host, string remoteSocket) =>
        PodmanSsh(host, null, null, remoteSocket);

    public static EngineTransport DockerSsh(string host, string? user, int port) =>
        DockerSsh(host, user, port, null, null);

    public static EngineTransport DockerSsh(string host, string? user = null, int? port = null) =>
        DockerSsh(host, user, port, null, null);

    internal static EngineTransport DockerSsh(string host, string? user, int? port, PeerProof? proof, SshFiles? files) =>
        Ssh(host, user, port, OpenSsh, proof, files);

    internal static EngineTransport Ssh(string host, string? user, int? port, string executable,
        PeerProof? proof = null, SshFiles? files = null)
    {
        var start = SshStream.Command(host, user, port, executable);
        if (proof != null || files != null) SshStream.RequireProof(start, files);
        return Local(async (_, token) =>
        {
            var ssh = new SshStream(start, token, proof);
            try
            {
                await ssh.Verified.WaitAsync(token).ConfigureAwait(false);
                return ssh;
            }
            catch { ssh.Dispose(); throw; }
        });
    }

    public static EngineTransport PodmanSsh(string host, string? user, int port, string remoteSocket,
        string? identityFile = null) => PodmanSsh(host, user, port, remoteSocket, identityFile, null, null);

    public static EngineTransport PodmanSsh(string host, string? user, int? port, string remoteSocket,
        string? identityFile = null) => PodmanSsh(host, user, port, remoteSocket, identityFile, null, null);

    internal static EngineTransport PodmanSsh(string host, string? user, int? port, string remoteSocket,
        string? identityFile, PeerProof? proof, SshFiles? files) =>
        Forward(host, user, port, remoteSocket, identityFile, OpenSsh, proof, files);

    internal static EngineTransport Forward(string host, string? user, int? port, string remoteSocket,
        string? identityFile, string executable, PeerProof? proof = null, SshFiles? files = null)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (proof != null)
            return Local(async (context, token) =>
            {
                var tunnel = new SshForward(host, user, port, remoteSocket, identityFile, executable, proof, files);
                try { return await tunnel.ConnectAsync(context, token).ConfigureAwait(false); }
                catch { tunnel.Dispose(); throw; }
            });
        var forward = new SshForward(host, user, port, remoteSocket, identityFile, executable, null, files);
        return new(new("http://localhost/"), new() { ConnectCallback = forward.ConnectAsync }, forward);
    }

    private static EngineTransport Local(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect) =>
        new(new("http://localhost/"), new() { ConnectCallback = connect });
}
