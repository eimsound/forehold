using System.Collections.Immutable;

namespace Forehold.Projects;

public sealed record Binding(string Docker, string Socket, string EngineId, string Directory,
    string Project, ImmutableArray<string> Files, string EnvironmentFile = "", ImmutableArray<string> Profiles = default)
{
    /// <summary>Optional approval digest of the first file, in its original encoding.</summary>
    public string? ConfigSha256 { get; init; }

    /// <summary>When supplied, replaces the legacy single EnvironmentFile in CLI order.</summary>
    public ImmutableArray<string> EnvironmentFiles { get; init; }
    public string Namespace { get; init; } = "default";

    public string TlsCaFile { get; init; } = "";
    public string TlsCertFile { get; init; } = "";
    public string TlsKeyFile { get; init; } = "";

    public string Provider => Path.GetFileNameWithoutExtension(Docker).ToLowerInvariant();

    public bool MatchesIdentity(string identity) =>
        identity == Provider + "/" + Uri.EscapeDataString(EngineId) ||
        Provider == "podman" && identity == "podman/" + EngineId ||
        Provider == "nerdctl" && (identity == EngineId || identity == "containerd/" + Uri.EscapeDataString(EngineId));

    internal static string Endpoint(string socket, bool tls = false)
    {
        if (string.IsNullOrWhiteSpace(socket) || socket.Any(char.IsControl))
            throw new ArgumentException("Expected an explicit engine endpoint.");
        if (!tls)
        {
            if (socket.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
                return "npipe://" + socket.Replace('\\', '/');
            if (Path.IsPathFullyQualified(socket)) return "unix://" + socket;
            if ((socket.StartsWith("unix:///", StringComparison.Ordinal) ||
                 socket.StartsWith("npipe:////./pipe/", StringComparison.Ordinal)) &&
                Uri.TryCreate(socket, UriKind.Absolute, out _)) return socket;
        }

        // Check raw segments too. Uri normalizes dot segments and the CLI may unescape options.
        if (!Uri.TryCreate(socket, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme is not ("ssh" or "tcp" or "https") || uri.Host.Length == 0 || uri.Port == 0 ||
            socket.Any(char.IsWhiteSpace) || socket.IndexOfAny(['?', '#', '%']) >= 0 ||
            uri.Host.StartsWith('-') || uri.UserInfo.StartsWith('-') ||
            socket.Split('/').Any(part => part.StartsWith('-') || part is "." or "..") ||
            uri.Scheme != "ssh" && (socket.Contains('@') || uri.AbsolutePath is not ("" or "/")))
            throw new ArgumentException("Expected an explicit engine endpoint.");
        if (tls != (uri.Scheme == "https"))
            throw new ArgumentException("HTTPS requires explicit TLS CA, certificate and key files.");
        return tls ? $"tcp://{uri.Host}:{uri.Port}" : socket;
    }

    internal string[] Host
    {
        get
        {
            if (TlsCaFile != "" || TlsCertFile != "" || TlsKeyFile != "")
            {
                if (!Canonical(TlsCaFile) || !Canonical(TlsCertFile) || !Canonical(TlsKeyFile))
                    throw new ArgumentException("Expected absolute TLS CA, certificate and key paths.");
                var endpoint = Endpoint(Socket, tls: true);
                if (Provider != "docker")
                    throw new PlatformNotSupportedException("Compose over mutual TLS requires the Docker CLI.");
                return ["--host", endpoint, "--tlsverify", "--tlscacert", TlsCaFile,
                    "--tlscert", TlsCertFile, "--tlskey", TlsKeyFile];
            }
            return Provider switch
            {
                "docker" => ["--host", Endpoint(Socket)],
                "podman" => ["--url", Endpoint(Socket)],
                "nerdctl" when ValidName(Namespace) => ["--address", Endpoint(Socket), "--namespace", Namespace],
                _ => throw new ArgumentException("Expected Docker, Podman or nerdctl with a namespace.")
            };
        }
    }

    static bool ValidName(string? name) => !string.IsNullOrEmpty(name) && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    static bool Canonical(string path) => Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path &&
        !path.Any(char.IsControl);

    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
            throw new ArgumentException("Expected a file path.");
        if (Canonical(path)) return path;
        var full = Path.GetFullPath(path, Directory);
        var relative = Path.GetRelativePath(Directory, full);
        if (Path.IsPathRooted(path) || relative is "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Relative paths must stay inside the project.");
        return full;
    }

    /// <summary>Validate the selection and resolve ordered paths without accessing the host.</summary>
    public Binding Resolve(bool replicasOnly = false)
    {
        _ = Host;
        if (!Canonical(Docker) || Path.GetExtension(Docker).ToLowerInvariant() is not ("" or ".exe") ||
            !ValidName(Project) || Project.Contains('.') || Project.Any(char.IsAsciiLetterUpper) ||
            string.IsNullOrWhiteSpace(EngineId) || EngineId.Any(char.IsControl))
            throw new ArgumentException("Invalid Compose target.");
        if (replicasOnly && Files.IsDefaultOrEmpty)
        {
            if (ConfigSha256 != null) throw new ArgumentException("A file pin requires a bound file.");
            return this with { Files = [], Profiles = [], EnvironmentFiles = [] };
        }
        if (!Canonical(Directory) || Files.IsDefaultOrEmpty ||
            !Profiles.IsDefault && Profiles.Any(p => p != "*" && !ValidName(p)))
            throw new ArgumentException("Invalid Compose project.");
        var files = Files.Select(ResolvePath).ToImmutableArray();
        ImmutableArray<string> env = EnvironmentFiles.IsDefault
            ? string.IsNullOrEmpty(EnvironmentFile) ? [] : [ResolvePath(EnvironmentFile)]
            : [.. EnvironmentFiles.Select(ResolvePath)];
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (files.Distinct(paths).Count() != files.Length || files.Intersect(env, paths).Any() ||
            files.Concat(env).Any(f => paths.Equals(f, Docker) || paths.Equals(f, Directory)))
            throw new ArgumentException("Expected distinct project files.");
        return this with { Files = files, EnvironmentFiles = env, Profiles = Profiles.IsDefault ? [] : [.. Profiles.ToArray()] };
    }

    internal string[] Compose(string[] command, string? stdin = null, bool progress = false) =>
        [.. Host, "compose", .. progress && Provider == "docker" ? new[] { "--ansi", "never", "--progress", "plain" } : [],
         "--project-name", Project, "--project-directory", Directory,
         .. EnvironmentFiles.SelectMany(path => new[] { "--env-file", path }),
         .. Files.SelectMany(path => new[] { "--file", path == stdin ? "-" : path }),
         .. Profiles.SelectMany(profile => new[] { "--profile", profile }), .. command];

    public async Task<int> CheckAsync(string selectedFile, byte[] input, CancellationToken token = default)
    {
        var b = Resolve();
        var path = b.ResolvePath(selectedFile);
        if (!b.Files.Contains(path)) throw new ArgumentException("Select a bound Compose file.");
        foreach (var file in b.InputPaths())
        {
            token.ThrowIfCancellationRequested();
            using var stream = RegularFile.ReadChecked(file);
        }
        var result = await Local.RunWithInput(b.Docker, b.Directory, b.Compose(["config", "--quiet"], path), input, token);
        return result.ExitCode;
    }

    internal IEnumerable<string> InputPaths(bool replicasOnly = false)
    {
        yield return Docker;
        if (TlsCaFile != "")
        {
            yield return TlsCaFile;
            yield return TlsCertFile;
            yield return TlsKeyFile;
        }
        // Replicas may outlive their project files. Transport inputs are always required.
        foreach (var file in Files)
            if (!replicasOnly || ConfigSha256 != null && file == Files[0] || File.Exists(file)) yield return file;
        foreach (var file in EnvironmentFiles)
            if (!replicasOnly || File.Exists(file)) yield return file;
        if (EnvironmentFiles.IsEmpty && !Files.IsEmpty)
        {
            var implicitEnv = Path.Combine(Directory, ".env");
            if (Path.Exists(implicitEnv) || new FileInfo(implicitEnv).LinkTarget != null) yield return implicitEnv;
        }
    }
}
