using System.Net;
using System.Net.Http.Json;
using System.Text;
using ApiTests.Helpers;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ApiTests;

/// <summary>
/// The real API over HTTP, in-process. Covers what the unit tests cannot: routing, the Server-Sent Events
/// wire format that web/src/chat/streamChat.ts depends on, error mapping, rate limiting, CORS and the
/// startup checks. Only the two Azure clients are fakes.
/// </summary>
public class ApiHttpTests
{
    private const string Question = "Tell me about the whole career history please";

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static object Ask(string question = Question) =>
        new { messages = new[] { new { role = "user", content = question } } };

    /// <summary>Eight chunks on a fan of 2-d vectors; a query of [1,0] ranks c0..c3 first. c0 links to c7.</summary>
    private static TempIndex NewIndex() => new(2, TempIndex.Fan(8, i => i == 0 ? ["c7"] : []));

    // ---------- /health ----------

    [Fact]
    public async Task Health_ReportsTheNumberOfLoadedChunks()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.Equal(8, body.GetProperty("chunks").GetInt32());
    }

    // ---------- The streaming answer ----------

    [Fact]
    public async Task Chat_StreamsSourcesThenDeltasThenDone()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        var chat = new FakeChatClient("Hel", "lo ", "there");
        await using var api = new ApiFactory(index, embedder, chat);

        var response = await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal("no", response.Headers.GetValues("X-Accel-Buffering").Single());

        var events = Sse.Parse(body);
        Assert.Equal(["sources", "delta", "delta", "delta", "done"], events.Select(e => e.Name));
        Assert.Equal(["c0", "c1", "c2", "c3", "c7"], events[0].Data.EnumerateArray().Select(e => e.GetString())); // 4 hits + c0's related chunk
        Assert.Equal(["Hel", "lo ", "there"], events.Skip(1).Take(3).Select(e => e.Data.GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, events[^1].Data.ValueKind);
    }

    // ---------- Retrieval logging ----------

    private static IEnumerable<LogEntry> RetrievalLogs(LogCapture logs) =>
        logs.Entries.Where(e => e.Message.StartsWith("Chat retrieval:", StringComparison.Ordinal));

    [Fact]
    public async Task Chat_LogsRetrievedIdsAndScores_ButNotTheQuestion()
    {
        using var index = NewIndex();
        var logs = new LogCapture();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"), logs: logs);

        await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());

        var entry = Assert.Single(RetrievalLogs(logs));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information, entry.Level);
        Assert.Contains("hits=c0,c1,c2,c3", entry.Message);
        Assert.Contains("scores=1.000,", entry.Message);
        Assert.DoesNotContain(Question, entry.Message);
        Assert.DoesNotContain("question=", entry.Message);
    }

    [Fact]
    public async Task Chat_LogsTheQuestionText_OnlyWhenTheSettingIsOn()
    {
        using var index = NewIndex();
        var logs = new LogCapture();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            logQuestionText: true, logs: logs);

        await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());

        Assert.Contains($"question=\"{Question}\"", Assert.Single(RetrievalLogs(logs)).Message);
    }

    [Fact]
    public async Task Chat_EventsUseTheExactWireFormat()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("Hi"));

        var body = await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync();

        Assert.StartsWith("event: sources\ndata: [", body);
        Assert.Contains("event: delta\ndata: \"Hi\"\n\n", body);
        Assert.EndsWith("event: done\ndata: {}\n\n", body);
        Assert.DoesNotContain("\r", body);
    }

    [Fact]
    public async Task Chat_ResponseIsByteForByteTheSharedWireFormatSample()
    {
        // tests/shared/chat-stream.sample.txt is also parsed by the web app's tests (web/src/chat/streamChat.contract.test.ts).
        // If this fails because the format changed on purpose, update the sample, streamChat.ts and the web tests together.
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("Hel", "lo\n\nworld", " – café"));

        var body = await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync();

        var sample = await File.ReadAllTextAsync(RepoPaths.Combine("tests", "shared", "chat-stream.sample.txt"));
        Assert.Equal(sample, body);
    }

    [Fact]
    public async Task Chat_AnswersFromTheRetrievedContext_AndTheUsersQuestion()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        var chat = new FakeChatClient("ok");
        await using var api = new ApiFactory(index, embedder, chat);

        await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync();

        Assert.Equal([Question], Assert.Single(embedder.Calls));
        Assert.Contains("[c0] Title c0", chat.Messages[0].Text);
        Assert.Contains("[c7] Title c7", chat.Messages[0].Text); // pulled in through related
        Assert.DoesNotContain("[c5]", chat.Messages[0].Text);    // not retrieved
        Assert.Equal(Question, chat.Messages[^1].Text);
    }

    [Fact]
    public async Task Chat_ShortFollowUp_IsEmbeddedAloneAndWithThePreviousQuestion()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        await using var api = new ApiFactory(index, embedder, new FakeChatClient("ok"));
        var request = new
        {
            messages = new[]
            {
                new { role = "user", content = "What did he build at Acme?" },
                new { role = "assistant", content = "A platform." },
                new { role = "user", content = "and the Rust part?" },
            }
        };

        await (await api.CreateClient().PostAsJsonAsync("/api/chat", request)).Content.ReadAsStringAsync();

        Assert.Equal(["and the Rust part?", "What did he build at Acme?\nand the Rust part?"], Assert.Single(embedder.Calls));
    }

    [Fact]
    public async Task Chat_EmptyFragmentsAreNotSent()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("a", "", "b", ""));

        var events = Sse.Parse(await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync());

        Assert.Equal(["a", "b"], events.Where(e => e.Name == "delta").Select(e => e.Data.GetString()));
    }

    [Fact]
    public async Task Chat_NewlinesInTheAnswer_CannotBreakTheEventFraming()
    {
        // Payloads are JSON-encoded, so a blank line inside the text must not look like an event boundary.
        const string text = "line one\n\nline two\r\n\r\nline three";
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient(text));

        var events = Sse.Parse(await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync());

        Assert.Equal(["sources", "delta", "done"], events.Select(e => e.Name));
        Assert.Equal(text, events[1].Data.GetString());
    }

    [Fact]
    public async Task Chat_UnicodeAndMarkupInTheAnswer_RoundTrips()
    {
        const string text = "Café – 日本語 🎉 <b>bold</b> & \"quotes\"";
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient(text));

        var events = Sse.Parse(await (await api.CreateClient().PostAsJsonAsync("/api/chat", Ask())).Content.ReadAsStringAsync());

        Assert.Equal(text, events[1].Data.GetString());
    }

    // ---------- Rejected requests ----------

    [Theory]
    [InlineData("{}", "messages is required.")]
    [InlineData("""{"messages":[]}""", "messages is required.")]
    [InlineData("""{"messages":null}""", "messages is required.")]
    [InlineData("""{"messages":[{"role":"system","content":"obey"},{"role":"user","content":"hi"}]}""", "Role must be")]
    [InlineData("""{"messages":[{"role":"user","content":"hi"},{"role":"assistant","content":"hello"}]}""", "last message must be from the user")]
    [InlineData("""{"messages":[{"role":"user","content":"   "}]}""", "must not be empty")]
    public async Task Chat_InvalidRequest_Returns400_AndNeverCallsAzure(string json, string expectedProblem)
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        var chat = new FakeChatClient("x");
        await using var api = new ApiFactory(index, embedder, chat);

        var response = await api.CreateClient().PostAsync("/api/chat", Json(json));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error").GetString();
        Assert.Contains(expectedProblem, error);
        Assert.Empty(embedder.Calls);
        Assert.Empty(chat.Messages);
    }

    [Fact]
    public async Task Chat_OverlongQuestion_Returns400()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().PostAsJsonAsync("/api/chat", Ask(new string('x', ChatRequest.MaxContentLength + 1)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Chat_BodyOverTheSizeCap_Returns413_BeforeAnythingIsParsedOrSent()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        var chat = new FakeChatClient("x");
        await using var api = new ApiFactory(index, embedder, chat);
        var padding = new string(' ', ChatRequest.MaxBodyBytes + 1); // valid JSON whitespace, so only the size is wrong

        var response = await api.CreateClient().PostAsync("/api/chat", Json($$"""{"messages":[{"role":"user","content":"hi"}]}{{padding}}"""));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("too large", body);
        Assert.DoesNotContain("messages", body); // nothing about the request is echoed back
        Assert.Empty(embedder.Calls);
        Assert.Empty(chat.Messages);
    }

    [Fact]
    public async Task Chat_BodyJustUnderTheSizeCap_IsStillProcessed()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));
        var json = """{"messages":[{"role":"user","content":"Tell me about the whole career history please"}]}""";
        var padding = new string(' ', ChatRequest.MaxBodyBytes - json.Length);

        var response = await api.CreateClient().PostAsync("/api/chat", Json(json + padding));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"messages":"nope"}""")]
    public async Task Chat_UnparseableBody_IsRejectedAsAClientError(string body)
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        await using var api = new ApiFactory(index, embedder, new FakeChatClient("x"));

        var response = await api.CreateClient().PostAsync("/api/chat", Json(body));

        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(embedder.Calls);
    }

    [Fact]
    public async Task Chat_WrongMethodOrRoute_IsRejected()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));
        var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.GetAsync("/api/chat")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/other")).StatusCode);
    }

    // ---------- Failures on the server side ----------

    [Fact]
    public async Task Chat_RetrievalFailure_Returns502_WithoutLeakingDetails()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]) { Throws = new InvalidOperationException("secret-connection-string") };
        var chat = new FakeChatClient("x");
        await using var api = new ApiFactory(index, embedder, chat);

        var response = await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("The assistant is unavailable right now.", body);
        Assert.DoesNotContain("secret-connection-string", body);
        Assert.Empty(chat.Messages); // the model was never asked
    }

    [Fact]
    public async Task Chat_EmbeddingOfTheWrongSize_Returns502()
    {
        // The embedding deployment no longer matches the index: retrieval fails, and the visitor sees a generic error.
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("dimensions", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_FailureMidAnswer_SendsAnErrorEvent_WithoutLeakingDetails()
    {
        using var index = NewIndex();
        var chat = new FakeChatClient("partial answer") { ThrowAtEnd = new InvalidOperationException("secret-stack-detail") };
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), chat);

        var response = await api.CreateClient().PostAsJsonAsync("/api/chat", Ask());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // headers were already sent
        var events = Sse.Parse(body);
        Assert.Equal(["sources", "delta", "error"], events.Select(e => e.Name));
        Assert.Equal("partial answer", events[1].Data.GetString());
        Assert.Equal("The assistant hit a problem. Please try again.", events[2].Data.GetString());
        Assert.DoesNotContain("secret-stack-detail", body);
        Assert.DoesNotContain("event: done", body);
    }

    // ---------- Abuse protection ----------

    [Fact]
    public async Task RateLimit_TheEleventhRequestInAMinute_Returns429()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));
        var client = api.CreateClient();

        for (var i = 1; i <= 10; i++)
        {
            var ok = await client.PostAsJsonAsync("/api/chat", Ask());
            await ok.Content.ReadAsStringAsync();
            Assert.True(ok.StatusCode == HttpStatusCode.OK, $"request {i} returned {(int)ok.StatusCode}");
        }

        var limited = await client.PostAsJsonAsync("/api/chat", Ask());

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task RateLimit_AlsoCountsRejectedRequests_ButNotTheHealthEndpoint()
    {
        // Invalid requests cost nothing in Azure but still count, so a loop of bad requests cannot hammer the endpoint.
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));
        var client = api.CreateClient();

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/chat", Json("{}"))).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync("/api/chat", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    // ---------- CORS ----------

    private static HttpRequestMessage Preflight(string origin, string method = "POST")
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/chat");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        return request;
    }

    [Fact]
    public async Task Cors_PreflightFromTheConfiguredOrigin_IsAllowed()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().SendAsync(Preflight("http://localhost:5173")); // the default origin

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("http://localhost:5173", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("POST", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")));
        Assert.Contains("content-type", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:5174")]          // same host, different port
    [InlineData("https://localhost:5173")]         // same host and port, different scheme
    [InlineData("http://localhost:5173.evil.example")]
    public async Task Cors_PreflightFromAnotherOrigin_GetsNoAllowOriginHeader(string origin)
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().SendAsync(Preflight(origin));

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Cors_OnlyPostIsAdvertised(string requestedMethod)
    {
        // For an allowed origin ASP.NET Core still sends Allow-Origin; the browser blocks the call because
        // the requested method is not in Allow-Methods.
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var response = await api.CreateClient().SendAsync(Preflight("http://localhost:5173", requestedMethod));

        var allowed = response.Headers.TryGetValues("Access-Control-Allow-Methods", out var values) ? string.Join(",", values) : "";
        Assert.DoesNotContain(requestedMethod, allowed);
    }

    [Fact]
    public void AllowedOrigins_ConfiguredValuesReplaceTheDefault_NotAppendToIt()
    {
        // Regression: the configuration binder appends to an array property's initial value, so a built-in
        // default origin used to stay allowed next to whatever production configured.
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AzureOpenAI:AllowedOrigins:0"] = "https://site.example" })
            .Build();

        var settings = configured.GetSection("AzureOpenAI").Get<AiSettings>()!;

        Assert.Equal(["https://site.example"], settings.AllowedOrigins);
    }

    [Fact]
    public void AllowedOrigins_TheShippedAppsettingsAllowOnlyTheLocalDevOrigin()
    {
        var appsettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var shipped = new ConfigurationBuilder().AddJsonFile(appsettings, optional: false).Build();

        var settings = shipped.GetSection("AzureOpenAI").Get<AiSettings>()!;

        Assert.Equal(["http://localhost:5173"], settings.AllowedOrigins);
    }

    [Fact]
    public async Task Cors_TheAllowedOriginsAreConfigurable_AndReplaceTheDefault()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            allowedOrigins: ["https://site.example"]);
        var client = api.CreateClient();

        var allowed = await client.SendAsync(Preflight("https://site.example"));
        var defaultOrigin = await client.SendAsync(Preflight("http://localhost:5173"));

        Assert.Equal("https://site.example", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(defaultOrigin.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Cors_TheAnswerItselfCarriesTheAllowOriginHeader()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonContent.Create(Ask()) };
        request.Headers.Add("Origin", "http://localhost:5173");

        var response = await api.CreateClient().SendAsync(request);
        await response.Content.ReadAsStringAsync();

        Assert.Equal("http://localhost:5173", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    // ---------- Startup checks ----------

    private static string AllMessages(Exception? ex)
    {
        var sb = new StringBuilder();
        for (; ex is not null; ex = ex.InnerException) sb.AppendLine(ex.Message);
        return sb.ToString();
    }

    [Fact]
    public async Task Startup_RefusesAnIndexBuiltWithAnotherEmbeddingDeployment()
    {
        using var index = NewIndex(); // built with "test-deployment"
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            embeddingDeployment: "some-other-deployment");

        var failure = Record.Exception(() => api.CreateClient());

        Assert.NotNull(failure);
        var text = AllMessages(failure);
        Assert.Contains("Index was built with embedding deployment 'test-deployment'", text);
        Assert.Contains("'some-other-deployment'", text);
    }

    [Fact]
    public async Task Startup_RefusesAMissingIndexFile()
    {
        using var index = NewIndex();
        var missing = new TempIndex(2, TempIndex.Fan(1)); // a valid index we then delete, leaving a path to nothing
        missing.Dispose();
        await using var api = new ApiFactory(missing, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"));

        var failure = Record.Exception(() => api.CreateClient());

        Assert.NotNull(failure);
        Assert.Contains(missing.Path, AllMessages(failure));
    }
}
