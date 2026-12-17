using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using IngestTests.Factories;
using IngestTests.Helpers;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace IngestTests;

/// <summary>Spec for one source chunk written to a temp data folder.</summary>
internal sealed record Spec(
    string Id,
    string Title = "Title",
    string? Text = null,
    string[]? Tags = null,
    string[]? Related = null,
    string? Org = null,
    string? Period = null)
{
    // 20 words: no "too short" warning. The marker makes the text (and so the hash) controllable.
    public static string Words(string marker = "v1") => marker + " " + string.Join(" ", Enumerable.Repeat("word", 19));

    public object ToJson() => new
    {
        id = Id,
        type = "story",
        title = Title,
        text = Text ?? Words(),
        org = Org,
        period = Period,
        tags = Tags ?? [],
        related = Related ?? []
    };
}

/// <summary>A temp data folder plus helpers to run the whole pipeline against it.</summary>
internal sealed class Harness : IDisposable
{
    public const string Endpoint = "https://test.openai.azure.com/";
    public const string Deployment = "text-embedding-3-small";

    public string Dir { get; } = TestTempDir.Create();
    public string OutPath => Path.Combine(Dir, "index.json");
    public int FactoryCalls { get; private set; }

    public void Write(string file, params Spec[] specs) =>
        File.WriteAllText(Path.Combine(Dir, file), JsonSerializer.Serialize(specs.Select(s => s.ToJson())));

    public Options Opts(
        string? endpoint = Endpoint, string? deployment = Deployment,
        bool dryRun = false, bool force = false, bool help = false, bool check = false, bool verbose = false) =>
        new(DataDir: Dir, OutPath: OutPath, Endpoint: endpoint, Deployment: deployment,
            DryRun: dryRun, Force: force, Help: help, Verbose: verbose, Check: check);

