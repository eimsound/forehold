using Forehold.Diagnostics;
using Forehold.Application;
using Fuju.Editor;
using static Fuju.Editor.EditorUI;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    static string EvidenceLabel(EvidenceState state) => state switch
    {
        EvidenceState.Unread => Insight("Unread", "未读取"),
        EvidenceState.Denied => Insight("Access denied", "访问被拒绝"),
        EvidenceState.Truncated => Insight("Incomplete", "数据不完整"),
        _ => Words.Unknown
    };

    sealed partial class InspectPane(Shell owner, Overview current, bool environment) : Component
    {
        [State] internal partial bool Json { get; set; }

        [State] private partial string Query { get; set; } = "";

        static FactLine Display(FactLine fact) => fact.Availability is { } state
            ? fact with { Value = EvidenceLabel(state) } : fact;

        Node Fields()
        {
            var label = environment ? Insight("Find a variable or value", "搜索变量或值") :
                Insight("Find a field or value", "搜索字段或值");
            var filter = TextField(() => Query, text => Query = text).Placeholder(label).AccessibleName(label)
                .ClearButton(true).MaxLength(128).AlignSelf(Align.Stretch).TestId("inspect-filter");
            return Column(filter, Dynamic(() =>
            {
                var query = Query.Trim();
                var fields = owner.Facts.Select((fact, index) => (fact: Display(fact), index)).Where(f =>
                    f.fact.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    f.fact.Value.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (fields.Length == 0) return Center(Caption(Words.NoMatchingResources),
                    Button(Words.ClearFilters, () => Query = ""));
                return List(() => fields, f => f.index, f => Fact(f.fact)).SelectionArea().Grow();
            })).Gap(8).Padding(12, 0).Grow()
                .Shortcut(new('f', KeyModifiers.Primary), () => filter.Focus());
        }

        protected override Node Build() => Column(
            Row(owner.CompareButton(), Spacer(),
                Show(() => !environment, () => ToggleButton("JSON", () => Json, value => Json = value)
                    .AccessibleName(Insight("Show inspect JSON", "显示检查 JSON")).TestId("inspect-switch")))
                .AlignItems(Align.Center).Padding(top: 6, end: 12, bottom: 6),
            Show(() => Json, () => current.Evidence is { RawJsonState: EvidenceState.Known, RawJson: { } raw }
                ? CodeEditor(new CodeDocument(raw)).Language(SyntaxLanguage.Json).WordWrap(true).ReadOnly(true)
                    .Theme(t => owner.Options.CodeTheme(t, owner.Options.EditorScheme, owner.Options.EditorSize))
                    .AccessibleName(Insight("Inspect · JSON", "检查 · JSON")).TestId("inspect-json").Grow()
                : Center(Caption(EvidenceLabel(current.Evidence.RawJsonState))),
                Fields)).Grow();
    }
}
