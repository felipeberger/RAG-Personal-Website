using ApiTests.Helpers;
using Xunit;

namespace ApiTests;

public class KnowledgeStoreTests
{
    // ---------- Loading ----------

    [Fact]
    public void MissingFile_Throws()
    {
        var missingInExistingFolder = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json");

        Assert.Throws<FileNotFoundException>(() => new KnowledgeStore(missingInExistingFolder));
        Assert.ThrowsAny<IOException>(() => new KnowledgeStore("/nonexistent-folder/index.json"));
    }

    [Fact]
    public void JsonNull_IsReportedAsUnreadable()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "null");

            var ex = Assert.Throws<InvalidDataException>(() => new KnowledgeStore(path));

            Assert.Contains(path, ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    public void MalformedFile_Throws(string content)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content);

            Assert.ThrowsAny<Exception>(() => new KnowledgeStore(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DuplicateIds_AreRejectedAtLoad()
    {
        var chunk = TempIndex.Chunk("same", [1f, 0f]);

        Assert.Throws<ArgumentException>(() => new TempIndex(2, chunk, chunk));
    }

    [Fact]
    public void PascalCaseKeys_AreAccepted()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"EmbeddingDeployment":"d","Dimensions":2,"CreatedUtc":"2024-01-01T00:00:00Z","Chunks":[
                  {"Id":"a","Type":"t","Title":"T","Text":"B","Source":"s","Tags":[],"Related":[],"File":"f","Hash":"H","Vector":[1,0]}]}
                """);

            var store = new KnowledgeStore(path);

            Assert.Equal(1, store.Count);
            Assert.Equal("d", store.EmbeddingDeployment);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Properties_ReflectTheIndex()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Equal(3, index.Store.Count);
        Assert.Equal(2, index.Store.Dimensions);
        Assert.Equal("test-deployment", index.Store.EmbeddingDeployment);
    }

    // ---------- Search ----------

    [Fact]
    public void Search_ReturnsTheNearestFirst_WithDescendingScores()
    {
        using var index = new TempIndex(2, TempIndex.Fan(6));

        var hits = index.Store.Search(new[] { 1f, 0f }, 4);

        Assert.Equal(["c0", "c1", "c2", "c3"], hits.Select(h => h.Chunk.Id));
        Assert.Equal(hits.Select(h => h.Score).OrderByDescending(s => s), hits.Select(h => h.Score));
    }

    [Fact]
    public void Search_NearestToADifferentDirection_RanksDifferently()
    {
        using var index = new TempIndex(2, TempIndex.Fan(6)); // angles 0, 0.1, ... 0.5 rad

        var hits = index.Store.Search(new[] { (float)Math.Cos(0.5), (float)Math.Sin(0.5) }, 2);

        Assert.Equal(["c5", "c4"], hits.Select(h => h.Chunk.Id));
    }

    [Fact]
    public void Search_TopLargerThanTheIndex_ReturnsEverything()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Equal(3, index.Store.Search(new[] { 1f, 0f }, 100).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Search_NonPositiveTop_ReturnsNothing(int top)
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Empty(index.Store.Search(new[] { 1f, 0f }, top));
    }

    [Fact]
    public void Search_EmptyIndex_ReturnsNothing()
    {
        using var index = new TempIndex(2);

        Assert.Empty(index.Store.Search(new[] { 1f, 0f }, 4));
    }

    [Fact]
    public void Search_EqualScores_KeepIndexOrder()
    {
        using var index = new TempIndex(2,
            TempIndex.Chunk("first", [1f, 0f]), TempIndex.Chunk("second", [1f, 0f]), TempIndex.Chunk("third", [1f, 0f]));

        var hits = index.Store.Search(new[] { 1f, 0f }, 3);

        Assert.Equal(["first", "second", "third"], hits.Select(h => h.Chunk.Id));
    }

    [Fact]
    public void Search_ScaleOfTheQueryDoesNotMatter()
    {
        using var index = new TempIndex(2, TempIndex.Fan(4));

        var small = index.Store.Search(new[] { 0.001f, 0f }, 4).Select(h => h.Chunk.Id);
        var large = index.Store.Search(new[] { 1000f, 0f }, 4).Select(h => h.Chunk.Id);

        Assert.Equal(small, large);
    }

    [Fact]
    public void Search_ZeroQueryVector_DoesNotThrow()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        var hits = index.Store.Search(new[] { 0f, 0f }, 3);

        Assert.Equal(3, hits.Count); // scores are meaningless (NaN or 0), but the call must not crash
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Search_QueryOfTheWrongSize_ExplainsTheCause(int length)
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        var ex = Assert.Throws<InvalidOperationException>(() => index.Store.Search(new float[length], 1));

        Assert.Contains($"{length} dimensions but the index has 2", ex.Message);
        Assert.Contains("same deployment", ex.Message);
    }

    [Fact]
    public void Search_EmptyQuery_IsRejected()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Throws<InvalidOperationException>(() => index.Store.Search(ReadOnlyMemory<float>.Empty, 1));
    }

    [Fact]
    public void Search_ChunkWhoseVectorHasTheWrongLength_ThrowsRatherThanRankingGarbage()
    {
        // A corrupt index. ingest --check exists to catch this before it is deployed.
        using var index = new TempIndex(2, TempIndex.Chunk("ok", [1f, 0f]), TempIndex.Chunk("bad", [1f, 0f, 0f]));

        Assert.Throws<ArgumentException>(() => index.Store.Search(new[] { 1f, 0f }, 2));
    }

    // ---------- Related ----------

    [Fact]
    public void Related_ReturnsLinkedChunks_InLinkOrder()
    {
        using var index = new TempIndex(2, TempIndex.Fan(5, i => i == 0 ? ["c3", "c1"] : []));
        var c0 = index.Store.Search(new[] { 1f, 0f }, 1)[0].Chunk;

        Assert.Equal(["c3", "c1"], index.Store.Related(c0).Select(c => c.Id));
    }

    [Fact]
    public void Related_SkipsUnknownIds()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3, i => i == 0 ? ["ghost", "c2", "also-missing"] : []));
        var c0 = index.Store.Search(new[] { 1f, 0f }, 1)[0].Chunk;

        Assert.Equal(["c2"], index.Store.Related(c0).Select(c => c.Id));
    }

    [Fact]
    public void Related_NoLinks_IsEmpty()
    {
        using var index = new TempIndex(2, TempIndex.Fan(2));
        var c0 = index.Store.Search(new[] { 1f, 0f }, 1)[0].Chunk;

        Assert.Empty(index.Store.Related(c0));
    }

    [Fact]
    public void Related_RepeatedLinks_AreRepeated()
    {
        // The store does not de-duplicate; ChatService.Expand does (see ExpandTests).
        using var index = new TempIndex(2, TempIndex.Fan(3, i => i == 0 ? ["c1", "c1"] : []));
        var c0 = index.Store.Search(new[] { 1f, 0f }, 1)[0].Chunk;

        Assert.Equal(["c1", "c1"], index.Store.Related(c0).Select(c => c.Id));
    }
}
