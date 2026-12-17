using IngestTests.Factories;
using IngestTests.Helpers;
using Xunit;

namespace IngestTests;

public class CheckIndexTests
{
    private const int Dims = 3;

    private static IndexedChunk Indexed(Chunk c, float[]? vector = null) =>
        Program.Build(c, "hash", vector ?? new float[Dims]);

    private static IndexFile IndexOf(IEnumerable<IndexedChunk> entries, string deployment = "dep", int dims = Dims) =>
        new(deployment, dims, DateTime.UtcNow, [.. entries]);

    private static (List<Chunk> Chunks, IndexFile Index) InSync(params string[] ids)
    {
        var chunks = ids.Select(i => ChunkFactory.Valid(i)).ToList();
        return (chunks, IndexOf(chunks.Select(c => Indexed(c))));
    }

    [Fact]
    public void UpToDate_NoProblems()
    {
        var (chunks, index) = InSync("a", "b");

        Assert.Empty(Program.CheckIndex(chunks, index));
    }

    [Fact]
    public void IndexOrderDoesNotMatter()
    {
        var (chunks, index) = InSync("a", "b");
        index.Chunks.Reverse();

        Assert.Empty(Program.CheckIndex(chunks, index));
    }

    [Fact]
    public void ChunkMissingFromIndex_IsReported()
    {
        var (chunks, index) = InSync("a");
        chunks.Add(ChunkFactory.Valid("new"));

        var problems = Program.CheckIndex(chunks, index);

        Assert.Equal(["new: missing from the index"], problems);
    }

    [Fact]
    public void IndexEntryNoLongerInSource_IsReported()
    {
        var (chunks, index) = InSync("a", "gone");
        chunks.RemoveAt(1);

        var problems = Program.CheckIndex(chunks, index);

        Assert.Equal(["gone: in the index but no longer in the source files"], problems);
    }

