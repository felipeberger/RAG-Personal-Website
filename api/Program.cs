using System.Globalization;
using System.Text.Json;
using System.Threading.RateLimiting;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;

// Local dev only: load the nearest .env (real environment variables win). `dotnet run` is Development through
// Properties/launchSettings.json; production (environment unset) never reads a .env. Must run before the
// builder so AzureOpenAI__* variables in .env reach the configuration system too.
if (Startup.ShouldLoadDotEnv(Environment.GetEnvironmentVariable)) DotEnv.LoadNearest();

var builder = WebApplication.CreateBuilder(args);

// ---------- Configuration ----------
// appsettings.json "AzureOpenAI" section, overridable with env vars such as
// AzureOpenAI__Endpoint. AZURE_OPENAI_ENDPOINT (used by tools/ingest) is accepted as a fallback.
var settings = builder.Configuration.GetSection("AzureOpenAI").Get<AiSettings>() ?? new AiSettings();
if (string.IsNullOrWhiteSpace(settings.Endpoint))
    settings.Endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT") ?? "";
if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint))
    throw new InvalidOperationException(
        "Set AzureOpenAI:Endpoint (or AZURE_OPENAI_ENDPOINT) to your Azure OpenAI endpoint URL.");
if (settings.DailyQuestionLimit < 0)
    throw new InvalidOperationException(
        "AzureOpenAI:DailyQuestionLimit must be 0 (no cap) or the number of questions answered per UTC day.");

// ---------- Knowledge store ----------
var indexPath = ResolveIndexPath(settings.IndexPath);
var store = new KnowledgeStore(indexPath);

// The index records which deployment produced its vectors. Questions must use the same one.
if (!string.Equals(store.EmbeddingDeployment, settings.EmbeddingDeployment, StringComparison.Ordinal))
    throw new InvalidOperationException(
        $"Index was built with embedding deployment '{store.EmbeddingDeployment}' but the API is configured " +
        $"for '{settings.EmbeddingDeployment}'. Re-run tools/ingest or fix the configuration.");

// ---------- Services ----------
// No API keys anywhere: DefaultAzureCredential (az login locally, managed identity in Azure).
var azure = new AzureOpenAIClient(endpoint, new DefaultAzureCredential());

builder.Services.AddSingleton(store);
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
    azure.GetEmbeddingClient(settings.EmbeddingDeployment).AsIEmbeddingGenerator());
builder.Services.AddSingleton<IChatClient>(
    azure.GetChatClient(settings.ChatDeployment).AsIChatClient());
builder.Services.AddSingleton(sp => new ChatService(
    sp.GetRequiredService<KnowledgeStore>(),
    sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
    sp.GetRequiredService<IChatClient>(),
    sp.GetRequiredService<ILogger<ChatService>>(),
    settings.LogQuestionText));

// The ceiling on spending: at most DailyQuestionLimit questions per UTC day, whoever asks (see DailyQuota).
builder.Services.AddSingleton(new DailyQuota(settings.DailyQuestionLimit, TimeProvider.System));

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(settings.AllowedOrigins)
    .WithHeaders("Content-Type")
    .WithMethods("POST")));

// Behind Azure's proxy every request arrives from the proxy's address. Hosting:TrustForwardedHeaders=true (env
// Hosting__TrustForwardedHeaders) makes the rate limiter see the visitor's address instead. Off by default: on a
// directly exposed server X-Forwarded-For is forgeable (see Startup.ConfigureForwardedHeaders).
var trustForwardedHeaders = builder.Configuration.GetValue<bool>(Startup.TrustForwardedHeadersKey);
if (trustForwardedHeaders)
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(Startup.ConfigureForwardedHeaders);

// Basic abuse protection: every call costs money. The partition key is the visitor's IP (see above).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("chat", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

// Kestrel enforces the cap in production (including chunked bodies, which have no Content-Length).
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = ChatRequest.MaxBodyBytes);

var app = builder.Build();
if (trustForwardedHeaders) app.UseForwardedHeaders(); // first: CORS and the rate limiter must see the real address
app.UseCors();
app.UseRateLimiter();

// A declared size over the cap is refused before anything is read or parsed. This also works with the in-process
// test server, which has no Kestrel limits.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/chat") && context.Request.ContentLength > ChatRequest.MaxBodyBytes)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        await context.Response.WriteAsJsonAsync(new { error = "The request is too large." });
        return;
    }

    await next();
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", chunks = store.Count }));

