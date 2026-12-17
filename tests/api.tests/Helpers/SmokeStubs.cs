using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ApiTests.Helpers;

/// <summary>Skips a test, instead of failing it, on a machine without bash or curl (the script needs both).</summary>
internal sealed class RequiresBashAndCurlFactAttribute : FactAttribute
{
    public RequiresBashAndCurlFactAttribute()
    {
        if (!OnPath("bash") || !OnPath("curl")) Skip = "the scripts under test need bash and curl on the PATH.";
    }

    internal static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, program)));
}

/// <summary>The same skip rule for data-driven tests.</summary>
internal sealed class RequiresBashAndCurlTheoryAttribute : TheoryAttribute
{
    public RequiresBashAndCurlTheoryAttribute()
    {
        if (!RequiresBashAndCurlFactAttribute.OnPath("bash") || !RequiresBashAndCurlFactAttribute.OnPath("curl"))
            Skip = "the scripts under test need bash and curl on the PATH.";
    }
}

internal sealed record ScriptResult(int ExitCode, string Output, string Error)
{
    public string All => Output + Error;
}

/// <summary>Runs scripts/smoke-check.sh as a child process.</summary>
internal static class SmokeScript
{
    public static string FilePath => RepoPaths.Combine("scripts", "smoke-check.sh");

    /// <summary>Quick retries so a failing wait-for-it check ends in seconds.</summary>
    public static readonly string[] Fast = ["--delay", "1", "--retries", "3"];

    public static async Task<ScriptResult> RunAsync(params string[] args) => await RunBashAsync([FilePath, .. args]);

    public static async Task<ScriptResult> RunBashAsync(params string[] bashArguments)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in bashArguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await process.WaitForExitAsync(timeout.Token);
        return new ScriptResult(process.ExitCode, await output, await error);
    }
}

/// <summary>A throwaway HTTP server on a free local port with one request handler.</summary>
internal sealed class StubServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StubServer(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    /// <summary>For example http://127.0.0.1:5123 (the only plain-http form the script accepts besides localhost).</summary>
    public string Url { get; }

    public static async Task<StubServer> StartAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // The API's appsettings.json (AllowedHosts: localhost) is copied next to the tests and would be read here too.
        builder.Configuration["AllowedHosts"] = "*";
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new StubServer(app, url);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// An API as the smoke script expects to find it, with switches to break one thing at a time. The default is a
/// healthy API that allows <see cref="AllowedOrigin"/> and rejects an empty chat request with 400.
/// </summary>
internal sealed class ApiStub
{
    public string AllowedOrigin { get; init; } = "https://site.example";
    public int Chunks { get; init; } = 3;
    /// <summary>When set, /health always answers this status.</summary>
    public int? HealthStatus { get; init; }
    /// <summary>/health answers 503 this many times, then 200.</summary>
    public int HealthFailuresBeforeOk { get; init; }
    public string? HealthBody { get; init; }
    public bool AllowAnyOrigin { get; init; }
    public bool OmitPostFromAllowedMethods { get; init; }
    public int EmptyChatStatus { get; init; } = 400;
    public bool EmptyChatOmitsCors { get; init; }
    /// <summary>What a real question gets back: SSE text.</summary>
    public string ChatProbeBody { get; init; } = "event: sources\ndata: []\n\nevent: delta\ndata: \"Canberra\"\n\nevent: done\ndata: {}\n\n";

    public int HealthCalls { get; private set; }

    public RequestDelegate Handler => async context =>
    {
        var request = context.Request;
        var response = context.Response;
        var origin = request.Headers.Origin.ToString();

        if (request.Path == "/health" && request.Method == "GET")
        {
            HealthCalls++;
            if (HealthStatus is { } status) { response.StatusCode = status; return; }
            if (HealthCalls <= HealthFailuresBeforeOk) { response.StatusCode = 503; return; }
            response.ContentType = "application/json";
            await response.WriteAsync(HealthBody ?? string.Create(CultureInfo.InvariantCulture, $$"""{"status":"ok","chunks":{{Chunks}}}"""));
            return;
        }

        if (request.Path == "/api/chat" && request.Method == "OPTIONS")
        {
            response.StatusCode = 204;
            if (AllowAnyOrigin || origin == AllowedOrigin)
            {
                response.Headers["Access-Control-Allow-Origin"] = origin;
                response.Headers["Access-Control-Allow-Methods"] = OmitPostFromAllowedMethods ? "GET" : "POST";
                response.Headers["Access-Control-Allow-Headers"] = "content-type";
            }
            return;
        }

        if (request.Path == "/api/chat" && request.Method == "POST")
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (origin == AllowedOrigin && !EmptyChatOmitsCors) response.Headers["Access-Control-Allow-Origin"] = origin;
            if (body.Contains("\"messages\"", StringComparison.Ordinal))
            {
                response.ContentType = "text/event-stream";
                await response.WriteAsync(ChatProbeBody);
                return;
            }
            response.StatusCode = EmptyChatStatus;
            response.ContentType = "application/json";
            await response.WriteAsync("""{"error":"Send at least one message."}""");
            return;
        }

        response.StatusCode = 404;
    };
}

