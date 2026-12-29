namespace Forehold.Desktop.Installation;

// Only these four choices can supply a launcher destination. Never parse display text or host data.
internal sealed class ManualGuide
{
    internal Uri Page { get; }
    internal string PackageAdvice { get; }
    internal string? Alternative { get; }
    internal string? MachineSteps { get; }
    internal string Connection { get; }
    internal const string Init = "podman machine init";
    internal const string Start = "podman machine start";
    internal const string Inspect = "podman machine inspect";

    internal string NextSteps => $"{Page.AbsoluteUri}\n{PackageAdvice}\n" +
        (Alternative == null ? "" : Alternative + "\n") +
        (MachineSteps == null ? "" : $"{MachineSteps}\n{Init}\n{Start}\n{Inspect}\n") + Connection;

    internal ManualGuide(InstallEngine engine, Platform platform)
    {
        Page = new((engine, platform) switch
        {
            (InstallEngine.Docker, Platform.Mac) => "https://docs.docker.com/desktop/setup/install/mac-install/",
            (InstallEngine.Docker, Platform.Windows) => "https://docs.docker.com/desktop/setup/install/windows-install/",
            (InstallEngine.Podman, Platform.Mac) => "https://podman.io/docs/installation#macos",
            (InstallEngine.Podman, Platform.Windows) => "https://podman.io/docs/installation#windows",
            _ => throw new ArgumentOutOfRangeException()
        });

        bool mac = platform == Platform.Mac;
        if (mac)
        {
            PackageAdvice = Chinese ? "手动备选方案，请先核对 Homebrew 软件源。"
                : "Manual alternative. Check the Homebrew source first.";
            Alternative = engine == InstallEngine.Docker ? "brew install --cask docker-desktop" : "brew install podman";
        }
        else if (engine == InstallEngine.Podman)
        {
            PackageAdvice = Chinese ? "手动备选方案，请先核对 App Installer 和 WinGet 软件源。"
                : "Manual alternative. Check App Installer and the WinGet source first.";
            Alternative = "winget install --id RedHat.Podman --exact --source winget --no-upgrade --interactive";
        }
        else
            PackageAdvice = Chinese ? "请使用官方安装器，WinGet 清单可能代为接受许可。"
                : "Use the vendor installer. WinGet manifests may accept licenses for you.";

        if (engine == InstallEngine.Docker)
        {
            Connection = mac ? Words.DockerDesktopSocketHint : Words.DockerDesktopPipeHint;
            return;
        }

        MachineSteps = Chinese ? "仅在首次创建默认虚拟机时执行 init（会下载镜像），仅在停止时执行 start。用 inspect 核对端点。"
            : "For the default machine, use init only to create it (downloads an image), start only if stopped, then inspect the endpoint.";
        Connection = mac ? Words.PodmanSocketHint : Words.PodmanPipeHint;
    }
}
