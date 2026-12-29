using Forehold.Desktop.Cluster;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Use the client's bounded block YAML directly. Preserve quoted scalars and
    // multiline values while removing server metadata that SSA cannot accept.
    internal static string ApplyDraft(string yaml)
    {
        using var reader = new StringReader(yaml);
        var parser = new Parser(reader);
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        parser.Consume<MappingStart>();
        var result = new System.Text.StringBuilder();
        int start = 0;
        while (parser.TryConsume<Scalar>(out var key))
        {
            if (key.Value != "metadata")
            {
                parser.SkipThisAndNestedEvents();
                continue;
            }
            if (parser.Consume<MappingStart>().Style != MappingStyle.Block) throw new InvalidDataException();
            while (parser.TryConsume<Scalar>(out var field))
            {
                parser.SkipThisAndNestedEvents();
                if (field.Value is "name" or "namespace" or "uid" or "resourceVersion" or "labels" or "annotations") continue;
                int cut = (int)(field.Start.Index - field.Start.Column + 1);
                result.Append(yaml, start, cut - start);
                var next = parser.Current!.Start;
                start = (int)(next.Index - next.Column + 1);
            }
            parser.Consume<MappingEnd>();
        }
        return result.Append(yaml, start, yaml.Length - start).ToString();
    }

    internal static string WorkloadTemplate(ResourceType type, string ns)
    {
        var name = "example-" + type.Kind.ToLowerInvariant();
        var head = $"apiVersion: {type.GroupVersion}\nkind: {type.Kind}\nmetadata:\n  name: {name}\n  namespace: '{ns}'\nspec:\n";
        if (type.Group is not ("apps" or "batch"))
            return $"apiVersion: {type.GroupVersion}\nkind: {type.Kind}\nmetadata:\n  name: {name}\n" +
                (type.Namespaced ? $"  namespace: '{ns}'\n" : "");
        const string job = """
            template:
              spec:
                restartPolicy: Never
                containers:
                  - name: example
                    image: busybox:1.37
                    command: ["echo", "hello"]
            """;
        if (type.Kind == "Job") return head + "  " + job.Replace("\n", "\n  ") + "\n";
        if (type.Kind == "CronJob")
            return head + "  schedule: '0 0 * * *'\n  suspend: true\n  jobTemplate:\n    spec:\n      " +
                job.Replace("\n", "\n      ") + "\n";
        var extra = type.Kind == "StatefulSet" ? $"  serviceName: {name}\n" : "";
        if (type.Kind != "DaemonSet") extra += "  replicas: 1\n";
        return head + extra + $$"""
              selector:
                matchLabels:
                  app: {{name}}
              template:
                metadata:
                  labels:
                    app: {{name}}
                spec:
                  containers:
                    - name: example
                      image: nginx:stable
            """ + "\n";
    }
}
