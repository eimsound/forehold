using Forehold.Clusters;
using Fuju.Accessibility;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class ManifestDialog
    {
        sealed class Mapping(bool metadata)
        {
            internal readonly HashSet<string> Keys = new(StringComparer.Ordinal);
            internal readonly bool Metadata = metadata;
            internal string? Key;
        }

        // Walk parser events once, without constructing objects or resolving aliases.
        // The cluster client remains responsible for schema, metadata and live identity checks.
        internal static TextAnnotation? Inspect(string source, ManifestTarget target, CancellationToken token, bool create = false)
        {
            TextAnnotation Issue(Mark mark, string? reason = null)
            {
                int start = (int)Math.Clamp(mark.Index, 0, source.Length);
                if (start > 0 && start < source.Length && char.IsSurrogatePair(source, start - 1)) start--;
                int end = Math.Min(source.Length, start + 1);
                if (end < source.Length && char.IsSurrogatePair(source, start)) end++;
                return new(start, end, TextAnnotationKind.Error, reason == null ? Words.SyntaxError(mark.Line, mark.Column)
                    : $"{mark.Line}, {mark.Column} · {reason}");
            }

            using var reader = new StringReader(source);
            var parser = new Parser(reader);
            var stack = new Stack<Mapping?>();
            var identity = new Dictionary<string, string>
            {
                ["apiVersion"] = target.Group == "" ? target.Version : $"{target.Group}/{target.Version}",
                ["kind"] = target.Kind
            };
            var metadata = new Dictionary<string, string>
            {
                ["namespace"] = target.Namespace, ["name"] = target.Name,
                ["uid"] = target.Uid, ["resourceVersion"] = target.Revision
            };
            if (target.Namespace.Length == 0) metadata.Remove("namespace");
            if (create)
            {
                metadata.Remove("name");
                metadata.Remove("uid");
                metadata.Remove("resourceVersion");
            }
            var mismatch = create ? YamlText("Match the selected API version, kind and namespace.",
                "请匹配所选 API 版本、类型和命名空间。") : YamlText("Keep the original object identity and resourceVersion.",
                "请保留原对象的身份和 resourceVersion。");
            int documents = 0, values = 0;
            try
            {
                while (parser.MoveNext())
                {
                    token.ThrowIfCancellationRequested();
                    var e = parser.Current!;
                    if (e is DocumentStart && ++documents > 1)
                        return Issue(e.Start, YamlText("Use a single YAML document.", "请仅编辑一份 YAML 文档。"));
                    if (e is MappingEnd or SequenceEnd) { stack.Pop(); continue; }
                    if (e is AnchorAlias || e is NodeEvent n && (!n.Anchor.IsEmpty || !n.Tag.IsEmpty))
                        return Issue(e.Start, YamlText("Remove aliases, anchors and explicit tags.", "请移除别名、锚点和显式标签。"));
                    if (e is not NodeEvent) continue;
                    bool enteringMetadata = false;
                    if (stack.TryPeek(out var map) && map != null)
                    {
                        if (map.Key == null)
                        {
                            if (e is not Scalar key) return Issue(e.Start);
                            if (!map.Keys.Add(key.Value))
                                return Issue(e.Start, YamlText("Duplicate mapping key.", "同一层级的键重复。"));
                            map.Key = key.Value;
                            continue;
                        }
                        var pins = stack.Count == 1 ? identity : map.Metadata ? metadata : null;
                        if (pins != null && pins.Remove(map.Key, out var value) && (e is not Scalar s || s.Value != value))
                            return Issue(e.Start, mismatch);
                        enteringMetadata = stack.Count == 1 && map.Key == "metadata";
                        map.Key = null;
                    }
                    if (++values > 32768 || stack.Count > 64) return Issue(e.Start, ManifestProblem(Clusters.State.Limit));
                    if (e is MappingStart) stack.Push(new(enteringMetadata));
                    if (e is SequenceStart) stack.Push(null);
                }
            }
            catch (YamlException e) { return Issue(e.Start); }
            return identity.Count + metadata.Count == 0 ? null : Issue(Mark.Empty, mismatch);
        }
    }
}
