using System.Buffers.Binary;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Runtime.V1;
using Xunit;
using Services = Containerd.Services;

namespace Forehold.Nodes.Tests;

public class NodeTests
{
    [Fact]
    public void RequiresIndependentGrantAndAbsolutePath()
    {
        Assert.Throws<UnauthorizedAccessException>(() => new NodeReader("/unused", default));
        Assert.Throws<ArgumentException>(() => new NodeReader("http://localhost", NodeAuthorization.ReadDiagnostics));
    }

    [Fact]
    public async Task ReadsOnlySelectedSocketAndNamespace()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.ListenUnixSocket(path, l => l.Protocols = HttpProtocols.Http2));
        await using var app = builder.Build();
        app.Run(Reply);
        await app.StartAsync();
        try
        {
            using var reader = new NodeReader(path, NodeAuthorization.ReadDiagnostics);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.VersionAsync(new(true)));
            Assert.Equal("cri-o", (await reader.VersionAsync()).Value!.Name);
            Assert.True(Assert.Single((await reader.StatusAsync()).Value!).Ready);
            var pods = (await reader.SandboxesAsync()).Value!;
            Assert.Null(pods[1].PodUid);
            var container = Assert.Single((await reader.ContainersAsync()).Value!);
            Assert.Equal(pods[0].Id, container.SandboxId);
            Assert.Equal("uid", pods[0].PodUid);
            Assert.Equal(pods[0], (await reader.SandboxStatusAsync(container.SandboxId)).Value);
            Assert.Equal(42, (await reader.ContainerStatusAsync(container.Id)).Value!.ExitCode);
            Assert.Equal(ReadState.InvalidResponse, (await reader.ContainerStatusAsync("prefix")).State);
            Assert.Empty((await reader.ImagesAsync()).Value!);
            Assert.Equal(ReadState.Unsupported, (await reader.SandboxStatsAsync()).State);
            var usage = Assert.Single((await reader.ContainerStatsAsync()).Value!);
            Assert.Equal(123UL, usage.CpuCoreNs);
            Assert.Null(usage.WorkingSetBytes);
            Assert.Equal("selected", Assert.Single((await reader.NamespacesAsync()).Value!));
            await Assert.ThrowsAsync<ArgumentException>(() => reader.InventoryAsync(""));
            var inventory = await reader.InventoryAsync("selected");
            Assert.Equal("id", Assert.Single(inventory.Containers.Value!).Id);
            Assert.Equal("id", Assert.Single(inventory.Tasks.Value!).ContainerId);
            Assert.Equal("repo", Assert.Single(inventory.Images.Value!).Name);
            Assert.Equal(ReadState.Denied, (await reader.InventoryAsync("other")).Tasks.State);
        }
        finally
        {
            await app.StopAsync();
            File.Delete(path);
        }
    }

    private static async Task Reply(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.ContentType = "application/grpc";
        var frame = new byte[5];
        await request.Body.ReadExactlyAsync(frame);
        var bytes = new byte[BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1))];
        await request.Body.ReadExactlyAsync(bytes);
        var ns = request.Headers["containerd-namespace"].ToString();
        var uid = new PodSandboxMetadata { Uid = "uid" };
        const string cri = "/runtime.v1.RuntimeService/";
        const string native = "/containerd.services.";
        IMessage? result = request.Path.Value switch
        {
            cri + "Version" => new VersionResponse { RuntimeName = "cri-o" },
            cri + "Status" => new StatusResponse { Status = new() { Conditions = { new RuntimeCondition { Status = true } } } },
            cri + "ListPodSandbox" => new ListPodSandboxResponse
            {
                Items = { new PodSandbox { Id = "pod", Metadata = uid }, new PodSandbox { Id = "unknown" } }
            },
            cri + "PodSandboxStatus" when PodSandboxStatusRequest.Parser.ParseFrom(bytes).PodSandboxId == "pod"
                => new PodSandboxStatusResponse { Status = new() { Id = "pod", Metadata = uid } },
            cri + "ListContainers" => new ListContainersResponse
            {
                Containers = { new Container { Id = "prefix-full", PodSandboxId = "pod" } }
            },
            cri + "ContainerStatus" when ContainerStatusRequest.Parser.ParseFrom(bytes).ContainerId.StartsWith("prefix")
                => new ContainerStatusResponse { Status = new() { Id = "prefix-full", State = ContainerState.ContainerExited, ExitCode = 42 } },
            cri + "ListContainerStats" => new ListContainerStatsResponse
            {
                Stats = { new ContainerStats { Attributes = new() { Id = "prefix-full" }, Cpu = new() { UsageCoreNanoSeconds = new() { Value = 123 } } } }
            },
            "/runtime.v1.ImageService/ListImages" => new ListImagesResponse(),
            native + "namespaces.v1.Namespaces/List" when ns == "" => new Services.Namespaces.V1.ListNamespacesResponse
            {
                Namespaces = { new Services.Namespaces.V1.Namespace { Name = "selected" } }
            },
            native + "containers.v1.Containers/List" when ns == "selected" => new Services.Containers.V1.ListContainersResponse
            {
                Containers = { new Services.Containers.V1.Container { Id = "id" } }
            },
            native + "tasks.v1.Tasks/List" when ns == "selected" => new Services.Tasks.V1.ListTasksResponse
            {
                Tasks = { new Containerd.V1.Types.Process { ContainerId = "id" } }
            },
            native + "images.v1.Images/List" when ns == "selected" => new Services.Images.V1.ListImagesResponse
            {
                Images = { new Services.Images.V1.Image { Name = "repo" } }
            },
            _ => null
        };
        if (result != null)
        {
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), result.CalculateSize());
            await response.Body.WriteAsync(frame);
            await response.Body.WriteAsync(result.ToByteArray());
        }
        response.AppendTrailer("grpc-status", result != null ? "0" : ns == "other" ? "7" : "12");
    }
}
