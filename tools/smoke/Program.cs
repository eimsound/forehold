using Forehold.Clusters;
using Forehold.Runtime;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
if (args is ["docker", "/run/docker.sock"])
{
    using var engine = await RuntimeClient.OpenAsync(args[1], EngineKind.Docker, token);
    var inventory = await engine.InventoryAsync(token);
    Console.WriteLine($"containers={inventory.Containers.Count} images={inventory.Images.Count} networks={inventory.Networks.Count} volumes={inventory.Volumes.Count}");
    return;
}

if (args is not ["envtest"])
    throw new ArgumentException("Expected docker /run/docker.sock or envtest");

static string Required(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
    ? value : throw new InvalidOperationException(key);

var file = Required("FOREHOLD_KUBECONFIG");
var context = Required("FOREHOLD_LIMITED_CONTEXT");
var ns = Required("FOREHOLD_NAMESPACE");
using var client = ClusterClient.CreateInProcess(token);

async Task<Reply> Expect(Request request, State expected = State.Ok)
{
    var reply = await client.CallAsync(request, token);
    if (reply.State != expected)
        throw new InvalidDataException($"{request.Operation} {request.Resource}: expected {expected}, got {reply.State}");
    return reply;
}

var choices = await Expect(new() { Operation = Operation.Candidates, File = file });
if (!choices.Candidates.Single(c => c.Context == context).Supported)
    throw new InvalidDataException("Unsupported fixture context");
await Expect(new()
{
    Operation = Operation.Activate, File = file, Context = context,
    Fingerprint = choices.Fingerprint
});
await Expect(new()
{
    Operation = Operation.List, Version = "v1", Resource = "namespaces", Scope = Scope.Cluster
}, State.Denied);

foreach (var (group, resource, name) in new[]
{
    ("", "pods", "web"), ("apps", "deployments", "web"),
    ("", "services", "web"), ("forehold.test", "widgets", "sample")
})
{
    var query = new Request
    {
        Operation = Operation.List, Group = group, Version = "v1",
        Resource = resource, Scope = Scope.Namespace, Namespace = ns
    };
    var row = (await Expect(query)).Rows.Single(r => r.Name == name && r.Namespace == ns);
    query.Operation = Operation.Detail;
    query.Name = name;
    query.Uid = row.Uid;
    var detail = (await Expect(query)).Rows.Single();
    if (row.Uid.Length == 0 || detail.Uid != row.Uid || detail.Name != name || detail.Namespace != ns)
        throw new InvalidDataException(resource);
    Console.WriteLine($"{resource} list/detail OK");
}
