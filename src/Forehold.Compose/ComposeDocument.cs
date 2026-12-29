using System.Text;
using Forehold.Connections;
using Forehold.Projects;

namespace Forehold.Desktop.Manifests;

public sealed record ComposeReviewLabels
{
    public required string LocalDockerCompose { get; init; }
    public required string File { get; init; }
    public required string Directory { get; init; }
    public required string EnvironmentFile { get; init; }
    public required string Profiles { get; init; }
    public required string NoProfiles { get; init; }
    public required string Socket { get; init; }
    public required string EngineID { get; init; }
    public required string Connection { get; init; }
    public required string ReadOnly { get; init; }
    public required string SaveScope { get; init; }
    public required string TestInput { get; init; }
    public required string ComposeTrustWarning { get; init; }
}

/// <summary>One immutable editor baseline. Keep the document returned by SaveAsync for subsequent edits.</summary>
public sealed class ComposeDocument
{
    public const int MaxBytes = 1024 * 1024;

    public SessionLease Lease { get; }
    public Binding Binding { get; }
    public string FilePath { get; }
    readonly Binding resolved;
    readonly record struct Baseline(string Path, ManifestFile.Version Version, byte[] Bytes);
    readonly Baseline[] siblings;
    public string Text { get; }

    readonly ManifestFile.Version version;
    readonly byte[] original;
    readonly bool bom;
    readonly string newline;
    static readonly UTF8Encoding Utf8 = new(false, true);

    ComposeDocument(SessionLease lease, Binding binding, Binding resolved, string path,
        ManifestFile.Version version, byte[] bytes, Baseline[] siblings)
    {
        Lease = lease;
        Binding = binding;
        FilePath = path;
        this.resolved = resolved;
        this.siblings = siblings;
        this.version = version;
        original = bytes;
        bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var raw = Decode(bytes.AsSpan(bom ? 3 : 0));
        if (raw.StartsWith('\uFEFF')) throw new InvalidDataException("Repeated UTF-8 signature.");
        int first = raw.AsSpan().IndexOfAny('\r', '\n');
        newline = first < 0 || raw[first] == '\n' ? "\n" : raw.AsSpan(first).StartsWith("\r\n") ? "\r\n" : "\r";
        Text = Normalize(raw);
    }

    /// <summary>Plain text for approval. Performs no filesystem, CLI or engine access.</summary>
    public static string Review(SessionLease lease, Binding binding, string selectedFile,
        ComposeReviewLabels labels)
    {
        lease.ThrowIfExpired();
        var (b, path) = Validate(lease, binding, selectedFile);
        var provider = b.Provider switch { "docker" => "Docker", "podman" => "Podman", _ => "nerdctl" };
        var files = string.Join("\n", b.Files.Select(f =>
            $"{labels.File}  \"{f}\"" + (b.Files.Length > 1 && f == path ? " *" : "")));
        return $"""
            {labels.LocalDockerCompose.Replace("Docker", provider)} · {binding.Project}
            {files}
            {labels.Directory}  "{binding.Directory}"
            {labels.EnvironmentFile}  "{string.Join("\" \"", b.EnvironmentFiles)}"
            {labels.Profiles}  {(b.Profiles.IsEmpty ? labels.NoProfiles : string.Join(", ", binding.Profiles))}
            {provider}  "{binding.Docker}"
            {labels.Socket}  "{binding.Socket}"
            {labels.EngineID}  {binding.EngineId}
            {labels.Connection}  {lease.ProfileId} · {lease.Generation}
            {(lease.ReadOnly ? labels.ReadOnly : labels.SaveScope)}
            {labels.TestInput}
            {labels.ComposeTrustWarning}
            """;
    }