/// <summary>
/// A built site as the smoke script expects to find it: a page with a canonical link and two assets, served with a
/// Content-Security-Policy and nosniff. Each switch breaks one thing.
/// </summary>
internal sealed class SiteStub
{
    public string SiteOrigin { get; init; } = "https://site.example";
    public string? ApiOrigin { get; init; }
    public bool NoCsp { get; init; }
    public bool CspAllowsUnsafeInline { get; init; }
    public bool CspWithoutApi { get; init; }
    public bool NoNosniff { get; init; }
    public string? CanonicalHref { get; init; }
    public bool MissingJsAsset { get; init; }
    public bool JsAssetIsHtml { get; init; }
    /// <summary>The page references this script instead of app.js (a different build).</summary>
    public string JsName { get; init; } = "app.js";
    /// <summary>Serve a stale build (other.js) this many times before the real one.</summary>
    public int StaleResponses { get; init; }

    public int PageCalls { get; private set; }

    public static string PageHtml(string siteOrigin, string jsName, string? canonicalHref = null) => $"""
        <!doctype html><html><head>
        <link rel="canonical" href="{canonicalHref ?? siteOrigin + "/"}">
        <script type="module" crossorigin src="/assets/{jsName}"></script>
        <link rel="stylesheet" crossorigin href="/assets/app.css">
        </head><body><div id="root"></div></body></html>
        """;

    public RequestDelegate Handler => async context =>
    {
        var request = context.Request;
        var response = context.Response;

        if (request.Path == "/")
        {
            PageCalls++;
            var js = PageCalls <= StaleResponses ? "other.js" : JsName;
            var connect = ApiOrigin is null || CspWithoutApi ? "'self' data:" : $"'self' data: {ApiOrigin}";
            var scripts = CspAllowsUnsafeInline ? "'self' 'unsafe-inline'" : "'self'";
            if (!NoCsp)
                response.Headers["Content-Security-Policy"] = $"default-src 'none'; script-src {scripts}; connect-src {connect}; object-src 'none'";
            if (!NoNosniff) response.Headers["X-Content-Type-Options"] = "nosniff";
            response.ContentType = "text/html";
            await response.WriteAsync(PageHtml(SiteOrigin, js, CanonicalHref));
            return;
        }

        if (request.Path.StartsWithSegments("/assets", StringComparison.Ordinal))
        {
            var name = request.Path.Value!["/assets/".Length..];
            if (name.EndsWith(".js", StringComparison.Ordinal) && MissingJsAsset) { response.StatusCode = 404; return; }
            response.ContentType = name.EndsWith(".js", StringComparison.Ordinal)
                ? (JsAssetIsHtml ? "text/html" : "text/javascript")
                : "text/css";
            await response.WriteAsync("x");
            return;
        }

        response.StatusCode = 404;
    };
}
