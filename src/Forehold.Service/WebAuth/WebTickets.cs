using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forehold.Service;

internal sealed class WebConfig
{
    public readonly ServiceConfig Options;
    public readonly ServerProfiles Profiles;
    public readonly byte[] PasswordHash;
    public readonly string? DirectoryPath;

    public WebConfig(ServiceConfig options, string root, string? password, string? directory, string? dataDir)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) ||
            string.IsNullOrWhiteSpace(password) || Encoding.UTF8.GetByteCount(password) > 4096)
            throw new InvalidDataException("Web hosting requires a client directory and password");
        Options = options;
        PasswordHash = Hash(password);
        DirectoryPath = Validate(directory);
        Profiles = new(options, Validate(dataDir));

        string? Validate(string? directory)
        {
            if (directory == null) return null;
            if (!Path.IsPathFullyQualified(directory)) throw new InvalidDataException("Use an absolute state directory");
            var full = Path.GetFullPath(directory);
            // Reject aliases as well as lexical containment. Both trees are trusted deployment inputs.
            foreach (var path in new[] { root, full })
                for (DirectoryInfo? d = new(path); d != null; d = d.Parent)
                    if (d.LinkTarget != null) throw new InvalidDataException("Use physical directories");
            var relative = Path.GetRelativePath(root, full);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Server state must be outside the web root");
            return full;
        }
    }

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

internal sealed record WebTicket(Guid Family, byte[] Digest, DateTimeOffset Expires)
{
    // Only in-flight requests may finish on the immediate predecessor. Never persist it.
    [JsonIgnore] public byte[]? Previous { get; init; }
    [JsonIgnore] public DateTimeOffset Grace { get; init; }
}

internal sealed record WebState(byte[] Salt, byte[] Verifier, WebTicket[] Tickets);

[JsonSerializable(typeof(WebState))]
internal partial class WebJson : JsonSerializerContext;

// Single writer per deployment. Commit before issuing a cookie or acknowledging revocation.
// Only digests of high-entropy tokens and a salted password verifier reach disk.
internal sealed class WebTickets : IDisposable
{
    internal const string Cookie = "__Host-Forehold";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    static readonly TimeSpan RenewalInterval = TimeSpan.FromMinutes(15);
    static readonly TimeSpan PreviousGrace = TimeSpan.FromSeconds(5);
    readonly Lock gate = new();
    readonly TimeProvider clock;
    readonly byte[] passwordHash;
    readonly string? file;
    readonly FileStream? lease;
    WebState state;

    public WebTickets(WebConfig config, TimeProvider clock)
    {
        this.clock = clock;
        passwordHash = config.PasswordHash;
        state = new(RandomNumberGenerator.GetBytes(32), [], []);
        if (config.DirectoryPath is not { } dir) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        file = Path.Combine(dir, "sessions.json");
        lease = OpenPrivate(Path.Combine(dir, ".lock"), FileMode.OpenOrCreate);
        try
        {
            WebState? saved = File.Exists(file)
                ? JsonSerializer.Deserialize(File.ReadAllBytes(file), WebJson.Default.WebState) : null;
            if (saved != null &&
                CryptographicOperations.FixedTimeEquals(saved.Verifier, Verifier(saved.Salt)))
                state = saved;
            else
            {
                // Replace the old epoch even if nobody logs in before the next password change.
                state = state with { Verifier = Verifier(state.Salt) };
                Commit([]);
            }
        }
        catch { lease.Dispose(); throw; }
    }

    byte[] Verifier(byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passwordHash, salt, 600_000, HashAlgorithmName.SHA256, 32);

    static FileStream OpenPrivate(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(path, options);
    }

    void Commit(WebTicket[] tickets)
    {
        var next = state with { Tickets = tickets };
        if (file != null)
        {
            var temp = file + "." + Path.GetRandomFileName();
            try
            {
                using (var stream = OpenPrivate(temp, FileMode.CreateNew))
                {
                    JsonSerializer.Serialize(stream, next, WebJson.Default.WebState);
                    stream.Flush(true);
                }
                File.Move(temp, file, true);
            }
            finally { File.Delete(temp); }
        }
        state = next;
    }

    static CookieOptions Options(DateTimeOffset expires) => new()
    {
        Path = "/", HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Expires = expires, MaxAge = Lifetime
    };

    WebTicket? Find(HttpContext http, DateTimeOffset now, out bool previous)
    {
        previous = false;
        if (http.Request.Cookies[Cookie] is not { Length: 64 } token) return null;
        var digest = WebConfig.Hash(token);
        foreach (var ticket in state.Tickets)
        {
            if (ticket.Expires <= now) continue;
            if (CryptographicOperations.FixedTimeEquals(ticket.Digest, digest)) return ticket;
            if (now < ticket.Grace && ticket.Previous != null && CryptographicOperations.FixedTimeEquals(ticket.Previous, digest))
            {
                previous = true;
                return ticket;
            }
        }
        return null;
    }

    public Guid? Login(HttpContext http, string password)
    {
        if (!CryptographicOperations.FixedTimeEquals(passwordHash, WebConfig.Hash(password))) throw new Failure(401);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var replaced = Find(http, now, out _)?.Family;
            var kept = state.Tickets.Where(t => t.Expires > now && t.Family != replaced).ToArray();
            if (kept.Length >= 256) throw new Failure(429);
            var token = RandomNumberGenerator.GetHexString(64);
            var ticket = new WebTicket(Guid.NewGuid(), WebConfig.Hash(token), now + Lifetime);
            Commit([.. kept, ticket]);
            http.Response.Cookies.Append(Cookie, token, Options(ticket.Expires));
            return replaced;
        }
    }

    public Guid Authenticate(HttpContext http, bool logout, bool renew = true)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var old = Find(http, now, out var previous) ?? throw new Failure(401);
            if (logout)
            {
                Commit(state.Tickets.Where(t => t.Family != old.Family).ToArray());
                http.Response.Cookies.Delete(Cookie, Options(now));
            }
            // Derive issuance from persisted expiry so a restart keeps the same renewal schedule.
            else if (renew && !previous && now >= old.Expires - Lifetime + RenewalInterval)
                http.Response.OnStarting(() => Renew(http, old));
            return old.Family;
        }
    }

    // Rotate only as headers go out. A long-running call leaves other tabs free to use
    // the current cookie and cannot overwrite a newer rotation or undo a logout.
    Task Renew(HttpContext http, WebTicket accepted)
    {
        if (http.Response.StatusCode is < 200 or >= 300) return Task.CompletedTask;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var old = state.Tickets.SingleOrDefault(t => t.Family == accepted.Family &&
                CryptographicOperations.FixedTimeEquals(t.Digest, accepted.Digest));
            if (old == null || old.Expires <= now || http.RequestAborted.IsCancellationRequested)
                return Task.CompletedTask;
            var token = RandomNumberGenerator.GetHexString(64);
            var ticket = old with
            {
                Expires = now + Lifetime,
                Digest = WebConfig.Hash(token), Previous = old.Digest,
                Grace = old.Expires < now + PreviousGrace ? old.Expires : now + PreviousGrace
            };
            Commit(state.Tickets.Select(t => t == old ? ticket : t).ToArray());
            http.Response.Cookies.Append(Cookie, token, Options(ticket.Expires));
        }
        return Task.CompletedTask;
    }

    public bool Active(Guid family)
    {
        lock (gate) return state.Tickets.Any(t => t.Family == family && t.Expires > clock.GetUtcNow());
    }

    public void Dispose() => lease?.Dispose();
}
