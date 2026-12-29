using Forehold.Connections;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization.Metadata;

namespace Forehold.Runtime;

public enum EngineKind { Docker, Podman }

public sealed partial class RuntimeClient : IDisposable
{
    private readonly HttpClient http;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken session;
    private CancellationTokenRegistration operationLease;
    private readonly string? unixPath;
    private bool compatibilityEndpoint;
    private string prefix = "";
    public EngineKind Kind { get; }
    public Version ApiVersion { get; private set; } = null!;
    private bool Native => Kind == EngineKind.Podman;

    private RuntimeClient(EngineKind kind, HttpMessageHandler handler, Uri address, CancellationToken token, string? unixPath,
        ReviewedRoute? route, SessionLease? boundLease)
    {
        this.route = route;
        this.boundLease = boundLease;
        this.unixPath = unixPath;
        Kind = kind;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        session = lifetime.Token;
        http = new(handler) { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };
    }

    public static Task<RuntimeClient> OpenAsync(string socketPath, EngineKind kind, CancellationToken session)
    {
        if (!Path.IsPathFullyQualified(socketPath)) throw new ArgumentException(nameof(socketPath));
        return OpenUnix(socketPath, kind, session, null);
    }

    private static Task<RuntimeClient> OpenUnix(string socketPath, EngineKind kind, CancellationToken session, string? pin)
    {
        return OpenCoreAsync(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = pin == null ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
            PlaintextStreamFilter = pin == null ? null : Once,
            ConnectCallback = (_, token) => ConnectUnix(socketPath, pin, session, token)
        }, new Uri("http://localhost/"), kind, session, socketPath);
    }

    private static async ValueTask<Stream> ConnectUnix(string path, string? pin, CancellationToken lifetime,
        CancellationToken token)
    {
        lifetime.ThrowIfCancellationRequested();
        // Darwin has no /proc/self/fd dial. Check the resolved socket on both
        // sides of connect, before handing HTTP a stream. A swap and restore
        // entirely between the checks cannot be excluded on this platform.
        using var file = pin != null && OperatingSystem.IsLinux() ? PinSocket(path, pin) : null;
        if (OperatingSystem.IsMacOS())
        {
            var before = SocketFingerprint(path);
            if (pin != null && pin != before) throw new UnauthorizedAccessException();
            pin = before;
        }
        else if (pin != null && file == null) throw new PlatformNotSupportedException();

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            var address = file == null ? path : DescriptorPath(file);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), token);
            if (OperatingSystem.IsMacOS() && SocketFingerprint(path) != pin)
                throw new UnauthorizedAccessException();
            lifetime.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    public static Task<RuntimeClient> OpenAsync(HttpMessageHandler handler, Uri baseAddress,
        EngineKind kind, CancellationToken session) => OpenCoreAsync(handler, baseAddress, kind, session, null);

    private static async Task<RuntimeClient> OpenCoreAsync(HttpMessageHandler handler, Uri baseAddress,
        EngineKind kind, CancellationToken session, string? unixPath,
        ReviewedRoute? route = null, SessionLease? boundLease = null)
    {
        if (!Enum.IsDefined(kind) || !baseAddress.IsAbsoluteUri || baseAddress.Scheme is not ("http" or "https")
            || baseAddress.UserInfo.Length + baseAddress.Query.Length + baseAddress.Fragment.Length != 0
            || !baseAddress.AbsolutePath.EndsWith('/')) throw new ArgumentException("Invalid engine or base URI");
        if (handler is HttpClientHandler standard) standard.AllowAutoRedirect = false;
        if (handler is SocketsHttpHandler sockets) sockets.AllowAutoRedirect = false;
        var client = new RuntimeClient(kind, handler, baseAddress, session, unixPath, route, boundLease);
        try
        {
            await client.Handshake();
            session.ThrowIfCancellationRequested();
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private async Task Handshake()
    {
        if (Native)
        {
            prefix = "v5.0.0/libpod/";
            var info = await Read("info", Wire.Default.JsonElement, session);
            var version = info.GetProperty("version");
            if (!Version.TryParse(version.GetProperty("APIVersion").GetString(), out var api) || api.Major != 5)
                throw new NotSupportedException("Expected Libpod API 5");
            ApiVersion = new(5, 0, 0);
            return;
        }
        using var timeout = Deadline(session);
        using var head = await http.SendAsync(new(HttpMethod.Head, "_ping"), timeout.Token);
        compatibilityEndpoint = head.Headers.Contains("Libpod-API-Version");
        if (head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
        {
            using var ping = await http.GetAsync("_ping", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            compatibilityEndpoint |= ping.Headers.Contains("Libpod-API-Version");
            ping.EnsureSuccessStatusCode();
        }
        else head.EnsureSuccessStatusCode();
        var server = await Read("version", Wire.Default.SystemVersion, session);
        if (!Version.TryParse(server.ApiVersion, out var max) || max.Build >= 0 || max < new Version(1, 41))
            throw new NotSupportedException("Expected Docker API >= 1.41");
        ApiVersion = max > new Version(1, 47) ? new(1, 47) : max;
        if (server.MinAPIVersion is { Length: > 0 } min &&
            (!Version.TryParse(min, out var floor) || floor > ApiVersion))
            throw new NotSupportedException("No common Docker API");
        prefix = $"v{ApiVersion}/";
    }

    private CancellationTokenSource Deadline(CancellationToken token)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(session, token);
        source.CancelAfter(TimeSpan.FromSeconds(30));
        return source;
    }

    private async Task<T> Read<T>(string path, JsonTypeInfo<T> type, CancellationToken token)
    {
        using var timeout = Deadline(token);
        using var response = await http.GetAsync(prefix + path, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var result = await BoundedJson.ReadAsync(response.Content, type, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        return result ?? throw new InvalidDataException("Null engine response");
    }

    public void Dispose()
    {
        operationLease.Dispose();
        if (session.IsCancellationRequested == false) lifetime.Cancel();
        http.Dispose();
        lifetime.Dispose();
    }
}
