using System.Text.Json.Nodes;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests.EngineUI;

public sealed partial class EngineUiTests
{
    static void SelectImage(UITest ui, Shell shell)
    {
        Connect(ui, shell);
        ChooseSection(ui, Section.Images);
        ui.RunUntil(() => shell.Page.FirstOrDefault()?.Id == SocketFixture.ImageId);
        ui.RunUntilIdle();
        ui.Click(ui.FindByText("public/api:v1"));
    }

    [Theory]
    [InlineData("used")]
    [InlineData("tag")]
    [InlineData("reference")]
    [InlineData("dismiss")]
    [InlineData("success")]
    [InlineData("unknown")]
    public void RemoveSelectedImage(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        SelectImage(ui, shell);
        var reader = shell.Engine;
        server.State = scenario == "used" ? "exited" : "";
        ui.Click("write-RemoveImage");
        if (scenario != "used")
        {
            WaitFor(ui, "write-confirm");
            Assert.NotEmpty(ui.FindAllContainingText($"Remove image {SocketFixture.ImageId} [public/api:v1]"));
            Assert.Empty(server.Writes);
            if (scenario == "dismiss")
            {
                Dismiss(ui);
                Assert.Empty(server.Writes);
                return;
            }
            if (scenario == "tag") server.Tag = "public/api:next";
            if (scenario == "reference") server.State = "exited";
            if (scenario == "unknown") server.WriteError = 500;
            ui.Click("write-confirm");
        }
        WaitFor(ui, "write-result");
        ui.RunUntil(() => !shell.EngineSubmitting && !shell.Loading && !shell.Filtering);
        Assert.Same(reader, shell.Engine);
        Assert.Equal(Section.Images, shell.Area);
        if (scenario is "success" or "unknown")
        {
            Assert.Equal($"DELETE /v1.45/images/{SocketFixture.ImageId}?force=false&noprune=true", Assert.Single(server.Writes));
            if (scenario == "success") Assert.Empty(shell.Page);
            else Assert.NotEmpty(ui.FindAllContainingText(Expected("Unknown outcome", "结果未知")));
        }
        else Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("write-ports", "0:80")]
    [InlineData("write-env", "K=x\nK=y")]
    [InlineData("write-volumes", "/host:/data")]
    [InlineData("write-cpu", "-1")]
    [InlineData("write-memory", "5")]
    [InlineData(null, null)]
    public void ConfigureStandaloneCreate(string? invalid, string? value)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        using var ui = Mount(out var shell);
        SelectImage(ui, shell);
        ui.Click("write-Create");
        WaitFor(ui, "write-options");
        ui.Type("write-input", "my-app");
        var options = ui.FindByTestId("write-options");
        ui.Click(options);
        ui.RunAnimations();
        Assert.Same(options, ui.FindByTestId("write-options"));
        WaitFor(ui, "write-env");
        if (invalid != null)
        {
            ui.Type(invalid, value!);
            PreviewInput(ui);
            WaitFor(ui, "write-form-error");
            ui.Expect("write-confirm").IsAbsent();
            Assert.Empty(server.Writes);
            return;
        }
        ui.Type("write-command", "serve\nhello world");
        ui.Type("write-env", "MODE=private-value=1");
        ui.Type("write-ports", "127.0.0.1:8080:80/tcp");
        ui.Type("write-volumes", "data:/data");
        ui.Type("write-cpu", "0.5");
        ui.Type("write-memory", "32");
        Capture(ui, "image-options");
        PreviewInput(ui);
        WaitFor(ui, "write-confirm");
        Assert.Empty(server.Writes);
        Assert.NotEmpty(ui.FindAllContainingText("MODE=private-value=1"));
        Capture(ui, "image-preview");
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        Assert.Equal("POST /v1.45/containers/create?name=my-app", Assert.Single(server.Writes));
        var body = JsonNode.Parse(server.Created!)!;
        Assert.Equal("hello world", (string?)body["Cmd"]![1]);
        Assert.Equal("MODE=private-value=1", (string?)body["Env"]![0]);
        var host = body["HostConfig"]!;
        Assert.Equal(500000000, (long?)host["NanoCpus"]);
        Assert.Equal(33554432, (long?)host["Memory"]);
        Assert.Equal("127.0.0.1", (string?)host["PortBindings"]!["80/tcp"]![0]!["HostIp"]);
        Assert.Equal("volume", (string?)host["Mounts"]![0]!["Type"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateRegistryDigestAndPlatform(bool native)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed(native);
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ChooseSection(ui, Section.Images);
        WaitFor(ui, "write-Pull");
        ui.Click("write-Pull");
        WaitFor(ui, "write-input");
        var reference = "registry.example:5000/auth-api@" + SocketFixture.ImageId;
        ui.Type("write-input", reference);
        ui.Type("write-platform", "linux/arm64");
        PreviewInput(ui);
        WaitFor(ui, "write-confirm");
        Assert.Empty(server.Writes);
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        var request = Uri.UnescapeDataString(Assert.Single(server.Writes));
        Assert.Contains("registry.example:5000/auth-api", request);
        Assert.Contains(SocketFixture.ImageId, request);
        Assert.Contains(native ? "OS=linux&Arch=arm64" : "platform=linux/arm64", request);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateAndStartUsesReturnedId(bool native)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed(native);
        using var ui = Mount(out var shell);
        shell.Options = shell.Options with { ConfirmChanges = false };
        Connect(ui, shell);
        ChooseSection(ui, Section.Images);
        ui.RunUntil(() => shell.Page.FirstOrDefault()?.Id == SocketFixture.ImageId);
        ui.Click(ui.FindByText("public/api:v1"));
        ui.Click("write-Create");
        WaitFor(ui, "write-options");
        ui.Type("write-input", "auth-api");
        ui.Click("write-options");
        ui.RunAnimations();
        ui.Click("write-start");
        ui.Type("write-networks", "shop");
        ui.Type("write-binds", "/tmp/config:/config:ro");
        ui.Type("write-health", "CMD-SHELL\ntrue");
        PreviewInput(ui);
        WaitFor(ui, "write-result");
        ui.Expect("write-confirm").IsAbsent();
        Assert.Collection(server.Writes, r => Assert.Contains("/containers/create", r),
            r => Assert.EndsWith($"/containers/{SocketFixture.Id}/start", r));
        Assert.Equal("running", server.State);
        Assert.Contains("/tmp/config", server.Created);
        Assert.Contains("shop", server.Created);
        Assert.Contains("CMD-SHELL", server.Created);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SystemdOwnershipAllowsDirectActions(bool initial)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = Seed();
        server.Managed = initial;
        using var ui = Mount(out var shell);
        Connect(ui, shell);
        ui.Click("write-Stop");
        WaitFor(ui, "write-confirm");
        server.Managed = true;
        ui.Click("write-confirm");
        WaitFor(ui, "write-result");
        Assert.Single(server.Writes);
    }
}
