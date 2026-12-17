using System.Net;
using System.Text;
using ApiTests.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ApiTests;

/// <summary>
/// What the API needs when it runs behind a proxy (Azure App Service): the visitor's address for the rate limiter
/// (<c>Hosting:TrustForwardedHeaders</c>) and the host names it answers to (<c>AllowedHosts</c>). The proxy is
/// simulated with an <c>X-Forwarded-For</c> header on the in-process server.
/// </summary>
public class HostingTests
{
    private const int Limit = 10; // the chat policy in Program.cs: 10 requests a minute per address

    private static TempIndex NewIndex() => new(2, TempIndex.Fan(8, _ => []));

    private static ApiFactory NewApi(TempIndex index, bool trustForwardedHeaders = false, string? allowedHosts = null) =>
        new(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            trustForwardedHeaders: trustForwardedHeaders, allowedHosts: allowedHosts);

    /// <summary>
    /// A request that costs nothing (invalid body, 400) but counts towards the rate limit, sent "through the proxy"
    /// with the given X-Forwarded-For value.
    /// </summary>
    private static async Task<HttpStatusCode> BadChatRequest(HttpClient client, string? forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> Get(HttpClient client, string path, string? host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (host is not null) request.Headers.Host = host;
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    // ---------- Forwarded headers ----------

    [Fact]
    public async Task ForwardedHeaders_AreIgnoredByDefault_SoAForgedAddressBuysNothing()
    {
        // Without the setting the API is assumed to be directly exposed, where X-Forwarded-For is just
        // visitor input. Every request counts against the same (unknown) address.
        using var index = NewIndex();
        await using var api = NewApi(index);
        var client = api.CreateClient();

        for (var i = 1; i <= Limit; i++)
            Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, $"203.0.113.{i}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await BadChatRequest(client, "203.0.113.99"));
    }

    [Fact]
    public async Task ForwardedHeaders_WhenTrusted_EachVisitorAddressHasItsOwnLimit()
    {
        using var index = NewIndex();
        await using var api = NewApi(index, trustForwardedHeaders: true);
        var client = api.CreateClient();

        for (var i = 1; i <= Limit; i++)
            Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, "203.0.113.1"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await BadChatRequest(client, "203.0.113.1"));
        // Another visitor is unaffected, and so is IPv6.
        Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, "203.0.113.2"));
        Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, "2001:db8::1"));
    }

    [Fact]
    public async Task ForwardedHeaders_WhenTrusted_OnlyTheAddressTheProxyAppendedCounts()
    {
        // A visitor who sends their own X-Forwarded-For gets it extended by the proxy: "forged, real". Only the last
        // entry (ForwardLimit = 1) is used, so changing the forged part does not dodge the limit.
        using var index = NewIndex();
        await using var api = NewApi(index, trustForwardedHeaders: true);
        var client = api.CreateClient();

        for (var i = 1; i <= Limit; i++)
            Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, $"10.0.0.{i}, 203.0.113.9"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await BadChatRequest(client, "10.0.0.200, 203.0.113.9"));
        Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, "10.0.0.1, 203.0.113.10"));
    }

    [Fact]
    public async Task ForwardedHeaders_WhenTrusted_AnAddressWithAPortIsTheSameVisitor()
    {
        // App Service appends the client address as "ip:port"; the port changes on every connection.
        using var index = NewIndex();
        await using var api = NewApi(index, trustForwardedHeaders: true);
        var client = api.CreateClient();

        for (var i = 1; i <= Limit; i++)
            Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(client, $"203.0.113.7:{50000 + i}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await BadChatRequest(client, "203.0.113.7:61000"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-address")]
    public async Task ForwardedHeaders_WhenTrusted_AMissingOrGarbageHeaderDoesNotBreakRequests(string? forwardedFor)
    {
        using var index = NewIndex();
        await using var api = NewApi(index, trustForwardedHeaders: true);

        Assert.Equal(HttpStatusCode.BadRequest, await BadChatRequest(api.CreateClient(), forwardedFor));
        Assert.Equal(HttpStatusCode.OK, await Get(api.CreateClient(), "/health", host: null));
    }

    [Fact]
    public void ForwardedHeaders_OptionsReadOnlyForAndProto_FromTheLastProxyHop_WithoutAProxyAllowList()
    {
        var options = new ForwardedHeadersOptions();

        Startup.ConfigureForwardedHeaders(options);

        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders); // never X-Forwarded-Host
        Assert.Equal(1, options.ForwardLimit);
        Assert.Empty(options.KnownProxies);      // App Service has no stable proxy address, so none can be listed
        Assert.Empty(options.KnownIPNetworks);   // (the defaults, loopback only, would reject the real proxy)
    }

    [Fact]
    public void ForwardedHeaders_TheShippedAppsettingsLeaveItOff()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false).Build();

        Assert.False(shipped.GetValue<bool>(Startup.TrustForwardedHeadersKey));
    }

    [Fact]
    public void ForwardedHeaders_TheSettingNameIsTheOneDocumented()
    {
        // The environment variable Hosting__TrustForwardedHeaders maps to this key; AGENTS.md and the deployment
        // settings use that name, so renaming it silently would leave production with the limit shared by everyone.
        Assert.Equal("Hosting:TrustForwardedHeaders", Startup.TrustForwardedHeadersKey);
    }

    // ---------- AllowedHosts ----------

    [Fact]
    public void AllowedHosts_TheShippedAppsettingsAllowOnlyLocalhost()
    {
        // Production must name its own host (AllowedHosts=api.example.com); forgetting it fails closed.
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false).Build();

        Assert.Equal("localhost", shipped["AllowedHosts"]);
    }

    [Fact]
    public async Task AllowedHosts_ByDefault_AnswersLocalhostAndRefusesOtherHosts()
    {
        using var index = NewIndex();
        await using var api = NewApi(index);
        var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await Get(client, "/health", host: null));            // TestServer's own host: localhost
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/health", host: "localhost:5000"));
        Assert.Equal(HttpStatusCode.BadRequest, await Get(client, "/health", host: "evil.example"));
        Assert.Equal(HttpStatusCode.BadRequest, await Get(client, "/health", host: "localhost.evil.example"));
    }

    [Fact]
    public async Task AllowedHosts_Configured_ReplacesTheDefault()
    {
        using var index = NewIndex();
        await using var api = NewApi(index, allowedHosts: "api.example.com;api2.example.com");
        var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await Get(client, "/health", host: "api.example.com"));
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/health", host: "API2.Example.com:443")); // case and port are ignored
        Assert.Equal(HttpStatusCode.BadRequest, await Get(client, "/health", host: "localhost"));
        Assert.Equal(HttpStatusCode.BadRequest, await Get(client, "/health", host: "other.example.com"));
    }

    [Fact]
    public async Task AllowedHosts_AlsoGuardsTheChatEndpoint()
    {
        using var index = NewIndex();
        await using var api = NewApi(index, allowedHosts: "api.example.com");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Host = "evil.example";

        using var response = await api.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        // Host filtering answered (its own page), not the chat handler, which would have replied with JSON.
        Assert.Contains("hostname is invalid", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }
}
