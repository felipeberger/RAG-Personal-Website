/// <summary>Startup decisions that are worth testing on their own, outside the top-level statements of Program.cs.</summary>
internal static class Startup
{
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
