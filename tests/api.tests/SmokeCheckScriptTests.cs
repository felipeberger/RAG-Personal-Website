using ApiTests.Helpers;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ApiTests;

/// <summary>
/// scripts/smoke-check.sh, the post-deploy check that deploy.yml runs, driven as a child process. The API and the site
/// are small stub servers, so every failure the script must catch can be produced on purpose; the real API is covered
/// by the last test. Needs bash and curl (the tests are skipped without them, never failed).
/// </summary>
public class SmokeCheckScriptTests
{
    private const string Site = "https://site.example";

    private static void AssertFails(ScriptResult result, string expected)
    {
        Assert.True(result.ExitCode == 1, $"expected exit 1, got {result.ExitCode}:\n{result.All}");
        Assert.Contains(expected, result.All, StringComparison.Ordinal);
    }

    private static void AssertPasses(ScriptResult result)
    {
        Assert.True(result.ExitCode == 0, $"expected exit 0, got {result.ExitCode}:\n{result.All}");
        Assert.Contains("all checks passed", result.Output, StringComparison.Ordinal);
    }

    private static Task<ScriptResult> RunApi(StubServer api, params string[] extra) =>
        SmokeScript.RunAsync(["--api", api.Url, "--origin", Site, .. SmokeScript.Fast, .. extra]);

    private static Task<ScriptResult> RunSite(StubServer site, params string[] extra) =>
        SmokeScript.RunAsync(["--site", site.Url, "--origin", Site, .. SmokeScript.Fast, .. extra]);

    // ---------- The script itself ----------

    [RequiresBashAndCurlFact]
    public async Task Script_HasValidBashSyntax()
    {
        var result = await SmokeScript.RunBashAsync("-n", SmokeScript.FilePath);

        Assert.True(result.ExitCode == 0, result.All);
    }

    [RequiresBashAndCurlFact]
    public async Task Help_PrintsTheUsage_AndExitsZero()
    {
        var result = await SmokeScript.RunAsync("--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage: smoke-check.sh", result.Output, StringComparison.Ordinal);
    }

    [RequiresBashAndCurlFact]
    public async Task UsageErrors_ExitWithTwo_AndSayWhatIsWrong()
    {
        var cases = new (string[] Args, string Message)[]
        {
            ([], "give --api, --site or both"),
            (["--bogus"], "unknown argument"),
            (["--api"], "needs a value"),
            (["--api", "https://api.example"], "--origin is required"),
            (["--api", "http://api.example", "--origin", Site], "plain http is only accepted for localhost"),
            (["--api", "https://api.example/v1", "--origin", Site], "must be an origin"),
            (["--site", "ftp://site.example"], "must be an origin"),
            (["--site", Site, "--dist", "/no/such/dir"], "index.html not found"),
            (["--site", Site, "--expect-chunks", "3"], "--expect-chunks needs --api"),
            (["--site", Site, "--chat-probe"], "--chat-probe needs --api"),
            (["--api", "https://api.example", "--origin", Site, "--expect-chunks", "many"], "must be a number"),
            (["--api", "https://api.example", "--origin", Site, "--retries", "0"], "positive integer"),
        };

        foreach (var (args, message) in cases)
        {
            var result = await SmokeScript.RunAsync(args);

            Assert.True(result.ExitCode == 2, $"{string.Join(' ', args)} exited {result.ExitCode}:\n{result.All}");
            Assert.Contains(message, result.Error, StringComparison.Ordinal);
        }
    }

    // ---------- The API ----------

