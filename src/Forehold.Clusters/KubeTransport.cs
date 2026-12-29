using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Forehold.Clusters;

internal sealed class KubeError(State state, string message, uint retry = 0) : Exception(message)
{
    internal State State => state;
    internal int HttpStatus { get; private init; }
    internal uint Retry => retry;
    internal static KubeError Http(int code, string body, uint retry = 0) => new(code switch
    {
        400 or 422 => State.Invalid, 401 => State.Unauthorized, 403 => State.Denied, 404 => State.Missing,
        405 or 406 or 415 => State.Unsupported, 409 or 412 => State.Conflict, 410 => State.Expired, 429 => State.Throttled,
        _ => State.Unavailable
    }, $"HTTP {code}: {body}", retry) { HttpStatus = code };

    internal static Reply Failure(Exception ex) => new()
    {
        State = ex switch
        {
            KubeError e => e.State, FileNotFoundException or DirectoryNotFoundException => State.Missing,
            UnauthorizedAccessException => State.Denied,
            InvalidDataException or YamlDotNet.Core.YamlException or ArgumentException or FormatException => State.Invalid,
            OperationCanceledException => State.Interrupted, _ => State.Unavailable
        },
        Diagnostic = ex.Message, RetrySeconds = (ex as KubeError)?.Retry ?? 0
    };
}

internal sealed class KubeTransport(KubeConfig config) : IDisposable
{
    readonly KubeAuth auth = new(config);
    readonly SemaphoreSlim refresh = new(1);
    readonly List<IDisposable> resources = [];
    readonly string server = config.Candidate.Server.TrimEnd('/');
    sealed record Connection(Credentials Login, HttpMessageInvoker Pool);
    volatile Connection? current;
    bool disposed;

