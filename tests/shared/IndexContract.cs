// Compiled into both tests/ingest.tests and tests/api.tests (see their csproj files).
//
// The ingest tool writes data/index.json and the API reads it, each with its own copy of the
// IndexFile / IndexedChunk records. These are the JSON keys both sides must agree on. If you change
// the index shape, change this file, tools/ingest and api/KnowledgeStore.cs in the same pull request.
internal static class IndexContract
{
    /// <summary>Top-level keys of index.json (sorted).</summary>
    public static readonly string[] RootKeys =
        ["chunks", "createdUtc", "dimensions", "embeddingDeployment"];

    /// <summary>Keys of every entry in <c>chunks</c> (sorted).</summary>
    public static readonly string[] ChunkKeys =
        ["file", "hash", "id", "org", "period", "related", "source", "tags", "text", "title", "type", "vector"];
}
