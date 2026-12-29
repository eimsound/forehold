using System.Net;
using System.Text;
using Forehold.Application;
using Forehold.Connections;
using Fuju;
using Fuju.Editor;
using Fuju.Testing;
using Xunit;
using Finding = Forehold.Desktop.ProjectCheck.Finding;

namespace Forehold.Desktop.Tests;

[Collection(nameof(DesktopScreenshotCollection))]
public sealed class ProjectCheckTests
{
    static ResourceRow Member(string? service, string? image, bool? once = false) =>
        new("id", [], container: new EngineRow(new("scope", Guid.NewGuid(), "id", "id"), [], image,
            null, null, "shop", service, []) { OneOff = once });

    static async Task<ProjectCheck.Review> Check(string text, params ResourceRow[] members)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return (await ProjectCheck.Read(input, new("shop", [], members: members), default)).Review;
    }

    [Theory]
    [InlineData("auth-api", "demo/session-key:1")]
    [InlineData("token-worker", "demo/secret-service:2")]
    public async Task CredentialWordsAreValidNames(string service, string image)
    {
        var review = await Check($"services:\n  {service}: {{image: {image}}}", Member(service, image));
        var row = Assert.Single(review.Lines);
        Assert.Equal(service, row.Service);
        Assert.Equal(image, row.Local);
        Assert.Equal(Finding.SameText, row.Result);
    }

    [Fact]
    public async Task NamesOnlyAndOneOffsAreSeparate()
    {
        var result = await Check("""
            services:
              api: {image: shop/api:1.8.2}
              cache: {image: redis:7}
              worker: {image: worker}
              job: {image: cron}
              test: {image: runner}
            """, Member("api", "shop/api:1.8.1"), Member("cache", "redis:7"), Member("cache", "redis:7"),
            Member("api", "shop/api:1.8.2", true), Member("worker", "worker"), Member("worker", "old"),
            Member("orphan", "other"), Member("job", "cron", true), Member("test", "runner", null), Member(null, null));
        Assert.Equal(4, result.Summary.Shared);
        Assert.Equal(5, result.Summary.Local);
        Assert.Equal(2, result.Summary.OneOffs);
        Assert.Equal(2, result.Summary.Missing);
        Assert.Equal(1, result.Summary.Differences);
        Assert.Contains(result.Lines, l => l is { Service: "api", Result: Finding.Different, Observed: "shop/api:1.8.1" });
        Assert.Contains(result.Lines, l => l is { Service: "worker", Result: Finding.Ambiguous });
        Assert.Contains(result.Lines, l => l is { Service: "cache", Result: Finding.SameText, Members: 2 });
        Assert.Contains(result.Lines, l => l is { Service: "job", Result: Finding.NotObserved });
        Assert.Contains(result.Lines, l => l is { Service: "test", Result: Finding.Unknown, UncertainRoles: 1 });
        Assert.Contains(result.Lines, l => l is { Service: null, Result: Finding.Unknown });
    }

    [Theory]
    [InlineData("services: {api: {image: '${TOKEN:-x}'}}")]
    [InlineData("services: {api: {extends: {file: other.yml}, image: app}}")]
    [InlineData("services: {api: {x-tool: test, image: app}}")]
    [InlineData("x-template: &base {image: app}\nservices: {api: {<<: *base, image: app}}")]
    [InlineData("x-template: &base {image: app}\nservices: {api: *base}")]
    [InlineData("services: {api: {image: !override app}}")]
    [InlineData("include: other.yml\nservices: {api: {image: app}}")]
    [InlineData("services: {api: {build: .}}")]
    [InlineData("services: {api: {image: null}}")]
    [InlineData("services: {api: {image: true}}")]
    [InlineData("services: {api: {image: 'dev:private@host/app'}}")]
    [InlineData("services: {api: {image: 'https://dev:private@host/app'}}")]
    [InlineData("services: {api: {environment: {image: app}}}")]
    public async Task IndirectOrUnsafeImagesAreUnknown(string yaml)
    {
        var line = Assert.Single((await Check(yaml, Member("api", "app"))).Lines);
        Assert.Equal(Finding.Unknown, line.Result);
        Assert.Null(line.Local);
    }

    [Theory]
    [InlineData("services: {api: {image: app, image: app}}")]
    [InlineData("services: {api: {image: app}, api: {image: different}}")]
    [InlineData("services: {api: {image: app}}\nservices: {}")]
    public async Task DuplicateKeysAreAmbiguous(string yaml)
    {
        Assert.Equal(Finding.Ambiguous, Assert.Single((await Check(yaml, Member("api", "app"))).Lines).Result);
    }

    [Fact]
    public async Task EnforcesLimitsAndDoesNotLeakDiagnostics()
    {
        foreach (var yaml in new[]
        {
            "services: {api: {image: [private}", "services: {}\n---\nservices: {}",
            "services: {}\0", "services: {} #\u202e", "services: {}\n#" + new string('x', 4096),
            "services: {}\nx: " + new string('[', 40) + new string(']', 40),
            "services: {}\nx:\n" + string.Concat(Enumerable.Repeat(" - [0,0,0,0,0,0]\n", 9000))
        })
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Check(yaml));
            Assert.DoesNotContain("private", failure.ToString());
        }
        var project = new ResourceRow("shop", [], members: []);
        using var bad = new MemoryStream([0xFF]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectCheck.Read(bad, project, default));
        using var large = new MemoryStream(new byte[ProjectCheck.MaxBytes * 2]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectCheck.Read(large, project, default));
        Assert.Equal(ProjectCheck.MaxBytes + 1, large.Position);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProjectCheck.Read(large, project, new(true)));
    }

    sealed class Fake : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/_ping" => "",
                "/version" => """{"ApiVersion":"1.44"}""",
                "/v1.44/containers/json" => """
                    [{"Id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","Image":"api:1","Names":["/api"],
                      "Labels":{"com.docker.compose.project":"shop","com.docker.compose.service":"api",
                      "com.docker.compose.oneoff":"False","com.docker.compose.project.config_files":"never-read.yml"}}]
                    """,
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitReviewAndDraftStayLocal(bool discovered)
    {
        var root = Directory.CreateTempSubdirectory("project-reference-");
        try
        {
            var path = Path.Combine(root.FullName, "compose.yaml");
            var files = new DesktopFiles(root.FullName);
            files.Change(null, Profile.ForTarget(discovered
                ? new DiscoveredTarget(EngineSource.DockerContext, "fixture", "unix:///tmp/fixture.sock",
                    EngineProvider.Colima, EnginePrivilege.Unknown)
                : new DockerSshTarget("fixture", "dev", 22), label: "fixture"));
            var fake = new Fake();
            using var ui = UITest.Mount(TestWindow(files, () => fake),
                new TestOptions { ImageDecoder = new Fuju.Imaging.PngDecoder() });
            var app = ui.Find<Shell>();
            ui.RunUntil(() => app.Ready);
            ui.Click("remote-authorize");
            ui.RunUntil(() => !app.Connecting && !app.Loading && !app.Filtering);
            ui.Click("nav-Projects");
            ui.RunUntil(() => !app.Loading && !app.Filtering);
            ui.Click(ui.FindByText("shop"));
            var lease = app.Engine!.Lease;
            var requests = fake.Requests;
            var entry = ui.Find<Shell.CheckEntry>();
            ui.Expect("compose-editor").IsVisible();
            ui.Expect("compose-rebuild").IsVisible();
            ui.ExpectText(Expected("Choose local project…", "选择本地工程…")).IsVisible();
            ui.Click("project-check");
            var dialog = ui.Find<Shell.CheckDialog>();
            var p = lease.Profile;
            app.Target = new(p.Id, p.LocalPath, p.Context, p.Target, "updated", true);
            ui.RunUntilIdle();
            Assert.NotEmpty(ui.FindAllContainingText($"{UiText.Words.ProdPrefix}updated  /  shop"));
            void Wait()
            {
                ui.RunUntil(() => !dialog.Busy);
                ui.RunUntilIdle();
            }
            ui.Expect("project-compare").IsDisabled();
            ui.Click("project-file");
            ui.AnswerFilePicker(path);
            Wait();
            Assert.Null(entry.Pinned);
            Assert.Null(dialog.Result);
            Assert.Empty(dialog.Status);
            ui.Expect("project-code").IsAbsent();
            var yaml = "services:\n  api: {image: 'api:2', environment: [PRIVATE=hidden]}\n" +
                string.Concat(Enumerable.Range(0, 600).Select(i => $"  worker{i}: {{image: demo}}\n"));
            File.WriteAllText(path, yaml);
            ui.Click("project-compare");
            Wait();
            Assert.Empty(dialog.Status);
            Assert.Equal(1, entry.Pinned!.Differences);
            Assert.Equal(601, dialog.Result!.Lines.Length);
            Assert.InRange(ui.FindAll(n => n.TestIdentifier == "project-check-row").Count, 1, 50);
            ui.ExpectText(Expected("Image mismatch", "镜像名不一致")).IsVisible();
            Assert.Null(dialog.Draft);
            ui.Expect("project-code").IsAbsent();
            ui.Click("project-view");
            Assert.Same(SyntaxLanguage.Yaml, ui.Find<CodeEditorNode>().Language);
            Assert.Equal(yaml, dialog.Draft!.Text);
            ui.Click("project-back");
            ui.Expect("project-code").IsAbsent();
            ui.Click("project-view");
            ui.Type("project-code", "# draft");
            ui.Click("project-export");
            ui.AnswerFilePicker(root.FullName);
            Wait();
            Assert.Equal(yaml, File.ReadAllText(path));
            Assert.Contains("# draft", File.ReadAllText(Assert.Single(Directory.GetFiles(root.FullName, "compose-*.yaml"))));
            ui.Click("project-close");
            ui.Click("project-discard");
            ui.RunUntilIdle();
            Assert.Null(dialog.Draft);
            Assert.Null(dialog.Result);
            Assert.NotNull(entry.Pinned);
            ui.Click("project-check");
            dialog = ui.Find<Shell.CheckDialog>();
            ui.Click("project-file");
            ui.AnswerFilePicker(path);
            Wait();
            Assert.Null(entry.Pinned);
            File.WriteAllText(path, "services: {api: [private}");
            ui.Click("project-compare");
            Wait();
            Assert.NotEmpty(dialog.Status);
            Assert.DoesNotContain("private", dialog.Status);
            Assert.Null(entry.Pinned);
            File.WriteAllText(path, "services: {api: {image: 'api:1'}}");
            ui.Click("project-compare");
            Wait();
            ui.Click("project-close");
            Assert.NotNull(entry.Pinned);
            Assert.True(lease.ReadOnly);
            Assert.Same(lease, app.Engine.Lease);
            Assert.Equal(requests, fake.Requests);
            ui.Expect("compose-editor").IsVisible();
            ui.Click("close-detail");
            ui.RunUntilIdle();
            Assert.Null(entry.Pinned);
            ui.Click(ui.FindByText("shop"));
            Assert.Null(ui.Find<Shell.CheckEntry>().Pinned);
            entry = ui.Find<Shell.CheckEntry>();
            ui.Click("project-check");
            dialog = ui.Find<Shell.CheckDialog>();
            ui.Click("project-file");
            ui.AnswerFilePicker(path);
            Wait();
            ui.Click("project-compare");
            Wait();
            ui.Click("project-view");
            Assert.NotNull(dialog.Draft);
            // Simulate forced teardown despite the modal guard.
            app.Saving = false;
            Assert.True(ui.Await(app.CloseAsync()));
            ui.RunUntilIdle();
            Assert.Null(entry.Pinned);
            Assert.Null(dialog.Draft);
            ui.Expect("project-code").IsAbsent();
            Assert.True(lease.Lifetime.IsCancellationRequested);
        }
        finally { root.Delete(true); }
    }
}
