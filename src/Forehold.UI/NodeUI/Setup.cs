using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // CliAsync requires a legacy path for Apple. Never infer its purpose from a filename or label.
    const string ApplePurpose = "forehold:apple-container:v1";
    internal static bool IsNative(Profile p) => p.Target is SocketTarget { Kind: SocketKind.Node or SocketKind.Containerd }
        || p is { Target: null, Context: ApplePurpose } && Path.GetFileName(p.LocalPath) == "container";

    static string LocalText(string english, string chinese) => UiText.Chinese ? chinese : english;
    static string ToolPath => LocalText("Absolute executable path", "可执行文件绝对路径");

#if !FOREHOLD_WEB
    internal enum Access { Cri, Containerd, Nerdctl, Apple }
#endif
    static string DriverName(Access driver) => driver switch
    {
        Access.Cri => "CRI v1 · CRI-O / containerd",
        Access.Containerd => "containerd",
        Access.Nerdctl => "nerdctl",
        _ => "Apple container"
    };

    static Access Driver(Profile p) => p.Target switch
    {
        SocketTarget { Kind: SocketKind.Node } => Access.Cri,
        SocketTarget { Kind: SocketKind.Containerd } => Access.Containerd,
        null when IsNative(p) => Access.Apple,
        _ => throw new ArgumentException()
    };

    static bool LocalReference(string path) => path.Length is > 1 and <= 1024 && path.StartsWith('/') &&
        !path.EndsWith('/') && !path.Contains(':') && !path.Contains('\\') && SafeText(path) &&
        path == path.Trim() && Path.GetFullPath(path) == path;

    static bool ScopeValid(string value) => value.Length is > 0 and <= 255 && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    internal static Profile NativeProfile(Profile? previous, Access driver, string label, string path, string scope, bool prod)
    {
        if (previous != null && Driver(previous) != driver || !LocalReference(path) || !SafeText(label) ||
            label.Trim().Length is 0 or > 80 || driver == Access.Apple && Path.GetFileName(path) != "container" ||
            driver == Access.Containerd && scope != "" && !ScopeValid(scope)) throw new ArgumentException();
        ProfileTarget? target = driver switch
        {
            Access.Cri => new SocketTarget(SocketKind.Node),
            Access.Containerd => new SocketTarget(SocketKind.Containerd),
            Access.Apple => null,
            _ => throw new ArgumentException()
        };
        return new(previous?.Id ?? Guid.NewGuid(), path, driver == Access.Apple ? ApplePurpose : null, target,
            label.Trim(), prod, driver == Access.Containerd ? scope == "" ? null : scope : previous?.PreferredNamespace);
    }

    internal void EditNative(Profile p, bool remove)
    {
        if (IsNative(p) && Environments.Contains(p)) OpenNativeEditor(p, remove);
    }

    void OpenNativeEditor(Profile? p, bool remove, Access initial = Access.Cri)
    {
        if (!IsActiveWorkspace || Saving || !Ready) return;
        editing = p;
        var kind = p == null ? initial : Driver(p);
        var mark = kind switch
        {
            Access.Cri => ConnectionMarks.Cri,
            Access.Containerd => ConnectionMarks.Containerd,
            _ => ConnectionMarks.Apple
        };
        ShowConnection(new(ConnectionStep.Native, DriverName(kind),
            () => new NativeEditor(this, p, remove, kind), 530, kind == Access.Containerd ? 516 : 450, mark));
    }

    async Task SaveNative(Profile? old, Profile? next)
    {
        var all = (await files.ChangeAsync(old, next)).Where(Supported).ToArray();
        await PublishProfiles(all, old, next);
    }

    sealed partial class NativeEditor(Shell shell, Profile? previous, bool remove, Access initial) : Component
    {
        readonly Access Mode = initial;
        [State] private partial bool Delete { get; set; } = remove;
        [State] private partial bool Busy { get; set; }
        [State] private partial string LabelText { get; set; } = previous?.Label ?? "";
        [State] private partial string PathText { get; set; } = previous?.LocalPath ?? "";
        [State] private partial string Scope { get; set; } = previous?.PreferredNamespace ?? "";
        [State] private partial bool Prod { get; set; } = previous?.Production ?? false;
        [State] private partial string Problem { get; set; } = "";

        async Task Submit()
        {
            if (!IsMounted || Busy || Delete && previous == null) return;
            Profile? next;
            try { next = Delete ? null : NativeProfile(previous, Mode, LabelText, PathText, Scope, Prod); }
            catch (ArgumentException) { Problem = Words.InvalidProfile + " " + Hint(Mode); return; }
            if (!shell.CanChangeProfiles(previous, message => Problem = message, next)) return;
            shell.Saving = Busy = true;
            try { await shell.SaveNative(previous, next); }
            catch { Problem = Words.ProfileSaveFailed; return; }
            finally { shell.Saving = Busy = false; }
        }

        static string Hint(Access mode) => mode switch
        {
            Access.Apple => LocalText("macOS only. Choose the installed Apple executable named container.",
                "仅限 macOS。请指定已安装的 Apple 可执行文件 container。"),
            Access.Containerd => LocalText("Use an exposed Unix socket. Choose native gRPC or nerdctl when connecting. Leave the namespace blank to list names.",
                "请指定已暴露的 Unix 套接字。连接时选择原生 gRPC 或 nerdctl。命名空间留空可列出名称。"),
            _ => LocalText("Use the CRI v1 socket of CRI-O or containerd. Node access requires separate authorization.",
                "请指定 CRI-O 或 containerd 的 CRI v1 套接字。访问节点需单独授权。")
        };

        Node Form() => Column(
            Row(Pill(Words.ReadOnly), Text(Hint(Mode)).Wrap().Color(Muted).Grow()).Gap(10).AlignItems(Align.Center),
            TextField(() => LabelText, v => LabelText = v).Header(Words.ConnectionName).MaxLength(80)
                .AlignSelf(Align.Stretch).TestId("native-label"),
            Dynamic(() => TextField(() => PathText, v => PathText = v).MaxLength(1024)
                .Header(Mode == Access.Apple ? ToolPath : Words.UnixSocketPath)
                .Placeholder(Mode == Access.Apple ? "/usr/local/bin/container" :
                    Mode == Access.Cri ? "/var/run/crio/crio.sock" : "/run/containerd/containerd.sock")
                .AlignSelf(Align.Stretch).TestId("native-path")),
            Show(() => Mode == Access.Containerd, () => TextField(() => Scope, v => Scope = v)
                .Header(Words.SuggestedNamespace).MaxLength(255).AlignSelf(Align.Stretch).TestId("native-default")),
            CheckBox(Words.MarkAsProduction, () => Prod, v => Prod = v),
            Text(Words.ConnectSeparately).Wrap().Color(Muted)).Gap(12);

        protected override Node Build() => Column(
            ScrollView(Column(
                Show(() => Delete, () => Column(Title(Words.RemoveThisConnection),
                    Text($"{previous?.Label} · {previous?.LocalPath}").Wrap(),
                    Text(Words.RemoveConnectionWarning).Wrap()).Gap(10), Form),
                Text(Words.DisconnectWarning).FontSize(12).Color(Muted).Wrap()).Gap(10)).Grow(),
            Show(() => Problem != "", () => Text(() => Problem).Wrap().Color(ThemeColors.Critical)),
            Row(Show(() => previous != null && !Delete, () => SubtleButton(Words.RemoveConnection, () => Delete = true)
                    .Foreground(ThemeColors.Critical).TestId("native-remove")), Spacer(),
                Button(Words.Cancel, shell.CancelConnection).TestId("native-cancel"),
                AccentButton(() => Delete ? Words.ConfirmRemoval : Words.Save, Submit).TestId("native-save"))
                .Gap(8).AlignItems(Align.Center)).Padding(start: 24, end: 24, bottom: 20).Gap(12).Grow();
    }
}
