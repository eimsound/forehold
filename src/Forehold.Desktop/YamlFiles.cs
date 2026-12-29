using System.Text;
using Forehold.Desktop.Manifests;

namespace Forehold.Desktop;

internal static class YamlFiles
{
    internal static async Task<Stream> OpenProject(FileItem file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsLinux())
        {
            var path = file.LocalPath;
            if (path == null || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
                throw new InvalidDataException();
            return new FileStream(ManifestFile.Regular(path), FileAccess.Read);
        }
        return await file.OpenReadAsync(token);
    }

    internal static async Task<bool> ExportProject(string name, string text, Func<bool> current, CancellationToken token)
    {
        var folder = await FilePicker.PickFolder(new() { Title = Words.ChooseExportFolder(name) }, token);
        if (folder == null || !current()) return false;
        if (folder.LocalPath is not { } path || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
            throw new NotSupportedException();
        await Task.Run(() =>
        {
            using var directory = OperatingSystem.IsLinux() ? ManifestFile.Directory(path) : null;
            var destination = directory == null ? Path.Combine(path, name) : $"/proc/self/fd/{directory.Fd()}/{name}";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            token.ThrowIfCancellationRequested();
            using var output = new FileStream(destination, options);
            output.Write(ProjectCheck.Utf8.GetBytes(text));
            output.Flush(true);
            GC.KeepAlive(directory);
        }, token);
        return true;
    }

    internal static async Task<bool> ExportManifest(string name, string text, Func<bool> current, CancellationToken token)
    {
        if (!FilePicker.CanPickFolder) throw new NotSupportedException();
        var folder = await FilePicker.PickFolder(new() { Title = Words.ChooseExportFolder(name) }, token);
        if (folder == null || !current()) return false;
        var path = folder.LocalPath ?? throw new NotSupportedException();
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
            throw new NotSupportedException();
        await Task.Run(() =>
        {
            if (!OperatingSystem.IsLinux()) throw new NotSupportedException();
            var bytes = new UTF8Encoding(false, true).GetBytes(text);
            using var directory = ManifestFile.Directory(path);
            token.ThrowIfCancellationRequested();
            using var output = new FileStream($"/proc/self/fd/{directory.Fd()}/{name}", new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            output.Write(bytes);
            output.Flush(true);
            GC.KeepAlive(directory);
        }, token);
        return true;
    }
}
