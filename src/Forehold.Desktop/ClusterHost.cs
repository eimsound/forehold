using Forehold.Desktop.Cluster;
using Fuju.Imaging;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    ClusterWorkspace NewWorkspace() => new(tasks);

    async Task PickConfig()
    {
        var id = previewId;
        try
        {
            var file = await FilePicker.PickFile();
            if (file == null || !AtConnection(ConnectionStep.Kubernetes) || id != previewId) return;
            if (file.LocalPath == null) { FormError = Words.SelectLocalFile; return; }
            ResetImport(file.LocalPath);
            await PreviewConfig();
        }
        catch { if (id == previewId && IsMounted) FormError = Words.PickerFailed; }
    }

    async Task<Avatar?> PickAvatarAsync(CancellationToken token)
    {
        if (!FilePicker.IsSupported) throw new NotSupportedException();
        var file = await FilePicker.PickFile(new() { Types = [new("PNG, JPEG, WebP", "png", "jpeg", "jpg", "webp")] }, token);
        if (file == null || !IsMounted) return null;
        if (file.LocalPath is not { } path || !Path.IsPathFullyQualified(path) || path is ['/' or '\\', '/' or '\\', ..])
            throw new InvalidDataException();
        var bytes = await Task.Run(async () =>
        {
            await using var input = await file.OpenReadAsync(token);
            return await AvatarImage.Read(input, token);
        }, token);
        IImageDecoder decoder = PngDecoder.IsPng(bytes) ? new PngDecoder() :
            App.Current.ImageDecoder ?? throw new NotSupportedException();
        return await Task.Run(() => AvatarImage.Decode(bytes, decoder, token), token);
    }
}
