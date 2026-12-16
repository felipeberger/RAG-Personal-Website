using IngestTests.Factories;
using IngestTests.Helpers;
using Xunit;

namespace IngestTests;

public class ComputeHashEdgeCaseTests
{
    // Expected values come from an independent SHA-256 of "<endpoint>\n<deployment>\n<input>" (UTF-8,
    // upper-case hex). If one of these fails, the hash recipe changed and EVERY stored vector is
    // invalidated: AGENTS.md says to ask first.
    [Theory]
    [InlineData("https://ep.openai.azure.com/", "text-embedding-3-small", "Title\nBody text",
        "9EE79627B5CEB245E776F6CE0F18C00174FBF03E9941653369C977A67BA2CDC0")]
    [InlineData("", "", "",
        "75A11DA44C802486BC6F65640AA48A730F0F684C5C07A42BA3CD1735EB3FB070")]
    [InlineData("https://ep.openai.azure.com/", "dep", "Café – 日本語 🎉\nBody",
        "A5648071A4E30FA786CE595F2AEEF5F70284A0303318B4EC349D1A6B9DCD568F")]
    public void HashRecipe_IsPinned(string endpoint, string deployment, string input, string expected)
    {
        Assert.Equal(expected, Program.ComputeHash(endpoint, deployment, input));
    }

    [Fact]
    public void SwappingEndpointAndDeployment_ChangesTheHash()
    {
        Assert.NotEqual(
            Program.ComputeHash("one", "two", "input"),
            Program.ComputeHash("two", "one", "input"));
    }

    [Theory]
    [InlineData("https://ep.openai.azure.com", "https://ep.openai.azure.com/")] // trailing slash (AGENTS.md: compared as a raw string)
    [InlineData("https://ep.openai.azure.com/", "https://EP.openai.azure.com/")] // letter case
    public void EndpointIsComparedAsARawString(string a, string b)
    {
        Assert.NotEqual(Program.ComputeHash(a, "dep", "x"), Program.ComputeHash(b, "dep", "x"));
    }

    [Fact]
    public void DeploymentNameIsCaseSensitive()
    {
        Assert.NotEqual(Program.ComputeHash("e", "Dep", "x"), Program.ComputeHash("e", "dep", "x"));
    }

    [Theory]
    [InlineData("x", "x ")]
    [InlineData("x", " x")]
    [InlineData("x", "x\n")]
    [InlineData("a b", "a  b")]
    public void WhitespaceInTheInputMatters(string a, string b)
    {
        Assert.NotEqual(Program.ComputeHash("e", "d", a), Program.ComputeHash("e", "d", b));
    }

    [Fact]
    public void LongInput_IsStillA64CharHash()
    {
        var hash = Program.ComputeHash("e", "d", new string('x', 1_000_000));

        Assert.Equal(64, hash.Length);
    }
}

public class EmbedInputEdgeCaseTests
{
    [Fact]
    public void Whitespace_IsNotTrimmed()
    {
        var chunk = ChunkFactory.Valid() with { Title = "  Title  ", Text = "\n body \n" };

        Assert.Equal("  Title  \n\n body \n", Program.EmbedInput(chunk));
    }

    [Fact]
    public void NewlinesInsideTitleAndText_ArePreserved()
    {
        var chunk = ChunkFactory.Valid() with { Title = "Line1\nLine2", Text = "A\r\nB" };

        Assert.Equal("Line1\nLine2\nA\r\nB", Program.EmbedInput(chunk));
    }

    [Fact]
    public void Unicode_IsPreserved()
    {
        var chunk = ChunkFactory.Valid() with { Title = "Café", Text = "日本語 🎉" };

        Assert.Equal("Café\n日本語 🎉", Program.EmbedInput(chunk));
    }

    [Fact]
    public void OnlyTitleAndText_AreEmbedded()
    {
        var plain = ChunkFactory.Valid("a");
        var decorated = plain with
        {
            Tags = ["x"],
            Related = ["y"],
            Org = "Acme",
            Period = "2024",
            Source = "other",
            File = "f.json",
            Type = "project"
        };

        Assert.Equal(Program.EmbedInput(plain), Program.EmbedInput(decorated));
    }
}

