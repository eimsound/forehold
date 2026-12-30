using System.Globalization;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class WriteReview
    {
        [State] internal partial bool Configure { get; set; }
        [State] internal partial string Arguments { get; set; } = "";
        [State] internal partial string Variables { get; set; } = "";
        [State] internal partial string Ports { get; set; } = "";
        [State] internal partial string Volumes { get; set; } = "";
        [State] internal partial string Restart { get; set; } = "no";
        [State] internal partial string Cpu { get; set; } = "";
        [State] internal partial string Memory { get; set; } = "";
        [State] internal partial string FormError { get; set; } = "";

        [State] internal partial string Binds { get; set; } = "";
        [State] internal partial string Networks { get; set; } = "";
        [State] internal partial string Health { get; set; } = "";
        [State] internal partial bool StartAfterCreate { get; set; }

        bool CanConfigure => action == RuntimeAction.Create && host.ConfigureCreate;

        Node CreateForm() => Column(
            CheckBox(EngineText("Customize container", "自定义容器设置"), () => Configure,
                v => { Configure = v; FormError = ""; }).Semantics(s => s.Expanded(Configure)).TestId("write-options"),
            Collapsible(() => Configure, () => Column(
                Text(EngineText("One entry per line, up to 32 each.", "每行一项，每栏最多 32 项。")).Color(Muted),
                CheckBox(EngineText("Start after creation", "创建后启动"), () => StartAfterCreate,
                    value => StartAfterCreate = value).TestId("write-start"),
                Row(TextArea(() => Binds, v => Binds = v).Header("Bind").Placeholder("/src:/dest:ro")
                        .Height(80).Grow().TestId("write-binds"),
                    TextArea(() => Networks, v => Networks = v).Header(Words.Network)
                        .Height(80).Grow().TestId("write-networks")).Gap(10),
                TextArea(() => Health, v => Health = v).Header("Healthcheck · argv")
                    .Placeholder("CMD-SHELL\ncurl -f localhost").Height(80).TestId("write-health"),
                Row(TextArea(() => Arguments, v => Arguments = v).Header(EngineText("Command arguments", "命令参数"))
                        .Placeholder("serve").MaxLength(4096).Height(86).Grow().TestId("write-command"),
                    TextArea(() => Variables, v => Variables = v).Header(Words.Environment)
                        .Placeholder("MODE=demo").MaxLength(4096).Height(86).Grow().TestId("write-env")).Gap(10),
                Row(TextArea(() => Ports, v => Ports = v).Header(EngineText("TCP/UDP · host → container", "TCP/UDP · 主机 → 容器"))
                        .Placeholder("127.0.0.1:8080:80/tcp").MaxLength(512).Height(86).Grow().TestId("write-ports"),
                    TextArea(() => Volumes, v => Volumes = v).Header(EngineText("Named volumes", "命名卷"))
                        .Placeholder("data:/app/data").MaxLength(4096).Height(86).Grow().TestId("write-volumes")).Gap(10),
                Row(Column(Caption(EngineText("Restart policy", "重启策略")),
                        OpaqueComboBox(() => Restart, v => Restart = v, ["no", "always", "unless-stopped", "on-failure"])
                            .TestId("write-restart")).Gap(4).Width(180),
                    TextField(() => Cpu, v => Cpu = v).Header(EngineText("CPU cores", "CPU 核数"))
                        .Placeholder("0.5").MaxLength(20).Grow().TestId("write-cpu"),
                    TextField(() => Memory, v => Memory = v).Header(Words.MemoryLimit + " (MiB)")
                        .Placeholder("≥ 6").MaxLength(13).Grow().TestId("write-memory"))
                    .Gap(10).AlignItems(Align.End)).Gap(8),
                ExpanderStyles.ExpandMotion, ExpanderStyles.CollapseMotion).Enabled(() => Configure),
            Show(() => FormError.Length > 0, () => Text(() => FormError).Color(ThemeColors.Critical).Wrap()
                .TestId("write-form-error"))).Gap(8);

        CreateOptions ReadOptions()
        {
            var env = new Dictionary<string, string>();
            var ports = new List<PublishedPort>();
            var binds = new List<BindMount>();
            var volumes = new Dictionary<string, string>();

            static string[] Lines(string text)
            {
                var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 32 || lines.Any(line => line.Any(char.IsControl)))
                    throw new ArgumentException(EngineText("Use up to 32 lines without control characters.",
                        "每栏最多 32 行，请勿输入控制字符。"));
                return lines;
            }

            foreach (var line in Lines(Variables))
            {
                var i = line.IndexOf('=');
                if (i is < 1 or > 255 || !env.TryAdd(line[..i], line[(i + 1)..]))
                    throw new ArgumentException(EngineText("Use unique KEY=value entries.", "请使用 KEY=value，变量名不能重复。"));
            }

            static bool Port(string text, out int port) =>
                int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
            foreach (var line in Lines(Ports))
            {
                var parts = line.Split('/');
                var fields = parts[0].Split(':');
                if (parts.Length > 2 || fields.Length < 2 || !Port(fields[^2], out var from) || !Port(fields[^1], out var to))
                    throw new ArgumentException("[IP:]host:container[/tcp|udp]");
                ports.Add(new(from, to, parts.Length == 2 ? parts[1] : "tcp",
                    fields.Length == 2 ? null : string.Join(':', fields[..^2]).Trim('[', ']')));
            }
            foreach (var line in Lines(Binds))
            {
                var parts = line.Split(':');
                if (parts.Length is < 2 or > 3 || parts.Length == 3 && parts[2] is not ("ro" or "rw"))
                    throw new ArgumentException("/source:/destination[:ro]");
                binds.Add(new(parts[0], parts[1], parts.Length == 3 && parts[2] == "ro"));
            }
            foreach (var line in Lines(Volumes))
            {
                if (line.Split(':') is not [var name, var path] || name.Length is 0 or > 255 || name.Contains('/') ||
                    !path.StartsWith('/') || volumes.ContainsValue(path) || !volumes.TryAdd(name, path))
                    throw new ArgumentException(EngineText("Use unique volume:/absolute/path entries.",
                        "请使用 卷名:/绝对路径，卷名和路径不能重复。"));
            }

            long? cpu = null, memory = null;
            if (Cpu.Length > 0)
            {
                if (!decimal.TryParse(Cpu, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cores) ||
                    cores <= 0 || cores > long.MaxValue / 1_000_000_000m ||
                    cores * 1_000_000_000m % 1 != 0)
                    throw new ArgumentException(EngineText("Enter positive CPU cores, e.g. 0.5.", "请输入正数 CPU 核数，例如 0.5。"));
                cpu = (long)(cores * 1_000_000_000m);
            }
            if (Memory.Length > 0)
            {
                if (!long.TryParse(Memory, NumberStyles.None, CultureInfo.InvariantCulture, out var mib) ||
                    mib is < 6 or > long.MaxValue / 1048576)
                    throw new ArgumentException(EngineText("Enter whole MiB, at least 6.", "请输入整数 MiB，最少为 6。"));
                memory = mib * 1048576;
            }
            return new(Input, selection!.Id, Lines(Arguments), env, new Dictionary<int, int>(), volumes,
                Restart, cpu, memory, StartAfterCreate)
            {
                Binds = binds, Ports = ports, Networks = Lines(Networks),
                Healthcheck = Lines(Health) is { Length: > 0 } test ? new(test) : null
            };
        }
    }
}
