using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Xunit;

namespace Forehold.Clusters.Tests;

internal sealed class MockApi : IAsyncDisposable
{
    readonly HttpListener listener = new();
    readonly Task loop;
    readonly Channel<Exception> failures = Channel.CreateUnbounded<Exception>();
    int stopping;
    internal readonly DirectoryInfo Dir = Directory.CreateTempSubdirectory();
    internal readonly ClusterClient Client = ClusterClient.CreateInProcess();
    internal string FileName => Path.Combine(Dir.FullName, "config");
    internal readonly string Url;
    internal Func<HttpListenerContext, Task<string>> Respond = _ => Task.FromResult("{}");
    internal int Calls;

    internal MockApi()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        Url = "http://" + tcp.LocalEndpoint;
        tcp.Stop();
        listener.Prefixes.Add(Url + "/");
        listener.Start();
        loop = ListenAsync();
    }

    async Task ListenAsync()
    {
        List<Task> pending = [];
        try
        {
            while (true) pending.Add(HandleAsync(await listener.GetContextAsync()));
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        await Task.WhenAll(pending);
    }

    async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            Interlocked.Increment(ref Calls);
            var body = await Respond(ctx);
            if (ctx.Request.IsWebSocketRequest) return;
            ctx.Response.Close(Encoding.UTF8.GetBytes(body), false);
        }
        catch (Exception e)
        {
            // Closing the listener can interrupt a response after the client has read its last frame.
            if (Volatile.Read(ref stopping) == 0 ||
                e is not (HttpListenerException or ObjectDisposedException or IOException or OperationCanceledException))
                failures.Writer.TryWrite(e);
            try { ctx.Response.Abort(); } catch { }
        }
    }

    internal static string Config(string url, string user = "{token: plain}", string cluster = "") => $$"""
        apiVersion: v1
        kind: Config
        current-context: keep
        contexts:
        - name: Dev
          context: {cluster: Home, user: Me, namespace: Space}
        clusters:
        - name: Home
          cluster:
            server: {{url}}
            {{cluster}}
        users:
        - name: Me
          user: {{user}}
        """;

    internal async Task ActivateAsync(string user = "{token: plain}", string cluster = "", string? url = null)
    {
        File.WriteAllText(FileName, Config(url ?? Url, user, cluster));
        var q = new Request { File = FileName, Operation = Operation.Candidates, Context = "Dev" };
        var reply = await Client.CallAsync(q);
        Assert.True(reply.State == State.Ok, reply.Diagnostic);
        q.Operation = Operation.Activate;
        q.Fingerprint = reply.Fingerprint;
        reply = await Client.CallAsync(q);
        Assert.True(reply.State == State.Ok, reply.Diagnostic);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref stopping, 1);
        Client.Dispose();
        listener.Close();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        Dir.Delete(true);
        if (failures.Reader.TryRead(out var e)) throw e;
    }
}
