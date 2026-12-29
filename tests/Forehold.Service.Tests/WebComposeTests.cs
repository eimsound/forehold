using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Desktop.Manifests;
using Forehold.Runtime;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebComposeTests : IAsyncLifetime
{
    const string Source = "services:\n  web:\n    image: demo:1\n    ports: [\"8080:80\"]\n";
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("webcompose-");
    readonly CancellationTokenSource stop = new();
    readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    string PathOf(string name) => Path.Combine(root.FullName, name);
    string SocketPath => PathOf("fixture.sock");
    string FilePath => PathOf("site.yaml");
    string Ran => PathOf("stdin");
    volatile string identity = "fixture";
    int probes;
    TaskCompletionSource? disconnected;
    Task serving = Task.CompletedTask;
    ComposeGateway gateway = null!;

    public Task InitializeAsync()
    {
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen();
        serving = Serve(stop.Token);
        File.WriteAllText(FilePath, Source.Replace("\n", "\r\n"), new UTF8Encoding(true));
        File.WriteAllText(PathOf("test.env"), "PRIVATE=hidden");
        File.WriteAllText(PathOf("docker"), "#!/bin/sh\ncat > stdin\nprintf '%s\\n' \"$@\" > args\necho hidden\nexit 7\n");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(PathOf("docker"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        gateway = new(new ServerProfiles(new([Profile.ForTarget(new SocketTarget(SocketKind.Docker), SocketPath)])));
        return Task.CompletedTask;
    }

    async Task Serve(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var socket = await listener.AcceptAsync(token);
            using var stream = new NetworkStream(socket);
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(token);
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            Interlocked.Increment(ref probes);
            var body = request!.Split(' ')[1] switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.45"}""",
                "/v5.0.0/libpod/info" => """
                    {"version":{"APIVersion":"5.4.2"},"host":{"hostname":"host","security":{"rootless":true}},"store":{"graphRoot":"/var/lib/containers"}}
                    """,
                "/v1.45/info" => new JsonObject { ["ID"] = identity }.ToJsonString(),
                _ => throw new InvalidOperationException()
            };
            var observe = request.StartsWith("GET /v1.45/info ") ? disconnected : null;
            var connection = observe == null ? "close" : "keep-alive";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: {connection}\r\n\r\n{body}"), token);
            if (observe != null)
            {
                Assert.Null(await reader.ReadLineAsync(token));
                observe.SetResult();
            }
        }
    }

    public async Task DisposeAsync()
    {
        await gateway.DisposeAsync();
        stop.Cancel();
        try { await serving; }
        catch (OperationCanceledException) { }
        listener.Dispose();
        stop.Dispose();
        root.Delete(true);
    }

    JsonObject Review(string language = "en") => new()
    {
        ["kind"] = "docker", ["path"] = SocketPath, ["project"] = "site", ["language"] = language,
        ["file"] = FilePath, ["directory"] = root.FullName, ["docker"] = PathOf("docker"),
        ["environmentFile"] = PathOf("test.env"), ["profiles"] = new JsonArray("dev")
    };

    static JsonObject Draft(string revision, string text) => new()
    {
        ["revision"] = revision, ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
    };

    static JsonObject Open(string revision) => new() { ["revision"] = revision, ["approved"] = true };
    Task<JsonObject> Send(string action, JsonObject data) => gateway.Handle(action, data, stop.Token);
    async Task Reject(int status, string action, JsonObject data)
    {
        var error = await Assert.ThrowsAsync<Failure>(() => Send(action, data));
        Assert.Equal(status, error.Status);
        Assert.Null(error.InnerException);
    }

    async Task<string> OpenFile()
    {
        var review = await Send("review", Review());
        var opened = await Send("open", Open(review["revision"]!.ToString()));
        Assert.Equal(Source, opened["text"]!.ToString());
        return opened["revision"]!.ToString();
    }

    [Fact]
    public async Task FailedReviewReleasesEngineConnectionBeforeAnotherRequest()
    {
        disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var invalid = Review();
        invalid["selected"] = PathOf("unbound.yaml");
        await Reject(400, "review", invalid);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disconnected = null;
        await OpenFile();
    }

    [Fact]
    public async Task MultiFileCheckAndSaveSelectedOverride()
    {
        var second = PathOf("override.yaml");
        File.WriteAllText(second, "services: {}\n");
        var input = Review();
        input["files"] = new JsonArray(FilePath, second);
        input["selected"] = second;
        var review = await Send("review", input);
        var opened = await Send("open", Open((string)review["revision"]!));
        Assert.Equal("services: {}\n", (string?)opened["text"]);
        var revision = (string)opened["revision"]!;
        var draft = Draft(revision, "x-env: &env {MODE: raw}\nservices: {web: {build: ., environment: *env}}\n");
        var plan = await Send("prepare-test", draft);
        var confirm = Open(revision);
        confirm["ticket"] = (string)plan["ticket"]!;
        await Send("test", confirm);
        Assert.Contains(FilePath, File.ReadAllLines(PathOf("args")));
        Assert.Contains(PathOf("test.env"), File.ReadAllLines(PathOf("args")));
        await Send("save", draft);
        Assert.Equal(File.ReadAllText(Ran), File.ReadAllText(second));
        Assert.Contains("demo:1", File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task SavesOnlyOriginalFileWithNewBaselineAndDetectsExternalChange()
    {
        var revision = await OpenFile();
        var input = Draft(revision, "unfinished: [\n");
        input["path"] = PathOf("other.yaml");
        await Reject(400, "save", input);
        input.Remove("path");
        var saved = await Send("save", input);
        Assert.Equal(new UTF8Encoding(true).GetPreamble().Concat("unfinished: [\r\n"u8.ToArray()), File.ReadAllBytes(FilePath));
        Assert.False(File.Exists(PathOf("other.yaml")));
        await Reject(409, "save", input);
        var next = await Send("save", Draft(saved["revision"]!.ToString(), Source));
        File.WriteAllText(FilePath, "external");
        await Reject(409, "save", Draft(next["revision"]!.ToString(), "change"));
        Assert.Equal("external", File.ReadAllText(FilePath));
        Assert.False(File.Exists(Ran));
    }

    [Theory]
    [InlineData(SocketKind.Podman, "podman", "--url")]
    [InlineData(SocketKind.Containerd, "nerdctl", "--address")]
    public async Task CheckUsesBoundNativeCli(SocketKind kind, string command, string option)
    {
        File.Copy(PathOf("docker"), PathOf(command));
        var profile = Profile.ForTarget(new SocketTarget(kind), SocketPath);
        var catalog = new ServerProfiles(new([profile]));
        await using var native = new ComposeGateway(catalog);
        if (kind == SocketKind.Containerd)
        {
            var edited = new Profile(profile.Id, SocketPath, null, profile.Target, "renamed", true, "green");
            catalog.Handle("profiles/save", new() { ["profile"] = JsonSerializer.SerializeToNode(edited, WorkspaceJson.Default.Profile) });
        }
        Task<JsonObject> Call(string action, JsonObject body) => native.Handle(action, body, stop.Token);
        var input = Review();
        input["kind"] = kind.ToString().ToLowerInvariant();
        input["key"] = profile.Id.ToString();
        input["docker"] = PathOf(command);
        var review = await Call("review", input);
        var opened = await Call("open", Open((string)review["revision"]!));
        var revision = (string)opened["revision"]!;
        var plan = await Call("prepare-test", Draft(revision, Source));
        var confirm = Open(revision);
        confirm["ticket"] = (string?)plan["ticket"];
        Assert.Equal(7, (int)(await Call("test", confirm))["code"]!);
        var args = File.ReadAllLines(PathOf("args"));
        Assert.Contains(option, args);
        if (kind == SocketKind.Containerd)
            Assert.Equal(["--namespace", "green"], args.SkipWhile(a => a != "--namespace").Take(2));
        Assert.Contains("compose", args);
        Assert.Contains("config", args);
    }

    [Fact]
    public async Task TestRequiresSeparateOneShotApprovalForExactDraftAndReturnsOnlyExitCode()
    {
        var revision = await OpenFile();
        var edited = Source.Replace("demo:1", "demo:2");
        async Task<JsonObject> Prepare()
        {
            var prepared = await Send("prepare-test", Draft(revision, edited));
            return new() { ["revision"] = revision, ["ticket"] = prepared["ticket"]!.ToString(), ["approved"] = true };
        }
        var first = await Prepare();
        first["approved"] = false;
        await Reject(403, "test", first);
        first["approved"] = true;
        await Reject(409, "test", first);
        var second = await Prepare();
        second["data"] = "other";
        await Reject(409, "test", second);
        var third = await Prepare();
        Assert.False(File.Exists(Ran));
        var result = await Send("test", third);
        Assert.Equal("""{"code":7}""", result.ToJsonString());
        await Reject(409, "test", third);
        Assert.Equal(edited.Replace("\n", "\r\n"), File.ReadAllText(Ran));
        Assert.Equal(Source.Replace("\n", "\r\n"), File.ReadAllText(FilePath));
        Assert.Equal(["--host", "unix://" + SocketPath, "compose", "--project-name", "site", "--project-directory",
            root.FullName, "--env-file", PathOf("test.env"), "--file", "-", "--profile", "dev", "config", "--quiet"],
            File.ReadAllLines(PathOf("args")));
    }

}
