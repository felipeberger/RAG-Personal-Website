using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ApiTests.Helpers;

/// <summary>
/// The real API (Program.cs: routing, SSE, rate limiting, CORS, startup checks) hosted in-process, with only
/// the two Azure clients replaced by fakes and the settings pointed at a throwaway index. Each test builds its
/// own instance, so rate-limit counters and settings never leak between tests, and no environment variable or
/// other process-wide state is changed.
/// </summary>
internal sealed class ApiFactory(
    TempIndex index,
    FakeEmbedder embedder,
    IChatClient chat,
    string? embeddingDeployment = "test-deployment",
    string[]? allowedOrigins = null,
    bool logQuestionText = false,
    LogCapture? logs = null,
    bool trustForwardedHeaders = false,
    string? allowedHosts = null,
    int? dailyQuestionLimit = null,
    DailyQuota? dailyQuota = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (dailyQuestionLimit is not null)
            builder.UseSetting("AzureOpenAI:DailyQuestionLimit", dailyQuestionLimit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (trustForwardedHeaders) builder.UseSetting(Startup.TrustForwardedHeadersKey, "true");
        if (allowedHosts is not null) builder.UseSetting("AllowedHosts", allowedHosts);
        if (logQuestionText) builder.UseSetting("AzureOpenAI:LogQuestionText", "true");
        if (logs is not null) builder.ConfigureLogging(l => l.AddProvider(logs));

        // Program.cs requires an endpoint; the fakes below mean it is never contacted.
        builder.UseSetting("AzureOpenAI:Endpoint", "https://fake.openai.azure.com/");
        builder.UseSetting("AzureOpenAI:IndexPath", index.Path);
        builder.UseSetting("AzureOpenAI:EmbeddingDeployment", embeddingDeployment);
        for (var i = 0; i < (allowedOrigins?.Length ?? 0); i++)
            builder.UseSetting($"AzureOpenAI:AllowedOrigins:{i}", allowedOrigins![i]);

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder);
            services.RemoveAll<IChatClient>();
            services.AddSingleton(chat);
            if (dailyQuota is not null)
            {
                // A quota on a clock the test controls, instead of the one built from the setting.
                services.RemoveAll<DailyQuota>();
                services.AddSingleton(dailyQuota);
            }
        });
    }
}

/// <summary>Reads Server-Sent Events the way web/src/chat/streamChat.ts does.</summary>
internal static class Sse
{
    public sealed record Event(string Name, string RawData)
    {
        /// <summary>The payload decoded from JSON (the API JSON-encodes every payload).</summary>
        public JsonElement Data => JsonElement.Parse(RawData);
    }

    /// <summary>Events are separated by a blank line; each has "event:" and one or more "data:" lines.</summary>
    public static List<Event> Parse(string body)
    {
        var events = new List<Event>();
        foreach (var block in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var name = "message";
            var data = new List<string>();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) name = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Add(line[5..].TrimStart());
            }
            if (data.Count > 0) events.Add(new Event(name, string.Join("\n", data)));
        }
        return events;
    }
}
