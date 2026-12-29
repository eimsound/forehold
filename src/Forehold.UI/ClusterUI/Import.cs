using Forehold.Connections;
using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record CandidateRow(ContextInfo Info, string Issue);
    [State] internal partial CandidateRow[] Candidates { get; set; } = [];
    [State] internal partial int CheckedCount { get; set; }
    [State] internal partial bool Previewing { get; set; }
    [State] internal partial KubePreview? Preview { get; set; }
    readonly HashSet<string> chosen = new(StringComparer.Ordinal);
    string[] eligible = [];
    int previewId;

    void OpenImport()
    {
        if (!IsActiveWorkspace || Saving) return;
        editing = null;
        ResetImport("");
        ShowConnection(new(ConnectionStep.Kubernetes, Words.AddKubernetesConnection, ImportPanel, 784, 582, ConnectionMarks.Kubernetes));
    }

    void ResetImport(string path)
    {
        previewId++;
        DraftPath = path;
        Previewing = false;
        Preview = null;
        Candidates = [];
        eligible = [];
        chosen.Clear();
        CheckedCount = 0;
        FormError = "";
    }

    static bool SafeText(string text) => text.Length <= 2048 && !text.Any(c => char.IsControl(c) ||
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
        System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);

    static bool SupportedContext(ContextInfo c) => c.Supported && !string.IsNullOrWhiteSpace(c.Context)
        && SafeText(c.Context) && SafeText(c.Cluster) && SafeText(c.Server) && SafeText(c.Namespace) && SafeText(c.User);

    async Task PreviewConfig()
    {
        if (Previewing || Saving) return;
        var path = DraftPath;
        ResetImport(path);
        if (!Path.IsPathFullyQualified(path) || !SafeText(path)) { FormError = Words.EnterAbsolutePath; return; }
        var id = previewId;
        Previewing = true;
        var token = Unmounted;
        var work = Task.Run(async () =>
        {
            await using var owner = NewWorkspace();
            var preview = await owner.PreviewAsync(path, token);
            var known = files.KnownContexts(preview.File);
            var rows = preview.Contexts.Select(c => new CandidateRow(c, known.Contains(c.Context)
                ? Words.Added : SupportedContext(c) ? "" : Words.Unsupported)).ToArray();
            return (preview, rows);
        });
        retiring.Add(work);
        try
        {
            var (preview, rows) = await work;
            if (id != previewId || !IsMounted || !AtConnection(ConnectionStep.Kubernetes)) return;
            eligible = rows.Where(r => r.Issue == "").Select(r => r.Info.Context).ToArray();
            Candidates = rows;
            Preview = preview;
        }
        catch
        {
            if (id == previewId && IsMounted && AtConnection(ConnectionStep.Kubernetes))
                FormError = Words.ConfigPreviewFailed;
        }
        finally
        {
            retiring.Remove(work);
            if (id == previewId && IsMounted) Previewing = false;
        }
    }

    async Task ImportSelected()
    {
        if (Saving || Preview is not { } preview || chosen.Count == 0 || !CanChangeProfiles(null, message => FormError = message)) return;
        Saving = true;
        var names = eligible.Where(chosen.Contains).ToArray();
        try
        {
            var (all, added) = await files.ImportAsync(preview, names);
            if (!IsMounted) return;
            if (added.Length == 0) { FormError = Words.ConnectionAlreadyExists; return; }
            ResetImport("");
            await PublishProfiles(all.Where(Supported).ToArray(), null, added[0]);
        }
        catch { FormError = Words.ImportFailed; }
        finally { Saving = false; }
    }

    Node CandidateOption(CandidateRow row)
    {
        var c = row.Info;
        var name = c.Context;
        bool SelectedContext() { _ = CheckedCount; return chosen.Contains(name); }
        void Toggle(bool on)
        {
            if (row.Issue != "") return;
            if (on) chosen.Add(name); else chosen.Remove(name);
            CheckedCount = chosen.Count;
        }
        return Row(CheckBox("", SelectedContext, Toggle).Width(26).AccessibleName(SafeText(name) ? name : Words.InvalidContext).TestId("candidate-check"),
            Hit(Column(Title(SafeText(name) ? name : Words.InvalidContext),
                Caption(SupportedContext(c) ? $"{c.Cluster}   ·   {c.User}   ·   {c.Namespace}" : Words.UnsupportedConfiguration))
                .Gap(3).Grow(), () => Toggle(!SelectedContext())),
            Caption(SupportedContext(c) ? c.Server : "").Grow(), Caption(row.Issue))
            .Enabled(row.Issue == "").Height(58).Gap(10).Padding(12, 0).AlignItems(Align.Center)
            .Background(() => SelectedContext() ? Tint : ClearFill).CornerRadius(5);
    }

    Node ImportPanel() =>
#if FOREHOLD_WEB
        Column(Title(Words.ImportKubeconfig), ServerConfigPicker(),
#else
        Column(Title(Words.ImportKubeconfig), Text(Words.ImportHint).Wrap().FontSize(12).Color(Muted),
            Row(TextField(() => DraftPath, value => { if (DraftPath != value) ResetImport(value); })
                    .MaxLength(1024).Placeholder(Words.AbsoluteKubeconfigPath).Grow().TestId("config-path"),
                Show(() => FilePicker.IsSupported, () => Button(Words.ChooseFile, PickConfig)),
                Button(Words.Preview, PreviewConfig).TestId("preview")).Enabled(() => !Previewing).Gap(8),
#endif
            Show(() => FormError != "", () => Text(() => FormError).Wrap().Color(ThemeColors.Critical)),
            Dynamic(() => Preview is { } p ? Column(Caption($"SHA-256   {p.Fingerprint}").SelectionArea(),
                Row(CheckBox(Words.SelectAll, () => CheckedCount > 0 && CheckedCount == eligible.Length, on =>
                {
                    chosen.Clear();
                    if (on) chosen.UnionWith(eligible);
                    CheckedCount = chosen.Count;
                }).Enabled(eligible.Length > 0).TestId("select-all"), Spacer(),
                    Text(() => eligible.Length == 0 ? Words.NoClustersToAdd : Words.SelectedCount(CheckedCount, eligible.Length)))
                    .AlignItems(Align.Center).Padding(12, 4), HRule(),
                List(() => Candidates, r => r.Info.Context, CandidateOption).ItemExtent(58).Grow().TestId("contexts"))
                    .Grow().Gap(6)
                : Center(Glyph(I.ServerMultiple20Regular, 36).Foreground(Blue),
#if FOREHOLD_WEB
                    Text(() => Previewing ? Words.Parsing : Chinese ? "选择服务器上已授权的配置" : "Select an approved server configuration"))),
#else
                    Text(() => Previewing ? Words.Parsing : Words.ChooseFileHint))),
#endif
            HRule(), Row(Spacer(), Button(Words.Cancel, CancelConnection),
                AccentButton(Words.AddClusters, ImportSelected).Enabled(() => CheckedCount > 0).TestId("import-selected")).Gap(8))
            .Padding(start: 24, end: 24, bottom: 20).Gap(12);
}
