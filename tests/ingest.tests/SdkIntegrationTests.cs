using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using Azure.AI.OpenAI;
using Azure.Core;
using IngestTests.Helpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace IngestTests;

/// <summary>
/// Runs the real pipeline with the REAL Azure OpenAI SDK against a local fake server
/// (<see cref="FakeAzureServer"/>). No Azure account or network is needed, but the SDK's actual request
/// building, response parsing and exception types are exercised. This is what would catch an SDK upgrade
/// that changes the exception types <c>DescribeAzureFailure</c> relies on, or how embeddings are returned.
/// </summary>
public class SdkIntegrationTests
{
    private static readonly float[] ThreeDimensions = [1f, 2f, 3f];

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fake-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(GetToken(requestContext, cancellationToken));
    }

    /// <summary>The same construction the tool uses, minus DefaultAzureCredential, with a bounded retry count so tests stay fast.</summary>
    private static Func<Uri, string, IEmbeddingGenerator<string, Embedding<float>>> RealClient(int maxRetries = 0) =>
        (endpoint, deployment) =>
        {
            var options = new AzureOpenAIClientOptions { RetryPolicy = new ClientRetryPolicy(maxRetries) };
            return new AzureOpenAIClient(endpoint, new FakeCredential(), options)
                .GetEmbeddingClient(deployment)
                .AsIEmbeddingGenerator();
        };

    private static Options OptsFor(Harness h, Uri endpoint, string deployment = "my-deployment") =>
        h.Opts(endpoint: endpoint.ToString(), deployment: deployment);

    // ---------- Happy path ----------

    [Fact]
    public async Task RealSdk_SendsOneRequestPerBatch_ToTheDeploymentsEmbeddingsRoute()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("a", "Alpha"), new Spec("b", "Beta"));

        var (exit, stdout, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.True(exit == 0, stderr);
        Assert.Contains("0 unchanged (reused), 2 to embed.", stdout);
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/openai/deployments/my-deployment/embeddings", request.Path);
        Assert.Contains("api-version=", request.Query);
        Assert.Equal([$"Alpha\n{Spec.Words()}", $"Beta\n{Spec.Words()}"], request.Inputs);
    }

    [Fact]
    public async Task RealSdk_VectorsAreStoredAgainstTheChunksTheyWereComputedFrom()
    {
        using var server = new FakeAzureServer(dimensions: 4);
        using var h = new Harness();
        // Titles of different lengths make the fake vectors differ: vector[0] is the input's length.
        h.Write("a.json", new Spec("short", "X"), new Spec("long", "XXXXXXXXXX"), new Spec("mid", "XXXXX"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.True(exit == 0, stderr);
        Assert.Equal(4, h.ReadIndex().GetProperty("dimensions").GetInt32());
        foreach (var (id, title) in new[] { ("short", "X"), ("long", "XXXXXXXXXX"), ("mid", "XXXXX") })
        {
            var expected = $"{title}\n{Spec.Words()}".Length;
            Assert.Equal(expected, h.IndexChunk(id).GetProperty("vector")[0].GetSingle());
        }
    }

    [Fact]
    public async Task RealSdk_BatchesOf16_Over40Chunks()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", [.. Enumerable.Range(0, 40).Select(i => new Spec($"id-{i:D2}", $"T{i}"))]);

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.True(exit == 0, stderr);
        Assert.Equal([16, 16, 8], server.Requests.Select(r => r.Inputs.Count));
        Assert.Equal(40, h.ReadIndex().GetProperty("chunks").GetArrayLength());
    }

    [Fact]
    public async Task RealSdk_SecondRunWithNothingChanged_SendsNoRequests()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));
        var requestsAfterFirstRun = server.Requests.Count;

        var (exit, stdout, _) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(0, exit);
        Assert.Contains("2 unchanged (reused), 0 to embed.", stdout);
        Assert.Equal(requestsAfterFirstRun, server.Requests.Count);
    }

    [Fact]
    public async Task RealSdk_OnlyTheChangedChunkIsSentOnTheNextRun()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));
        h.Write("a.json", new Spec("a"), new Spec("b", Text: Spec.Words("changed")));

        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal([$"Title\n{Spec.Words("changed")}"], server.Requests[1].Inputs);
    }

    [Fact]
    public async Task RealSdk_TextWithUnicodeAndNewlines_ArrivesIntact()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        var text = "Café – 日本語 🎉\nsecond line with \"quotes\" and \\ backslash " + Spec.Words();
        h.Write("a.json", new Spec("a", Title: "Título", Text: text));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.True(exit == 0, stderr);
        Assert.Equal([$"Título\n{text}"], Assert.Single(server.Requests).Inputs);
    }

    // ---------- Failures reported by the service ----------

    [Theory]
    [InlineData(400, "request failed (400)")]
    [InlineData(401, "Cognitive Services OpenAI User")]
    [InlineData(403, "Cognitive Services OpenAI User")]
    [InlineData(404, "deployment name")]
    [InlineData(429, "rate limited")]
    [InlineData(500, "request failed (500)")]
    [InlineData(503, "request failed (503)")]
    public async Task RealSdk_HttpError_ExitsWith2_ExplainsIt_AndWritesNoIndex(int status, string expectedText)
    {
        using var server = new FakeAzureServer { Handler = _ => FakeResponse.Error(status) };
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains($"Azure OpenAI request failed ({status})", stderr);
        Assert.Contains(expectedText, stderr);
        Assert.False(File.Exists(h.OutPath));
        Assert.False(File.Exists(h.OutPath + ".tmp"));
    }

    [Fact]
    public async Task RealSdk_ErrorOnALaterBatch_KeepsTheExistingIndexUntouched()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("seed"));
        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));
        var original = File.ReadAllText(h.OutPath);

        // 20 new chunks need two batches; the second one fails.
        h.Write("a.json", [.. Enumerable.Range(0, 20).Select(i => new Spec($"n-{i:D2}", $"New{i}"))]);
        var calls = 0;
        server.Handler = req => ++calls == 1
            ? FakeAzureServer.FakeResponse_Embeddings(req.Inputs, 3)
            : FakeResponse.Error(500);
        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains("request failed (500)", stderr);
        Assert.Equal(original, File.ReadAllText(h.OutPath));
    }

    // ---------- Failures reaching the service ----------

    [Fact]
    public async Task RealSdk_ConnectionRefused_ExitsWith2()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, FakeAzureServer.UnusedEndpoint()));

        Assert.Equal(2, exit);
        Assert.Contains("Could not reach Azure OpenAI", stderr);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task RealSdk_ConnectionRefusedAfterRetries_IsUnwrappedFromTheAggregateException()
    {
        // With retries enabled the SDK throws AggregateException("Retry failed after N tries").
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(maxRetries: 1), OptsFor(h, FakeAzureServer.UnusedEndpoint()));

        Assert.Equal(2, exit);
        Assert.Contains("Could not reach Azure OpenAI", stderr);
        Assert.DoesNotContain("Unhandled", stderr);
    }

    [Fact]
    public async Task RealSdk_RetriedServerError_IsUnwrappedFromTheAggregateException()
    {
        using var server = new FakeAzureServer { Handler = _ => FakeResponse.Error(503) };
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        var clock = Stopwatch.StartNew();

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(maxRetries: 1), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains("request failed (503)", stderr);
        Assert.Equal(2, server.Requests.Count); // the original request plus one retry
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }

    // ---------- A response that does not match the request ----------

    [Theory]
    [InlineData(0)] // an empty data array
    [InlineData(1)] // fewer embeddings than inputs
    public async Task RealSdk_TooFewEmbeddings_ExitsWith2_AndWritesNoIndex(int returned)
    {
        using var server = new FakeAzureServer
        {
            Handler = req => new FakeResponse(200,
                FakeAzureServer.EmbeddingsJson(req.Inputs.Take(returned).Select(_ => ThreeDimensions)))
        };
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains($"Expected 2 embeddings but received {returned}", stderr);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task RealSdk_MoreEmbeddingsThanInputs_ExitsWith2()
    {
        using var server = new FakeAzureServer
        {
            Handler = req => new FakeResponse(200,
                FakeAzureServer.EmbeddingsJson(Enumerable.Repeat(ThreeDimensions, req.Inputs.Count + 1)))
        };
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains("Expected 1 embeddings but received 2", stderr);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("<html><body>Sign in to the network</body></html>")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"data":[{"index":0}]""")] // truncated
    public async Task RealSdk_UnusableSuccessBody_ExitsWith2NotACrash(string body)
    {
        // For example a captive portal or proxy answering 200 with something that is not the embeddings API.
        // (Valid JSON of the wrong shape, such as {"data":"nope"}, makes the SDK throw a generic
        // InvalidOperationException, which cannot be told apart from a bug, so it is deliberately not mapped.)
        using var server = new FakeAzureServer { Handler = _ => new FakeResponse(200, body) };
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        Assert.Equal(2, exit);
        Assert.Contains("unexpected response", stderr);
        Assert.False(File.Exists(h.OutPath));
    }

    // ---------- What the index ends up containing ----------

    [Fact]
    public async Task RealSdk_WrittenIndexPassesTheStaleCheck()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Tags: ["x"], Related: ["b"]), new Spec("b"));
        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(endpoint: null, deployment: null, check: true));

        Assert.Equal(0, exit);
        Assert.Contains("Index is up to date", stdout);
    }

    [Fact]
    public async Task RealSdk_RequestBodyIsValidJsonWithAnInputArray()
    {
        using var server = new FakeAzureServer();
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        await h.RunWithClientAsync(RealClient(), OptsFor(h, server.Endpoint));

        using var doc = JsonDocument.Parse(Assert.Single(server.Requests).Body);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("input").ValueKind);
    }
}
