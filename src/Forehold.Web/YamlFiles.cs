namespace Forehold.Desktop;

internal static class YamlFiles
{
    internal static async Task<Stream> OpenProject(FileItem file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return await file.OpenReadAsync(token);
    }

    internal static async Task<bool> ExportProject(string name, string text, Func<bool> current, CancellationToken token) =>
        await FilePicker.Save(new() { SuggestedName = name, Types = [new("YAML", "yaml", "yml")] }, text, token) != null;

    internal static Task<bool> ExportManifest(string name, string text, Func<bool> current, CancellationToken token) =>
        ExportProject(name, text, current, token);
}