    private static Chunk Edit(string field, Chunk c) => field switch
    {
        "title" => c with { Title = "Other title" },
        "text" => c with { Text = c.Text + " extra" },
        "type" => c with { Type = "project" },
        "org" => c with { Org = "Acme" },
        "period" => c with { Period = "2024" },
        "source" => c with { Source = "other-source" },
        "file" => c with { File = "renamed.json" },
        "tags" => c with { Tags = ["new"] },
        "related" => c with { Related = ["b"] },
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    [Theory]
    [InlineData("title")]
    [InlineData("text")]
    [InlineData("type")]
    [InlineData("org")]
    [InlineData("period")]
    [InlineData("source")]
    [InlineData("file")]
    [InlineData("tags")]
    [InlineData("related")]
    public void ChangedField_IsReportedByName(string field)
    {
        var (chunks, index) = InSync("a", "b");
        chunks[0] = Edit(field, chunks[0]);

        var problems = Program.CheckIndex(chunks, index);

        var problem = Assert.Single(problems);
        Assert.StartsWith("a: changed since the index was built", problem);
        Assert.Contains(field, problem);
    }

    [Fact]
    public void TagOrderChange_IsReported()
    {
        var chunk = ChunkFactory.Valid("a") with { Tags = ["x", "y"] };
        var index = IndexOf([Indexed(chunk)]);

        var problems = Program.CheckIndex([chunk with { Tags = ["y", "x"] }], index);

        Assert.Single(problems);
    }

    [Fact]
    public void SeveralChangedFields_AreListedTogether()
    {
        var (chunks, index) = InSync("a");
        chunks[0] = chunks[0] with { Title = "t", Text = "x", Org = "o" };

        var problem = Assert.Single(Program.CheckIndex(chunks, index));

        Assert.Contains("title, text, org", problem);
    }

    [Fact]
    public void VectorWithWrongLength_IsReported()
    {
        var chunk = ChunkFactory.Valid("a");
        var index = IndexOf([Indexed(chunk, new float[Dims + 1])]);

        var problem = Assert.Single(Program.CheckIndex([chunk], index));

        Assert.Contains("a: vector has 4 dimensions but the index says 3", problem);
    }

    [Fact]
    public void EmptyVector_IsReported()
    {
        var chunk = ChunkFactory.Valid("a");
        var index = IndexOf([Indexed(chunk, [])]);

        Assert.Equal(["a: has no vector"], Program.CheckIndex([chunk], index));
    }

    [Fact]
    public void DuplicateIdInIndex_IsReported()
    {
        var chunk = ChunkFactory.Valid("a");
        var index = IndexOf([Indexed(chunk), Indexed(chunk)]);

        Assert.Equal(["a: duplicated in the index"], Program.CheckIndex([chunk], index));
    }

    [Fact]
    public void NullEntryInIndex_IsReportedNotThrown()
    {
        var chunk = ChunkFactory.Valid("a");
        var index = IndexOf([Indexed(chunk), null!]);

        Assert.Equal(["index contains a null entry"], Program.CheckIndex([chunk], index));
    }

    [Fact]
    public void NullChunkListInIndex_ReportsEverythingMissing()
    {
        var index = new IndexFile("dep", Dims, DateTime.UtcNow, null!);

        Assert.Equal(["a: missing from the index"], Program.CheckIndex([ChunkFactory.Valid("a")], index));
    }

    [Fact]
    public void DeploymentMismatch_IsReportedOnlyWhenExpectedDeploymentGiven()
    {
        var (chunks, index) = InSync("a");

        Assert.Empty(Program.CheckIndex(chunks, index));
        Assert.Empty(Program.CheckIndex(chunks, index, "dep"));
        Assert.Empty(Program.CheckIndex(chunks, index, ""));
        Assert.Empty(Program.CheckIndex(chunks, index, null));
        var problem = Assert.Single(Program.CheckIndex(chunks, index, "other"));
        Assert.Contains("built with deployment 'dep', expected 'other'", problem);
    }

    private const string Ep = "https://ep.openai.azure.com/";

    private static (List<Chunk> Chunks, IndexFile Index) Hashed(string endpoint, string deployment, params string[] ids)
    {
        var chunks = ids.Select(i => ChunkFactory.Valid(i)).ToList();
        var entries = chunks.Select(c =>
            Program.Build(c, Program.ComputeHash(endpoint, deployment, Program.EmbedInput(c)), new float[Dims]));
        return (chunks, IndexOf(entries, deployment));
    }

    [Fact]
    public void Hash_MatchingEndpointAndDeployment_NoProblems()
    {
        var (chunks, index) = Hashed(Ep, "dep", "a", "b");

        Assert.Empty(Program.CheckIndex(chunks, index, "dep", Ep));
    }

    [Fact]
    public void Hash_BuiltWithAnotherEndpoint_IsReported()
    {
        var (chunks, index) = Hashed("https://other.openai.azure.com/", "dep", "a", "b");

        var problems = Program.CheckIndex(chunks, index, "dep", Ep);

        Assert.Equal(2, problems.Count);
        Assert.All(problems, p => Assert.Contains("hash does not match the configured endpoint and deployment", p));
        Assert.StartsWith("a:", problems[0]);
    }

    [Theory]
    [InlineData(null, "dep")]
    [InlineData(Ep, null)]
    [InlineData("", "dep")]
    [InlineData(Ep, " ")]
    public void Hash_IsSkippedUnlessBothEndpointAndDeploymentAreConfigured(string? endpoint, string? deployment)
    {
        var (chunks, index) = Hashed("https://other.openai.azure.com/", "dep", "a");

        // Only the deployment comparison may apply here; the hash must not be looked at.
        Assert.DoesNotContain(Program.CheckIndex(chunks, index, deployment, endpoint), p => p.Contains("hash"));
    }

    [Fact]
    public void Hash_ARealTextChangeIsReportedOnceAsChangedNotAsHash()
    {
        var (chunks, index) = Hashed(Ep, "dep", "a");
        chunks[0] = chunks[0] with { Text = chunks[0].Text + " extra" };

        var problem = Assert.Single(Program.CheckIndex(chunks, index, "dep", Ep));

        Assert.StartsWith("a: changed since the index was built (text)", problem);
    }

    [Fact]
    public void Hash_MetadataOnlyChangesDoNotAffectTheHashCheck()
    {
        var (chunks, index) = Hashed(Ep, "dep", "a");
        chunks[0] = chunks[0] with { Tags = ["x"] };

        var problem = Assert.Single(Program.CheckIndex(chunks, index, "dep", Ep));

        Assert.Contains("(tags)", problem);
    }

    [Fact]
    public void ProblemsInDifferentChunksAreAllReported()
    {
        var (chunks, index) = InSync("a", "b", "c");
        chunks[0] = chunks[0] with { Title = "t" };
        chunks.RemoveAt(2);
        chunks.Add(ChunkFactory.Valid("d"));

        var problems = Program.CheckIndex(chunks, index);

        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("a: changed", StringComparison.Ordinal));
        Assert.Contains(problems, p => p == "d: missing from the index");
        Assert.Contains(problems, p => p.StartsWith("c: in the index but no longer", StringComparison.Ordinal));
    }
}

public class ReadIndexFileTests
{
    [Fact]
    public void MissingFile_ReturnsError()
    {
        var (index, error) = Program.ReadIndexFile("/nonexistent/index.json");

        Assert.Null(index);
        Assert.Contains("not found", error);
    }

    [Fact]
    public void CorruptFile_ReturnsErrorInsteadOfThrowing()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ nope");

            var (index, error) = Program.ReadIndexFile(path);

