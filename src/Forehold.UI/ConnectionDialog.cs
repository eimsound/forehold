using Fuju.Accessibility;
using Fuju.Imaging;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // The workspace stays mounted under one modal. Moving between steps swaps
    // just the contents, including when a VM links to a different API.
    enum ConnectionStep { Picker, Socket, Kubernetes, Endpoint, Native, Cluster, Catalog, Details }

    sealed record ConnectionPage(ConnectionStep Step, string Title, Func<Node> Body,
        float Width, float Height, ImageSource? Mark = null, Func<string>? Api = null)
    {
        public string Heading => Api == null ? Title : $"{Title} · {Api()} API";
    }

    ConnectionDialog? connectionDialog;

    bool AtConnection(ConnectionStep step) => connectionDialog?.Page.Step == step;

    void ShowConnection(ConnectionPage page)
    {
        if (!Ready || !IsActiveWorkspace || Saving || WindowHost is not { } host) return;
        FormError = "";
        if (connectionDialog != null)
        {
            // Keep the preset name on an alternate setup page, without changing its target.
            if (page.Step is ConnectionStep.Kubernetes or ConnectionStep.Native &&
                SourcePage is { Mode: EntryMode.Bridge } product)
            {
                var api = page.Step == ConnectionStep.Kubernetes ? "Kubernetes" : page.Title;
                page = page with { Title = $"{ProviderName(product.Provider)} · {api}" };
            }
            connectionDialog.Page = page;
            return;
        }
        if (Screen == Surface.Commands) Screen = Surface.Workspace;
        var dialog = new ConnectionDialog(this, page);
        connectionDialog = dialog;
        try { host.ShowOverlay(dialog, modal: true); }
        catch { connectionDialog = null; throw; }
    }

    void EndConnection()
    {
        if (connectionDialog is not { } dialog) return;
        connectionDialog = null;
        WindowHost?.RemoveOverlay(dialog);
        SourcePage = null;
        Picture = null;
        ResetImport("");
        DraftName = "";
        editing = null;
        Removing = false;
    }

    void CancelConnection()
    {
        if (!Saving) EndConnection();
    }

    void PickConnection()
    {
        if (!IsActiveWorkspace || Saving) return;
        ResetImport("");
        editing = null;
        Production = Removing = false;
        SourcePage = null;
        DraftName = "";
        ShowConnection(new(ConnectionStep.Picker, Words.AddConnection, ConnectionPicker, 932, 636));
    }

    sealed partial class ConnectionDialog(Shell shell, ConnectionPage initial) : Component
    {
        [State] internal partial ConnectionPage Page { get; set; } = initial;

        protected override void OnUnmount()
        {
            if (shell.connectionDialog == this) shell.connectionDialog = null;
            base.OnUnmount();
        }

        Node Content(ConnectionPage page)
        {
            var window = shell.window;
            bool back = page.Step is not (ConnectionStep.Picker or ConnectionStep.Details) && shell.editing == null;
            var close = ActionIcon(I.Dismiss20Regular, Words.Close, shell.CancelConnection).TestId("connection-close");
            // Switching steps detaches the focused card or Back button. Keep Escape and Tab inside the dialog.
            window.Post(() => { if (close.IsMounted) close.Focus(); });
            return Column(
                Row(Show(() => back, () => ActionIcon(I.ArrowLeft20Regular, LocalText("Back to connection types", "返回连接类型"),
                        shell.PickConnection).TestId("connection-back")),
                    Show(() => page.Mark != null, () => page.Api == null ? Image(page.Mark!).Width(24).Height(24)
                        : Row(Image(page.Mark!).Width(22).Height(22)).Padding(4).Background(TileFill).CornerRadius(7)),
                    Text(() => page.Heading).FontSize(20).FontWeight(600).MaxLines(1).Grow().TestId("connection-title"),
                    close)
                    .Height(62).Gap(9).Padding(start: back ? 14 : 24, end: 18).AlignItems(Align.Center),
                page.Body().Grow())
                .Width(() => Math.Min(page.Width, window.Size.Width - 32))
                .Height(() => Math.Min(page.Height, window.Size.Height - 32))
                .Background(Paper).CornerRadius(12).Border(1, Line)
                .Enabled(() => !shell.Saving).TestId("connection-surface");
        }

        protected override Node Build() => Column(Dynamic(() =>
            {
                var page = Page;
                return Reactive.Untracked(() => Content(page));
            }))
            .Justify(Justify.Center).AlignItems(Align.Center).Background(Color.Hex(0x000000).WithAlpha(.36f))
            .Provide(UiLocale.Key, UiText.Locale).Font(() => shell.Options.Interface).FontSize(13)
            .FocusScope(contain: true).AccessibleName(() => Page.Heading)
            .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).TestId("connection-dialog")
            .Shortcut(new(Key.Escape), shell.CancelConnection);
    }

    sealed record ConnectionType(string Label, string Id, Action Select, ImageSource? Mark = null,
        VectorPath? Icon = null, bool ReadOnly = false);

    static readonly ColorToken TileFill = ColorToken.Define(Color.Hex(0xf7f7f7), Color.Hex(0xf2f3f5));
    static readonly ColorToken TileGlyph = ColorToken.Define(Color.Hex(0x585858), Color.Hex(0x454545));
    static readonly ColorToken TileBorder = ColorToken.Define(Color.Hex(0xdedede), Color.Hex(0x474747));
    static readonly ColorToken TileHover = ColorToken.Define(Color.Hex(0xeeeeee), Color.Hex(0x383838));

    static Node ProviderTile(ConnectionType type, bool small, bool narrow = false)
    {
        float box = small ? 38 : 50;
        float size = small ? 26 : 34;
        var symbol = type.Mark == null ? Glyph(type.Icon!, size - 2).Foreground(TileGlyph)
            : Image(type.Mark).Width(size).Height(size).TestId(type.ReadOnly ? "crio-logo" : type.Id + "-logo");
        var icon = Row(symbol).AlignItems(Align.Center).Justify(Justify.Center)
            .Background(TileFill).Width(box).Height(box).CornerRadius(box * .31f).TestId(type.Id + "-icon");
        var content = Column(icon, Text(type.Label).FontSize(narrow ? 13 : small ? 14 : 16).FontWeight(500)
                .Wrap().MaxLines(2).TextAlign(TextAlignment.Center).TestId(type.Id + "-label"))
            .Gap(small ? 8 : 13).Padding(5, 0).Justify(Justify.Center).AlignItems(Align.Center)
            .AlignSelf(Align.Stretch, Align.Stretch);
        var label = type.ReadOnly ? $"{type.Label} · {Words.ReadOnly}" : type.Label;
        var tile = type.ReadOnly ? Stack(content, Absolute(Text(Words.ReadOnly).FontSize(10).Color(Muted).End(6).Top(3)
            .TestId("crio-read-only")).AlignSelf(Align.Stretch, Align.Stretch)) : Stack(content);
        return tile
            .Grow().Height(small ? 102 : 132).CornerRadius(8).Background(Paper).Border(1, TileBorder)
            .Clickable(type.Select).Role(SemanticRole.Button).AccessibleName(label).TestId(type.Id)
            .Hover(s => s.Background(TileHover).Border(1, ThemeColors.Foreground))
            .Pressed(s => s.Background(Tint).Border(1, Blue))
            .FocusVisible(s => s.FocusVisual());
    }

    Node ConnectionPicker()
    {
        Node Sections(bool small, bool narrow)
        {
            Node Heading(string label) => Row(Title(label))
                .Height(small ? 36 : 46).AlignItems(Align.Center).Padding(top: small ? 2 : 8);

            Node Preset(ProductPreset product)
            {
                var id = $"source-{product.Provider}";
                string name = ProviderName(product.Provider);
                float size = small ? 20 : 24;
                var icon = Row(Image(product.Mark).Width(size).Height(size).TestId(id + "-logo"))
                    .Width(size + 10).Height(size + 10).CornerRadius(8).Background(TileFill)
                    .AlignItems(Align.Center).Justify(Justify.Center).TestId(id + "-icon");
                var row = Row(icon, Column(Title(name).TestId(id + "-label"),
                        Caption(product.Apis).TestId(id + "-apis")).Gap(small ? 1 : 3).Grow(),
                    Glyph(I.ChevronRight20Regular, 15).Foreground(Muted))
                    .AlignItems(Align.Center).Gap(12).Padding(14, 0).Grow().CornerRadius(6);
                return Hit(row, () => SelectSource(new(EntryMode.Bridge, product.Provider, product.Default)))
                    .Role(SemanticRole.Button).AccessibleName($"{name} · {product.Apis}").TestId(id);
            }

            Node Presets(IEnumerable<ProductPreset> products) => Column(products.SelectMany(product =>
                new[] { HRule(), Preset(product) }).Skip(1).ToArray()).Grow().Border(1, TileBorder).CornerRadius(8);

            Node Transport(ConnectionType type) => Hit(Row(
                    Glyph(type.Icon!, 19).Foreground(Muted).TestId(type.Id + "-icon"),
                    Text(type.Label).FontWeight(500).TestId(type.Id + "-label"))
                .Gap(9).AlignItems(Align.Center).Justify(Justify.Center).Height(small ? 42 : 52)
                .Grow().Border(1, TileBorder).CornerRadius(8), type.Select)
                .Role(SemanticRole.Button).AccessibleName(type.Label).TestId(type.Id);

            return Column(
                Row(Title(ConnectionText("Engines & clusters", "引擎与集群"))).Height(30).AlignItems(Align.Center),
                Row(Providers().Select(type => ProviderTile(type, small, narrow)).ToArray()).Gap(10)
                    .TestId("connection-providers"),
                Heading(ConnectionText("Connect by product", "按产品连接")),
                Row(Presets(Products.Take(4)), Presets(Products.Skip(4))).Gap(12).Grow().TestId("connection-presets"),
                Heading(ConnectionText("Transport & import", "连接方式与导入")),
                Row(Transports().Select(Transport).ToArray()).Gap(10).TestId("connection-transports"))
                .Padding(24, 0, 24, small ? 20 : 24).Grow();
        }
        return Dynamic(() => Sections(window.Size.Height < 628, window.Size.Width < 940))
            .TestId("connection-grid");
    }
}

// Fixed bundled artwork only. Connection metadata cannot supply an image location.
internal static class ConnectionMarks
{
    static ImageSource Svg(string name) =>
        SvgSource.FromResource(typeof(ConnectionMarks).Assembly, $"Forehold.Connections.{name}.svg");

    internal static readonly ImageSource Kubernetes = Svg("kubernetes");
    internal static readonly ImageSource Docker = Svg("docker");
    internal static readonly ImageSource Podman = Svg("podman");
    internal static readonly ImageSource Containerd = Svg("containerd");
    internal static readonly ImageSource Cri = Svg("crio");
    internal static readonly ImageSource Apple = Svg("apple");
    internal static readonly ImageSource Linux = Svg("linux");
    internal static readonly ImageSource Kiri = Svg("kiri");
    internal static readonly ImageSource Lima = Svg("lima");
    internal static readonly ImageSource Rancher = Svg("rancher-desktop");
    internal static readonly ImageSource Colima = Svg("colima");
    internal static readonly ImageSource OrbStack =
        ImageSource.FromResource(typeof(ConnectionMarks).Assembly, "Forehold.Connections.orbstack.png");
}
