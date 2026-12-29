using System.Text;
using Forehold.Application;
using Forehold.Connections;
using Forehold.Desktop.Manifests;
using Binding = Forehold.Projects.Binding;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    ComposeAccess? ComposeSupport => Engine == null ? null : new(Import: true, ShowReference: true);

    IComposeHost NodeCompose(SessionLease lease) => new LocalComposeHost(this, lease, null);

    internal Func<Shell, EngineSession, IComposeHost> ComposeFactory { get; set; } =
        static (shell, engine) => new LocalComposeHost(shell, engine.Lease, engine);

    internal static ComposeReviewLabels ReviewLabels(Messages.Snapshot words) => new()
    {
        LocalDockerCompose = words.LocalDockerCompose,
        File = words.File,
        Directory = words.Directory,
        EnvironmentFile = words.EnvironmentFile,
        Profiles = words.Profiles,
        NoProfiles = words.NoProfiles,
        Socket = words.Socket,
        EngineID = words.EngineID,
        Connection = words.Connection,
        ReadOnly = words.ReadOnly,
        SaveScope = words.SaveScope,
        TestInput = words.TestInput,
        ComposeTrustWarning = words.ComposeTrustWarning,
    };

    sealed partial class LocalComposeHost : IComposeHost, IComposeFiles, IComposeDeployment
    {
        readonly Shell shell;
        readonly SessionLease parent;
        readonly EngineSession? engine;
        Projects.Projects? node;
        string selectedFile = "";
        readonly Session files = new();
        readonly CancellationTokenRegistration expiration;
        string identity = "", fingerprint = "";
        Binding binding = null!;
        SessionLease lease = null!;
        ComposeDocument document = null!;

        public LocalComposeHost(Shell shell, SessionLease parent, EngineSession? engine)
        {
            this.shell = shell;
            this.parent = parent;
            this.engine = engine;
            expiration = parent.Lifetime.Register(files.Dispose);
        }

        string Pin() => engine?.OperationFingerprint() ?? RuntimeClient.SocketFingerprint(parent.Endpoint);

        public bool Current => lease == null || files.Current == lease;
        public CancellationToken WriterLifetime => parent.Lifetime;

        public void Dispose()
        {
            expiration.Dispose();
            files.Dispose();
            ReleaseWriter();
        }

        public void Reset()
        {
            if (files.Current is { } prior) files.Invalidate(prior);
            lease = null!;
        }

        public async Task<string?> PickAsync(string title, bool folder, bool yaml, CancellationToken token)
        {
            if (folder ? !FilePicker.CanPickFolder : !FilePicker.IsSupported) throw new NotSupportedException();
            StorageItem? item = folder
                ? await FilePicker.PickFolder(new() { Title = title }, token)
                : await FilePicker.PickFile(new() { Title = title, Types = yaml ? [new("YAML", "yaml", "yml")] : [] }, token);
            if (item == null) return null;
            if (yaml && item is FileItem { CanWrite: false }) throw new UnauthorizedAccessException();
            return item.LocalPath ?? throw new NotSupportedException();
        }

        public async Task<ComposeReview> VerifyAsync(string project, ComposePaths? paths, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(paths);
            var pin = await Task.Run(Pin, token);
            identity = engine == null ? "containerd/" + Uri.EscapeDataString(pin) : await engine.EngineIdentityAsync(token);
            if (Pin() != pin) throw new UnauthorizedAccessException();
            fingerprint = pin;
            var id = identity[(identity.IndexOf('/') + 1)..];
            var tls = EngineTarget(parent.Profile) as TlsTarget;
            binding = new Binding(paths.Docker, parent.Endpoint, engine?.Kind == EngineKind.Podman ? id : Uri.UnescapeDataString(id),
                paths.Directory, project, [.. ComposePaths.Split(paths.Yaml)], Profiles: [.. ComposePaths.Split(paths.Profiles)])
            {
                EnvironmentFiles = [.. ComposePaths.Split(paths.Environment)],
                Namespace = shell.LiveProfile(parent).PreferredNamespace ?? "default",
                TlsCaFile = tls?.CaFile ?? "", TlsCertFile = tls?.CertificateFile ?? "", TlsKeyFile = tls?.KeyFile ?? ""
            }.Resolve();
            selectedFile = paths.Selected == null ? binding.Files[0] : binding.ResolvePath(paths.Selected);
            lease = files.Activate(parent.Profile, binding.Socket, identity, fingerprint, readOnly: false);
            if (engine == null) node = new(parent.Generation, parent.Lifetime, writable: true, socketCurrent: () => Pin() == pin);
            var review = ComposeDocument.Review(lease, binding, selectedFile, ReviewLabels(Words));
            var available = File.Exists(binding.Docker);
            return new ComposeReview(review, $"{Words.Fingerprint}  {fingerprint}\n{review}",
                new(true, available, available ? [.. Enum.GetValues<Projects.Operation>()] : []));
        }

        Task CheckPin(CancellationToken token) => Task.Run(() =>
        {
            lease.ThrowIfExpired();
            if (Pin() != fingerprint) throw new UnauthorizedAccessException();
        }, token);

        public async Task<ComposeBaseline> OpenAsync(CancellationToken token)
        {
            await CheckPin(token);
            document = await ComposeDocument.OpenAsync(lease, binding, selectedFile, approved: true, token);
            return new(document.FilePath, document.Text);
        }

        public async Task<ComposeBaseline> SaveAsync(string text, CancellationToken token)
        {
            await CheckPin(token);
            document = await document.SaveAsync(text, token);
            return new(document.FilePath, document.Text);
        }

        public async Task<int> TestAsync(string text, CancellationToken token)
        {
            await CheckPin(token);
            return await document.TestAsync(text, approved: true, token);
        }

        public async Task<bool> ExportAsync(string name, string text, Func<bool> current, CancellationToken token)
        {
            if (!FilePicker.CanPickFolder) throw new NotSupportedException();
            var folder = await FilePicker.PickFolder(new() { Title = Words.ChooseExportFolder(name) }, token);
            if (folder == null || !current()) return false;
            var path = folder.LocalPath ?? throw new NotSupportedException();
            if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path) throw new ArgumentException();
            // FilePicker.Save can overwrite the original behind the baseline check. Only create new copies.
            await Task.Run(() =>
            {
                if (!OperatingSystem.IsLinux()) throw new NotSupportedException();
                var bytes = new UTF8Encoding(false, true).GetBytes(text);
                using var directory = ManifestFile.Directory(path);
                token.ThrowIfCancellationRequested();
                using var output = new FileStream($"/proc/self/fd/{directory.Fd()}/{name}", new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
                output.Write(bytes);
                output.Flush(true);
                GC.KeepAlive(directory);
            }, token);
            return true;
        }

        public ComposeFailure Describe(Exception error, bool actions) => new(error switch
        {
            ManifestCommitException => Words.ReplacementUnverified,
            ManifestConflictException => Words.FileChanged,
            UnauthorizedAccessException => Words.AccessUnverified,
            InvalidDataException => Words.InvalidFile,
            ArgumentException => Words.InvalidBinding,
            OperationCanceledException => Words.OperationCanceled,
            TimeoutException => Words.ProgramTimeout,
            NotSupportedException => Words.EditorUnsupported,
            IOException => Words.FileOperationFailed,
            _ => Words.CheckSelection
        }, error is ManifestCommitException or ManifestConflictException);
    }
}
