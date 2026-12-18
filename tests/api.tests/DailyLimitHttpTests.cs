using System.Net;
using System.Net.Http.Json;
using System.Text;
using ApiTests.Helpers;
using Xunit;

namespace ApiTests;

/// <summary>
/// The daily question cap over HTTP: what a visitor and the web client see when the day's allowance is used up, that
/// nothing reaches Azure after that, and that it does not get in the way of anything else.
/// </summary>
public class DailyLimitHttpTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static object Ask(string question = "Tell me about the whole career history please") =>
        new { messages = new[] { new { role = "user", content = question } } };

    private static TempIndex NewIndex() => new(2, TempIndex.Fan(8));

    private static async Task<HttpStatusCode> AskOnce(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/chat", Ask());
        await response.Content.ReadAsStringAsync();
        return response.StatusCode;
    }

    [Fact]
    public async Task AfterTheLimit_ChatAnswers503WithRetryAfter_AndNothingReachesAzure()
    {
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]);
        var chat = new FakeChatClient("x");
        await using var api = new ApiFactory(index, embedder, chat, dailyQuota: new DailyQuota(2, new ManualTime(Morning)));
        var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
        var callsBefore = embedder.Calls.Count;
        var messagesBefore = chat.Messages.Count;

        var refused = await client.PostAsJsonAsync("/api/chat", Ask());
        var body = await refused.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Contains("daily limit", body, StringComparison.Ordinal);
        // The web client tells this 503 from a platform 503 by this exact code (web/src/chat/streamChat.test.ts).
        Assert.Equal("daily-limit", System.Text.Json.JsonElement.Parse(body).GetProperty("code").GetString());
        Assert.Equal("50400", refused.Headers.GetValues("Retry-After").Single()); // 14 hours to UTC midnight
        Assert.Equal(callsBefore, embedder.Calls.Count);
        Assert.Equal(messagesBefore, chat.Messages.Count);
    }

    [Fact]
    public async Task TheRefusalCarriesTheCorsHeader_SoTheBrowserCanReadTheStatus()
    {
        // Without it the browser would hide the response and the visitor would see "couldn't reach the assistant".
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            dailyQuota: new DailyQuota(1, new ManualTime(Morning)));
        var client = api.CreateClient();
        await AskOnce(client);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonContent.Create(Ask()) };
        request.Headers.Add("Origin", "http://localhost:5173");

        var refused = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("http://localhost:5173", refused.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task TheNextUtcDayServesAgain()
    {
        using var index = NewIndex();
        var time = new ManualTime(Morning);
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            dailyQuota: new DailyQuota(1, time));
        var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await AskOnce(client));

        time.Advance(TimeSpan.FromHours(14));

        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
    }

    [Fact]
    public async Task InvalidRequests_DoNotUseUpTheAllowance()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            dailyQuota: new DailyQuota(1, new ManualTime(Morning)));
        var client = api.CreateClient();

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsync("/api/chat", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
    }

    [Fact]
    public async Task AQuestionThatFailsInAzure_StillCounts()
    {
        // The cap must hold even when Azure errors: a failing request has already been billed in part.
        using var index = NewIndex();
        var embedder = new FakeEmbedder([1f, 0f]) { Throws = new InvalidOperationException("boom") };
        await using var api = new ApiFactory(index, embedder, new FakeChatClient("x"),
            dailyQuota: new DailyQuota(1, new ManualTime(Morning)));
        var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.BadGateway, await AskOnce(client));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await AskOnce(client));
        Assert.Single(embedder.Calls);
    }

    [Fact]
    public async Task HealthAndCors_KeepWorkingWhenTheLimitIsUsedUp()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"),
            dailyQuota: new DailyQuota(1, new ManualTime(Morning)));
        var client = api.CreateClient();
        await AskOnce(client);
        await AskOnce(client);

        var health = await client.GetAsync("/health");
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/chat");
        preflight.Headers.Add("Origin", "http://localhost:5173");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        var cors = await client.SendAsync(preflight);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.True(cors.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task TheLimitComesFromTheSetting()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"), dailyQuestionLimit: 2);
        var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
        Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await AskOnce(client));
    }

    [Fact]
    public async Task ZeroInTheSetting_TurnsTheCapOff()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"), dailyQuestionLimit: 0);
        var client = api.CreateClient();

        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, await AskOnce(client));
    }

    [Fact]
    public async Task ANegativeLimit_StopsTheApiFromStarting()
    {
        using var index = NewIndex();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"), dailyQuestionLimit: -5);

        var failure = Record.Exception(() => api.CreateClient());

        Assert.NotNull(failure);
        for (var ex = failure; ex is not null; ex = ex.InnerException)
            if (ex.Message.Contains("AzureOpenAI:DailyQuestionLimit", StringComparison.Ordinal)) return;
        Assert.Fail($"the startup error does not name the setting: {failure}");
    }

    [Fact]
    public async Task TheFirstRefusalIsLoggedOnce_WithoutTheQuestion()
    {
        using var index = NewIndex();
        var logs = new LogCapture();
        await using var api = new ApiFactory(index, new FakeEmbedder([1f, 0f]), new FakeChatClient("x"), logs: logs,
            dailyQuota: new DailyQuota(1, new ManualTime(Morning)));
        var client = api.CreateClient();

        await AskOnce(client);
        for (var i = 0; i < 4; i++) await AskOnce(client);

        var warning = Assert.Single(logs.Entries, e => e.Message.Contains("Daily question limit", StringComparison.Ordinal));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
        Assert.Contains("limit of 1 reached", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("career history", warning.Message, StringComparison.Ordinal);
    }
}
