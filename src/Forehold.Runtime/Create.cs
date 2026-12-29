using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Forehold.Runtime;

public sealed partial class RuntimeClient
{
    static Creation PrepareCreate(CreateOptions options, bool native)
    {
        static string Name(string name) => char.IsAsciiLetterOrDigit(Key(name)[0]) ? name : throw new ArgumentException();
        static string PathName(string path) => path.StartsWith('/') && !path.Contains('\0') ? path : throw new ArgumentException();
        static long? Nanos(TimeSpan? duration) => duration?.Ticks < 0
            ? throw new ArgumentException() : checked(duration?.Ticks * 100);

        Name(options.Name);
        if (options.Restart is not ("no" or "always" or "unless-stopped" or "on-failure")
            || options.MemoryBytes is < 6291456 || options.NanoCpus is <= 0) throw new ArgumentException();

        // Preserve loopback for legacy mappings. New mappings can inherit the
        // engine default or specify an explicit IPv4/IPv6 address.
        var ports = options.HostToContainerPorts.Select(p => new PublishedPort(p.Key, p.Value, HostIp: "127.0.0.1"))
            .Concat(options.Ports).ToArray();
        if (ports.Any(p => p.Container is < 1 or > 65535 || p.Host is < 1 or > 65535 ||
            p.Protocol is not ("tcp" or "udp") || p.HostIp != null && !IPAddress.TryParse(p.HostIp, out _)))
            throw new ArgumentException(nameof(options.Ports));

        var mounts = options.VolumeTargets.Select(v => new Mount("volume", Name(v.Key), PathName(v.Value), null))
            .Concat(options.Binds.Select(b => new Mount("bind", PathName(b.Source), PathName(b.Target), b.ReadOnly))).ToArray();
        var networks = options.Networks.Select(Name).ToArray();
        var env = options.Environment.ToDictionary();
        if (env.Any(e => string.IsNullOrEmpty(e.Key) || e.Key.IndexOfAny(['=', '\0']) >= 0 || e.Value.Contains('\0')))
            throw new ArgumentException(nameof(options.Environment));
        var cmd = options.Command.ToArray();
        if (cmd.Any(a => a == null || a.Contains('\0'))) throw new ArgumentException(nameof(options.Command));
        var h = options.Healthcheck;
        if (h != null && (h.Retries < 0 || h.Test.Any(a => a == null || a.Contains('\0')) ||
            h.Test is not (["NONE"] or ["CMD", _, ..] or ["CMD-SHELL", _])))
            throw new ArgumentException(nameof(options.Healthcheck));

        JsonElement json;
        if (native)
        {
            // Libpod uses OCI CPU quota/period in microseconds.
            var cpu = options.NanoCpus is long nanos ? new LinuxCPU(100000, Math.Max(1, nanos / 10000)) : null;
            var memory = options.MemoryBytes is long bytes ? new LinuxMemory(bytes) : null;
            var spec = new SpecGenerator(options.Name, options.ImageId, cmd.Length == 0 ? null : cmd, env,
                ports.Select(p => new PortMapping(p.HostIp, p.Host, p.Container, p.Protocol, 1)).ToArray(),
                mounts.Where(m => m.Type == "bind").Select(m => new OciMount(m.Type, m.Source, m.Target,
                    ["rbind", m.ReadOnly == true ? "ro" : "rw"])).ToArray(),
                mounts.Where(m => m.Type == "volume").Select(m => new NamedVolume(m.Source, m.Target, null)).ToArray(),
                networks.Length == 0 ? null : networks.ToDictionary(n => n, _ => new PerNetworkOptions()),
                h == null ? null : new(h.Test, Nanos(h.Interval), Nanos(h.Timeout), h.Retries,
                    Nanos(h.StartPeriod), Nanos(h.StartInterval)), options.Restart,
                cpu == null && memory == null ? null : new(cpu, memory));
            json = JsonSerializer.SerializeToElement(spec, Wire.Default.SpecGenerator);
        }
        else
        {
            var bindings = ports.GroupBy(p => $"{p.Container}/{p.Protocol}").ToDictionary(g => g.Key,
                g => g.Select(p => new PortBinding(p.HostIp, p.Host.ToString(CultureInfo.InvariantCulture))).ToArray());
            var body = new CreateBody(options.ImageId, cmd.Length == 0 ? null : cmd,
                env.Select(e => e.Key + "=" + e.Value).ToArray(),
                bindings.Keys.ToDictionary(k => k, _ => new Dictionary<string, string>()),
                new(bindings, mounts, new(options.Restart), options.NanoCpus, options.MemoryBytes),
                networks.Length == 0 ? null : new(networks.ToDictionary(n => n, _ => new EndpointSettings())),
                h == null ? null : new(h.Test, Nanos(h.Interval), Nanos(h.Timeout), h.Retries,
                    Nanos(h.StartPeriod), Nanos(h.StartInterval)));
            json = JsonSerializer.SerializeToElement(body, Wire.Default.CreateBody);
        }
        return new(options.ImageId, json, ports, options.Start);
    }
}
