using Forehold.Connections;
using Fuju;
using Fuju.Testing;
using Xunit;

namespace Forehold.Desktop.Tests;

public sealed partial class DialogTests
{
    const string DeploymentCli = """
        #!/bin/sh
        set -eu
        test "$1" = --host
        test -S "${2#unix://}"
        test "$DOCKER_HOST" = "$2"
        shift 2
        echo "$*" >> calls
        case "$1" in
          info) echo fixture ;;
          ps) cat replicas ;;
          container)
            test "$2" = inspect
            printf '[{"Id":"%s","Name":"/store-web-1","State":{"Status":"running"},"Config":{"Labels":{"com.docker.compose.project":"store","com.docker.compose.service":"web","com.docker.compose.container-number":"1","com.docker.compose.oneoff":"False","com.docker.compose.project.config_files":"%s/store.yml","com.docker.compose.project.working_dir":"%s"}}}]' "$3" "$PWD" "$PWD" ;;
          compose)
            shift
            if test "$1" = version; then echo 5.0.1; exit; fi
            test "$1 $2 $3 $4" = "--ansi never --progress plain"
            shift 4
            test "$1 $2 $3" = "--project-name store --project-directory"
            test "$4" = "$PWD"
            test "$5" = --env-file && test "$6" = "$PWD/test.env"
            test "$7" = --file && test "$8" = "$PWD/store.yml"
            shift 8
            case "$1" in
              config)
                if test -d app; then
                  printf '{"name":"store","services":{"web":{"image":"demo/web","build":{"context":"%s/app"}}}}' "$PWD"
                else echo '{"name":"store","services":{"web":{"image":"demo/web"}}}'; fi ;;
              --dry-run)
                case "$2" in
                  pull) echo 'Image web Pulled' ;;
                  build) echo 'Image store-web Built' ;;
                  down) echo 'Container store-web-1 Removed' ;;
                  up)
                    case "$*" in *--force-recreate*) echo 'Container store-web-1 Recreated' ;; esac
                    echo 'Container store-web-1 Started' ;;
                esac ;;
              *)
                echo "$*" >> submitted
                if test -f hang; then exec sleep 15; fi
                if test -f fail; then echo secret-output >&2; exit 1; fi
                case "$1" in
                  pull) echo 'Image web Pulled' ;;
                  build) echo 'Image store-web Built' ;;
                  down) : > replicas ;;
                  up) printf '%064d' 1 > replicas ;;
                esac ;;
            esac ;;
          *) exit 3 ;;
        esac
        """;

