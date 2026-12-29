using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Forehold.Clusters;

[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(TerminalSize))]
internal partial class KubeJson : JsonSerializerContext;
internal record TerminalSize(uint Width, uint Height);

internal sealed record Credentials(string Token, X509Certificate2? Certificate, DateTimeOffset Expiry);

internal sealed class KubeAuth(KubeConfig config)
{
    static string Pem(JsonNode node, string key) =>
        node.S(key + "-data") is { Length: > 0 } data ? Encoding.UTF8.GetString(Convert.FromBase64String(data)) :
        node.S(key) is { Length: > 0 } file ? File.ReadAllText(file) : "";

    internal string Authority { get; } = Pem(config.Cluster, "certificate-authority");

    internal async Task<Credentials> LoadAsync(CancellationToken ct)
    {
        var user = config.User;
        string token = user.S("token"), cert = Pem(user, "client-certificate"), key = Pem(user, "client-key");
        DateTimeOffset expiry = DateTimeOffset.MaxValue;
        if (user.S("tokenFile") is { Length: > 0 } path) token = (await File.ReadAllTextAsync(path, ct)).Trim();
        if (user["exec"] is { } plugin)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            JsonNode status;
            try { status = await ExecuteAsync(plugin, deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new KubeError(State.Unavailable, $"Credential plugin {plugin.S("command")} timed out after 30 seconds");
            }
            token = status.S("token");
            cert = status.S("clientCertificateData");
            key = status.S("clientKeyData");
            if (token == "" && cert == "") throw new InvalidDataException("ExecCredential returned no credentials");
            if (status.S("expirationTimestamp") is { Length: > 0 } time) expiry = DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);
        }
        if ((cert == "") != (key == "")) throw new InvalidDataException("Client certificate and key must be paired");
        X509Certificate2? client = cert == "" ? null : X509Certificate2.CreateFromPem(cert, key);
        if (OperatingSystem.IsWindows() && client != null)
        {
            // Schannel requires a key accessible through the Windows key provider.
            using var raw = client;
            var pfx = raw.Export(X509ContentType.Pkcs12);
            try { client = X509CertificateLoader.LoadPkcs12(pfx, null); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx); }
        }
        if (client != null && client.NotAfter.ToUniversalTime() < expiry) expiry = client.NotAfter.ToUniversalTime();
        return new(token, client, expiry);
    }

    async Task<JsonNode> ExecuteAsync(JsonNode plugin, CancellationToken ct)
    {
        var version = plugin.S("apiVersion");
        if (version is not ("client.authentication.k8s.io/v1" or "client.authentication.k8s.io/v1beta1") ||
            plugin.S("interactiveMode") == "Always")
            throw new KubeError(State.Unsupported, "Expected a noninteractive ExecCredential v1 or v1beta1 plugin");
        JsonObject spec = new() { ["interactive"] = false };
        if (plugin.Yes("provideClusterInfo"))
        {
            var cluster = config.Cluster.DeepClone().AsObject();
            cluster.Remove("certificate-authority");
            if (Authority != "") cluster["certificate-authority-data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Authority));
            cluster["insecure-skip-tls-verify"] = cluster.Yes("insecure-skip-tls-verify");
            foreach (var extension in cluster.Items("extensions"))
                if (extension.S("name") == "client.authentication.k8s.io/exec") cluster["config"] = extension!["extension"]?.DeepClone();
            cluster.Remove("extensions");
            spec["cluster"] = cluster;
        }
        var info = new JsonObject { ["kind"] = "ExecCredential", ["apiVersion"] = version, ["spec"] = spec };
        string command = plugin.S("command");
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (var arg in plugin.Items("args")) start.ArgumentList.Add(arg?.ToString() ?? "");
        foreach (var pair in plugin.Items("env")) start.Environment[pair.S("name")] = pair.S("value");
        start.Environment["KUBERNETES_EXEC_INFO"] = System.Text.Json.JsonSerializer.Serialize(info, KubeJson.Default.JsonObject);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {command}");
        process.StandardInput.Close();
        string diagnostic;
        JsonNode? result;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            diagnostic = await stderr;
            if (process.ExitCode != 0) throw new KubeError(State.Unavailable, $"{command} exited {process.ExitCode}: {diagnostic}");
            result = JsonNode.Parse(await stdout);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            throw;
        }
        if (result.S("kind") != "ExecCredential" || result.S("apiVersion") != version || result?["status"] == null)
            throw new InvalidDataException($"Invalid ExecCredential from {command}: {diagnostic}");
        return result["status"]!;
    }
}