app.MapPost("/api/chat", async (
        ChatRequest request, HttpContext http, ChatService chat, DailyQuota quota, ILogger<ChatService> log,
        CancellationToken ct) =>
    {
        if (request.Validate() is { } problem)
            return Results.BadRequest(new { error = problem });

        // Taken before anything is sent to Azure. Invalid requests above never use the allowance.
        var allowance = quota.TryTake();
        if (!allowance.Allowed)
        {
            if (allowance.FirstDenialToday) log.DailyLimitReached(quota.Limit);
            http.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(allowance.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            // "code" is what web/src/chat/streamChat.ts looks for to tell this 503 from a platform 503 (for example
            // while App Service restarts): change it there and in the tests together.
            return Results.Json(
                new { error = "The assistant has reached its daily limit. Try again tomorrow.", code = "daily-limit" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var turns = request.Messages!;

        IReadOnlyList<IndexedChunk> context;
        try
        {
            context = await chat.RetrieveAsync(turns, ct);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        catch (Exception ex)
        {
            log.RetrievalFailed(ex);
            return Results.Json(new { error = "The assistant is unavailable right now." },
                statusCode: StatusCodes.Status502BadGateway);
        }

        // Server-Sent Events: "sources" once, then "delta" per text fragment, then "done".
        var res = http.Response;
        res.ContentType = "text/event-stream";
        res.Headers.CacheControl = "no-cache";
        res.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await WriteEvent(res, "sources", context.Select(c => c.Id), ct);

            await foreach (var update in chat.StreamAnswerAsync(turns, context, ct))
                if (!string.IsNullOrEmpty(update.Text))
                    await WriteEvent(res, "delta", update.Text, ct);

            await WriteEvent(res, "done", new { }, ct);
        }
        catch (OperationCanceledException)
        {
            // Visitor closed the page; nothing to do.
        }
        catch (Exception ex)
        {
            log.StreamingFailed(ex);
            await WriteEvent(res, "error", "The assistant hit a problem. Please try again.", CancellationToken.None);
        }

        return Results.Empty;
    })
    .RequireRateLimiting("chat");

app.Run();

// ---------- Helpers ----------

static async Task WriteEvent(HttpResponse res, string name, object data, CancellationToken ct)
{
    // JSON-encode the payload so newlines inside text can't break SSE framing.
    await res.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data)}\n\n", ct);
    await res.Body.FlushAsync(ct);
}

static string ResolveIndexPath(string configured)
{
    if (Path.IsPathRooted(configured) || File.Exists(configured)) return configured;
    var besideBinary = Path.Combine(AppContext.BaseDirectory, configured);
    return File.Exists(besideBinary) ? besideBinary : configured; // let the store report the missing file
}

// Cached log delegates (CA1848): no per-call formatting or allocation when the level is off.
internal static class ChatLog
{
    private static readonly Action<ILogger, Exception?> RetrievalFailedMessage =
        LoggerMessage.Define(LogLevel.Error, new EventId(1, nameof(RetrievalFailed)), "Retrieval failed");

    private static readonly Action<ILogger, Exception?> StreamingFailedMessage =
        LoggerMessage.Define(LogLevel.Error, new EventId(2, nameof(StreamingFailed)), "Streaming failed");

    // Retrieval diagnostics: how many messages, which chunks matched and how well. Never the question
    // text, unless AzureOpenAI:LogQuestionText is switched on (see ChatService).
    private static readonly Action<ILogger, int, string, string, Exception?> RetrievedMessage =
        LoggerMessage.Define<int, string, string>(
            LogLevel.Information, new EventId(3, nameof(Retrieved)),
            "Chat retrieval: messages={MessageCount} hits={Hits} scores={Scores}");

    private static readonly Action<ILogger, int, string, string, string, Exception?> RetrievedWithQuestionMessage =
        LoggerMessage.Define<int, string, string, string>(
            LogLevel.Information, new EventId(4, nameof(RetrievedWithQuestion)),
            "Chat retrieval: messages={MessageCount} hits={Hits} scores={Scores} question={Question}");

    private static readonly Action<ILogger, int, Exception?> DailyLimitReachedMessage =
        LoggerMessage.Define<int>(
            LogLevel.Warning, new EventId(5, nameof(DailyLimitReached)),
            "Daily question limit of {Limit} reached; the chat answers 503 until the next UTC day");

    // Once per day, on the first refused question. Look for it when deciding whether the limit is set right.
    public static void DailyLimitReached(this ILogger log, int limit) => DailyLimitReachedMessage(log, limit, null);

    public static void Retrieved(this ILogger log, int messageCount, string hits, string scores) =>
        RetrievedMessage(log, messageCount, hits, scores, null);

    public static void RetrievedWithQuestion(this ILogger log, int messageCount, string hits, string scores, string question) =>
        RetrievedWithQuestionMessage(log, messageCount, hits, scores, question, null);

    public static void RetrievalFailed(this ILogger log, Exception ex) => RetrievalFailedMessage(log, ex);

    public static void StreamingFailed(this ILogger log, Exception ex) => StreamingFailedMessage(log, ex);
}

internal sealed class AiSettings
{
    public string Endpoint { get; set; } = "";
    public string EmbeddingDeployment { get; set; } = "text-embedding-3-small";
    public string ChatDeployment { get; set; } = "chat";
    public string IndexPath { get; set; } = "data/index.json";
    // Off by default: visitors' questions can contain personal details. Retrieval ids and scores are always logged.
    public bool LogQuestionText { get; set; }
    // The most questions answered per UTC day, from anyone: the only hard ceiling on spending (0 turns it off).
    // About $0.0025 a question with gpt-4.1-mini, so 500 is roughly $1.25 a day at most.
    public int DailyQuestionLimit { get; set; } = 500;
    // No default here on purpose: the configuration binder APPENDS configured items to an array property's
    // default, so a default would stay allowed next to whatever production sets. appsettings.json carries
    // the local-development origin instead.
    public string[] AllowedOrigins { get; set; } = [];
}
