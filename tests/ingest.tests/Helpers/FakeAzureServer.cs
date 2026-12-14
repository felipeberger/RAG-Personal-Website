using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace IngestTests.Helpers;

/// <summary>One request received by <see cref="FakeAzureServer"/>.</summary>
internal sealed record RecordedRequest(string Method, string Path, string Query, string Body, IReadOnlyList<string> Inputs);

/// <summary>What <see cref="FakeAzureServer"/> should answer with.</summary>
internal sealed record FakeResponse(int Status, string Body)
{
    public static FakeResponse Error(int status, string message = "boom") =>
        new(status, "{\"error\":{\"code\":\"test_error\",\"message\":\"" + message + "\"}}");
}

/// <summary>
/// A tiny local HTTP server that speaks just enough of the Azure OpenAI embeddings API for the
/// real SDK (Azure.AI.OpenAI + Microsoft.Extensions.AI) to talk to it. No Azure account, credentials
/// or network are involved, so tests can exercise the SDK's real request building, response parsing
/// and exception types.
/// </summary>
internal sealed class FakeAzureServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly object _gate = new();
    private readonly List<RecordedRequest> _requests = [];

    /// <summary>Answers a request. Defaults to a valid embeddings response (one vector per input).</summary>
    public Func<RecordedRequest, FakeResponse> Handler { get; set; }

    public Uri Endpoint { get; }

    public FakeAzureServer(int dimensions = 3)
    {
        Handler = request => FakeResponse_Embeddings(request.Inputs, dimensions);

        // HttpListener cannot bind to port 0, so find a free port first.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Endpoint = new Uri($"http://localhost:{port}/");
        _listener.Prefixes.Add(Endpoint.ToString());
        _listener.Start();
        _ = Task.Run(Loop);
    }

    public IReadOnlyList<RecordedRequest> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    /// <summary>A port nothing is listening on, to simulate an unreachable endpoint.</summary>
    public static Uri UnusedEndpoint()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return new Uri($"http://localhost:{port}/");
    }

    /// <summary>A valid response: embedding i is [input.Length, input.Length + 1, ...] (so tests can tell inputs apart).</summary>
    public static FakeResponse FakeResponse_Embeddings(IReadOnlyList<string> inputs, int dimensions) =>
        new(200, EmbeddingsJson(inputs.Select(i => Enumerable.Range(0, dimensions).Select(k => (float)(i.Length + k)).ToArray())));

    public static string EmbeddingsJson(IEnumerable<float[]> vectors)
    {
        var data = vectors.Select((v, i) =>
            "{\"object\":\"embedding\",\"index\":" + i + ",\"embedding\":[" +
            string.Join(",", v.Select(x => x.ToString("R", CultureInfo.InvariantCulture))) + "]}");
        return "{\"object\":\"list\",\"data\":[" + string.Join(",", data) +
               "],\"model\":\"fake\",\"usage\":{\"prompt_tokens\":1,\"total_tokens\":1}}";
    }

    private async Task Loop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) // listener stopped
            {
                return;
            }

            try
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var request = new RecordedRequest(
                    context.Request.HttpMethod,
                    context.Request.Url!.AbsolutePath,
                    context.Request.Url.Query,
                    body,
                    ParseInputs(body));
                lock (_gate) _requests.Add(request);

                var response = Handler(request);
                var bytes = Encoding.UTF8.GetBytes(response.Body);
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            catch (Exception)
            {
                context.Response.StatusCode = 500;
            }
            finally
            {
                context.Response.Close();
            }
        }
    }

    private static IReadOnlyList<string> ParseInputs(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("input", out var input)) return [];
            return input.ValueKind == JsonValueKind.Array
                ? input.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
                : [input.GetString() ?? ""];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Dispose() => _listener.Close();
}