public class PlanEdgeCaseTests
{
    private const string Ep = "https://ep.openai.azure.com/";
    private const string Dep = "dep";

    private static IndexedChunk Stored(Chunk c, string endpoint = Ep, string deployment = Dep) =>
        Program.Build(c, Program.ComputeHash(endpoint, deployment, Program.EmbedInput(c)), [1f, 2f]);

    [Fact]
    public void ChangedEndpoint_ReembedsEverything()
    {
        // AGENTS.md: the endpoint is part of the hash on purpose.
        var c = ChunkFactory.Valid("a");
        var existing = new Dictionary<string, IndexedChunk> { ["a"] = Stored(c) };

        var (reused, pending) = Program.Plan([c], existing, "https://other.openai.azure.com/", Dep);

        Assert.Empty(reused);
        Assert.Single(pending);
    }

    [Fact]
    public void EmptyChunkList_PlansNothing()
    {
        var (reused, pending) = Program.Plan([], new Dictionary<string, IndexedChunk>(), Ep, Dep);

        Assert.Empty(reused);
        Assert.Empty(pending);
    }

    [Fact]
    public void PendingChunksKeepSourceOrder_AndCarryTheirHashAndInput()
    {
        var chunks = new[] { ChunkFactory.Valid("c"), ChunkFactory.Valid("a"), ChunkFactory.Valid("b") };

        var (_, pending) = Program.Plan(chunks, new Dictionary<string, IndexedChunk>(), Ep, Dep);

        Assert.Equal(["c", "a", "b"], pending.Select(p => p.Chunk.Id));
        Assert.All(pending, p =>
        {
            Assert.Equal(Program.EmbedInput(p.Chunk), p.Input);
            Assert.Equal(Program.ComputeHash(Ep, Dep, p.Input), p.Hash);
        });
    }

    [Fact]
    public void MixOfReusedAndPending_IsSplitPerChunk()
    {
        var keep = ChunkFactory.Valid("keep");
        var edit = ChunkFactory.Valid("edit");
        var existing = new Dictionary<string, IndexedChunk> { ["keep"] = Stored(keep), ["edit"] = Stored(edit) };

        var (reused, pending) = Program.Plan(
            [keep, edit with { Text = "changed text" }, ChunkFactory.Valid("new")], existing, Ep, Dep);

        Assert.Equal(["keep"], reused.Keys);
        Assert.Equal(["edit", "new"], pending.Select(p => p.Chunk.Id));
    }

    [Fact]
    public void ReusedEntry_KeepsTheStoredHash()
    {
        var c = ChunkFactory.Valid("a");
        var stored = Stored(c);

        var (reused, _) = Program.Plan([c], new Dictionary<string, IndexedChunk> { ["a"] = stored }, Ep, Dep);

        Assert.Equal(stored.Hash, reused["a"].Hash);
    }

    [Fact]
    public void StoredHashInDifferentCase_IsTreatedAsChanged()
    {
        // Hashes are compared exactly; a hand-edited or lower-cased hash simply causes a re-embed.
        var c = ChunkFactory.Valid("a");
        var stored = Stored(c) with { Hash = Stored(c).Hash.ToLowerInvariant() };

        var (reused, pending) = Program.Plan([c], new Dictionary<string, IndexedChunk> { ["a"] = stored }, Ep, Dep);

        Assert.Empty(reused);
        Assert.Single(pending);
    }
}

public class BuildEdgeCaseTests
{
    [Fact]
    public void CopiesEveryFieldFromTheChunk()
    {
        var chunk = new Chunk("id", "type", "title", "text", "org", "period", "source", ["t1", "t2"], ["r1"], "f.json");
        var vector = new[] { 0.5f, -1f };

        var indexed = Program.Build(chunk, "HASH", vector);

        // Records compare arrays by reference, so check each field.
        Assert.Equal(
            ("id", "type", "title", "text", "org", "period", "source", "f.json", "HASH"),
            (indexed.Id, indexed.Type, indexed.Title, indexed.Text, indexed.Org, indexed.Period,
                indexed.Source, indexed.File, indexed.Hash));
        Assert.Equal(["t1", "t2"], indexed.Tags);
        Assert.Equal(["r1"], indexed.Related);
        Assert.Same(vector, indexed.Vector);
    }