    public async Task<(int Exit, string Out, string Err)> RunAsync(FakeEmbedder? embedder = null, Options? opts = null)
    {
        embedder ??= new FakeEmbedder();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(opts ?? Opts(), (_, _) => { FactoryCalls++; return embedder; }, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Runs the pipeline with a caller-supplied embedder factory (for example a real SDK client).</summary>
    public async Task<(int Exit, string Out, string Err)> RunWithClientAsync(
        Func<Uri, string, IEmbeddingGenerator<string, Embedding<float>>> createEmbedder, Options? opts = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(opts ?? Opts(), (e, d) => { FactoryCalls++; return createEmbedder(e, d); }, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    public JsonElement ReadIndex()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(OutPath));
        return doc.RootElement.Clone();
    }

    public JsonElement IndexChunk(string id) =>
        ReadIndex().GetProperty("chunks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);

    public void Dispose() => TestTempDir.Cleanup(Dir);
}

public class RunAsyncTests
{
    [Fact]
    public async Task FirstRun_EmbedsEverythingAndWritesIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", "Alpha"), new Spec("b", "Beta"));
        var embedder = new FakeEmbedder(dimensions: 4);

        var (exit, stdout, _) = await h.RunAsync(embedder);

        Assert.Equal(0, exit);
        Assert.Contains("0 unchanged (reused), 2 to embed.", stdout);
        Assert.Equal([$"Alpha\n{Spec.Words()}", $"Beta\n{Spec.Words()}"], embedder.AllInputs);

        var index = h.ReadIndex();
        Assert.Equal(Harness.Deployment, index.GetProperty("embeddingDeployment").GetString());
        Assert.Equal(4, index.GetProperty("dimensions").GetInt32());
        Assert.Equal(["a", "b"], index.GetProperty("chunks").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(4, h.IndexChunk("a").GetProperty("vector").GetArrayLength());
    }

    [Fact]
    public async Task Index_UsesCamelCaseKeys()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        await h.RunAsync();

        var root = h.ReadIndex();
        // The same lists tests/api.tests pins the API's models to (see IndexContract).
        Assert.Equal(IndexContract.RootKeys, root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(IndexContract.ChunkKeys, h.IndexChunk("a").EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task SecondRun_NothingChanged_DoesNotCreateEmbedderOrEmbed()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        var before = h.IndexChunk("a").GetProperty("vector").ToString();
        var callsBefore = h.FactoryCalls;
        var second = new FakeEmbedder(dimensions: 99); // would be inconsistent if it were ever used

        var (exit, stdout, _) = await h.RunAsync(second);

        Assert.Equal(0, exit);
        Assert.Contains("2 unchanged (reused), 0 to embed.", stdout);
        Assert.Equal(callsBefore, h.FactoryCalls);
        Assert.Empty(second.Batches);
        Assert.Equal(before, h.IndexChunk("a").GetProperty("vector").ToString());
    }

    [Fact]
    public async Task TextChange_ReembedsOnlyThatChunk()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("b", Text: Spec.Words("v2")));
        var embedder = new FakeEmbedder();

        var (exit, stdout, _) = await h.RunAsync(embedder);

        Assert.Equal(0, exit);
        Assert.Contains("1 unchanged (reused), 1 to embed.", stdout);
        Assert.Equal([$"Title\n{Spec.Words("v2")}"], embedder.AllInputs);
    }

    [Fact]
    public async Task TitleChange_ReembedsThatChunk()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a", "New title"), new Spec("b"));
        var embedder = new FakeEmbedder();

        await h.RunAsync(embedder);

        Assert.Equal([$"New title\n{Spec.Words()}"], embedder.AllInputs);
    }

    [Fact]
    public async Task MetadataOnlyChange_DoesNotReembedButRefreshesMetadata()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Tags: ["old"]), new Spec("b"));
        await h.RunAsync();
        var vectorBefore = h.IndexChunk("a").GetProperty("vector").ToString();
        var hashBefore = h.IndexChunk("a").GetProperty("hash").GetString();
        var embedder = new FakeEmbedder();

        h.Write("a.json",
            new Spec("a", Tags: ["new", "tags"], Related: ["b"], Org: "Acme", Period: "2024"),
            new Spec("b"));
        var (exit, stdout, _) = await h.RunAsync(embedder);

        Assert.Equal(0, exit);
        Assert.Contains("2 unchanged (reused), 0 to embed.", stdout);
        Assert.Empty(embedder.Batches);

        var a = h.IndexChunk("a");
        Assert.Equal(vectorBefore, a.GetProperty("vector").ToString());
        Assert.Equal(hashBefore, a.GetProperty("hash").GetString());
        Assert.Equal(["new", "tags"], a.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(["b"], a.GetProperty("related").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Acme", a.GetProperty("org").GetString());
        Assert.Equal("2024", a.GetProperty("period").GetString());
    }

    [Fact]
    public async Task DeploymentChange_ReembedsEverything()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        var embedder = new FakeEmbedder();

        var (exit, stdout, _) = await h.RunAsync(embedder, h.Opts(deployment: "other-deployment"));

        Assert.Equal(0, exit);
        Assert.Contains("0 unchanged (reused), 2 to embed.", stdout);
        Assert.Equal("other-deployment", h.ReadIndex().GetProperty("embeddingDeployment").GetString());
    }

    [Fact]
    public async Task Force_ReembedsEverythingEvenWhenUnchanged()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        var embedder = new FakeEmbedder();

        var (exit, stdout, _) = await h.RunAsync(embedder, h.Opts(force: true));

        Assert.Equal(0, exit);
        Assert.Contains("0 unchanged (reused), 2 to embed.", stdout);
        Assert.Equal(2, embedder.AllInputs.Count());
    }

    [Theory]
    [InlineData(false, true)]  // normal run: the damaged index is reported, then everything is embedded
    [InlineData(true, false)]  // --force never reads the existing index, so there is nothing to warn about
    public async Task CorruptExistingIndex_IsRecoveredFrom(bool force, bool expectWarning)
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        File.WriteAllText(h.OutPath, "{ not json");

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(force: force));

        Assert.Equal(0, exit);
        Assert.Equal(expectWarning, stdout.Contains("warning: could not read the existing index"));
        Assert.Contains("0 unchanged (reused), 2 to embed.", stdout);
        Assert.Equal(2, h.ReadIndex().GetProperty("chunks").GetArrayLength());
    }

    [Fact]
    public async Task ExistingEntryWithEmptyVector_IsReembedded()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();
        var json = File.ReadAllText(h.OutPath);
        var emptied = System.Text.RegularExpressions.Regex.Replace(json, "\"vector\":\\[[^\\]]*\\]", "\"vector\":[]");
        File.WriteAllText(h.OutPath, emptied);
        var embedder = new FakeEmbedder();

        var (exit, stdout, _) = await h.RunAsync(embedder);

        Assert.Equal(0, exit);
        Assert.Contains("0 unchanged (reused), 1 to embed.", stdout);
        Assert.Single(embedder.AllInputs);
    }

    [Fact]
    public async Task RemovedChunk_DisappearsFromIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"), new Spec("c"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("c"));

        var (exit, stdout, _) = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(["a", "c"],
            h.ReadIndex().GetProperty("chunks").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.Contains("Removed 1 chunk(s)", stdout);
    }

    [Fact]
    public async Task Force_ReportsChunksRemovedFromTheSources()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"), new Spec("c"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("c"));

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(force: true));

        Assert.Equal(0, exit);
        Assert.Contains("Removed 1 chunk(s)", stdout);
        Assert.Equal(["a", "c"],
            h.ReadIndex().GetProperty("chunks").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Force_WithADamagedIndex_StaysQuietAndReportsNothingRemoved()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        File.WriteAllText(h.OutPath, "{ not json");

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(force: true));

        Assert.Equal(0, exit);
        Assert.DoesNotContain("warning", stdout);
        Assert.DoesNotContain("Removed", stdout);
    }

    [Fact]
    public async Task NothingChanged_LeavesTheIndexByteIdentical()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Tags: ["x"]), new Spec("b"));
        await h.RunAsync();
        var before = File.ReadAllBytes(h.OutPath);
        await Task.Delay(20); // a rewrite would stamp a new createdUtc

        var (exit, stdout, _) = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("Index already up to date; nothing written.", stdout);
        Assert.DoesNotContain("Wrote", stdout);
        Assert.Equal(before, File.ReadAllBytes(h.OutPath));
        Assert.False(File.Exists(h.OutPath + ".tmp"));
    }

    [Fact]
    public async Task Force_AlwaysWritesEvenWhenNothingChanged()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(force: true));

        Assert.Equal(0, exit);
        Assert.DoesNotContain("already up to date", stdout);
        Assert.Contains("Wrote 1 chunks", stdout);
    }

    [Fact]
    public async Task MetadataChange_IsStillWritten()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Org: "Old"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a", Org: "New"));

        var (exit, stdout, _) = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.DoesNotContain("already up to date", stdout);
        Assert.Equal("New", h.IndexChunk("a").GetProperty("org").GetString());
    }

    [Fact]
    public async Task ReorderedSources_AreStillWritten()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("b"), new Spec("a"));

        var (_, stdout, _) = await h.RunAsync();

        Assert.DoesNotContain("already up to date", stdout);
    }

    [Fact]
    public async Task DamagedIndex_IsNeverMistakenForUpToDate()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();
        File.WriteAllText(h.OutPath, h.ReadIndex().GetRawText().Replace("\"chunks\":[", "\"chunks\":[null,"));

        var (exit, stdout, _) = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("0 unchanged (reused), 1 to embed.", stdout);
        Assert.Equal(1, h.ReadIndex().GetProperty("chunks").GetArrayLength());
    }

    [Fact]
    public async Task Verbose_ListsEveryChunkAsReusedOrEmbedded()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("b", Text: Spec.Words("v2")), new Spec("c"));
        var hashA = h.IndexChunk("a").GetProperty("hash").GetString()![..8];

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(verbose: true));

        Assert.Equal(0, exit);
        Assert.Contains($"  reuse a ({hashA})", stdout);
        Assert.Contains($"  embed b ({h.IndexChunk("b").GetProperty("hash").GetString()![..8]})", stdout);
        Assert.Contains($"  embed c ({h.IndexChunk("c").GetProperty("hash").GetString()![..8]})", stdout);
    }

    [Fact]
    public async Task NotVerbose_DoesNotListChunks()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (_, stdout, _) = await h.RunAsync();

        Assert.DoesNotContain("  embed a", stdout);
        Assert.DoesNotContain("  reuse a", stdout);
    }

    [Fact]
    public async Task UnknownRelatedId_Exits1BeforeCreatingEmbedder()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Related: ["ghost"]));

        var (exit, _, stderr) = await h.RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("error: a: related id 'ghost' does not exist", stderr);
        Assert.Equal(0, h.FactoryCalls);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task UnknownRelatedId_FailsDryRun()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Related: ["ghost"]));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(dryRun: true));

        Assert.Equal(1, exit);
        Assert.Contains("related id 'ghost' does not exist", stderr);
    }

    [Fact]
    public async Task IndexFollowsSourceOrder_NotExistingIndexOrder()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("b"), new Spec("a"));

        await h.RunAsync();

        Assert.Equal(["b", "a"],
            h.ReadIndex().GetProperty("chunks").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Batching_SendsAtMost16InputsPerCall()
    {
        using var h = new Harness();
        h.Write("a.json", [.. Enumerable.Range(0, 40).Select(i => new Spec($"id-{i:D2}", $"T{i}"))]);
        var embedder = new FakeEmbedder();

        var (exit, stdout, _) = await h.RunAsync(embedder);

        Assert.Equal(0, exit);
        Assert.Equal([16, 16, 8], embedder.Batches.Select(b => b.Count));
        Assert.Contains("embedded 16/40", stdout);
        Assert.Contains("embedded 32/40", stdout);
        Assert.Contains("embedded 40/40", stdout);
        Assert.Equal(40, h.ReadIndex().GetProperty("chunks").GetArrayLength());
    }

    [Fact]
    public async Task EmbeddingsAreAssignedToTheRightChunks()
    {
        using var h = new Harness();
        // Titles of different lengths give different fake vectors (first element = input length).
        h.Write("a.json", new Spec("a", "X"), new Spec("b", "XXXX"));

        await h.RunAsync();

        var a = h.IndexChunk("a").GetProperty("vector")[0].GetSingle();
        var b = h.IndexChunk("b").GetProperty("vector")[0].GetSingle();
        Assert.Equal(3f, b - a);
    }

    // ---------- Failure paths ----------

    [Fact]
    public async Task EmbeddingCountMismatch_Exits2AndWritesNothing()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));

        var (exit, _, stderr) = await h.RunAsync(new FakeEmbedder(returnCount: 1));

        Assert.Equal(2, exit);
        Assert.Contains("Expected 2 embeddings but received 1", stderr);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task AzureRequestFailure_Exits2AndKeepsExistingIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();
        var original = File.ReadAllText(h.OutPath);
        h.Write("a.json", new Spec("a", Text: Spec.Words("changed")));

        var response = new Mock<PipelineResponse>();
        response.SetupGet(r => r.Status).Returns(429);
        var failing = new FakeEmbedder(throws: new ClientResultException("slow down", response.Object));
        var (exit, _, stderr) = await h.RunAsync(failing);

        Assert.Equal(2, exit);
        Assert.Contains("request failed (429)", stderr);
        Assert.Equal(original, File.ReadAllText(h.OutPath));
        Assert.False(File.Exists(h.OutPath + ".tmp"));
    }

    [Fact]
    public async Task UnrelatedExceptionFromEmbedder_IsNotSwallowed()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.RunAsync(new FakeEmbedder(throws: new InvalidOperationException("bug"))));
    }

    [Fact]
    public async Task InconsistentDimensions_Exits1SuggestsForceAndKeepsExistingIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync(new FakeEmbedder(dimensions: 2));
        var original = File.ReadAllText(h.OutPath);
        h.Write("a.json", new Spec("a"), new Spec("b", Text: Spec.Words("changed")));

        var (exit, _, stderr) = await h.RunAsync(new FakeEmbedder(dimensions: 3));

        Assert.Equal(1, exit);
        Assert.Contains("inconsistent sizes (2, 3)", stderr);
        Assert.Contains("--force", stderr);
        Assert.Equal(original, File.ReadAllText(h.OutPath));
    }

    [Fact]
    public async Task ValidationError_Exits1BeforeCreatingEmbedder()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("dup"), new Spec("dup"));

        var (exit, _, stderr) = await h.RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("error: Duplicate id 'dup'", stderr);
        Assert.Equal(0, h.FactoryCalls);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task ValidationWarning_DoesNotStopTheRun()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Text: "too short"));

        var (exit, stdout, _) = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("warning: a: only 2 words", stdout);
        Assert.True(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task InvalidJson_Exits1()
    {
        using var h = new Harness();
        File.WriteAllText(Path.Combine(h.Dir, "bad.json"), "{ nope");

        var (exit, _, stderr) = await h.RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("bad.json: invalid JSON", stderr);
        Assert.Equal(0, h.FactoryCalls);
    }

    [Theory]
    [InlineData(null, "dep")]
    [InlineData("https://x.openai.azure.com/", null)]
    [InlineData("https://x.openai.azure.com/", "  ")]
    [InlineData("not a url", "dep")]
    [InlineData("", "dep")]
    public async Task MissingOrInvalidConfig_Exits1BeforeAnyAzureCall(string? endpoint, string? deployment)
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(endpoint, deployment));

        Assert.Equal(1, exit);
        Assert.Contains("AZURE_OPENAI_ENDPOINT", stderr);
        Assert.Equal(0, h.FactoryCalls);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task DryRun_ValidatesOnlyWithoutConfigOrWriting()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(endpoint: null, deployment: null, dryRun: true));

        Assert.Equal(0, exit);
        Assert.Contains("Dry run: validation passed", stdout);
        Assert.Equal(0, h.FactoryCalls);
        Assert.False(File.Exists(h.OutPath));
    }

    [Fact]
    public async Task DryRun_StillFailsOnValidationErrors()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Title: ""));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(dryRun: true));

        Assert.Equal(1, exit);
        Assert.Contains("empty title", stderr);
    }

    [Fact]
    public async Task Help_PrintsUsageAndExits0()
    {
        using var h = new Harness();

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(help: true));

        Assert.Equal(0, exit);
        Assert.Contains("Usage:", stdout);
    }

    [Fact]
    public async Task MissingDataDirectory_Exits1()
    {
        var h = new Harness();
        var opts = h.Opts();
        h.Dispose(); // directory no longer exists

        var (exit, _, stderr) = await h.RunAsync(opts: opts);

        Assert.Equal(1, exit);
        Assert.Contains("Data directory not found", stderr);
    }

    [Fact]
    public async Task NoChunks_Exits1()
    {
        using var h = new Harness();
        File.WriteAllText(Path.Combine(h.Dir, "empty.json"), "[]");

        var (exit, _, stderr) = await h.RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("No chunks found.", stderr);
    }

    [Fact]
    public async Task OutputInsideDataDir_IsNeverReadAsChunks()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        var opts = h.Opts() with { OutPath = Path.Combine(h.Dir, "custom-out.json") };
        await h.RunAsync(opts: opts);

        // Second run: custom-out.json now sits next to the sources and must be ignored.
        var (exit, stdout, _) = await h.RunAsync(opts: opts);

        Assert.Equal(0, exit);
        Assert.Contains("Loaded 1 chunks", stdout);
        Assert.Contains("1 unchanged (reused), 0 to embed.", stdout);
    }
}

