using Xunit;

namespace ApiTests;

/// <summary>
/// The API loads the nearest .env only in Development. In production a stray .env in the working directory (or a
/// parent folder) must never supply or break settings, and a malformed one would stop the API from starting.
/// </summary>
public class StartupTests
{
    private static Func<string, string?> Env(string? aspNetCore = null, string? dotNet = null) => name => name switch
    {
        "ASPNETCORE_ENVIRONMENT" => aspNetCore,
        "DOTNET_ENVIRONMENT" => dotNet,
        _ => null
    };

    [Theory]
    [InlineData("Development", null)]
    [InlineData("development", null)] // the check ignores case, like ASP.NET Core itself
    [InlineData("DEVELOPMENT", null)]
    [InlineData(null, "Development")]
    [InlineData("", "Development")] // an empty ASPNETCORE_ENVIRONMENT counts as not set
    [InlineData("Development", "Production")]
    public void DotEnv_IsLoaded_InDevelopment(string? aspNetCore, string? dotNet)
    {
        Assert.True(Startup.ShouldLoadDotEnv(Env(aspNetCore, dotNet)));
    }

    [Theory]
    [InlineData(null, null)] // App Service and containers leave it unset: that means Production
    [InlineData("", "")]
    [InlineData("Production", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "Development")] // ASPNETCORE_ENVIRONMENT wins over DOTNET_ENVIRONMENT
    [InlineData(null, "Production")]
    [InlineData("Dev", null)] // only the exact name
    [InlineData(" Development", null)]
    public void DotEnv_IsNotLoaded_Otherwise(string? aspNetCore, string? dotNet)
    {
        Assert.False(Startup.ShouldLoadDotEnv(Env(aspNetCore, dotNet)));
    }

    [Fact]
    public void LaunchSettings_RunLocalDevelopmentOnThePortTheViteProxyUses()
    {
        // `dotnet run` has no other way to be Development, and web/vite.config.ts proxies /api to this port.
        using var launch = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Helpers.RepoPaths.Combine("api", "Properties", "launchSettings.json")));
        var profile = launch.RootElement.GetProperty("profiles").EnumerateObject().First().Value;

        Assert.Equal("Development", profile.GetProperty("environmentVariables").GetProperty("ASPNETCORE_ENVIRONMENT").GetString());
        Assert.Equal("http://localhost:5000", profile.GetProperty("applicationUrl").GetString());
        var viteConfig = File.ReadAllText(Helpers.RepoPaths.Combine("web", "vite.config.ts"));
        Assert.Contains("http://localhost:5000", viteConfig);
    }
}
