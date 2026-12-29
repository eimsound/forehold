using System.Collections.Immutable;
using System.Text.Json;

namespace Forehold.Projects;

public enum State { Unavailable, Ready, Unsupported, TrustRequired, ReadOnly, Invalid, Stale, Cancelled, Unknown }
public enum Operation { Start, Stop, Restart }
public sealed record Result<T>(Guid Generation, State State, T? Value = default) where T : class;
public sealed record Instance(string Id, string Status, string? Health, string? Project,
    string? Service, string? Number, bool? OneOff)
{
    public string? Name { get; internal init; }
    public bool MatchesBinding { get; internal init; }
}
public sealed record Snapshot(ImmutableArray<string> Services, ImmutableArray<Instance> Instances);
public sealed record Preview(Guid Ticket, DateTimeOffset Expires, Operation Operation,
    ImmutableArray<Instance> Targets);
public sealed record Outcome(int? ExitCode, Result<Snapshot> Reconciliation);

public sealed partial class Projects
{
    readonly Guid generation;
    readonly CancellationToken lifetime;
    readonly Cli cli;
    readonly bool writable;
    readonly Func<bool>? socketCurrent;
    readonly TimeProvider clock;
    readonly object gate = new();
    Plan? pending;
    sealed record Plan(Binding Binding, Preview Preview, string Fingerprint, long Created, bool WholeProject);
    sealed record Observation(Snapshot Snapshot, string Fingerprint);
    sealed class Failure(State state) : Exception { public State State => state; }

    public Projects(Guid generation, CancellationToken lifetime, bool writable = false,
        Cli? cli = null, TimeProvider? clock = null, Func<bool>? socketCurrent = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(generation, Guid.Empty);
        this.generation = generation;
        this.lifetime = lifetime;
        this.writable = writable;
        this.socketCurrent = socketCurrent;
        this.cli = cli ?? Local.Run;
        this.clock = clock ?? TimeProvider.System;
    }

    static void Require(bool valid, State state = State.Invalid)
    {
        if (!valid) throw new Failure(state);
    }

    static bool Name(string? s) => !string.IsNullOrEmpty(s) && char.IsAsciiLetterOrDigit(s[0])
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    static string Absolute(string path)
    {
        Require(Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path &&
            !path.Any(char.IsControl));
        return path;
    }

