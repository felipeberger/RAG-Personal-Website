using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ApiTests.Helpers;

/// <summary>A throwaway index.json on disk plus the API's real KnowledgeStore loaded from it.</summary>
internal sealed class TempIndex : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"api-test-{Guid.NewGuid():N}.json");
    public KnowledgeStore Store { get; }

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public TempIndex(int dimensions, params IndexedChunk[] chunks)
    {
        File.WriteAllText(Path, JsonSerializer.Serialize(
            new IndexFile("test-deployment", dimensions, DateTime.UtcNow, [.. chunks]), Camel));
        try
        {
            Store = new KnowledgeStore(Path);
        }
        catch
        {
            Dispose(); // the caller never gets the instance, so nothing else would delete the file
            throw;
        }
    }

    public static IndexedChunk Chunk(string id, float[] vector, params string[] related) =>
        new(id, "story", $"Title {id}", $"Text of {id}", null, null, "src", [], related, "f.json", "hash", vector);

    /// <summary>Chunks "c0".."c{n-1}" with 2-d vectors at increasing angles, so similarity to [1,0] strictly decreases.</summary>
    public static IndexedChunk[] Fan(int count, Func<int, string[]>? related = null) =>
        [.. Enumerable.Range(0, count)
            .Select(i => Chunk($"c{i}",
                [(float)Math.Cos(i * 0.1), (float)Math.Sin(i * 0.1)],
                related?.Invoke(i) ?? []))];

    public void Dispose()
    {
        if (File.Exists(Path)) File.Delete(Path);
    }
}

internal sealed record LogEntry(LogLevel Level, string Category, string Message);

/// <summary>
/// Collects log entries in memory. Use it as an <see cref="ILoggerProvider"/> inside the hosted API, or call
/// <see cref="CreateLogger{T}"/> to hand a logger straight to a class under test.
/// </summary>
internal sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);

    public ILogger<T> CreateLogger<T>() => new Capture<T>(this);

    public void Dispose() { }

    private class Capture(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._entries.Enqueue(new LogEntry(logLevel, category, formatter(state, exception)));
    }

    private sealed class Capture<T>(LogCapture owner) : Capture(owner, typeof(T).FullName!), ILogger<T>;
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Embedding generator that returns a fixed vector and records what it was asked to embed.</summary>
internal sealed class FakeEmbedder(float[] vector) : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<List<string>> Calls { get; } = [];

    /// <summary>When set, every call throws it (after being recorded).</summary>
    public Exception? Throws { get; init; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        if (Throws is not null)
        {
            Calls.Add(inputs);
            throw Throws;
        }
        Calls.Add(inputs);
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var _ in inputs) result.Add(new Embedding<float>(vector));
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>
/// Embedding generator that picks the vector for each input, so one request can look like two different questions
/// (for example a short question alone and the same question with the previous one in front). Records every call.
/// </summary>
internal sealed class ScriptedEmbedder(Func<string, float[]> vectorFor, int? returnCount = null) : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<List<string>> Calls { get; } = [];

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        Calls.Add(inputs);
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var input in inputs.Take(returnCount ?? inputs.Count)) result.Add(new Embedding<float>(vectorFor(input)));
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>Chat client that records the request it receives and streams back fixed fragments.</summary>
internal sealed class FakeChatClient(params string[] fragments) : IChatClient
{
    public List<ChatMessage> Messages { get; private set; } = [];
    public ChatOptions? Options { get; private set; }
    public CancellationToken Token { get; private set; }

    /// <summary>When set, thrown after every fragment has been streamed (a failure part-way through an answer).</summary>
    public Exception? ThrowAtEnd { get; init; }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The API only streams.");

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Messages = [.. messages];
        Options = options;
        Token = cancellationToken;
        foreach (var fragment in fragments)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, fragment);
        }

        if (ThrowAtEnd is not null) throw ThrowAtEnd;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
