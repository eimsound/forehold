using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [State] internal partial string[] ConfigPaths { get; set; } = [];
    static string? LiveServer => WebApi.LiveServer;
    ClusterWorkspace NewWorkspace() => new(tasks);
    Task CloseServerWorkspace() => WebApi.CloseWorkspaceAsync(tasks);

    async Task SignOut()
    {
        if (IsActiveWorkspace && await CloseAsync()) await WebApi.Logout();
    }

    async Task<Avatar?> PickAvatarAsync(CancellationToken token)
    {
        var bytes = await DesktopFiles.PickAvatar();
        if (bytes.Length == 0 || !IsMounted) return null;
        var decoder = App.Current.ImageDecoder ?? throw new NotSupportedException();
        return await AvatarImage.Decode(bytes, decoder, token);
    }
}