    [Fact]
    public void NullOrgAndPeriod_AreKept()
    {
        var indexed = Program.Build(ChunkFactory.Valid("a"), "H", [1f]);

        Assert.Null(indexed.Org);
        Assert.Null(indexed.Period);
    }
}

public class EmbedAsyncTests
{
    private static List<PendingChunk> Pending(int count) =>
        Enumerable.Range(0, count)
            .Select(i =>
            {
                var c = ChunkFactory.Valid($"id-{i:D3}") with { Title = $"T{i}" };
                return new PendingChunk(c, Program.EmbedInput(c), $"hash-{i}");
            })
            .ToList();

    [Fact]
    public async Task NothingPending_MakesNoCalls()
    {
        var embedder = new FakeEmbedder();
        var indexed = new Dictionary<string, IndexedChunk>();

        await Program.EmbedAsync(embedder, [], indexed);

        Assert.Empty(embedder.Batches);
        Assert.Empty(indexed);
    }

    [Theory]
    [InlineData(1, new[] { 1 })]
    [InlineData(15, new[] { 15 })]
    [InlineData(16, new[] { 16 })]
    [InlineData(17, new[] { 16, 1 })]
    [InlineData(32, new[] { 16, 16 })]
    [InlineData(33, new[] { 16, 16, 1 })]
    public async Task BatchSizes(int count, int[] expectedBatches)
    {
        var embedder = new FakeEmbedder();

        await Program.EmbedAsync(embedder, Pending(count), new Dictionary<string, IndexedChunk>());

        Assert.Equal(expectedBatches, embedder.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task ProgressIsReportedAfterEachBatch()
    {
        var calls = new List<(int Done, int Total)>();

        await Program.EmbedAsync(new FakeEmbedder(), Pending(20), new Dictionary<string, IndexedChunk>(),
            (done, total) => calls.Add((done, total)));

        Assert.Equal([(16, 20), (20, 20)], calls);
    }

    [Fact]
    public async Task EachChunkGetsItsOwnVectorAndHash()
    {
        var pending = Pending(3);
        var indexed = new Dictionary<string, IndexedChunk>();

        await Program.EmbedAsync(new FakeEmbedder(dimensions: 2), pending, indexed);

        foreach (var p in pending)
        {
            Assert.Equal(p.Hash, indexed[p.Chunk.Id].Hash);
            Assert.Equal(p.Input.Length, indexed[p.Chunk.Id].Vector[0]); // fake: first element = input length
        }
    }

    [Fact]
    public async Task ExistingEntriesInTheDictionaryAreKept()
    {
        var reused = ChunkFactory.Valid("reused");
        var indexed = new Dictionary<string, IndexedChunk> { ["reused"] = Program.Build(reused, "H", [9f]) };

        await Program.EmbedAsync(new FakeEmbedder(), Pending(2), indexed);

        Assert.Equal(3, indexed.Count);
        Assert.Equal([9f], indexed["reused"].Vector);
    }

    [Theory]
    [InlineData(1, 2)]  // fewer than requested
    [InlineData(3, 2)]  // more than requested
    [InlineData(0, 2)]  // none
    public async Task WrongEmbeddingCount_ThrowsAndNamesBothNumbers(int returned, int requested)
    {
        var embedder = new FakeEmbedder(returnCount: returned);

        var ex = await Assert.ThrowsAsync<EmbeddingResponseException>(() =>
            Program.EmbedAsync(embedder, Pending(requested), new Dictionary<string, IndexedChunk>()));

        Assert.Contains($"Expected {requested} embeddings but received {returned}", ex.Message);
    }

    [Fact]
    public async Task FailureInALaterBatch_StopsFurtherBatches()
    {
        var embedder = new FakeEmbedder(returnCount: 1); // wrong from the first call on
        var indexed = new Dictionary<string, IndexedChunk>();

        await Assert.ThrowsAsync<EmbeddingResponseException>(() =>
            Program.EmbedAsync(embedder, Pending(40), indexed));

        Assert.Single(embedder.Batches);
        Assert.Empty(indexed); // nothing from the failed batch is recorded
    }

    [Fact]
    public async Task UnparseableResponse_BecomesAnEmbeddingResponseException_KeepingTheCause()
    {
        var cause = new System.Text.Json.JsonException("'<' is an invalid start of a value");
        var embedder = new FakeEmbedder(throws: cause);

        var ex = await Assert.ThrowsAsync<EmbeddingResponseException>(() =>
            Program.EmbedAsync(embedder, Pending(1), new Dictionary<string, IndexedChunk>()));

        Assert.Contains("could not be parsed", ex.Message);
        Assert.Same(cause, ex.InnerException);
    }

    [Fact]
    public async Task ExceptionFromTheEmbedder_Propagates()
    {
        var embedder = new FakeEmbedder(throws: new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.EmbedAsync(embedder, Pending(1), new Dictionary<string, IndexedChunk>()));
    }
}

public class DotEnvEdgeCaseTests
{
    private static Dictionary<string, string> Parse(params string[] lines) =>
        DotEnv.Parse(lines).ToDictionary(p => p.Key, p => p.Value);

    // ---------- Parse ----------

    [Fact]
    public void NothingButBlankLinesAndComments_YieldsNothing()
    {
        Assert.Empty(Parse());
        Assert.Empty(Parse("", "   ", "# a", "   # b"));
    }

    [Fact]
    public void KeyNamedExport_IsAnOrdinaryKey()
    {
        Assert.Equal("1", Parse("export=1")["export"]);
    }

    [Fact]
    public void ExportWithoutASpace_IsPartOfTheKey()
    {
        Assert.Equal("v", Parse("exportKEY=v")["exportKEY"]);
    }

    [Fact]
    public void ExportWithExtraSpaces_IsStripped()
    {
        Assert.Equal("v", Parse("export    KEY=v")["KEY"]);
    }

    [Fact]
    public void OnlyTheFirstEqualsSplits()
    {
        var result = Parse("A==x", "B=a=b=c");

        Assert.Equal("=x", result["A"]);
        Assert.Equal("a=b=c", result["B"]);
    }

    [Fact]
    public void KeysAreCaseSensitive_SoDifferentCasesAreNotDuplicates()
    {
        var result = Parse("Key=1", "KEY=2", "key=3");

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void InnerWhitespaceIsKept_OuterWhitespaceIsTrimmed()
    {
        Assert.Equal("a  b c", Parse("K=   a  b c   ")["K"]);
    }

    [Fact]
    public void QuotedValues_KeepOuterWhitespaceInsideTheQuotes()
    {
        var result = Parse("D=\"  padded  \"", "S='  padded  '");

        Assert.Equal("  padded  ", result["D"]);
        Assert.Equal("  padded  ", result["S"]);
    }

    [Fact]
    public void MismatchedQuotes_AreKeptLiterally()
    {
        var result = Parse("A=\"abc'", "B='abc\"");

        Assert.Equal("\"abc'", result["A"]);
        Assert.Equal("'abc\"", result["B"]);
    }

    [Fact]
    public void ExportWithQuotedValue()
    {
        Assert.Equal("a b", Parse("export K=\"a b\"")["K"]);
    }

    [Fact]
    public void WindowsLineEndings_AreTrimmed()
    {
        var result = Parse("A=1\r", "B=\"two\"\r", "C=3 # c\r");

        Assert.Equal("1", result["A"]);
        Assert.Equal("two", result["B"]);
        Assert.Equal("3", result["C"]);
    }

    [Theory]
    [InlineData("1ABC", "1")] // current behaviour: digits may lead
    [InlineData("_", "x")]
    [InlineData("CLÉ", "x")] // current behaviour: any Unicode letter or digit
    public void UnusualButAcceptedKeys(string key, string value)
    {
        Assert.Equal(value, Parse($"{key}={value}")[key]);
    }

    [Theory]
    [InlineData("A.B=1", "A.B")]
    [InlineData("A:B=1", "A:B")]
    [InlineData("INVALID KEY=value", "INVALID KEY")] // embedded whitespace
    [InlineData("A-B=value", "A-B")]                 // hyphen
    [InlineData("KEY@=value", "KEY@")]
    [InlineData("$A=1", "$A")]
    public void InvalidKeys_Throw(string line, string expectedKeyInMessage)
    {
        var ex = Assert.Throws<FormatException>(() => DotEnv.Parse([line]).ToList());

        Assert.Contains("Invalid key", ex.Message);
        Assert.Contains($"'{expectedKeyInMessage}'", ex.Message);
    }

    [Fact]
    public void ErrorsAreRaisedLazily_SoCallersMustMaterializeBeforeApplying()
    {
        // Parse is an iterator: the bad line only throws once enumeration reaches it.
        var enumerator = DotEnv.Parse(["OK=1", "BAD KEY=2"]).GetEnumerator();

        Assert.True(enumerator.MoveNext());
        Assert.Equal(("OK", "1"), enumerator.Current);
        Assert.Throws<FormatException>(() => enumerator.MoveNext());
    }

    // ---------- LoadNearest ----------

    private static string Key() => $"INGEST_TEST_{Guid.NewGuid():N}";

    [Fact]
    public void NearestEnvWins_AndParentIsNotAlsoLoaded()
    {
        var root = TestTempDir.Create();
        var shared = Key();
        var parentOnly = Key();
        try
        {
            File.WriteAllText(Path.Combine(root, ".env"), $"{shared}=parent\n{parentOnly}=p\n");
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            File.WriteAllText(Path.Combine(child, ".env"), $"{shared}=child\n");

            var loaded = DotEnv.LoadNearest(child);

            Assert.Equal(Path.Combine(child, ".env"), loaded);
            Assert.Equal("child", Environment.GetEnvironmentVariable(shared));
            Assert.Null(Environment.GetEnvironmentVariable(parentOnly));
        }
        finally
        {
            Environment.SetEnvironmentVariable(shared, null);
            Environment.SetEnvironmentVariable(parentOnly, null);
            TestTempDir.Cleanup(root);
        }
    }

    [Fact]
    public void DirectoryNamedDotEnv_IsSkipped_AndTheSearchContinuesUpward()
    {
        var root = TestTempDir.Create();
        var key = Key();
        try
        {
            File.WriteAllText(Path.Combine(root, ".env"), $"{key}=found\n");
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            Directory.CreateDirectory(Path.Combine(child, ".env"));

            var loaded = DotEnv.LoadNearest(child);

            Assert.Equal(Path.Combine(root, ".env"), loaded);
            Assert.Equal("found", Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            TestTempDir.Cleanup(root);
        }
    }

    [Fact]
    public void NoEnvFileAnywhere_ReturnsNull()
    {
        var root = TestTempDir.Create();
        try
        {
            // The search walks up to the filesystem root; skip if a real .env exists above the temp folder.
            for (var d = new DirectoryInfo(root); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, ".env"))) return;

            Assert.Null(DotEnv.LoadNearest(root));
        }
        finally { TestTempDir.Cleanup(root); }
    }

    [Fact]
    public void EmptyEnvFile_IsLoadedAndSetsNothing()
    {
        var root = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(root, ".env"), "");

            Assert.Equal(Path.Combine(root, ".env"), DotEnv.LoadNearest(root));
        }
        finally { TestTempDir.Cleanup(root); }
    }

    [Fact]
    public void FileWithBomCrlfAndNoTrailingNewline_IsLoaded()
    {
        var root = TestTempDir.Create();
        var first = Key();
        var last = Key();
        try
        {
            var text = $"# comment\r\n{first}=one\r\n{last}=\"two\"";
            File.WriteAllText(Path.Combine(root, ".env"), text, new System.Text.UTF8Encoding(true));

            DotEnv.LoadNearest(root);

            Assert.Equal("one", Environment.GetEnvironmentVariable(first));
            Assert.Equal("two", Environment.GetEnvironmentVariable(last));
        }
        finally
        {
            Environment.SetEnvironmentVariable(first, null);
            Environment.SetEnvironmentVariable(last, null);
            TestTempDir.Cleanup(root);
        }
    }

    [Fact]
    public void StartDirectoryThatDoesNotExist_DoesNotThrow()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"ingest-missing-{Guid.NewGuid():N}", "sub");

        // The upward search starts from a non-existent path; it must not blow up.
        var result = Record.Exception(() => DotEnv.LoadNearest(missing));

        Assert.Null(result);
    }
}
