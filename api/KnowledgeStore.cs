using System.Numerics.Tensors;
using System.Text.Json;

// These two records must match tools/ingest (IndexedChunk / IndexFile). Change them together.
internal sealed record IndexedChunk(
    string Id, string Type, string Title, string Text, string? Org, string? Period,
    string Source, string[] Tags, string[] Related, string File, string Hash, float[] Vector);

internal sealed record IndexFile(
    string EmbeddingDeployment, int Dimensions, DateTime CreatedUtc, List<IndexedChunk> Chunks);

/// <summary>In-memory knowledge store loaded from data/index.json. Swappable for Azure AI Search later.</summary>
internal sealed class KnowledgeStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly IndexFile _index;
    private readonly Dictionary<string, IndexedChunk> _byId;

    public KnowledgeStore(string path)
    {
        _index = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(path), Json)
                 ?? throw new InvalidDataException($"Could not read index file: {path}");
        _byId = ValidateAndIndex(_index, path);
    }

    /// <summary>
    /// Fails at startup, naming the file and the chunk, instead of on every question later: an index
    /// with no chunks, a non-positive dimension count, a null entry, a duplicate id, or a vector whose
    /// length differs from <c>Dimensions</c> (cosine similarity would throw on every search).
    /// <c>tools/ingest --check</c> enforces the same rules before the index is committed.
    /// </summary>
    private static Dictionary<string, IndexedChunk> ValidateAndIndex(IndexFile index, string path)
    {
        if (index.Chunks is null || index.Chunks.Count == 0)
            throw new InvalidDataException($"Index file {path} has no chunks. Re-run tools/ingest.");
        if (index.Dimensions <= 0)
            throw new InvalidDataException($"Index file {path} declares {index.Dimensions} dimensions; it must be positive.");

        var byId = new Dictionary<string, IndexedChunk>(index.Chunks.Count);
        foreach (var c in index.Chunks)
        {
            if (c is null)
                throw new InvalidDataException($"Index file {path} contains a null chunk entry.");
            if (!byId.TryAdd(c.Id, c))
                throw new InvalidDataException($"Index file {path} has a duplicate chunk id '{c.Id}'.");
            if (c.Vector is null || c.Vector.Length != index.Dimensions)
                throw new InvalidDataException(
                    $"Index file {path}: chunk '{c.Id}' has a vector of {c.Vector?.Length ?? 0} dimensions " +
                    $"but the index says {index.Dimensions}. Re-run tools/ingest with --force.");
        }

        return byId;
    }

    public string EmbeddingDeployment => _index.EmbeddingDeployment;
    public int Dimensions => _index.Dimensions;
    public int Count => _index.Chunks.Count;

    public IReadOnlyList<(IndexedChunk Chunk, float Score)> Search(ReadOnlyMemory<float> query, int top)
    {
        if (query.Length != _index.Dimensions)
            throw new InvalidOperationException(
                $"Query vector has {query.Length} dimensions but the index has {_index.Dimensions}. " +
                "Embed with the same deployment the index was built with.");

        return
        [
            .. _index.Chunks
                .Select(c => (Chunk: c, Score: TensorPrimitives.CosineSimilarity(query.Span, c.Vector)))
                .OrderByDescending(x => x.Score)
                .Take(top)
        ];
    }

    /// <summary>The chunk with this id, or null when the index has none.</summary>
    public IndexedChunk? Find(string id) => _byId.GetValueOrDefault(id);

    public IEnumerable<IndexedChunk> Related(IndexedChunk chunk) =>
        chunk.Related.Where(_byId.ContainsKey).Select(id => _byId[id]);
}
