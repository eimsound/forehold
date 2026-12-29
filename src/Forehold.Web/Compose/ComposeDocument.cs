using System.Text;
using System.Text.Json.Nodes;

namespace Forehold.Desktop.Manifests;

// Only the workspace owns a filesystem baseline. The opaque revision changes after each save.
internal sealed record ComposeDocument(WebChannel Channel, string Revision, string FilePath, string Text)
{
    internal const int MaxBytes = 1024 * 1024;
    string? ticket;
    string? prepared;

    JsonObject Input(string text)
    {
        var utf8 = new UTF8Encoding(false, true);
        if (text.Length > MaxBytes || utf8.GetByteCount(text) > MaxBytes || text.Contains('\0'))
            throw new InvalidDataException();
        return new() { ["revision"] = Revision, ["data"] = Convert.ToBase64String(utf8.GetBytes(text)) };
    }

    internal sealed class UnconfirmedSave(Exception cause) : IOException(null, cause);

    internal async Task<ComposeDocument> SaveAsync(string text, CancellationToken token)
    {
        var input = Input(text);
        try
        {
            var result = await Channel.Post("compose/save", input, token);
            return new(Channel, result["revision"]!.GetValue<string>(), FilePath, text);
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.BadRequest) { throw; }
        catch (Exception e) { throw new UnconfirmedSave(e); }
    }

    internal async Task PrepareAsync(string text, CancellationToken token)
    {
        ticket = prepared = null;
        var result = await Channel.Post("compose/prepare-test", Input(text), token);
        token.ThrowIfCancellationRequested();
        ticket = result["ticket"]!.GetValue<string>();
        prepared = text;
    }

    internal async Task<int> TestAsync(string text, bool approved, CancellationToken token)
    {
        if (!approved || ticket == null || text != prepared) throw new UnauthorizedAccessException();
        var input = new JsonObject { ["revision"] = Revision, ["ticket"] = ticket, ["approved"] = true };
        ticket = prepared = null;
        var result = await Channel.Post("compose/test", input, token);
        return result["code"]!.GetValue<int>();
    }
}
