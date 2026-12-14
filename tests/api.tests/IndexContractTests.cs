using System.Text.Json;
using Xunit;

namespace ApiTests;

/// <summary>
/// The ingest tool writes data/index.json and the API reads it. These tests load the committed
/// index through the API's real <see cref="KnowledgeStore"/>, so a change on either side that
/// breaks the other fails here (AGENTS.md: "confirm the API still loads the result").
/// </summary>
public class IndexContractTests
{
    // ---------- Locating the committed files ----------

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PersonalSite.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not find the repository root (PersonalSite.slnx).");
    }

    private static string CommittedIndexPath() => Path.Combine(RepoRoot(), "data", "index.json");

    private static KnowledgeStore CommittedStore() => new(CommittedIndexPath());

    private static float[] UnitVector(int dimensions) => [1f, .. new float[dimensions - 1]];

    // ---------- The committed index, read by the API ----------

    [Fact]
    public void CommittedIndex_LoadsThroughTheApiStore()
    {
        var store = CommittedStore();

        Assert.True(store.Count > 0);
        Assert.True(store.Dimensions > 0);
        Assert.False(string.IsNullOrWhiteSpace(store.EmbeddingDeployment));
    }

    [Fact]
    public void CommittedIndex_UsesExactlyTheContractKeys()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(CommittedIndexPath()));
        var root = doc.RootElement;

        Assert.Equal(IndexContract.RootKeys, root.EnumerateObject().Select(p => p.Name).Order());
        foreach (var chunk in root.GetProperty("chunks").EnumerateArray())
        {
            Assert.Equal(IndexContract.ChunkKeys, chunk.EnumerateObject().Select(p => p.Name).Order());
        }
    }

    [Fact]
    public void CommittedIndex_EveryVectorHasTheDeclaredDimensions()
    {
        var store = CommittedStore();
        var all = store.Search(UnitVector(store.Dimensions), store.Count);

        Assert.Equal(store.Count, all.Count);
        Assert.All(all, hit => Assert.Equal(store.Dimensions, hit.Chunk.Vector.Length));
    }

    [Fact]
    public void CommittedIndex_EveryRelatedIdResolves()
    {
        // KnowledgeStore.Related silently drops unknown ids; for the committed data none should be dropped.
        var store = CommittedStore();
        var all = store.Search(UnitVector(store.Dimensions), store.Count);

        foreach (var (chunk, _) in all)
            Assert.Equal(chunk.Related.Length, store.Related(chunk).Count());
    }

    [Fact]
    public void CommittedIndex_SearchFindsAChunkByItsOwnVector()
    {
        var store = CommittedStore();
        var probe = store.Search(UnitVector(store.Dimensions), 1)[0].Chunk;

        var hits = store.Search(probe.Vector, 3);

        Assert.Equal(probe.Id, hits[0].Chunk.Id);
        Assert.InRange(hits[0].Score, 0.999f, 1.001f);
        Assert.True(hits[0].Score >= hits[1].Score && hits[1].Score >= hits[2].Score);
    }

    [Fact]
    public void CommittedIndex_DeploymentMatchesTheApiDefaultConfiguration()
    {
        // The API refuses to start if its configured embedding deployment differs from the index's.
        var appsettings = Path.Combine(RepoRoot(), "api", "appsettings.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(appsettings));
        var configured = doc.RootElement.GetProperty("AzureOpenAI").GetProperty("EmbeddingDeployment").GetString();

        Assert.Equal(configured, CommittedStore().EmbeddingDeployment);
    }

    // ---------- The API's models, pinned to the contract ----------

    [Fact]
    public void ApiModels_SerializeToExactlyTheContractKeys()
    {
        var chunk = new IndexedChunk("id", "type", "title", "text", null, null, "source", [], [], "file.json", "hash", [1f]);
        var index = new IndexFile("deployment", 1, DateTime.UtcNow, [chunk]);
        var camel = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(index, camel));

        Assert.Equal(IndexContract.RootKeys, doc.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(IndexContract.ChunkKeys,
            doc.RootElement.GetProperty("chunks")[0].EnumerateObject().Select(p => p.Name).Order());
    }

    // ---------- Reader tolerance ----------

    [Fact]
    public void Store_ReadsIngestShapedJson_WithNullsAndUnknownKeys()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {
                  "embeddingDeployment": "dep", "dimensions": 2, "createdUtc": "2024-01-01T00:00:00Z",
                  "somethingNewFromAFutureIngest": true,
                  "chunks": [
                    { "id": "a", "type": "story", "title": "A", "text": "Text", "org": null, "period": null,
                      "source": "s", "tags": ["t"], "related": ["b", "missing"], "file": "f.json",
                      "hash": "H", "vector": [1, 0], "extra": 1 },
                    { "id": "b", "type": "story", "title": "B", "text": "Text", "org": "Acme", "period": "2024",
                      "source": "s", "tags": [], "related": [], "file": "f.json", "hash": "H", "vector": [0, 1] }
                  ]
                }
                """);

            var store = new KnowledgeStore(path);

            Assert.Equal(2, store.Count);
            var a = store.Search(new float[] { 1, 0 }, 1)[0].Chunk;
            Assert.Equal("a", a.Id);
            Assert.Null(a.Org);
            Assert.Equal(["b"], store.Related(a).Select(r => r.Id)); // unknown related ids are skipped
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Store_RejectsQueryWithWrongDimensions()
    {
        var store = CommittedStore();

        var ex = Assert.Throws<InvalidOperationException>(() => store.Search(new float[store.Dimensions + 1], 1));

        Assert.Contains("same deployment", ex.Message);
    }
}
