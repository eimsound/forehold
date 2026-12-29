using Forehold.Connections;
using System.Net.Http.Json;
using System.Text.Json;

namespace Forehold.Runtime;

public sealed partial class RuntimeClient
{
    public sealed partial class Writer
    {
        static bool MatchesPorts(Creation body, Container observed)
        {
            static bool Matches(PublishedPort expected, Binding actual) =>
                actual.Host == expected.Host && actual.Target == expected.Container && actual.Count == 1 &&
                actual.Supports(expected.Protocol) && (expected.HostIp == null || expected.HostIp == actual.Address);
            return body.Ports.All(p => observed.Ports.Any(b => Matches(p, b))) &&
                observed.Ports.All(b => body.Ports.Any(p => Matches(p, b))) &&
                observed.Ports.Distinct().Count() == observed.Ports.Length;
        }

        static string Reference(RuntimePlan plan) => plan.Target +
            (plan.Expected!.StartsWith("sha256:", StringComparison.Ordinal) ? "@" : ":") + plan.Expected;

        string PullPath(RuntimePlan plan)
        {
            if (!client.Native)
                return $"images/create?fromImage={Uri.EscapeDataString(plan.Target)}&tag={Uri.EscapeDataString(plan.Expected!)}"
                    + (plan.Platform == null ? "" : "&platform=" + Uri.EscapeDataString(plan.Platform));
            var path = "images/pull?reference=" + Uri.EscapeDataString(Reference(plan));
            if (plan.Platform?.Split('/') is { } parts)
                path += $"&OS={parts[0]}&Arch={parts[1]}" + (parts.Length == 3 ? "&Variant=" + parts[2] : "");
            return path;
        }

        async Task<WriteResult> PullResult(RuntimePlan plan, HttpResponseMessage response, CancellationToken ct)
        {
            var reference = Reference(plan);
            bool completed = false;
            string? hash = null;
            var stream = await response.Content.ReadAsStreamAsync(ct);
            await foreach (var root in JsonSerializer.DeserializeAsyncEnumerable(stream, Wire.Default.JsonElement,
                topLevelValues: true, cancellationToken: ct))
            {
                if (root.TryGetProperty("error", out var error) && !string.IsNullOrEmpty(error.GetString()) ||
                    root.TryGetProperty("errorDetail", out var detail) && detail.ValueKind != JsonValueKind.Null)
                    return new(WriteState.Failed, HttpStatus: (int)response.StatusCode);
                if (client.Native)
                {
                    string? id = root.TryGetProperty("id", out var value) ? value.GetString() : null;
                    if (string.IsNullOrEmpty(id) && root.TryGetProperty("images", out var images)
                        && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() == 1)
                        id = images[0].GetString();
                    if (!string.IsNullOrEmpty(id)) hash = ImageHash(id);
                    completed = hash != null;
                }
                else if (root.TryGetProperty("status", out var progress))
                {
                    var status = progress.GetString();
                    completed = status == "Status: Downloaded newer image for " + reference
                        || status == "Status: Image is up to date for " + reference;
                }
            }
            if (!completed || (int)response.StatusCode != 200) return new(WriteState.Unknown);
            var pulled = (await client.ListImagesAsync(ct)).Values.SingleOrDefault(i =>
                hash != null ? ImageHash(i.Id) == hash : i.Tags.Contains(reference) || i.RepoDigests.Contains(reference));
            return new(pulled == null ? WriteState.Unknown : WriteState.Succeeded, pulled?.Id);
        }

        public async Task<WriteResult> ConfirmAsync(RuntimePlan plan, SessionLease current, CancellationToken token = default)
        {
            if (plan.Owner != this || current != lease || !plan.Claim()) return new(WriteState.Rejected);
            var action = plan.Action;
            var target = plan.Target;
            bool dispatched = false;
            string? created = null, warning = null;
            int? status = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, client.session);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var ct = deadline.Token;

