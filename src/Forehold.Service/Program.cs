using System.Net;
using Forehold.Connections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Forehold.Service;

public sealed record ServiceConfig(Profile[]? Profiles = null, bool TrustLoopback = false, int Limit = 16, int IdleSeconds = 300);

[JsonSerializable(typeof(ServiceConfig))]
[JsonSerializable(typeof(JsonObject))]
internal partial class Json : JsonSerializerContext;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var password = Password(args, Environment.GetEnvironmentVariable("FOREHOLD_PASSWORD"));
        Environment.SetEnvironmentVariable("FOREHOLD_PASSWORD", null);
        var file = Environment.GetEnvironmentVariable("FOREHOLD_CONFIG");
        var config = file == null ? new ServiceConfig() :
            JsonSerializer.Deserialize(File.ReadAllBytes(file), Json.Default.ServiceConfig) ?? throw new InvalidDataException();
        if (Environment.GetEnvironmentVariable("FOREHOLD_TRUST_LOOPBACK") is { } trust)
            config = config with { TrustLoopback = trust switch { "1" => true, "0" => false, _ => bool.Parse(trust) } };
        await using var app = Build(config, webRoot: Environment.GetEnvironmentVariable("FOREHOLD_WEBROOT"),
            password: password, authDir: Environment.GetEnvironmentVariable("FOREHOLD_AUTH_DIR"),
            dataDir: Environment.GetEnvironmentVariable("FOREHOLD_DATA_DIR"));
        await app.RunAsync();
    }

    internal static string? Password(string[] args, string? fallback)
    {
        string? supplied = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] != "--password" && !args[i].StartsWith("--password=", StringComparison.Ordinal)) continue;
            if (supplied != null || (args[i] == "--password" && i + 1 == args.Length))
                throw new InvalidDataException("Invalid password option");
            supplied = args[i] == "--password" ? args[++i] : args[i]["--password=".Length..];
        }
        return supplied ?? fallback;
    }

    static bool Secure(HttpContext http, ServiceConfig config) =>
        http.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() != null ||
        (config.TrustLoopback && http.Connection.RemoteIpAddress is {} peer && IPAddress.IsLoopback(peer)
            && http.Connection.LocalIpAddress is {} local && IPAddress.IsLoopback(local));

    public static WebApplication Build(ServiceConfig config, TimeProvider? clock = null, string? webRoot = null,
        string? password = null, string? authDir = null, string? dataDir = null)
    {
        if (config.Limit is < 1 or > 256 || config.IdleSeconds is < 1 or > 3600) throw new InvalidDataException();
        clock ??= TimeProvider.System;
        var web = new WebConfig(config, webRoot ?? "", password, authDir, dataDir);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production", WebRootPath = webRoot });
        builder.WebHost.UseSetting("forwardedHeaders_enabled", "false");
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.UseKestrel(o => o.AddServerHeader = false);
        builder.Services.AddSingleton(_ => new WebTickets(web, clock));
        builder.Services.AddSingleton(_ => new WebGateways(web.Profiles));
        builder.Services.AddHostedService(sp => new Workspaces(web, clock,
            sp.GetRequiredService<WebTickets>(), sp.GetRequiredService<WebGateways>()));
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = Timeout.InfiniteTimeSpan });
        var api = new WebEndpoints(app.Services.GetRequiredService<WebTickets>(),
            app.Services.GetServices<IHostedService>().OfType<Workspaces>().Single(), clock, app.Lifetime.ApplicationStopping);
        // Only the published client directory is public. Keep API paths out of static file handling.
        app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/auth") && !ctx.Request.Path.StartsWithSegments("/workspace") &&
            (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)), site =>
        {
            site.Use(async (context, next) =>
            {
                if (!Secure(context, config)) { context.Response.StatusCode = 403; return; }
                var headers = context.Response.Headers;
                headers.XFrameOptions = "DENY";
                headers.XContentTypeOptions = "nosniff";
                // Preserve Origin on same-origin browser POSTs.
                headers["Referrer-Policy"] = "same-origin";
                headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; " +
                    "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; worker-src 'self' blob:; " +
                    "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
                await next();
            });
            site.UseDefaultFiles();
            site.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache"
            });
        });
        app.Run(http => api.Handle(http, Secure(http, config)));
        return app;
    }
}

internal sealed class Failure(int status) : Exception
{
    public int Status => status;
}