public class PlanTests
{
    private const string Ep = "https://ep.openai.azure.com/";
    private const string Dep = "dep";

    private static IndexedChunk Stored(Chunk c, string? deployment = Dep, float[]? vector = null) =>
        Program.Build(c, Program.ComputeHash(Ep, deployment!, Program.EmbedInput(c)), vector ?? [1f, 2f]);

    [Fact]
    public void NoExistingIndex_EverythingPending()
    {
        var chunks = new[] { ChunkFactory.Valid("a"), ChunkFactory.Valid("b") };

        var (reused, pending) = Program.Plan(chunks, new Dictionary<string, IndexedChunk>(), Ep, Dep);

        Assert.Empty(reused);
        Assert.Equal(["a", "b"], pending.Select(p => p.Chunk.Id));
        Assert.All(pending, p => Assert.Equal(Program.EmbedInput(p.Chunk), p.Input));
    }

    [Fact]
    public void MatchingHash_ReusesVectorAndRefreshesMetadata()
    {
        var original = ChunkFactory.Valid("a");
        var existing = new Dictionary<string, IndexedChunk> { ["a"] = Stored(original, vector: [7f, 8f]) };
        var edited = original with { Tags = ["new"], Related = ["x"], Org = "Acme", Period = "2024" };

        var (reused, pending) = Program.Plan([edited], existing, Ep, Dep);

        Assert.Empty(pending);
        Assert.Equal([7f, 8f], reused["a"].Vector);
        Assert.Equal(["new"], reused["a"].Tags);
        Assert.Equal("Acme", reused["a"].Org);
        Assert.Equal("2024", reused["a"].Period);
    }