    [RequiresBashAndCurlFact]
    public async Task HealthyApi_Passes()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { Chunks = 71 }.Handler);

        var result = await RunApi(api, "--expect-chunks", "71");

        AssertPasses(result);
        Assert.Contains("GET /health: status ok, 71 chunks", result.Output, StringComparison.Ordinal);
        Assert.Contains("CORS preflight allows " + Site, result.Output, StringComparison.Ordinal);
        Assert.Contains("answers 400 with the allow-origin header", result.Output, StringComparison.Ordinal);
    }

    [RequiresBashAndCurlFact]
    public async Task Health_WaitsAndRetries_WhileTheApiStarts()
    {
        var stub = new ApiStub { HealthFailuresBeforeOk = 2 };
        await using var api = await StubServer.StartAsync(stub.Handler);

        var result = await RunApi(api);

        AssertPasses(result);
        Assert.Contains("GET /health answered 503", result.Output, StringComparison.Ordinal);
        Assert.Equal(3, stub.HealthCalls);
    }

    [RequiresBashAndCurlFact]
    public async Task Health_GivesUpAfterTheRetries()
    {
        var stub = new ApiStub { HealthStatus = 503 };
        await using var api = await StubServer.StartAsync(stub.Handler);

        var result = await SmokeScript.RunAsync("--api", api.Url, "--origin", Site, "--delay", "1", "--retries", "2");

        AssertFails(result, "GET /health never answered 200 (last: 503)");
        Assert.Equal(2, stub.HealthCalls);
    }

    [RequiresBashAndCurlFact]
    public async Task Health400_FailsAtOnce_WithTheAllowedHostsHint()
    {
        var stub = new ApiStub { HealthStatus = 400 };
        await using var api = await StubServer.StartAsync(stub.Handler);

        var result = await RunApi(api);

        AssertFails(result, "AllowedHosts");
        Assert.Equal(1, stub.HealthCalls); // no retries: a wrong host name never fixes itself
    }

    [RequiresBashAndCurlFact]
    public async Task Health_WithAnotherChunkCountThanExpected_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { Chunks = 70 }.Handler);

        AssertFails(await RunApi(api, "--expect-chunks", "71"), "reports 70 chunks, expected 71");
    }

    [RequiresBashAndCurlFact]
    public async Task Health_WithABodyThatIsNotOk_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { HealthBody = """{"status":"starting"}""" }.Handler);

        AssertFails(await RunApi(api), "did not report status ok");
    }

    [RequiresBashAndCurlFact]
    public async Task Cors_WhenTheSiteOriginIsNotAllowed_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { AllowedOrigin = "https://someone-else.example" }.Handler);

        AssertFails(await RunApi(api), "CORS preflight from " + Site);
    }

    [RequiresBashAndCurlFact]
    public async Task Cors_WhenEveryOriginIsAllowed_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { AllowAnyOrigin = true }.Handler);

        AssertFails(await RunApi(api), "was answered with allow-origin");
    }

    [RequiresBashAndCurlFact]
    public async Task Cors_WhenPostIsNotAllowed_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { OmitPostFromAllowedMethods = true }.Handler);

        AssertFails(await RunApi(api), "allow-methods 'GET'");
    }

    [RequiresBashAndCurlFact]
    public async Task EmptyChatRequest_MustBeRejectedWith400_ByTheRealRouting()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { EmptyChatStatus = 500 }.Handler);

        AssertFails(await RunApi(api), "answered 500, expected 400");
    }

    [RequiresBashAndCurlFact]
    public async Task EmptyChatRequest_WhenRateLimited_SaysSo()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { EmptyChatStatus = 429 }.Handler);

        AssertFails(await RunApi(api), "hit the rate limit");
    }

    [RequiresBashAndCurlFact]
    public async Task EmptyChatRequest_WithoutTheCorsHeader_Fails()
    {
        await using var api = await StubServer.StartAsync(new ApiStub { EmptyChatOmitsCors = true }.Handler);

        AssertFails(await RunApi(api), "without an error body or the allow-origin header");
    }

    [RequiresBashAndCurlFact]
    public async Task ChatProbe_IsOptIn_AndNeedsAnEventDone()
    {
        var stub = new ApiStub();
        await using var api = await StubServer.StartAsync(stub.Handler);
        AssertPasses(await RunApi(api, "--chat-probe"));
        Assert.DoesNotContain("a real question", (await RunApi(api)).Output, StringComparison.Ordinal); // not without the flag

        await using var broken = await StubServer.StartAsync(new ApiStub { ChatProbeBody = "event: error\ndata: \"boom\"\n\n" }.Handler);
        AssertFails(await RunApi(broken, "--chat-probe"), "no clean 'event: done'");
    }

    // ---------- The site ----------

    [RequiresBashAndCurlFact]
    public async Task HealthySite_Passes()
    {
        await using var site = await StubServer.StartAsync(new SiteStub().Handler);

        var result = await RunSite(site);

        AssertPasses(result);
        Assert.Contains("canonical link is " + Site + "/", result.Output, StringComparison.Ordinal);
        Assert.Contains("GET /assets/app.js answers 200", result.Output, StringComparison.Ordinal);
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WithoutACsp_Fails()
    {
        await using var site = await StubServer.StartAsync(new SiteStub { NoCsp = true }.Handler);

        AssertFails(await RunSite(site), "no Content-Security-Policy header");
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WithACspThatAllowsInlineScript_Fails()
    {
        await using var site = await StubServer.StartAsync(new SiteStub { CspAllowsUnsafeInline = true }.Handler);

        AssertFails(await RunSite(site), "'unsafe-inline' or 'unsafe-eval'");
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WithoutNosniff_Fails()
    {
        await using var site = await StubServer.StartAsync(new SiteStub { NoNosniff = true }.Handler);

        AssertFails(await RunSite(site), "X-Content-Type-Options: nosniff is missing");
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WithAWrongCanonicalLink_Fails()
    {
        await using var site = await StubServer.StartAsync(new SiteStub { CanonicalHref = "https://elsewhere.example/" }.Handler);

        AssertFails(await RunSite(site), "canonical link " + Site + "/ not found");
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WhoseBundleIsMissing_Fails()
    {
        await using var site = await StubServer.StartAsync(new SiteStub { MissingJsAsset = true }.Handler);

        AssertFails(await RunSite(site), "GET /assets/app.js answered 404");
    }

    [RequiresBashAndCurlFact]
    public async Task Site_WhoseBundleIsServedAsHtml_Fails()
    {
        // A single-page-app fallback answering 200 with index.html for a missing file looks fine to a status check.
        await using var site = await StubServer.StartAsync(new SiteStub { JsAssetIsHtml = true }.Handler);

        AssertFails(await RunSite(site), "GET /assets/app.js answered 200 (text/html)");
    }

    [RequiresBashAndCurlFact]
    public async Task Csp_MustNameTheApiOrigin_InConnectSrc()
    {
        await using var api = await StubServer.StartAsync(new ApiStub().Handler);
        await using var good = await StubServer.StartAsync(new SiteStub { ApiOrigin = api.Url }.Handler);
        await using var bad = await StubServer.StartAsync(new SiteStub { ApiOrigin = api.Url, CspWithoutApi = true }.Handler);

        var passes = await SmokeScript.RunAsync(["--api", api.Url, "--site", good.Url, "--origin", Site, .. SmokeScript.Fast]);
        var fails = await SmokeScript.RunAsync(["--api", api.Url, "--site", bad.Url, "--origin", Site, .. SmokeScript.Fast]);

        AssertPasses(passes);
        Assert.Contains("CSP connect-src names the API origin " + api.Url, passes.Output, StringComparison.Ordinal);
        AssertFails(fails, "CSP connect-src does not name " + api.Url);
    }

    // ---------- Is the deployed site the build we just made? ----------

    private static string DistFor(string jsName)
    {
        var dir = Directory.CreateTempSubdirectory("smoke-dist-").FullName;
        File.WriteAllText(Path.Combine(dir, "index.html"), SiteStub.PageHtml(Site, jsName));
        return dir;
    }

    [RequiresBashAndCurlFact]
    public async Task Dist_WhenTheSiteServesThatBuild_Passes()
    {
        var dist = DistFor("app.js");
        try
        {
            await using var site = await StubServer.StartAsync(new SiteStub().Handler);

            var result = await RunSite(site, "--dist", dist);

            AssertPasses(result);
            Assert.Contains("serves the build from " + dist, result.Output, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dist, recursive: true); }
    }

    [RequiresBashAndCurlFact]
    public async Task Dist_WhenTheSiteKeepsServingAnotherBuild_FailsAfterTheRetries()
    {
        var dist = DistFor("app.js");
        try
        {
            await using var site = await StubServer.StartAsync(new SiteStub { JsName = "old.js" }.Handler);

            AssertFails(await RunSite(site, "--dist", dist), "still serves another build");
        }
        finally { Directory.Delete(dist, recursive: true); }
    }

    [RequiresBashAndCurlFact]
    public async Task Dist_WhenTheCdnServesTheOldBuildForAWhile_WaitsUntilItIsTheNewOne()
    {
        var dist = DistFor("app.js");
        try
        {
            var stub = new SiteStub { StaleResponses = 2 };
            await using var site = await StubServer.StartAsync(stub.Handler);

            var result = await RunSite(site, "--dist", dist);

            AssertPasses(result);
            Assert.Contains("still serves another build", result.Output, StringComparison.Ordinal);
            Assert.True(stub.PageCalls >= 3);
        }
        finally { Directory.Delete(dist, recursive: true); }
    }

    // ---------- The real API ----------

    [RequiresBashAndCurlFact]
    public async Task TheRealApi_PassesTheSameChecks()
    {
        using var index = new TempIndex(2, TempIndex.Fan(8));
        await using var factory = new ApiFactory(
            index, new FakeEmbedder([1f, 0f]), new FakeChatClient("Canberra"), allowedOrigins: [Site]);
        factory.UseKestrel(0);
        factory.StartServer();
        // The API answers to localhost only (AllowedHosts), so use that name, not the 127.0.0.1 Kestrel reports.
        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var url = new Uri(address).GetLeftPart(UriPartial.Authority).Replace("127.0.0.1", "localhost", StringComparison.Ordinal);

        var result = await SmokeScript.RunAsync(["--api", url, "--origin", Site, "--expect-chunks", "8", "--chat-probe", .. SmokeScript.Fast]);

        AssertPasses(result);
        Assert.Contains("a real question was answered", result.Output, StringComparison.Ordinal);
    }
}