            Assert.Null(index);
            Assert.Contains("could not read", error);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void JsonNull_ReturnsError()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "null");

            var (index, error) = Program.ReadIndexFile(path);

            Assert.Null(index);
            Assert.Contains("is empty", error);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ValidFile_ReturnsIndex()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"embeddingDeployment":"d","dimensions":2,"createdUtc":"2024-01-01T00:00:00Z","chunks":[]}""");

            var (index, error) = Program.ReadIndexFile(path);

            Assert.Null(error);
            Assert.Equal("d", index!.EmbeddingDeployment);
            Assert.Equal(2, index.Dimensions);
        }
        finally { File.Delete(path); }
    }
}

public class CheckModeTests
{
    [Fact]
    public async Task UpToDateIndex_Exits0_WithoutEndpointOrEmbedder()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        var callsBefore = h.FactoryCalls;

        var (exit, stdout, _) = await h.RunAsync(opts: h.Opts(endpoint: null, deployment: null, check: true));

        Assert.Equal(0, exit);
        Assert.Contains("Index is up to date: 2 chunks, 3 dimensions, deployment 'text-embedding-3-small'.", stdout);
        Assert.Equal(callsBefore, h.FactoryCalls);
    }

    [Fact]
    public async Task Check_NeverModifiesTheIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a", Text: Spec.Words("changed")));
        var before = File.ReadAllBytes(h.OutPath);

        var (exit, _, _) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Equal(before, File.ReadAllBytes(h.OutPath));
        Assert.False(File.Exists(h.OutPath + ".tmp"));
    }

    [Fact]
    public async Task ChangedText_Exits1WithHint()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("b", Text: Spec.Words("changed")));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("is out of date (1 problem(s))", stderr);
        Assert.Contains("b: changed since the index was built (text)", stderr);
        Assert.Contains("commit data/index.json", stderr);
        Assert.Equal(0, h.FactoryCalls - 1); // only the initial run created an embedder
    }

    [Fact]
    public async Task ChangedTagsOnly_Exits1()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a", Tags: ["old"]));
        await h.RunAsync();
        h.Write("a.json", new Spec("a", Tags: ["new"]));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("a: changed since the index was built (tags)", stderr);
    }

    [Fact]
    public async Task AddedAndRemovedChunks_Exit1()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();
        h.Write("a.json", new Spec("a"), new Spec("c"));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("c: missing from the index", stderr);
        Assert.Contains("b: in the index but no longer in the source files", stderr);
    }

    [Fact]
    public async Task MissingIndex_Exits1()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("not found", stderr);
        Assert.Contains("commit data/index.json", stderr);
    }

    [Fact]
    public async Task CorruptIndex_Exits1()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        File.WriteAllText(h.OutPath, "{ nope");

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("could not read", stderr);
    }

    [Fact]
    public async Task DeploymentFromConfig_MustMatchTheIndex()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(deployment: "other", check: true));

        Assert.Equal(1, exit);
        Assert.Contains("built with deployment 'text-embedding-3-small', expected 'other'", stderr);
    }

    [Fact]
    public async Task EndpointChange_FailsTheCheckWhenEndpointAndDeploymentAreConfigured()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"), new Spec("b"));
        await h.RunAsync();

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(endpoint: "https://other.openai.azure.com/", check: true));

        Assert.Equal(1, exit);
        Assert.Contains("a: hash does not match the configured endpoint and deployment", stderr);
        Assert.Contains("(2 problem(s))", stderr);
    }

    [Fact]
    public async Task SameEndpointAndDeployment_PassTheHashCheck()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();

        var (exit, _, _) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task WithoutAnEndpoint_TheHashIsNotChecked()
    {
        // This is what CI does: no configuration, so only the content of the index is compared.
        using var h = new Harness();
        h.Write("a.json", new Spec("a"));
        await h.RunAsync();

        var (exit, _, _) = await h.RunAsync(opts: h.Opts(endpoint: null, deployment: null, check: true));

        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task ValidationErrorsStillFailTheCheck()
    {
        using var h = new Harness();
        h.Write("a.json", new Spec("dup"), new Spec("dup"));

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("Duplicate id 'dup'", stderr);
    }

    [Fact]
    public async Task ManyProblems_AreTruncatedWithACount()
    {
        using var h = new Harness();
        var specs = Enumerable.Range(0, 25).Select(i => new Spec($"id-{i:D2}")).ToArray();
        h.Write("a.json", specs);
        await h.RunAsync();
        h.Write("a.json", [.. specs.Select(s => s with { Title = "changed" })]);

        var (exit, _, stderr) = await h.RunAsync(opts: h.Opts(check: true));

        Assert.Equal(1, exit);
        Assert.Contains("(25 problem(s))", stderr);
        Assert.Contains("... and 5 more", stderr);
        Assert.Equal(20, stderr.Split('\n').Count(l => l.Contains("changed since the index was built")));
    }
}

public class CheckOptionsTests
{
    [Fact]
    public void Check_IsParsed_AndOffByDefault()
    {
        Assert.True(Options.Parse(["--check"], _ => null).Check);
        Assert.False(Options.Parse([], _ => null).Check);
    }

    [Theory]
    [InlineData("--dry-run")]
    [InlineData("--force")]
    public void Check_CannotBeCombinedWithWritingModes(string other)
    {
        var ex = Assert.Throws<OptionsException>(() => Options.Parse(["--check", other], _ => null));

        Assert.Equal([$"--check cannot be combined with {other}."], ex.Errors);
    }

    [Fact]
    public void HelpText_DocumentsCheck()
    {
        Assert.Contains("--check", Options.HelpText);
    }
}