    public static Task<ComposeDocument> OpenAsync(SessionLease lease, Binding binding, string selectedFile,
        bool approved, CancellationToken token = default)
    {
        if (!approved) throw new UnauthorizedAccessException();
        lease.ThrowIfExpired();
        var (b, path) = Validate(lease, binding, selectedFile);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            lease.ThrowIfExpired();
            var siblings = b.Files.Where(f => f != path).Select(f =>
            {
                token.ThrowIfCancellationRequested();
                return new Baseline(f, ManifestFile.Load(f, out var other), other);
            }).ToArray();
            var version = ManifestFile.Load(path, out var bytes);
            var document = new ComposeDocument(lease, binding, b, path, version, bytes, siblings);
            token.ThrowIfCancellationRequested();
            lease.ThrowIfExpired();
            return document;
        }, token);
    }

    void CheckBaseline()
    {
        foreach (var sibling in siblings)
            ManifestFile.Check(sibling.Path, sibling.Version, sibling.Bytes);
        ManifestFile.Check(FilePath, version, original);
    }

    public static void ValidateYaml(string text, CancellationToken token = default) =>
        ComposeCheck.Validate(text, token);

    /// <summary>Returns the actual config --quiet exit code. Only zero means the check passed.</summary>
    public async Task<int> TestAsync(string edited, bool approved, CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        if (!approved) throw new UnauthorizedAccessException();
        Lease.ThrowIfExpired();
        var budget = timeout ?? TimeSpan.FromSeconds(30);
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = new CancellationTokenSource(budget);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, Lease.Lifetime, deadline.Token);
        var ct = stop.Token;
        try
        {
            return await Task.Run(async () =>
            {
                var input = Encode(edited);
                CheckBaseline();
                ct.ThrowIfCancellationRequested();
                var result = await resolved.CheckAsync(FilePath, input, ct);
                ct.ThrowIfCancellationRequested();
                CheckBaseline();
                ct.ThrowIfCancellationRequested();
                Lease.ThrowIfExpired();
                return result;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
            !token.IsCancellationRequested && !Lease.Lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("Compose configuration check timed out.");
        }
    }

    public async Task<ComposeDocument> SaveAsync(string edited, CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, Lease.Lifetime);
        var ct = stop.Token;
        return await Task.Run(() =>
        {
            var bytes = Encode(edited);
            ct.ThrowIfCancellationRequested();
            CheckBaseline();
            if (original.AsSpan().SequenceEqual(bytes))
            {
                ct.ThrowIfCancellationRequested();
                Lease.ThrowIfExpired();
                return this;
            }
            var next = ManifestFile.Replace(FilePath, version, original, bytes, Lease, ct);
            return new ComposeDocument(Lease, Binding, resolved, FilePath, next, bytes, siblings);
        }, ct).ConfigureAwait(false);
    }

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (!bytes.Contains((byte)0)) return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException) { }
        throw new InvalidDataException("Expected UTF-8 text without NUL.");
    }

    byte[] Encode(string edited)
    {
        if (edited.Length > MaxBytes || edited.Contains('\0') || edited.StartsWith('\uFEFF'))
            throw new InvalidDataException("Invalid or oversized document.");
        string text = Normalize(edited);
        if (text == Text) return original;
        // Text is the complete draft, including its final terminator. Preserve it
        // exactly so explicitly adding or deleting the last newline is editable.
        text = RestoreLineEndings(text);
        try
        {
            int count = Utf8.GetByteCount(text) + (bom ? 3 : 0);
            if (count <= MaxBytes)
            {
                var bytes = new byte[count];
                if (bom) Encoding.UTF8.Preamble.CopyTo(bytes);
                Utf8.GetBytes(text, bytes.AsSpan(bom ? 3 : 0));
                return bytes;
            }
        }
        catch (EncoderFallbackException) { }
        throw new InvalidDataException("Invalid or oversized UTF-8 document.");
    }

    // Unicode line/paragraph separators can be literal content in YAML.
    static string Normalize(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');

    string RestoreLineEndings(string text)
    {
        if (!original.AsSpan().Contains((byte)'\r')) return text;
        // Keep mixed terminators by ordinal. Additional lines use the first observed style.
        var result = new StringBuilder(text.Length);
        ReadOnlySpan<byte> previous = original;
        ReadOnlySpan<char> remaining = text;
        while (remaining.IndexOf('\n') is int index and >= 0)
        {
            result.Append(remaining[..index]);
            remaining = remaining[(index + 1)..];
            int next = previous.IndexOfAny((byte)'\r', (byte)'\n');
            if (next < 0)
            {
                result.Append(newline);
                previous = [];
                continue;
            }
            previous = previous[next..];
            int length = previous.StartsWith("\r\n"u8) ? 2 : 1;
            if (length == 2) result.Append("\r\n");
            else result.Append((char)previous[0]);
            previous = previous[length..];
        }
        return result.Append(remaining).ToString();
    }

    static (Binding, string) Validate(SessionLease lease, Binding binding, string selected)
    {
        static string Ssh(string host, string? user, int? port)
        {
            if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
            return "ssh://" + (user == null ? "" : user + "@") + host +
                (port == null ? "" : FormattableString.Invariant($":{port}"));
        }

        var b = binding.Resolve();
        var (target, localPath) = lease.Profile.Target is DiscoveredTarget d
            ? d.Resolve() : (lease.Profile.Target, lease.Profile.LocalPath);
        var provider = target switch
        {
            SocketTarget s when localPath == lease.Endpoint => s.Kind,
            PipeTarget p when lease.Endpoint == "npipe:////./pipe/" + p.Name => p.Kind,
            PodmanSshTarget s when lease.Endpoint == Ssh(s.Host, s.UserOverride, s.Port) + s.RemoteSocket => SocketKind.Podman,
            DockerSshTarget s when lease.Endpoint == Ssh(s.Host, s.UserOverride, s.Port) => SocketKind.Docker,
            TlsTarget t when t.Origin == lease.Endpoint && t.CaFile == b.TlsCaFile &&
                t.CertificateFile == b.TlsCertFile && t.KeyFile == b.TlsKeyFile => t.Kind ?? SocketKind.Docker,
            _ => (SocketKind?)null
        };
        var expected = b.Provider switch
        {
            "docker" => SocketKind.Docker,
            "podman" => SocketKind.Podman,
            _ => SocketKind.Containerd
        };
        if (provider != expected || b.Socket != lease.Endpoint ||
            lease.Identity != expected.ToString() && !b.MatchesIdentity(lease.Identity))
            throw new UnauthorizedAccessException("Select the verified Compose engine.");
        var path = b.ResolvePath(selected);
        if (!b.Files.Contains(path)) throw new ArgumentException("Select a bound Compose file.");
        return (b, path);
    }
}
