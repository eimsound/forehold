using System.Text.Json;
using Forehold.Application;
using Forehold.Connections;
#if !FOREHOLD_WEB
using Forehold.Transports;
#endif

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Validate both the stored URI and the effective destination (including decoded socket paths).
    static bool SafeReference(Profile p)
    {
        if (!SafeText(p.Label ?? "") || !SafeText(Destination(p))) return false;
        var target = p.Target;
        if (target is DiscoveredTarget d)
        {
            if (!SafeText(d.Name) || !SafeText(d.TlsDirectory ?? "")) return false;
            var resolved = d.Resolve();
            if (!SafeText(resolved.LocalPath)) return false;
            target = resolved.Target;
        }
        return target switch
        {
            TlsTarget tls => SafeText(tls.CaFile) && SafeText(tls.CertificateFile) && SafeText(tls.KeyFile),
            PodmanSshTarget ssh => SafeText(ssh.IdentityFile ?? ""),
            _ => true
        };
    }

#if !FOREHOLD_WEB
    internal static DiscoveredTarget[] Metadata(string path, SocketKind kind)
    {
        if (!Path.IsPathFullyQualified(path) || path is ['/' or '\\', '/' or '\\', ..] || !SafeText(path))
            throw new ArgumentException();
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 2_097_152) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        var start = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        using var json = JsonDocument.Parse(bytes.AsMemory(start), new() { MaxDepth = 24, AllowDuplicateProperties = false });
        var candidates = kind switch
        {
            SocketKind.Docker => Discovery.DockerContexts(json.RootElement),
            SocketKind.Podman => Discovery.PodmanConnections(json.RootElement),
            _ => throw new ArgumentException()
        };
        var entries = candidates.Take(DesktopFiles.MaxProfiles + 1).Select(EngineReview.Reference).ToArray();
        if (entries.Length is 0 or > DesktopFiles.MaxProfiles ||
            entries.Any(d => !SafeReference(Profile.ForTarget(d)))) throw new InvalidDataException();
        return entries.Distinct().ToArray();
    }

#endif
    sealed partial class MetadataPicker(Shell shell, SocketKind initial) : Component
    {
        [State] private partial SocketKind Kind { get; set; } = initial;
        [State] private partial string PathText { get; set; } = "";
        [State] private partial DiscoveredTarget[] Entries { get; set; } = [];
        [State] private partial bool Busy { get; set; }
        [State] private partial string Problem { get; set; } = "";

        void Reset(string path, SocketKind kind)
        {
            Entries = [];
            Problem = "";
            PathText = path;
            Kind = kind;
        }

#if !FOREHOLD_WEB
        async Task Pick()
        {
            try
            {
                var file = await FilePicker.PickFile();
                if (!IsMounted || file == null) return;
                if (file.LocalPath is not { } path) { Problem = Words.SelectLocalFile; return; }
                Reset(path, Kind);
            }
            catch { if (IsMounted) Problem = Words.PickerFailed; }
        }

#endif
        async Task PreviewFile()
        {
            if (Busy || !IsMounted) return;
            var (path, kind) = (PathText, Kind);
            Reset(path, kind);
            Busy = true;
            try
            {
#if FOREHOLD_WEB
                var request = new System.Text.Json.Nodes.JsonObject();
                if (path.Length != 0)
                {
                    request["path"] = path;
                    request["kind"] = kind.ToString().ToLowerInvariant();
                }
                var result = await DesktopFiles.DiscoverAsync(request, WebApi.PageLifetime);
                var rows = new DesktopFiles(result).Load().Select(p => p.Target).OfType<DiscoveredTarget>().ToArray();
#else
                var rows = await Task.Run(() => Metadata(path, kind));
#endif
                if (IsMounted && PathText == path && Kind == kind) Entries = rows;
            }
            catch
            {
                if (IsMounted) Problem = ConnectionText("Cannot preview. Check the JSON format, local path and endpoints.",
                    "无法预览。请检查 JSON 格式、本机路径和端点。");
            }
            finally { if (IsMounted) Busy = false; }
        }

        protected override Node Build()
        {
            var known = shell.Environments.Select(p => p.Target).OfType<DiscoveredTarget>()
                .Select(d => (d.Source, d.Name, d.Endpoint)).ToHashSet();
            Node RowFor(DiscoveredTarget d) =>
                Row(Column(Title(d.Name), Caption(d.Endpoint)).Grow().Gap(4),
                    Caption(ProviderName(d.Provider)), Show(() => known.Contains((d.Source, d.Name, d.Endpoint)), () => Pill(Words.Added)),
                    Glyph(I.ChevronRight20Regular)).Gap(8).AlignItems(Align.Center);
            return Column(Title(ConnectionText("Import engine metadata", "导入引擎元数据")),
                RadioRow(LocalText("File format", "文件格式"), group => [group.RadioButton("Docker context", () => Kind == SocketKind.Docker, () => Reset("", SocketKind.Docker)),
                    group.RadioButton("Podman", () => Kind == SocketKind.Podman, () => Reset("", SocketKind.Podman))
                        .TestId("metadata-podman")]),
                Text(() => Kind == SocketKind.Docker ? "meta.json · docker context inspect (JSON)" :
                    "podman-connections.json · podman system connection list (JSON)").Wrap(),
#if FOREHOLD_WEB
                Text(ConnectionText("Leave blank to discover server sockets or enter a JSON path on the server.",
                    "留空发现服务器上的套接字，或输入服务器上的 JSON 路径。")).Wrap().Color(Muted),
#else
                Text(ConnectionText("Preview reads only this trusted local JSON file (2 MiB max). Keep credentials out. Select one entry to review.",
                    "预览仅读取指定的可信本机 JSON 文件（最多 2 MiB）。请勿提供凭据。选择一项核对。")).Wrap().Color(Muted),
#endif
                Row(TextField(() => PathText, v => Reset(v, Kind)).MaxLength(1024).Placeholder(Words.EnterAbsolutePath)
                        .Grow().TestId("metadata-path"),
#if !FOREHOLD_WEB
                    Show(() => FilePicker.IsSupported, () => Button(Words.ChooseFile, Pick)),
#endif
                    Button(Words.Preview, PreviewFile).TestId("metadata-preview")).Gap(6),
                Show(() => Problem != "", () => Text(() => Problem).Wrap().Color(ThemeColors.Critical)),
                HRule(), ListView(() => Entries, d => d, RowFor)
                    .ItemHeight(56).Selects(SelectionMode.None).TypeAheadText(d => d.Name)
                    .ItemContainer((d, row) => row.ToolTip(d.Endpoint).TestId("metadata-entry"))
                    .OnItemInvoked(d => shell.SelectSource(new(EntryMode.Snapshot, d.Provider, SourceKind(d.Source), d))).Grow())
                .Padding(20).Gap(12).Enabled(() => !Busy);
        }
    }
}
