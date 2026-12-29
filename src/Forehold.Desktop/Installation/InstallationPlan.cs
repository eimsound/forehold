namespace Forehold.Desktop.Installation;

public enum InstallEngine { Docker = 1, Podman }
public enum InstallationMode { Unavailable, Manual, Executable }

internal enum Platform { Unsupported, Apt, Dnf, Windows, Mac }
internal sealed record TerminalDisplay(string Home, string? RuntimeDirectory, string? Wayland, string? X11, string? Authority);
internal sealed record LocalSystem(Platform Platform, string Name, string? Tool = null, TerminalDisplay? Terminal = null);
internal sealed class InstallCommand(string description, string file, params string[] arguments)
{
    internal string Description { get; } = description;
    internal string File { get; } = file;
    internal IReadOnlyList<string> Arguments { get; } = Array.AsReadOnly(arguments);
    internal string Display => File + " " + string.Join(' ', Arguments);
}

/// <summary>Keep this exact instance in the desktop dialog. Only Commands are dispatched, never guidance.</summary>
public sealed class InstallationPlan
{
    public InstallEngine Engine { get; }
    public InstallationMode Mode { get; }
    public string Target { get; }
    public string Source { get; }
    public string Prerequisites { get; }
    public string Privilege { get; }
    public string Impact { get; }
    public string NextSteps { get; }
    public IReadOnlyList<string> Commands { get; }
    public DateTimeOffset? ExpiresAt { get; }
    public string Cancellation => Mode != InstallationMode.Executable ? Words.NoCommands
        : System.Terminal != null
            ? Words.TerminalCancellation
            : Words.PolkitCancellation;

    internal ManualGuide? Guide { get; private init; }
    internal LocalSystem System { get; }
    internal IReadOnlyList<InstallCommand> Steps { get; }

    private InstallationPlan(InstallEngine engine, LocalSystem system, InstallationMode mode,
        string source, string prerequisites, string privilege, string impact, string nextSteps,
        DateTimeOffset? expiresAt = null, params InstallCommand[] steps)
    {
        Engine = engine;
        System = system;
        Mode = mode;
        Target = Words.LocalInstallTarget(engine.ToString(), system.Name);
        Source = source;
        Prerequisites = prerequisites + (mode == InstallationMode.Unavailable ? "" :
            engine == InstallEngine.Podman
                ? Words.LibpodRequirement
                : Words.DockerApiRequirement);
        Privilege = privilege;
        Impact = impact;
        NextSteps = nextSteps;
        ExpiresAt = expiresAt;
        Steps = Array.AsReadOnly(steps);
        Commands = Array.AsReadOnly(Array.ConvertAll(steps, step => step.Display));
    }

    internal static InstallationPlan Create(InstallEngine engine, LocalSystem host, DateTimeOffset expires)
    {
        bool docker = engine == InstallEngine.Docker;
        if (host.Platform is Platform.Mac or Platform.Windows)
        {
            bool mac = host.Platform == Platform.Mac;
            var guide = new ManualGuide(engine, host.Platform);
            string source = mac
                ? (Chinese ? "官方安装器或 " : "Official installer or ") + Words.HomebrewSource
                : docker ? Words.WindowsDockerSource : Words.WindowsPodmanSource;
            string prerequisites = Words.VmRequirements + (mac ? Words.PreferVendorInstaller : Words.WslSetup);
            if (docker) prerequisites += (Chinese ? "" : " ") + Words.DockerLicense;
            return new(engine, host, InstallationMode.Manual, source, prerequisites,
                mac ? Words.MacAuthorization : Words.WindowsAuthorization, Words.VmImpact, guide.NextSteps) { Guide = guide };
        }

        if (host.Platform is not (Platform.Apt or Platform.Dnf))
            return new(engine, host, InstallationMode.Unavailable, Words.NoPlanAvailable,
                Words.SupportedPlatforms,
                Words.NoAuthorizationRequired, Words.NoActionTaken, Words.ManualSetup);

        bool apt = host.Platform == Platform.Apt;
        string package = docker ? (apt ? "docker.io" : "moby-engine") : "podman";
        var manager = apt ? "APT" : "DNF5";
        string sourceName = Words.PackageSource(host.Name, manager, package) +
            (docker ? Words.MobySource : "");
        string requirements = Words.LinuxRequirements +
            (host.Name.StartsWith("Ubuntu", StringComparison.Ordinal) ? Words.EnableUniverseFirst : "");
        if (!docker)
            requirements += host.Name switch
            {
                "Ubuntu 24.04" or "Debian 12" => Words.Podman4Incompatible,
                "Ubuntu 22.04" => Words.Podman3Incompatible,
                "Fedora 45" => Words.Podman6Incompatible,
                _ => ""
            };
        string connect = docker
            ? Words.DockerNextSteps
            : Words.PodmanNextSteps;
        string impact = Words.PackageImpact +
            (apt ? "" : Words.DnfKeys);
        if (host.Tool == null)
            return new(engine, host, InstallationMode.Manual, sourceName, requirements,
                Words.NoTrustedInstaller, impact,
                Words.AskAdministrator(package) + connect);

        if (host.Terminal != null)
        {
            string[] args = apt ? ["install", "--no-remove", package] : ["install", package];
            return new(engine, host, InstallationMode.Executable, sourceName,
                requirements + Words.KonsoleRequirements + (apt ? Words.AptIndexHint : ""),
                Words.SudoAuthorization,
                impact + (apt ? Words.AbortOnRemoval : "") +
                Words.TerminalConfirmation,
                connect, expires, new InstallCommand(Words.OpeningKonsole,
                    "/usr/bin/konsole", ["--builtin-profile", "--separate", "--hold", "-e", "/usr/bin/sudo", "--", host.Tool, .. args]));
        }

        InstallCommand Elevated(string title, params string[] args) =>
            new(title, "/usr/bin/pkexec", ["--disable-internal-agent", host.Tool, .. args]);
        return new(engine, host, InstallationMode.Executable, sourceName, requirements + Words.PolkitRequirement,
            Words.PolkitAuthorization,
            Words.CacheRefresh + impact +
            (apt ? Words.AbortOnRemoval : ""),
            connect, expires, apt ?
            [
                Elevated(Words.RefreshPackageIndex, "update", "--error-on=any"),
                Elevated(Words.InstallDependencies(package), "install", "--assume-yes", "--no-remove", package)
            ] : [Elevated(Words.InstallDependencies(package), "install", "--assumeyes", package)]);
    }
}
