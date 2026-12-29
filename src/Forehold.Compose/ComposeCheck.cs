using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Forehold.Desktop.Manifests;

internal static class ComposeCheck
{
    // Consume events only. Never follow includes, instantiate tagged objects or
    // expand aliases offline. Providers own merge and Compose schema semantics.
    internal static void Validate(string text, CancellationToken ct)
    {
        using var reader = new StringReader(text);
        var parser = new Parser(reader);
        try
        {
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            parser.Consume<MappingStart>();
            int depth = 1;
            while (depth > 0 && parser.Current != null)
            {
                ct.ThrowIfCancellationRequested();
                depth += parser.Current.NestingIncrease;
                parser.MoveNext();
            }
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
        }
        catch (YamlException e) { throw new InvalidDataException("Expected a YAML mapping.", e); }
    }
}
