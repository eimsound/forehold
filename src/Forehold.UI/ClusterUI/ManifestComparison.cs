using System.Text;
using Forehold.Desktop.Manifests;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;
using Client = Forehold.Clusters.ClusterClient;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static Node RenderDiff(Shell shell, DiffEditorNode diff, string comparisonLabel)
    {
        int added = 0, removed = 0;
        foreach (var change in diff.Hunks)
        {
            added += change.ModifiedCount;
            removed += change.OriginalCount;
        }
        Effect.Start(() => diff.Inline = shell.window.Size.Width < 960);
        shell.window.Post(() => { if (diff.IsMounted) diff.Focus(); });
        void Move(bool forward)
        {
            if (forward) diff.NextChange();
            else diff.PreviousChange();
            diff.Focus();
        }
        var changes = Row(
            ActionIcon(I.ChevronUp20Regular, YamlText("Previous change", "上一处更改") + " · Shift+F7", () => Move(false))
                .TestId("diff-previous"),
            ActionIcon(I.ChevronDown20Regular, YamlText("Next change", "下一处更改") + " · F7", () => Move(true))
                .TestId("diff-next")).Enabled(!diff.Hunks.IsEmpty);
        return PageEntrance(Column(
            Row(Caption(comparisonLabel).ToolTip(comparisonLabel),
                Caption(EditorStrings.Current.DiffKeys).Grow().ToolTip(EditorStrings.Current.DiffKeys),
                Text($"+ {added}").Color(ThemeColors.Success), Text($"− {removed}").Color(ThemeColors.Critical),
                changes).AlignItems(Align.Center).Gap(10).Padding(10, 3).Background(Side),
            diff.Grow()).Grow());
    }

    static async Task<string?> PickYaml(string title, CancellationToken token)
    {
        var file = await FilePicker.PickFile(new() { Title = title, Types = [new("YAML", "yaml", "yml")] }, token);
        if (file == null) return null;
        if (Path.GetExtension(file.Name).ToLowerInvariant() is not (".yaml" or ".yml"))
            throw new InvalidDataException();
        return await Task.Run(async () =>
        {
            await using var stream = await file.OpenReadAsync(token);
            var bytes = new byte[Client.ManifestLimit + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (count == bytes.Length) throw new InvalidDataException();
            var text = new UTF8Encoding(false, true).GetString(bytes, 0, count);
            if (text.Contains('\0')) throw new InvalidDataException();
            return text.TrimStart('\uFEFF').ReplaceLineEndings("\n");
        }, token);
    }

    internal sealed partial class ManifestDialog
    {
        internal static string InvalidComparison => YamlText("Select a UTF-8 .yml or .yaml file up to 256 KiB.",
            "请选择不超过 256 KiB 的 UTF-8 .yml 或 .yaml 文件。");
        static string LocalLabel => YamlText("Compare file", "对比文件");
        static string PreviewLabel => YamlText("Server preview", "服务器预览");

        Node Toolbar() => Row(
            SubtleButton(() => Editable ? Words.Edit : Words.ReadOnly, () => { Comparison = null; editor.Focus(); })
                .TestId("manifest-edit"),
            SubtleButton(Words.CompareChanges, () => Compare(Document!.Yaml, Words.SavedVsCurrent))
                .TestId("manifest-diff"),
            SubtleButton(LocalLabel, PickComparison).Enabled(FilePicker.IsSupported).TestId("manifest-local"),
            SubtleButton(PreviewLabel, ShowPreview).Visible(() => Preview != null).TestId("manifest-preview"),
            Spacer(),
            Button(Words.CheckSyntax, Diagnose).ToolTip("F8").TestId("manifest-check"),
            Button(Words.ExportYAML, Export).ToolTip(Confidential).TestId("manifest-export"))
            .Gap(5).AlignItems(Align.Center).Enabled(() => !Busy && Confirm == Decision.None);

        bool DraftFits => Draft.Length <= LocalYaml.MaxChars && Draft.LineCount <= LocalYaml.MaxLines;

        void Compare(string original, string label)
        {
            if (!DraftFits || !LocalYaml.Fits(original)) { Error = Words.DiffLimit; return; }
            Error = "";
            Diff(original, Draft.Text, label);
        }

        void ShowPreview()
        {
            if (Preview is not { } preview) return;
            Error = "";
            if (DraftFits && LocalYaml.Fits(preview))
                Diff(Draft.Text, preview, YamlText("Current edits → Server preview", "当前修改 → 服务器预览"));
            else
            {
                Error = Words.DiffLimit;
                Comparison = Column(Caption(PreviewLabel), CodeEditor(new CodeDocument(preview))
                    .Language(SyntaxLanguage.Yaml).ReadOnly(true).AccessibleName(PreviewLabel).Grow()).Grow();
            }
        }

        string comparisonLabel = "";

        void Diff(string left, string right, string label)
        {
            comparisonLabel = label;
            Comparison = DiffEditor(left, right).AccessibleName(label).TestId("manifest-comparison");
        }

        Node RenderDiff(DiffEditorNode diff) => Shell.RenderDiff(shell, diff, comparisonLabel);

        Task PickComparison() => Run(async () =>
        {
            if (!DraftFits) { Error = Words.DiffLimit; return; }
            var token = Unmounted;
            int revision = Draft.Version;
            try
            {
                var local = await PickYaml(LocalLabel, token);
                if (local == null) return;
                if (IsMounted && revision == Draft.Version)
                    Compare(local, YamlText("Local file → Current edits", "本地文件 → 当前修改"));
            }
            catch { if (IsMounted) Error = InvalidComparison; }
        });

        Task Export() => Run(async () =>
        {
            int revision = Draft.Version;
            var token = Unmounted;
            var name = $"manifest-{Guid.NewGuid():N}.yaml";
            if (Draft.Length > ComposeDocument.MaxBytes) { Error = Words.FileOperationFailed; return; }
            var text = Draft.Text;
            try
            {
                if (!await YamlFiles.ExportManifest(name, text, () => IsMounted && revision == Draft.Version, token)) return;
                if (IsMounted && revision == Draft.Version) Message = YamlText("Current edits exported.", "当前修改已导出。");
            }
            catch { if (IsMounted) Error = Words.FileOperationFailed; }
        });
    }
}
