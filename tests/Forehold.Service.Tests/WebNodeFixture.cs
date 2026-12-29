using System.Buffers.Binary;
using System.Collections.Concurrent;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Forehold.Service.Tests;

// The generated clients are private to Forehold.Nodes. Encode just the fixture
// fields from tools/nodes, including fields the gateway must never expose.
internal sealed class WebNodeFixture : IAsyncDisposable
{
    readonly WebApplication app;
    public readonly string Socket = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public readonly ConcurrentQueue<(string Rpc, string Scope)> Calls = new();
    public bool Duplicate, DenyContainers, WrongStatus;
    public Action? OnVersion;
    public string ImageRef = "repo@sha256:abcd";

    public WebNodeFixture()
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.ListenUnixSocket(Socket, l => l.Protocols = HttpProtocols.Http2));
        app = builder.Build();
        app.Run(Reply);
    }

    public Task Start() => app.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        File.Delete(Socket);
    }

    static byte[] Message(params (int Number, object Value)[] fields)
    {
        using var bytes = new MemoryStream();
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
            foreach (var (number, value) in fields)
            {
                if (value is int or ulong)
                {
                    output.WriteTag(number, WireFormat.WireType.Varint);
                    output.WriteUInt64(Convert.ToUInt64(value));
                }
                else
                {
                    output.WriteTag(number, WireFormat.WireType.LengthDelimited);
                    if (value is string text) output.WriteString(text);
                    else output.WriteBytes(ByteString.CopyFrom((byte[])value));
                }
            }
        return bytes.ToArray();
    }

    async Task Reply(HttpContext http)
    {
        var frame = new byte[5];
        await http.Request.Body.ReadExactlyAsync(frame);
        var request = new byte[BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1))];
        await http.Request.Body.ReadExactlyAsync(request);
        string scope = http.Request.Headers["containerd-namespace"].ToString();
        string rpc = http.Request.Path.Value!;
        Calls.Enqueue((rpc, scope));
        const string cri = "/runtime.v1.RuntimeService/", native = "/containerd.services.";
        if (rpc == cri + "Version") OnVersion?.Invoke();
        var label = Message((1, "private"), (2, "hidden-marker"));
        var container = Message((1, "cid-full"), (2, "sandbox"), (3, Message((1, "worker"))),
            (5, ImageRef), (6, 2), (8, label));
        byte[]? result = rpc switch
        {
            cri + "Version" => Message((2, "cri-o"), (3, "1.2"), (4, "v1")),
            cri + "Status" => Message((1, Message((1, Message((1, "RuntimeReady"), (2, 1),
                (3, "Running"), (4, "token hidden-marker"))))), (2, label)),
            cri + "ListPodSandbox" => Message((1, Message((1, "sandbox"),
                (2, Message((1, "pod"), (2, "uid"), (3, "dev"))), (5, label)))),
            cri + "ListContainers" when !DenyContainers => Duplicate
                ? Message((1, container), (1, container)) : Message((1, container)),
            cri + "ListContainerStats" => Message((1, Message((1, Message((1, "cid-full"))),
                (2, Message((1, 1700000000000000001UL), (2, Message((1, ulong.MaxValue)))))))),
            "/runtime.v1.ImageService/ListImages" => Message((1, Message((1, "iid"), (2, "repo:v1"),
                (2, "repo:v2"), (3, "repo@sha256:abcd"), (4, 999), (6, "hidden-marker")))),
            cri + "ContainerStatus" when request.SequenceEqual(Message((1, "cid-full"))) =>
                Message((1, Message((1, WrongStatus ? "other" : "cid-full"), (3, 2), (7, 42),
                    (10, "OOMKilled"), (11, "password=hidden-marker"), (12, label))), (2, label)),
            native + "namespaces.v1.Namespaces/List" when scope == "" =>
                Message((1, Message((1, "k8s.io"), (2, label)))),
            native + "containers.v1.Containers/List" when scope == "k8s.io" =>
                Message((1, Message((1, "stored"), (2, label), (3, "repo"), (4, Message((1, "runc")))))),
            native + "tasks.v1.Tasks/List" when scope == "k8s.io" =>
                Message((1, Message((1, "stored"), (2, "exec"), (3, 123), (4, 2), (5, "hidden-marker")))),
            _ => null
        };
        http.Response.ContentType = "application/grpc";
        if (result != null)
        {
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), result.Length);
            await http.Response.Body.WriteAsync(frame);
            await http.Response.Body.WriteAsync(result);
        }
        http.Response.AppendTrailer("grpc-status", result != null ? "0" : rpc == cri + "ListContainers" ? "7" : "12");
    }
}