    async Task<Result<T>> Guard<T>(Func<CancellationToken, Task<T>> read, CancellationToken token) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var ct = timeout.Token;
            ct.ThrowIfCancellationRequested();
            var value = await Task.Run(() => read(ct), ct).WaitAsync(ct);
            timeout.Token.ThrowIfCancellationRequested();
            return new(generation, State.Ready, value);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException) { return new(generation, State.Invalid); }
        catch (PlatformNotSupportedException) { return new(generation, State.Unsupported); }
        catch (Failure e) { return new(generation, e.State); }
        catch (OperationCanceledException) { return new(generation, State.Cancelled); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException
            or System.ComponentModel.Win32Exception) { return new(generation, State.Unsupported); }
        catch (Exception) { return new(generation, State.Unavailable); }
    }

    async Task<string> Run(string exe, string cwd, string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(socketCurrent?.Invoke() != false, State.Stale);
        var result = await cli(Absolute(exe), cwd, args, ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        Require(result.ExitCode == 0, State.Unavailable);
        return result.Output;
    }

    static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
            ? value.GetString() : null;

    public Task<Result<Snapshot>> AppleAsync(string executable, CancellationToken token = default) =>
        Guard(async ct =>
        {
            Require(Path.GetFileName(executable) == "container");
            Require(OperatingSystem.IsMacOS() || cli != Local.Run, State.Unsupported);
            using var doc = JsonDocument.Parse(await Run(executable, "/", ["list", "--all", "--format", "json"], ct));
            var members = doc.RootElement.EnumerateArray().Select(item =>
            {
                var id = Field(item, "id") ?? Field(item.GetProperty("configuration"), "id");
                var status = Field(item, "status") ?? Field(item, "state");
                Require(Name(id) && Name(status), State.Unsupported);
                return new Instance(id!, status!, null, null, null, null, null);
            });
            return new Snapshot([], [.. members]);
        }, token);

    public Task<Result<Snapshot>> NerdctlAsync(string executable, string socket, string ns,
        CancellationToken token = default) => Guard(async ct =>
    {
        Require(Path.GetFileNameWithoutExtension(executable).Equals("nerdctl", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(executable).ToLowerInvariant() is "" or ".exe" && Name(ns));
        var members = await Inventory(executable, Path.GetPathRoot(executable)!, ["--address", Binding.Endpoint(socket), "--namespace", ns], null, ct);
        return new Snapshot([], members);
    }, token);

    async Task<ImmutableArray<Instance>> Inventory(string exe, string cwd, string[] prefix,
        Binding? binding, CancellationToken ct, string[]? exact = null)
    {
        var project = binding?.Project;
        string[] filter = project == null ? [] : ["--filter", "label=com.docker.compose.project=" + project];
        var ids = exact ?? (await Run(exe, cwd, [.. prefix, "ps", "--all", "--quiet", "--no-trunc", .. filter], ct))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length == 0) return [];
        Require(ids.Distinct().Count() == ids.Length &&
            ids.All(id => Name(id) && (project == null || binding?.Provider == "nerdctl" || id.Length == 64 && id.All(char.IsAsciiHexDigitLower))), State.Unsupported);
        // Bound both command-line length and per-process inspect output, not the inventory.
        var result = new List<Instance>(ids.Length);
        foreach (var batch in ids.Chunk(64))
        {
            using var doc = JsonDocument.Parse(await Run(exe, cwd, [.. prefix, "container", "inspect", .. batch], ct));
            UniqueKeys(doc.RootElement);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = Field(item, "Id") ?? Field(item, "ID");
                var state = item.GetProperty("State");
                var labels = item.GetProperty("Config").GetProperty("Labels");
                string? Label(string key) => Field(labels, "com.docker.compose." + key);
                var owner = Label("project");
                Require(project == null || owner == project, State.Stale);
                var status = Field(state, "Status");
                Require(Name(status) && id != null, State.Unsupported);
                var name = Field(item, "Name")?.TrimStart('/');
                var healthStatus = state.TryGetProperty("Health", out var health) ? Field(health, "Status") : null;
                if (binding != null || exact != null)
                    Require((name == null || name.Length <= 255 && Name(name)) && status!.Length <= 64 &&
                        (healthStatus == null || healthStatus.Length <= 64 && Name(healthStatus)), State.Unsupported);
                result.Add(new(id!, status!, healthStatus,
                    owner, Label("service"), Label("container-number"),
                    bool.TryParse(Label("oneoff"), out var once) ? once : null)
                {
                    Name = name,
                    MatchesBinding = binding != null && (binding.Files.IsEmpty ||
                        (Label("project.working_dir") is not string dir || dir == binding.Directory) &&
                        (Label("project.config_files") is not string paths || paths == string.Join(",", binding.Files)))
                });
            }
        }
        Require(ids.Order(StringComparer.Ordinal).SequenceEqual(result.Select(x => x.Id).Order(StringComparer.Ordinal)), State.Stale);
        return [.. result.OrderBy(x => x.Id, StringComparer.Ordinal)];
    }

    static async Task VerifyEngine(Binding b, Func<string[], Task<string>> run)
    {
        // containerd has no Docker daemon ID. Its identity is the selected address
        // and namespace, guarded by the session's socket fingerprint.
        if (b.Provider == "nerdctl") return;
        if (b.Provider == "podman")
        {
            var info = await run([.. b.Host, "info", "--format", "json"]);
            using var json = JsonDocument.Parse(info);
            var host = json.RootElement.GetProperty("host");
            var store = json.RootElement.GetProperty("store");
            var id = Uri.EscapeDataString(host.GetProperty("hostname").GetString()!) + "/" +
                Uri.EscapeDataString(store.GetProperty("graphRoot").GetString()!) + "/" +
                host.GetProperty("security").GetProperty("rootless").GetBoolean();
            Require(id == b.EngineId, State.Stale);
            return;
        }
        var engine = await run([.. b.Host, "info", "--format", "{{.ID}}"]);
        Require(engine.Trim() == b.EngineId, State.Stale);
    }

    static string WorkingDirectory(Binding b) =>
        Directory.Exists(b.Directory) ? b.Directory : Path.GetDirectoryName(b.Docker)!;

    async Task<Observation> Observe(Binding b, CancellationToken ct, bool replicasOnly, string? expectedPin = null)
    {
        var cwd = WorkingDirectory(b);
        var pin = Inputs(b, ct, replicasOnly);
        Require(expectedPin == null || pin == expectedPin, State.Stale);
        Task<string> Query(string[] args) => Run(b.Docker, cwd, args, ct);
        await VerifyEngine(b, Query);
        ImmutableArray<string> services = [];
        if (!replicasOnly)
        {
            var config = await Query(b.Compose(["config", "--format", "json"]));
            using var doc = Config(config, b.Project);
            services = [.. doc.RootElement.GetProperty("services").EnumerateObject().Select(s => s.Name)];
        }
        var members = await Inventory(b.Docker, cwd, b.Host, b, ct);
        await VerifyEngine(b, Query);
        Require(pin == Inputs(b, ct, replicasOnly), State.Stale);
        if (replicasOnly)
            services = [.. members.Select(m => m.Service).OfType<string>().Distinct()];
        return new(new(services, members), pin);
    }

    public Task<Result<Snapshot>> ReadAsync(Binding binding, bool trusted = false, CancellationToken token = default) =>
        Guard(async ct =>
        {
            Require(trusted, State.TrustRequired);
            var replicasOnly = binding.Files.IsDefaultOrEmpty;
            return (await Observe(binding.Resolve(replicasOnly), ct, replicasOnly)).Snapshot;
        }, token);

    public Task<Result<Preview>> PreviewAsync(Binding binding, Operation operation, IEnumerable<string> services,
        bool trusted = false, CancellationToken token = default, bool wholeProject = false) => Guard(async ct =>
    {
        Require(writable, State.ReadOnly);
        var names = services.ToArray();
        Require(Enum.IsDefined(operation) && (wholeProject ? names.Length == 0 : names.Length > 0) &&
            names.All(Name) && names.Distinct().Count() == names.Length);
        Require(trusted, State.TrustRequired);
        binding = binding.Resolve(replicasOnly: true);
        var observation = await Observe(binding, ct, replicasOnly: true);
        var selected = names.ToHashSet(StringComparer.Ordinal);
        var targets = observation.Snapshot.Instances.Where(x => x.OneOff != true &&
            (wholeProject || x.Service != null && selected.Contains(x.Service))).ToImmutableArray();
        Require(targets.Length > 0 && targets.All(x => Name(x.Service)) &&
            (wholeProject || selected.SetEquals(targets.Select(t => t.Service!))), State.Unsupported);
        var preview = new Preview(Guid.NewGuid(), clock.GetUtcNow().AddMinutes(1), operation, targets);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            pending = new(binding, preview with { Targets = [.. targets.ToArray()] }, observation.Fingerprint, clock.GetTimestamp(), wholeProject);
        }
        return preview;
    }, token);

    public async Task<Result<Outcome>> ConfirmAsync(Guid ticket, CancellationToken token = default)
    {
        Plan plan;
        lock (gate)
        {
            if (pending == null || pending.Preview.Ticket != ticket) return new(generation, State.Stale);
            plan = pending;
            pending = null;
        }
        var b = plan.Binding;
        var p = plan.Preview;
        bool Expired() => clock.GetElapsedTime(plan.Created) >= TimeSpan.FromMinutes(1) || clock.GetUtcNow() >= p.Expires;
        if (Expired()) return new(generation, State.Stale);
        var check = await Guard(ct => Observe(b, ct, replicasOnly: true, expectedPin: plan.Fingerprint), token);
        if (check.Value is not { } current) return new(generation, check.State == State.Cancelled ? State.Cancelled : State.Stale);
        var selected = p.Targets.Select(t => t.Service).ToHashSet(StringComparer.Ordinal);
        var targets = current.Snapshot.Instances.Where(x => x.OneOff != true && (plan.WholeProject || selected.Contains(x.Service)));
        if (current.Fingerprint != plan.Fingerprint || !targets.SequenceEqual(p.Targets) || Expired())
            return new(generation, State.Stale);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (timeout.IsCancellationRequested) return new(generation, State.Cancelled);
        // Only this last pin check is known to precede dispatch. A missing socket can throw.
        bool currentSocket;
        try { currentSocket = socketCurrent?.Invoke() ?? true; }
        catch (Exception) { return new(generation, State.Stale); }
        if (!currentSocket || Expired()) return new(generation, State.Stale);
        int? code = null;
        try
        {
            var ct = timeout.Token;
            foreach (var batch in p.Targets.Chunk(128))
            {
                code = null;
                ct.ThrowIfCancellationRequested();
                if (socketCurrent?.Invoke() == false) break;
                code = (await Task.Run(() => cli(b.Docker, WorkingDirectory(b), [.. b.Host, "container",
                    p.Operation.ToString().ToLowerInvariant(), .. batch.Select(t => t.Id)], ct), ct)
                    .WaitAsync(ct)).ExitCode;
                if (code != 0) break;
            }
            if (timeout.IsCancellationRequested) code = null;
        }
        catch (Exception) { /* A partial change is possible. */ }
        var after = await Guard(async ct =>
        {
            var cwd = WorkingDirectory(b);
            Task<string> Query(string[] args) => Run(b.Docker, cwd, args, ct);
            await VerifyEngine(b, Query);
            var instances = await Inventory(b.Docker, cwd, b.Host, null, ct, [.. p.Targets.Select(t => t.Id)]);
            await VerifyEngine(b, Query);
            return new Snapshot([.. p.Targets.Select(t => t.Service!).Distinct()], instances);
        }, CancellationToken.None);
        return new(generation, code == 0 && after.State == State.Ready ? State.Ready : State.Unknown, new(code, after));
    }
}