    [Fact]
    public void ChangedTextOrTitle_IsPending()
    {
        var original = ChunkFactory.Valid("a");
        var existing = new Dictionary<string, IndexedChunk> { ["a"] = Stored(original) };

        Assert.Single(Program.Plan([original with { Text = "different" }], existing, Ep, Dep).Pending);
        Assert.Single(Program.Plan([original with { Title = "different" }], existing, Ep, Dep).Pending);
    }

    [Fact]
    public void ChangedDeployment_IsPending()
    {
        var c = ChunkFactory.Valid("a");
        var existing = new Dictionary<string, IndexedChunk> { ["a"] = Stored(c) };

        var (reused, pending) = Program.Plan([c], existing, Ep, "other");

        Assert.Empty(reused);
        Assert.Single(pending);
    }

    [Fact]
    public void ExistingWithEmptyVector_IsPending()
    {
        var c = ChunkFactory.Valid("a");
        var existing = new Dictionary<string, IndexedChunk> { ["a"] = Stored(c, vector: []) };

        var (reused, pending) = Program.Plan([c], existing, Ep, Dep);

        Assert.Empty(reused);
        Assert.Single(pending);
    }

    [Fact]
    public void ExistingChunkNoLongerInSource_IsNotCarriedOver()
    {
        var gone = ChunkFactory.Valid("gone");
        var existing = new Dictionary<string, IndexedChunk> { ["gone"] = Stored(gone) };

        var (reused, pending) = Program.Plan([ChunkFactory.Valid("a")], existing, Ep, Dep);

        Assert.Empty(reused);
        Assert.Equal(["a"], pending.Select(p => p.Chunk.Id));
    }
}

