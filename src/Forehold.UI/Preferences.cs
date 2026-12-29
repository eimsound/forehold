using Forehold.Connections;
using Fuju.Accessibility;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] private partial Profile? editing { get; set; }
    [State] internal partial string DraftName { get; set; } = "";
    [State] internal partial string DraftPath { get; set; } = "";
    [State] internal partial SocketKind DraftKind { get; set; }
    [State] internal partial bool Production { get; set; }
    [State] internal partial bool Removing { get; set; }
    [State] internal partial string FormError { get; set; } = "";

    void Edit(Profile? current)
    {
        if (!IsActiveWorkspace || Saving || connectionDialog != null) return;
        if (current == null) { PickConnection(); return; }
        if (IsNative(current)) { EditNative(current, false); return; }
        ResetImport("");
        editing = current;
        DraftName = current.Label ?? "";
        DraftPath = current.LocalPath ?? "";
        DraftKind = current.Target is SocketTarget socket ? socket.Kind : SocketKind.Docker;
        Production = current.Production;
        FormError = "";
        Removing = false;
        if (!IsEngineSocket(current)) { SelectSource(SourceFor(current)); return; }
        ShowConnection(new(ConnectionStep.Socket, Words.ManageConnection, SocketEditor, 536, 568));
    }

    async Task SaveProfile(bool remove)
    {
        if (Saving || editing != null && !IsEngineSocket(editing) ||
            DraftKind is not (SocketKind.Docker or SocketKind.Podman)) return;
        var previous = editing;
        Profile? next = null;
        if (!remove)
        {
            try
            {
                var name = DraftName.Trim();
                if (name.Length is 0 or > 80 || DraftPath.Length > 1024 ||
                    (name + DraftPath).Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                    throw new ArgumentException();
                next = new(previous?.Id ?? Guid.NewGuid(), DraftPath, null, new SocketTarget(DraftKind), name, Production);
            }
            catch (ArgumentException)
            {
                FormError = Words.InvalidProfile;
                return;
            }
        }
        await PersistProfile(previous, next);
    }

    async Task PersistProfile(Profile? previous, Profile? next)
    {
        if (Saving || !CanChangeProfiles(previous, message => FormError = message, next)) return;
        FormError = "";
        Saving = true;
        try
        {
            var profiles = (await files.ChangeAsync(previous, next)).Where(Supported).ToArray();
            await PublishProfiles(profiles, previous, next);
        }
        catch { FormError = Words.ProfileSaveFailed; }
        finally { Saving = false; }
    }

    static Node RadioRow(string name, Func<RadioGroup, Node[]> choices) =>
        Row(choices(new RadioGroup())).Gap(18).Role(SemanticRole.RadioGroup).AccessibleName(name);

    Node PageHeader(string title) => Row(Title(title).Grow(),
        ActionIcon(I.Dismiss20Regular, Words.BackToWorkspace, () => Screen = Surface.Workspace).TestId("return"))
        .Height(44).Padding(16, 0).AlignItems(Align.Center);

    Node SocketEditor() => Column(ScrollView(Column(
            Text(Words.ReferenceWarning).Wrap().Color(Muted),
            Show(() => editing != null, () => RadioRow("API", group => [group.RadioButton("Docker", () => DraftKind == SocketKind.Docker, () => DraftKind = SocketKind.Docker),
                group.RadioButton("Podman", () => DraftKind == SocketKind.Podman, () => DraftKind = SocketKind.Podman).TestId("podman")])),
            InstallationEntry(),
            Text(() => DraftKind == SocketKind.Docker
                ? "Rootful · /var/run/docker.sock\nRootless · $XDG_RUNTIME_DIR/docker.sock"
                : "Rootless · $XDG_RUNTIME_DIR/podman/podman.sock\nRootful · /run/podman/podman.sock")
                .Wrap().Color(Muted).FontSize(12),
            TextField(() => DraftName, value => DraftName = value).Header(Words.ConnectionName).MaxLength(80)
                .Placeholder(Words.LocalDevelopmentHint).AlignSelf(Align.Stretch).TestId("name"),
            TextField(() => DraftPath, value => DraftPath = value).Header(Words.UnixSocketPath).MaxLength(1024)
                .Placeholder(() => DraftKind == SocketKind.Docker ? "/run/docker.sock" : "/run/user/1000/podman/podman.sock")
                .AlignSelf(Align.Stretch).TestId("path"),
            CheckBox(Words.MarkAsProduction, () => Production, value => Production = value),
            Show(() => editing != null && (Removing || DraftPath != editing.LocalPath || editing.Target != new SocketTarget(DraftKind)), () => Caption(Words.DisconnectWarning)),
            Spacer()).Gap(13).Padding(start: 24, end: 24, bottom: 8)).Grow(),
        Column(Show(() => FormError.Length != 0, () => Text(() => FormError).Wrap().Color(ThemeColors.Critical)),
            Show(() => Removing, () => Column(
                Text(Words.RemoveConnectionWarning).Wrap().Color(ThemeColors.Critical),
                Row(Button(Words.Cancel, () => Removing = false), AccentButton(Words.ConfirmRemoval, () => SaveProfile(true))
                    .TestId("confirm-remove")).Gap(8)).Gap(10),
                () => Row(Show(() => editing != null, () => SubtleButton(Words.RemoveConnection, () => Removing = true)
                    .Foreground(ThemeColors.Critical).TestId("remove")), Spacer(),
                    Button(Words.Cancel, CancelConnection),
                    AccentButton(Words.Save, () => SaveProfile(false)).TestId("save")).Gap(8)))
            .Gap(8).Padding(24, 16));

    async Task Apply(Appearance options)
    {
        if (Saving || options == Options) return;
        Saving = true;
        try
        {
            await Task.Run(() => files.Save(options));
            foreach (var shell in LiveWorkspaces) shell.SetAppearance(options);
        }
        catch { Notice = Words.SettingsSaveFailed; }
        finally { Saving = false; }
    }

    sealed record CommandItem(string Title, string Hint, VectorPath Icon, Action Run)
    {
        internal int? Result { get; init; }
    }

    Node Commands()
    {
        var items = new List<CommandItem>();
        CommandItem? filter = null;
        if (Engine is { } engine)
        {
            filter = new(Area == Section.Overview ? Words.FilterContainers : Words.FilterCurrentList, Label(Area).Title, I.Search20Regular, () =>
            {
                Screen = Surface.Workspace;
                if (Area == Section.Overview) Navigate(Section.Containers);
                Query = CommandQuery;
                _ = Project();
            });
            foreach (var section in Enum.GetValues<Section>())
            {
                if (section == Section.Pods && engine.Kind != EngineKind.Podman) continue;
                var (title, icon) = Label(section);
                items.Add(new(title, Words.GoToResource, icon, () => Navigate(section)));
            }
        }
        if (Browser != null) filter = ClusterCommands(items);
        items.Add(new(Words.ImportKubeconfig, "Kubernetes", I.ServerMultiple20Regular, OpenImport));
        items.Add(new(Words.AddConnection, "Kubernetes / Docker / Podman / CRI", I.Add20Regular, () => Edit(null)));
        items.Add(new(Words.Settings, Words.AppearanceAndLanguage, I.Settings20Regular, () => Screen = Surface.Settings));
        foreach (var p in Environments.OrderBy(ProfileGroup))
            items.Add(new(Name(p), Description(p), I.PlugConnected20Regular, () => Choose(p)));

        PaletteActions(items);
        return Column(PageHeader(Words.SearchAndCommands), HRule(), new Palette(this, items, filter).Grow()).Grow();
    }
}
