using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace Forehold.Service.Tests;

public sealed partial class WebComposeTests
{
    static readonly string Web = new('a', 64), Db = new('b', 64), Once = new('c', 64);
    string Writes => PathOf("writes");

    void EnableActions()
    {
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(PathOf("docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(PathOf("docker"), $$$$"""
            #!/bin/sh
            set -eu
            dir=${0%/*}
            case "$3" in
              info) echo fixture ;;
              compose)
                case " $* " in
                  *" config "*) echo '{"name":"site","services":{"web":{"image":"demo","build":"."},"db":{"image":"db"}}}' ;;
                  *" --dry-run "*) echo preview ;;
                  *) echo "$*" >> "$dir/deploy" ;;
                esac
                ;;
              ps) printf '%s\n' '{{{{Web}}}}' '{{{{Db}}}}' '{{{{Once}}}}' ;;
              container)
                if [ "$4" != inspect ]; then
                  echo "$*" >> "$dir/writes"
                  if [ -f "$dir/fail" ]; then exit 7; fi
                  exit 0
                fi
                shift 4
                printf '['
                sep=""
                for id in "$@"; do
                  service=web; once=False
                  if [ "$id" = "{{{{Db}}}}" ]; then service=db; fi
                  if [ "$id" = "{{{{Once}}}}" ]; then once=True; fi
                  printf '%s{"Id":"%s","Name":"/site-%s-1","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"site","com.docker.compose.service":"%s","com.docker.compose.oneoff":"%s","com.docker.compose.project.config_files":"%s/site.yaml","com.docker.compose.project.working_dir":"%s"}}}' "$sep" "$id" "$service" "$service" "$once" "$dir" "$dir"
                  sep=,
                done
                printf ']'
                ;;
              *) exit 3 ;;
            esac
            """);
    }

    static JsonObject PreviewInput(string revision, string operation = "Restart", string? service = null)
    {
        var request = Open(revision);
        request["operation"] = operation;
        request["scope"] = service == null ? "project" : "service";
        if (service != null) request["service"] = service;
        return request;
    }

    static JsonObject ConfirmInput(string revision, JsonObject preview)
    {
        Assert.Equal("Ready", preview["state"]!.ToString());
        var confirm = Open(revision);
        confirm["ticket"] = preview["ticket"]!.ToString();
        return confirm;
    }

    [Theory]
    [InlineData("Restart", null)]
    [InlineData("Start", "web")]
    public async Task OnlyPreviewedRegularIdsAreSubmittedOnce(string operation, string? service)
    {
        EnableActions();
        var revision = await OpenFile();
        Assert.False(File.Exists(Ran));
        var preview = await Send("preview-action", PreviewInput(revision, operation, service));
        var confirm = ConfirmInput(revision, preview);
        Assert.False(File.Exists(Writes));
        Assert.DoesNotContain("hidden", preview.ToJsonString());
        Assert.DoesNotContain(Once, preview.ToJsonString());
        Assert.Equal("site-web-1", preview["targets"]![0]!["name"]!.ToString());
        var ids = service == null ? new[] { Web, Db } : [Web];
        Assert.Equal(ids, preview["targets"]!.AsArray().Select(t => t!["id"]!.ToString()));
        var result = await Send("confirm-action", confirm);
        Assert.Equal("Ready", result["state"]!.ToString());
        Assert.Equal(ids, result["observed"]!.AsArray().Select(t => t!["id"]!.ToString()));
        await Reject(409, "confirm-action", confirm);
        Assert.Equal($"--host unix://{SocketPath} container {operation.ToLowerInvariant()} {string.Join(" ", ids)}",
            Assert.Single(File.ReadAllLines(Writes)));
    }

    [Theory]
    [InlineData("pull")]
    [InlineData("build")]
    [InlineData("up")]
    [InlineData("down")]
    public async Task DeploymentUsesPinnedHostCommandOnce(string operation)
    {
        EnableActions();
        var revision = await OpenFile();
        var pins = await Send("deployment-pins", Open(revision));
        var input = Open(revision);
        input["yaml"] = (string?)pins["yaml"];
        input["docker"] = (string?)pins["docker"];
        input["operation"] = operation;
        var preview = await Send("preview-deployment", input);
        Assert.Equal("Ready", (string?)preview["state"]);
        Assert.False(File.Exists(PathOf("deploy")));
        var confirm = Open(revision);
        confirm["ticket"] = Guid.Parse((string)preview["value"]!["ticket"]!).ToString("N");
        var result = await Send("confirm-deployment", confirm);
        Assert.Equal(0, (int?)result["value"]?["exitCode"]);
        await Reject(409, "confirm-deployment", confirm);
        Assert.Contains(" " + operation, Assert.Single(File.ReadAllLines(PathOf("deploy"))));
    }

    [Fact]
    public async Task UnknownIncludesObservationWithoutRetry()
    {
        EnableActions();
        var revision = await OpenFile();
        var confirm = ConfirmInput(revision, await Send("preview-action", PreviewInput(revision)));
        File.WriteAllText(PathOf("fail"), "");
        var result = await Send("confirm-action", confirm);
        Assert.Equal("Unknown", result["state"]!.ToString());
        Assert.Equal(7, result["exit"]!.GetValue<int>());
        Assert.Equal(2, result["observed"]!.AsArray().Count);
        await Reject(409, "confirm-action", confirm);
        Assert.Single(File.ReadAllLines(Writes));
    }
}

public sealed partial class WebAuthTests
{
    [Fact]
    public async Task DirectLifecyclePostsRequireLoginAndAnOpenWorkspaceBinding()
    {
        await Start(tls: true, useCookies: true);
        const string preview = "/workspace/compose/preview-action";
        const string confirm = "/workspace/compose/confirm-action";
        const string forged = """{"approved":true,"revision":"fake","ticket":"fake","command":"up"}""";
        await Post(preview, 401, body: forged);
        await Post(confirm, 401, body: forged);
        await Post(Login, 200, body: Credentials);
        await Post(preview, 409, body: forged);
        await Post(confirm, 409, body: forged);
        await Post(confirm, 403, body: forged, edit: req => req.Headers.Remove("X-Forehold-Web"));
    }
}
