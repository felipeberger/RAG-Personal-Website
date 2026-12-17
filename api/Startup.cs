using Microsoft.AspNetCore.HttpOverrides;

/// <summary>Startup decisions that are worth testing on their own, outside the top-level statements of Program.cs.</summary>
internal static class Startup
{
    /// <summary>
    /// Configuration key (environment variable <c>Hosting__TrustForwardedHeaders</c>) that makes the API take the
    /// visitor's address and scheme from the proxy's <c>X-Forwarded-*</c> headers. Off by default.
    /// </summary>
    public const string TrustForwardedHeadersKey = "Hosting:TrustForwardedHeaders";

    /// <summary>
    /// Forwarded-header rules for an API that sits behind exactly one proxy that appends the real client address
    /// (Azure App Service does). Only <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> are read (never
    /// <c>X-Forwarded-Host</c>), and with a <see cref="ForwardedHeadersOptions.ForwardLimit"/> of 1 only the LAST
    /// address in the list counts: that is the one the proxy added, so a visitor who sends their own
    /// <c>X-Forwarded-For</c> cannot choose the address the rate limiter sees. The proxy's own address is not
    /// checked (App Service gives no stable one), so enable this only when every request really passes through the
    /// proxy; on a directly exposed server the header would be forgeable.
    /// </summary>
    public static void ConfigureForwardedHeaders(ForwardedHeadersOptions options)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    }

    /// <summary>
    /// True only in Development: ASPNETCORE_ENVIRONMENT, or DOTNET_ENVIRONMENT when that is not set, equals
    /// "Development" (case-insensitive). Unset means Production, which is what App Service and containers run as, so
    /// a stray .env there is ignored. Locally, api/Properties/launchSettings.json makes `dotnet run` Development.
    /// </summary>
    public static bool ShouldLoadDotEnv(Func<string, string?> getEnv)
    {
        var environment = NonEmpty(getEnv("ASPNETCORE_ENVIRONMENT")) ?? NonEmpty(getEnv("DOTNET_ENVIRONMENT"));
        return string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
