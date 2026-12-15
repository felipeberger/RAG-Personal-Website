using Microsoft.Extensions.AI;

namespace IngestTests.Helpers;

/// <summary>
/// In-memory embedding generator for pipeline tests. Records every batch it receives and
/// can be told to return the wrong number of embeddings or to throw.
/// </summary>
internal sealed class FakeEmbedder(int dimensions = 3, int? returnCount = null, Exception? throws = null)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<List<string>> Batches { get; } = [];

    public IEnumerable<string> AllInputs => Batches.SelectMany(b => b);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (throws is not null) throw throws;

        var inputs = values.ToList();
        Batches.Add(inputs);

        var result = new GeneratedEmbeddings<Embedding<float>>();
        var count = returnCount ?? inputs.Count;
        for (var i = 0; i < count; i++)
        {
            var input = inputs[i % inputs.Count];
            var vector = new float[dimensions];
            for (var k = 0; k < dimensions; k++) vector[k] = input.Length + k; // deterministic per input
            result.Add(new Embedding<float>(vector));
        }

        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
