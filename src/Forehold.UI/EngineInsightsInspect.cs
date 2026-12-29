using Forehold.Diagnostics;
using Forehold.Application;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal static string InspectJson(Overview value) =>
        value.Evidence is { RawJsonState: EvidenceState.Known, RawJson: { } raw }
            ? raw : value.Evidence.RawJsonState.ToString();

    sealed partial class InspectPane(Shell owner, Overview current, bool environment) : Component
    {
        [State] internal partial bool Json { get; set; }

        protected override Node Build() => Column(
            owner.CompareButton(),
            Row(Text(environment
                    ? Words.Environment
                    : Insight("Selected fields. Tags alone cannot verify image identity.", "仅显示部分字段。标签相同不能证明镜像相同。"))
                    .Wrap().FontSize(12).Color(Muted).Grow(),
                Show(() => !environment, () => Dynamic(() =>
                    Button(Json ? Insight("Fields", "字段") : "JSON", () => Json = !Json).TestId("inspect-switch"))))
                .Padding(12, 8).Gap(8).AlignItems(Align.Center),
            Show(() => Json, () =>
                CodeEditor(new CodeDocument(InspectJson(current))).Language(SyntaxLanguage.Json).WordWrap(true).ReadOnly(true)
                    .Theme(t => owner.Options.CodeTheme(t, owner.Options.EditorScheme, owner.Options.EditorSize))
                    .AccessibleName(Insight("Inspect · JSON", "检查 · JSON")).TestId("inspect-json").Grow(),
                () => List(() => owner.Facts.Select((fact, index) => (fact, index)), f => f.index, f => Fact(f.fact))
                    .SelectionArea().Grow())).Grow();
    }
}