    HttpMessageInvoker Pool(X509Certificate2? cert)
    {
        var cluster = config.Cluster;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.GZip
        };
        var pool = new HttpMessageInvoker(handler);
        resources.Add(pool);
        if (cluster.S("proxy-url") is { Length: > 0 } proxy)
        {
            var uri = new Uri(proxy);
            var webProxy = new WebProxy(uri);
            if (uri.UserInfo != "")
            {
                var parts = uri.UserInfo.Split(':', 2);
                webProxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts.ElementAtOrDefault(1) ?? ""));
            }
            handler.Proxy = webProxy;
        }
        var tls = handler.SslOptions;
        if (cert != null) tls.ClientCertificates = new X509CertificateCollection { cert };
        if (cluster.Yes("insecure-skip-tls-verify")) tls.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        else if (auth.Authority != "")
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.ImportFromPem(auth.Authority);
            foreach (var root in policy.CustomTrustStore) resources.Add(root);
            if (policy.CustomTrustStore.Count == 0) throw new InvalidDataException("No CA certificates");
            policy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
            tls.CertificateChainPolicy = policy;
        }
        return pool;
    }

    // Only the request which still sees the rejected generation performs the refresh.
    async Task<Connection> GetAsync(CancellationToken ct, Connection? rejected = null)
    {
        await refresh.WaitAsync(ct);
        try
        {
            if (current is { } cached && !ReferenceEquals(cached, rejected) && cached.Login.Expiry > DateTimeOffset.UtcNow) return cached;
            var login = await auth.LoadAsync(ct);
            lock (resources)
            {
                if (disposed) { login.Certificate?.Dispose(); throw new ObjectDisposedException(nameof(KubeTransport)); }
                if (login.Certificate != null) resources.Add(login.Certificate);
                var pool = current != null && login.Certificate == null && current.Login.Certificate == null
                    ? current.Pool : Pool(login.Certificate);
                return current = new(login, pool);
            }
        }
        finally { refresh.Release(); }
    }

    internal async Task InitializeAsync(CancellationToken ct) => await GetAsync(ct);
    internal async Task RefreshAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.RequestMessage?.Options.TryGetValue(Generation, out var rejected) == true)
            await GetAsync(ct, rejected);
    }

    static readonly HttpRequestOptionsKey<Connection> Generation = new("Forehold.CredentialGeneration");

    string Host => config.Cluster.S("tls-server-name");

    internal async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct, HttpMethod? method = null,
        JsonNode? body = null, string media = "application/json", string accept = "application/json")
    {
        var connection = await GetAsync(ct);
        for (int i = 0; ; i++)
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, server + path);
            request.Options.Set(Generation, connection);
            if (Host != "") request.Headers.Host = Host;
            if (connection.Login.Token != "") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Login.Token);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, media);
            var response = await connection.Pool.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                response.RequestMessage = request;
                return response;
            }
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && i == 0)
                {
                    connection = await GetAsync(ct, connection);
                    continue;
                }
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                throw KubeError.Http((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct),
                    (uint)Math.Clamp(Math.Ceiling(delay?.TotalSeconds ?? 0), 0, int.MaxValue));
            }
        }
    }

    internal async Task<JsonNode> JsonAsync(string path, CancellationToken ct, HttpMethod? method = null,
        JsonNode? body = null, string media = "application/json", string accept = "application/json")
    {
        using var response = await SendAsync(path, ct, method, body, media, accept);
        if (response.Content.Headers.ContentLength == 0) return new JsonObject();
        return await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
            ?? throw new InvalidDataException("Empty Kubernetes response");
    }

    internal async Task<ClientWebSocket> SocketAsync(string path, string[] protocols, CancellationToken ct)
    {
        var connection = await GetAsync(ct);
        var uri = new UriBuilder(server + path) { Scheme = server.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws" }.Uri;
        for (int i = 0; ; i++)
        {
            var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            try
            {
                if (Host != "") socket.Options.SetRequestHeader("Host", Host);
                if (connection.Login.Token != "") socket.Options.SetRequestHeader("Authorization", "Bearer " + connection.Login.Token);
                bool tunnel = protocols.Contains(PortTunnel.Protocol);
                foreach (var protocol in protocols) socket.Options.AddSubProtocol(protocol == PortTunnel.Protocol ? Alias : protocol);
                using var upgrade = tunnel ? new HttpMessageInvoker(new TunnelUpgrade(connection.Pool)) : null;
                await socket.ConnectAsync(uri, upgrade ?? connection.Pool, ct);
                if (socket.SubProtocol == null) throw new KubeError(State.Unsupported, "No Kubernetes WebSocket protocol negotiated");
                return socket;
            }
            catch (Exception e)
            {
                var code = (int)socket.HttpStatusCode;
                socket.Dispose();
                if (code == 401 && i == 0) { connection = await GetAsync(ct, connection); continue; }
                if (code >= 400) throw KubeError.Http(code, e.Message);
                throw;
            }
        }
    }

    // ClientWebSocket accepts only RFC tokens. Kubernetes uses a slash in its
    // tunnel protocol. Translate just this token at the HTTP upgrade boundary.
    const string Alias = "spdy-portforward";
    sealed class TunnelUpgrade(HttpMessageInvoker inner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string header = "Sec-WebSocket-Protocol";
            var protocols = request.Headers.GetValues(header).Select(p => p.Replace(Alias, PortTunnel.Protocol)).ToArray();
            request.Headers.Remove(header);
            request.Headers.TryAddWithoutValidation(header, protocols);
            var response = await inner.SendAsync(request, ct);
            if (response.Headers.TryGetValues(header, out var values) && values.SequenceEqual([PortTunnel.Protocol]))
            {
                response.Headers.Remove(header);
                response.Headers.TryAddWithoutValidation(header, Alias);
            }
            return response;
        }
    }

    public void Dispose()
    {
        lock (resources)
        {
            disposed = true;
            foreach (var item in resources) item.Dispose();
            resources.Clear();
        }
    }
}