            async Task<HttpResponseMessage> Send(RuntimeAction operation, string id)
            {
                var path = operation switch
                {
                    RuntimeAction.Pull => PullPath(plan),
                    RuntimeAction.RemoveImage when client.Native => $"images/{id}?force=false",
                    RuntimeAction.Create when client.Native => "containers/create",
                    RuntimeAction.RemoveImage => $"images/{id}?force=false&noprune=true",
                    RuntimeAction.Create => $"containers/create?name={id}",
                    RuntimeAction.Start => $"containers/{id}/start",
                    RuntimeAction.Restart => $"containers/{id}/restart?t=10",
                    RuntimeAction.Stop => $"containers/{id}/stop?{(client.Native ? "timeout" : "t")}=10",
                    RuntimeAction.DeleteForce => $"containers/{id}?force=true&v=false",
                    RuntimeAction.DeleteExited => $"containers/{id}?force=false&v=false",
                    _ => throw new InvalidOperationException()
                };
                using var request = new HttpRequestMessage(operation is RuntimeAction.DeleteExited or RuntimeAction.DeleteForce or RuntimeAction.RemoveImage
                    ? HttpMethod.Delete : HttpMethod.Post, client.prefix + path);
                if (operation == RuntimeAction.Create)
                    request.Content = JsonContent.Create(plan.Body!.Json, Wire.Default.JsonElement);
                ct.ThrowIfCancellationRequested();
                plan.Ticket.Confirm(current);
                dispatched = true;
                status = null;
                var response = await client.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                status = (int)response.StatusCode;
                return response;
            }

            try
            {
                await Verify(ct);
                switch (action)
                {
                    case RuntimeAction.RemoveImage:
                        var image = await Image(target, true, ct);
                        if (string.Join(", ", image.Tags.Order(StringComparer.Ordinal)) != plan.Expected)
                            return new(WriteState.Rejected);
                        break;
                    case RuntimeAction.Create:
                        await Image(plan.Body!.Image, false, ct);
                        break;
                    case RuntimeAction.Pull: break;
                    default:
                        if ((await Resolve(target, action, ct)).State != plan.Expected) return new(WriteState.Rejected);
                        break;
                }

                using var response = await Send(action, target);
                if (!response.IsSuccessStatusCode)
                    return new(status is >= 400 and < 500 ? WriteState.Failed : WriteState.Unknown, HttpStatus: status);
                if (action is RuntimeAction.Start or RuntimeAction.Stop or RuntimeAction.Restart && status != 204)
                    return new(WriteState.Unknown, target, HttpStatus: status);
                if (action == RuntimeAction.Pull) return await PullResult(plan, response, ct);
                if (action == RuntimeAction.RemoveImage)
                    return new((await client.ListImagesAsync(ct)).Keys.Any(k => ImageHash(k) == ImageHash(target))
                        ? WriteState.Unknown : WriteState.Succeeded, target);
                if (action == RuntimeAction.Create)
                {
                    var result = await response.Content.ReadFromJsonAsync(Wire.Default.ContainerCreateResponse, ct);
                    if (result?.Warnings is { Length: > 0 })
                        warning = result.Warnings.Any(w => w?.Contains("limit", StringComparison.OrdinalIgnoreCase) == true)
                            ? $"{client.Kind} reported a limit warning. Verify effective resource limits."
                            : $"{client.Kind} reported a create warning. Verify effective container settings.";
                    created = target = Full(result?.Id);
                    if (plan.Body!.Start)
                    {
                        await Verify(ct);
                        var candidate = await Resolve(target, RuntimeAction.Start, ct);
                        if (candidate.ImageId == null || ImageHash(candidate.ImageId) != ImageHash(plan.Body.Image))
                            return new(WriteState.Partial, target, candidate) { Warning = warning };
                        using var start = await Send(RuntimeAction.Start, target);
                        if (status != 204) return new(WriteState.Partial, target, HttpStatus: status) { Warning = warning };
                    }
                }
                var observed = (await client.ListContainersAsync(ct)).GetValueOrDefault(target);
                bool matched = action switch
                {
                    RuntimeAction.DeleteExited or RuntimeAction.DeleteForce => observed == null,
                    RuntimeAction.Stop => observed?.State is "exited" or "stopped",
                    RuntimeAction.Create when !plan.Body!.Start => observed?.State is "created" or "configured",
                    RuntimeAction.Create => observed?.State == "running" && MatchesPorts(plan.Body!, observed),
                    _ => observed?.State == "running"
                };
                return new(matched && warning == null ? WriteState.Succeeded : created != null ? WriteState.Partial : WriteState.Unknown,
                    target, observed, status) { Warning = warning };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(created != null ? WriteState.Partial : dispatched ? WriteState.Unknown : WriteState.Rejected,
                    created ?? (action is RuntimeAction.Create or RuntimeAction.Pull ? null : target), HttpStatus: status) { Warning = warning };
            }
        }
    }
}