public class CheckDimensionsTests
{
    private static IndexedChunk WithVector(string id, int length) =>
        Program.Build(ChunkFactory.Valid(id), "h", new float[length]);

    [Fact]
    public void AllSameLength_ReturnsDimension()
    {
        var (dimensions, error) = Program.CheckDimensions([WithVector("a", 3), WithVector("b", 3)]);

        Assert.Equal(3, dimensions);
        Assert.Null(error);
    }

    [Fact]
    public void MixedLengths_ReturnsErrorSuggestingForce()
    {
        var (_, error) = Program.CheckDimensions([WithVector("a", 2), WithVector("b", 3)]);

        Assert.NotNull(error);
        Assert.Contains("inconsistent sizes (2, 3)", error);
        Assert.Contains("--force", error);
    }
}

public class WriteIndexTests
{
    private static IndexFile SampleIndex() =>
        new("dep", 2, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            [Program.Build(ChunkFactory.Valid("a"), "h", [1f, 2f])]);

    [Fact]
    public void WritesIndexAndLeavesNoTempFile()
    {
        var dir = TestTempDir.Create();
        try
        {
            var path = Path.Combine(dir, "nested", "index.json"); // parent directory is created

            var full = Program.WriteIndex(SampleIndex(), path);

            Assert.Equal(Path.GetFullPath(path), full);
            Assert.True(File.Exists(full));
            Assert.False(File.Exists(full + ".tmp"));
            Assert.DoesNotContain("\n", File.ReadAllText(full)); // not indented
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void RoundTrips_ThroughLoadExisting()
    {
        var dir = TestTempDir.Create();
        try
        {
            var path = Path.Combine(dir, "index.json");
            Program.WriteIndex(SampleIndex(), path);

            var loaded = Program.LoadExisting(path);

            Assert.Equal([1f, 2f], loaded["a"].Vector);
            Assert.Equal("h", loaded["a"].Hash);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void OverwritesExistingIndexAndStaleTempFile()
    {
        var dir = TestTempDir.Create();
        try
        {
            var path = Path.Combine(dir, "index.json");
            File.WriteAllText(path, "old");
            File.WriteAllText(path + ".tmp", "stale");

            Program.WriteIndex(SampleIndex(), path);

            Assert.Contains("\"embeddingDeployment\":\"dep\"", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void FailedMove_CleansUpTempFile()
    {
        var dir = TestTempDir.Create();
        try
        {
            var path = Path.Combine(dir, "index.json");
            Directory.CreateDirectory(path); // a directory where the file should go: the move must fail

            Assert.ThrowsAny<IOException>(() => Program.WriteIndex(SampleIndex(), path));

            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { TestTempDir.Cleanup(dir); }
    }
}
