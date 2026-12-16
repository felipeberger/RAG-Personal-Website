using ApiTests.Helpers;
using Xunit;

namespace ApiTests;

public class KnowledgeStoreTests
{
    private static readonly float[] UnitX = [1f, 0f];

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

    // ---------- Startup validation: a bad index fails at load with a message, not on every question ----------

    [Fact]
    public void DuplicateIds_AreRejectedAtLoad()
    {
        var chunk = TempIndex.Chunk("same", [1f, 0f]);

        var ex = Assert.Throws<InvalidDataException>(() => new TempIndex(2, chunk, chunk));

        Assert.Contains("duplicate chunk id 'same'", ex.Message);
    }

    [Fact]
    public void VectorOfTheWrongLength_IsRejectedAtLoad_NamingTheChunkAndTheFile()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            new TempIndex(2, TempIndex.Chunk("ok", [1f, 0f]), TempIndex.Chunk("bad", [1f, 0f, 0f])));

        Assert.Contains("'bad'", ex.Message);
        Assert.Contains("3 dimensions", ex.Message);
        Assert.Contains("says 2", ex.Message);
        Assert.Contains("api-test-", ex.Message); // the file path
        Assert.DoesNotContain("'ok'", ex.Message);
    }

    [Fact]
    public void EmptyVector_IsRejectedAtLoad()
    {
        var ex = Assert.Throws<InvalidDataException>(() => new TempIndex(2, TempIndex.Chunk("empty", [])));

        Assert.Contains("'empty'", ex.Message);
    }

    [Fact]
    public void IndexWithNoChunks_IsRejectedAtLoad()
    {
        var ex = Assert.Throws<InvalidDataException>(() => new TempIndex(2));

        Assert.Contains("no chunks", ex.Message);
    }

    [Fact]
    public void NullChunkList_IsRejectedAtLoad()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"embeddingDeployment":"d","dimensions":2,"createdUtc":"2024-01-01T00:00:00Z","chunks":null}""");

            var ex = Assert.Throws<InvalidDataException>(() => new KnowledgeStore(path));

            Assert.Contains("no chunks", ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void NullChunkEntry_IsRejectedAtLoad()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"embeddingDeployment":"d","dimensions":2,"createdUtc":"2024-01-01T00:00:00Z","chunks":[null]}""");

            Assert.Throws<InvalidDataException>(() => new KnowledgeStore(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void NonPositiveDimensions_AreRejectedAtLoad(int dimensions)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""
                {"embeddingDeployment":"d","dimensions":{{dimensions}},"createdUtc":"2024-01-01T00:00:00Z","chunks":[
                  {"id":"a","type":"t","title":"T","text":"B","source":"s","tags":[],"related":[],"file":"f","hash":"H","vector":[1,0]}]}
                """);

            var ex = Assert.Throws<InvalidDataException>(() => new KnowledgeStore(path));

            Assert.Contains("dimensions", ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ValidIndex_StillLoads()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Equal(3, index.Store.Count);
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

        var hits = index.Store.Search(UnitX, 4);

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

        Assert.Equal(3, index.Store.Search(UnitX, 100).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Search_NonPositiveTop_ReturnsNothing(int top)
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Empty(index.Store.Search(UnitX, top));
    }

    [Fact]
    public void Search_EqualScores_KeepIndexOrder()
    {
        using var index = new TempIndex(2,
            TempIndex.Chunk("first", [1f, 0f]), TempIndex.Chunk("second", [1f, 0f]), TempIndex.Chunk("third", [1f, 0f]));

        var hits = index.Store.Search(UnitX, 3);

        Assert.Equal(["first", "second", "third"], hits.Select(h => h.Chunk.Id));
    }

    [Fact]
    public void Search_ScaleOfTheQueryDoesNotMatter()
    {
        using var index = new TempIndex(2, TempIndex.Fan(4));

        float[] tiny = [0.001f, 0f];
        float[] huge = [1000f, 0f];

        var small = index.Store.Search(tiny, 4).Select(h => h.Chunk.Id);
        var large = index.Store.Search(huge, 4).Select(h => h.Chunk.Id);

        Assert.Equal(small, large);
    }

    [Fact]
    public void Search_ZeroQueryVector_DoesNotThrow()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        float[] zero = [0f, 0f];

        var hits = index.Store.Search(zero, 3);

        Assert.Equal(3, hits.Count); // scores are meaningless (NaN or 0), but the call must not crash
    }

    [Theory]
    [InlineData(0)] // an empty query
    [InlineData(1)]
    [InlineData(3)]
    public void Search_QueryOfTheWrongSize_ExplainsTheCause(int length)
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        var ex = Assert.Throws<InvalidOperationException>(() => index.Store.Search(new float[length], 1));

        Assert.Contains($"{length} dimensions but the index has 2", ex.Message);
        Assert.Contains("same deployment", ex.Message);
    }

    // ---------- Find ----------

    [Fact]
    public void Find_ReturnsTheChunkById_OrNullWhenUnknown()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3));

        Assert.Equal("c1", index.Store.Find("c1")?.Id);
        Assert.Null(index.Store.Find("ghost"));
        Assert.Null(index.Store.Find(""));
    }

    // ---------- Related ----------

    [Fact]
    public void Related_ReturnsLinkedChunks_InLinkOrder()
    {
        using var index = new TempIndex(2, TempIndex.Fan(5, i => i == 0 ? ["c3", "c1"] : []));
        var c0 = index.Store.Search(UnitX, 1)[0].Chunk;

        Assert.Equal(["c3", "c1"], index.Store.Related(c0).Select(c => c.Id));
    }

    [Fact]
    public void Related_SkipsUnknownIds()
    {
        using var index = new TempIndex(2, TempIndex.Fan(3, i => i == 0 ? ["ghost", "c2", "also-missing"] : []));
        var c0 = index.Store.Search(UnitX, 1)[0].Chunk;

        Assert.Equal(["c2"], index.Store.Related(c0).Select(c => c.Id));
    }

    [Fact]
    public void Related_NoLinks_IsEmpty()
    {
        using var index = new TempIndex(2, TempIndex.Fan(2));
        var c0 = index.Store.Search(UnitX, 1)[0].Chunk;

        Assert.Empty(index.Store.Related(c0));
    }

    [Fact]
    public void Related_RepeatedLinks_AreRepeated()
    {
        // The store does not de-duplicate; ChatService.Expand does (see ExpandTests).
        using var index = new TempIndex(2, TempIndex.Fan(3, i => i == 0 ? ["c1", "c1"] : []));
        var c0 = index.Store.Search(UnitX, 1)[0].Chunk;

        Assert.Equal(["c1", "c1"], index.Store.Related(c0).Select(c => c.Id));
    }
}
