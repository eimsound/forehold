using Forehold.Desktop.Cluster;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    [System.Runtime.InteropServices.JavaScript.JSImport("globalThis.forehold.openForward")]
    private static partial void OpenForward(string url);

    Node ForwardLink(ForwardHandle handle)
    {
        var path = cluster!.Connection!.ForwardUrl(handle.Token);
        return Row(Button(LocalText("Open proxy", "打开代理"), () => OpenForward(path)).TestId("forward-open"),
            Text(path).MaxLines(1).ToolTip(path).SelectionArea().Grow().TestId("forward-url")).Gap(6).Grow();
    }

    static string ServerLoopback => Chinese
        ? "在服务器的 127.0.0.1 上监听随机端口，并生成需要登录的浏览器地址。浏览器所在设备不会开启端口。服务器上的其他进程也能访问。"
        : "Opens a random port on the server’s loopback interface and creates an authenticated browser URL. Other processes on that server can connect.";

    async Task CheckServerForwards()
    {
        if (cluster?.Connection is not { } connection || Browser is not { } owner || !Live(owner)) return;
        var before = Forwards;
        try
        {
            var running = await connection.Running();
            if (Live(owner) && before == Forwards)
                Forwards = [.. before.Where(h => running.Contains(h.Token))];
        }
        catch { if (Live(owner)) Notice = Words.StopUnverified; }
        finally { UpdateTasks(); }
    }

    Node ServerConfigPicker()
    {
        async Task LoadCatalog()
        {
            if (Previewing || Saving) return;
            ConfigPaths = [];
            ResetImport("");
            var id = previewId;
            Previewing = true;
            try
            {
                var paths = await ClusterWorkspace.Catalog(Unmounted);
                if (id != previewId || !IsMounted || !AtConnection(ConnectionStep.Kubernetes)) return;
                ConfigPaths = paths.Where(SafeText).ToArray();
                if (ConfigPaths.Length == 0) FormError = Words.NoClustersToAdd;
            }
            catch { if (id == previewId && IsMounted) FormError = Words.ConfigPreviewFailed; }
            finally { if (id == previewId && IsMounted) Previewing = false; }
        }
        return Column(Text(Chinese ? "按服务器路径导入。仅保存路径和上下文，不上传文件或连接集群。"
                : "Import by server path. Only the path and context are saved. No upload or cluster connection.")
                .Wrap().FontSize(12).Color(Muted),
            Row(TextField(() => DraftPath, value => { if (DraftPath != value) ResetImport(value); })
                    .MaxLength(2048).Placeholder(Words.AbsoluteKubeconfigPath).Grow().TestId("config-path"),
                Button(Chinese ? "已保存路径" : "Saved paths", LoadCatalog),
                Button(Words.Preview, PreviewConfig).TestId("preview")).Gap(8),
            Show(() => ConfigPaths.Length > 0 && Preview == null, () =>
                ListView(() => ConfigPaths, p => p, p => Text(p).MaxLines(1).ToolTip(p))
                    .ItemHeight(32).Selects(SelectionMode.None).OnItemInvoked(ResetImport)
                    .TypeAheadText(p => p).AccessibleName(Chinese ? "已保存路径" : "Saved paths")
                    .Height(() => Math.Min(4, ConfigPaths.Length) * 32)))
            .Enabled(() => !Previewing).Gap(8);
    }
}