    UITest MountDeployment(bool fresh = false, bool build = false)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (fresh) api.Inventory = "[]";
        var ui = Mount("services:\n  web:\n    image: demo/web\n" + (build ? "    build: ./app\n" : ""));
        File.WriteAllText(Local("replicas"), fresh ? "" : EngineUI.SocketFixture.Id);
        File.WriteAllText(Local("test.env"), "");
        File.SetUnixFileMode(Local("docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Local("docker"), DeploymentCli);
        if (build)
        {
            Directory.CreateDirectory(Local("app"));
            File.WriteAllText(Local("app/Dockerfile"), "FROM scratch");
        }
        return ui;
    }

    Shell.ComposeDialog PickDeployment(UITest ui, string action, bool fresh = false)
    {
        var dialog = Setup(ui, import: fresh);
        ui.Click("yaml-open");
        Wait(ui, dialog);
        ui.Window.Resize(new Size(800, 560), 1);
        if (fresh) Capture(ui, "import-editor");
        ui.Click("compose-deploy");
        Wait(ui, dialog);
        if (fresh) ui.Expect("deploy-Down-project").IsAbsent();
        if (action == "ForceRecreate-service-web") Capture(ui, "deploy-picker");
        ui.Expect("deploy-Down-service-web").IsAbsent();
        ui.Click("deploy-" + action);
        return dialog;
    }

    [Theory]
    [InlineData("Up-project", "up -d", true)]
    [InlineData("ForceRecreate-service-web", "up -d --force-recreate --no-deps web")]
    [InlineData("Down-project", "down")]
    [InlineData("Pull-service-web", "pull web")]
    [InlineData("Build-project", "build")]
    public void DeploymentRequiresSingleExplicitConfirmation(string action, string command, bool fresh = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment(fresh, command == "build");
        var dialog = PickDeployment(ui, action, fresh);
        Wait(ui, dialog);
        Assert.False(File.Exists(Local("submitted")));
        if (fresh || command.Contains("recreate")) Capture(ui, fresh ? "deploy-fresh" : "deploy-review");
        ui.Expect("deploy-confirm").IsEnabled();
        var confirm = ui.FindByTestId("deploy-confirm");
        ui.Click(confirm);
        confirm.InvokeClick();
        Wait(ui, dialog);
        Assert.NotEmpty(dialog.Message);
        if (fresh) Capture(ui, "deploy-result");
        ui.Expect("deploy-confirm").IsAbsent();
        ui.Click("deploy-editor");
        ui.Expect("yaml-code").IsVisible();
        Assert.Equal(command, Assert.Single(File.ReadAllLines(Local("submitted"))));
        Assert.NotEmpty(socket!.Requests);
        Assert.Empty(socket.Writes);
        Assert.True(ui.Find<Shell>().Engine!.Lease.ReadOnly);
    }

    [Theory]
    [InlineData("replicas")]
    [InlineData("file")]
    [InlineData("draft")]
    [InlineData("selection")]
    [InlineData("inactive")]
    [InlineData("lease")]
    [InlineData("back")]
    [InlineData("hang")]
    [InlineData("fail")]
    public void DeploymentReviewCannotBeReplayed(string change)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment();
        var dialog = PickDeployment(ui, "Up-service-web");
        Wait(ui, dialog);
        var shell = ui.Find<Shell>();
        switch (change)
        {
            case "draft": dialog.Draft.Insert(0, "# revision\n"); break;
            case "back": ui.Click("deploy-back"); break;
            case "selection": shell.Selected = null; break;
            case "inactive":
                shell.Saving = false;
                ui.Find<Shell.WorkspaceHost>().Open(shell, shell.Target!);
                Assert.False(shell.IsActiveWorkspace);
                break;
            case "lease":
                shell.Saving = false;
                Assert.True(ui.Await(shell.CloseAsync()));
                break;
            case "replicas": File.WriteAllText(Local("replicas"), new string('b', 64)); break;
            case "file": File.AppendAllText(Local("store.yml"), "# external"); break;
            default: File.WriteAllText(Local(change), ""); break;
        }
        ui.RunUntilIdle();
        if (change is "selection" or "lease" or "inactive")
        {
            Assert.True(dialog.IsMounted);
            ui.RunUntil(() => dialog.Error != "", TimeSpan.FromSeconds(1));
            ui.RunUntilIdle();
        }
        else if (change is not ("draft" or "back"))
        {
            ui.Click("deploy-confirm");
            if (change == "hang")
            {
                ui.RunUntil(() => File.Exists(Local("submitted")));
                ui.Click("deploy-cancel");
            }
            Wait(ui, dialog, false);
            Assert.NotEmpty(dialog.Error);
        }
        ui.Expect("deploy-confirm").IsAbsent();
        if (change is "hang" or "fail")
        {
            Assert.Contains(Expected("unknown", "未知"), dialog.Error);
            Assert.DoesNotContain("secret-output", dialog.Error);
            Assert.Single(File.ReadAllLines(Local("submitted")));
        }
        else Assert.False(File.Exists(Local("submitted")));
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("replicas")]
    public void DeploymentDisallowsUnreviewedInputs(string input)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment(fresh: true);
        var dialog = PickDeployment(ui, "Up-project", fresh: true);
        Wait(ui, dialog);
        if (input == "docker") File.AppendAllText(Local("docker"), "\n# replacement");
        if (input == "replicas") File.WriteAllText(Local("replicas"), EngineUI.SocketFixture.Id);
        ui.Click("deploy-confirm");
        Wait(ui, dialog, false);
        Assert.NotEmpty(dialog.Error);
        ui.Expect("deploy-confirm").IsAbsent();
        Assert.False(File.Exists(Local("submitted")));
    }

    [Fact]
    public void DeploymentChecksExactSavedBaselineBeforeOpeningWriter()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment();
        var dialog = Open(ui);
        dialog.Draft.Insert(0, "# edited\n");
        ui.Expect("compose-deploy").IsDisabled();
        ui.Click("yaml-save");
        Wait(ui, dialog);
        ui.Click("compose-deploy");
        Wait(ui, dialog);
        File.WriteAllText(Local("store.yml"), dialog.Draft.Text.Replace("\n", "\r\n"));
        ui.Click("deploy-Up-project");
        Wait(ui, dialog, false);
        Assert.True(dialog.Blocked);
        ui.Expect("deploy-preview").IsDisabled();
        Assert.Empty(socket!.Writes);
        Assert.False(File.Exists(Local("calls")));
    }

    [Fact]
    public void DeploymentRequiresSameSocket()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment();
        var dialog = Open(ui);
        File.Move(Local("fixture.sock"), Local("replaced.sock"));
        ui.Click("compose-deploy");
        Wait(ui, dialog, false);
        if (dialog.Error == "")
        {
            ui.Click("deploy-Pull-project");
            Wait(ui, dialog, false);
        }
        Assert.NotEmpty(dialog.Error);
        ui.Expect("deploy-confirm").IsAbsent();
        Assert.False(File.Exists(Local("submitted")));
    }

    [Fact]
    public void DeploymentAvailableOnPodman()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = Mount(kind: SocketKind.Podman);
        var shell = ui.Find<Shell>();
        ui.RunUntil(() => shell.Ready);
        ui.Click("connect");
        ui.RunUntil(() => !shell.Connecting && !shell.Loading && !shell.Filtering);
        ui.Click("nav-Projects");
        ui.RunUntil(() => !shell.Loading && !shell.Filtering);
        Assert.NotNull(shell.Engine);
        ui.Expect("project-assets").IsVisible();
        ui.Expect("compose-import").IsVisible();
    }

    [Fact]
    public void DeploymentIncludesSelectedProfiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = MountDeployment();
        var dialog = Setup(ui, profile: true);
        ui.Click("yaml-open");
        Wait(ui, dialog);
        ui.Click("compose-deploy");
        Wait(ui, dialog);
        ui.Expect("deploy-Up-project").IsVisible();
        Assert.False(File.Exists(Local("calls")));
    }
}
