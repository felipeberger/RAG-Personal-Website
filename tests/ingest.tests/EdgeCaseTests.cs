using System.Text;
using IngestTests.Factories;
using IngestTests.Helpers;
using Xunit;

namespace IngestTests;

public class ValidateEdgeCaseTests
{
    private static (List<string> Errors, List<string> Warnings) Run(params Chunk[] chunks)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        Program.Validate(chunks.ToList(), errors, warnings);
        return (errors, warnings);
    }

    private static Chunk WithWords(int count, string id = "id-1") =>
        ChunkFactory.Valid(id) with { Text = string.Join(" ", Enumerable.Repeat("word", count)) };

    // ---------- Word-count thresholds: warn below 15 and above 200 ----------

    [Theory]
    [InlineData(1, true)]
    [InlineData(14, true)]
    [InlineData(15, false)]
    [InlineData(16, false)]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public void WordCount_Boundaries(int words, bool expectWarning)
    {
        var (errors, warnings) = Run(WithWords(words));

        Assert.Empty(errors);
        Assert.Equal(expectWarning ? 1 : 0, warnings.Count);
    }

    [Fact]
    public void WordCount_WarningMessagesNameTheCount()
    {
        Assert.Contains("only 14 words; very short chunks retrieve poorly", Run(WithWords(14)).Warnings.Single());
        Assert.Contains("201 words; consider splitting this chunk", Run(WithWords(201)).Warnings.Single());
    }

    [Fact]
    public void WordCount_SplitsOnAnyWhitespace()
    {
        var text = string.Join("\t\n  \r\n", Enumerable.Repeat("word", 15)); // 15 words, odd separators

        var (_, warnings) = Run(ChunkFactory.Valid() with { Text = text });

        Assert.Empty(warnings);
    }

    [Fact]
    public void WordCount_IgnoresLeadingAndTrailingWhitespace()
    {
        var text = "   " + string.Join(" ", Enumerable.Repeat("word", 14)) + "  \n";

        var (_, warnings) = Run(ChunkFactory.Valid() with { Text = text });

        Assert.Single(warnings); // still 14 words
    }

    // ---------- Whitespace-only values ----------

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("\n \r\n")]
    public void WhitespaceOnlyId_IsAnEmptyIdError(string id)
    {
        var (errors, _) = Run(ChunkFactory.Valid(id));

        Assert.Single(errors);
        Assert.Contains("empty id", errors[0]);
    }

    [Fact]
    public void WhitespaceOnlyTitle_IsAnError()
    {
        var (errors, _) = Run(ChunkFactory.Valid() with { Title = "  \t " });

        Assert.Equal(["id-1: empty title"], errors);
    }

    [Fact]
    public void WhitespaceOnlyText_IsAnErrorWithoutAShortTextWarning()
    {
        var (errors, warnings) = Run(ChunkFactory.Valid() with { Text = " \n\t " });

        Assert.Equal(["id-1: empty text"], errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void EmptyIdChunk_IsReportedWithItsTitle_AndSkipsOtherChecks()
    {
        var (errors, warnings) = Run(ChunkFactory.Valid("") with { Title = "Orphan", Text = "" });

        Assert.Single(errors);
        Assert.Contains("(title: 'Orphan')", errors[0]);
        Assert.Contains("test.json", errors[0]);
        Assert.Empty(warnings);
    }

    // ---------- Ids are compared exactly ----------

    [Fact]
    public void IdsDifferingByCaseOrSurroundingWhitespace_AreDistinct()
    {
        var (errors, _) = Run(
            ChunkFactory.Valid("alpha"), ChunkFactory.Valid("Alpha"), ChunkFactory.Valid("alpha "));

        Assert.Empty(errors); // documents current behaviour: ordinal comparison, no trimming
    }

    [Fact]
    public void DuplicateId_MessageNamesBothFiles()
    {
        var (errors, _) = Run(
            ChunkFactory.Valid("dup") with { File = "a.json" },
            ChunkFactory.Valid("dup") with { File = "b.json" });

        Assert.Equal(["Duplicate id 'dup' in b.json (first seen in a.json)"], errors);
    }

    [Fact]
    public void IdUsedThreeTimes_ReportsEachRepeat()
    {
        var (errors, _) = Run(ChunkFactory.Valid("x"), ChunkFactory.Valid("x"), ChunkFactory.Valid("x"));

        Assert.Equal(2, errors.Count);
    }

    // ---------- Related ids ----------

    [Fact]
    public void RelatedToItself_IsNotAWarning()
    {
        var (_, warnings) = Run(ChunkFactory.WithRelated("a", "a"));

        Assert.Empty(warnings);
    }

    [Fact]
    public void DuplicateRelatedEntries_AreNotAWarningWhenTheyExist()
    {
        var (_, warnings) = Run(ChunkFactory.WithRelated("a", "b", "b"), ChunkFactory.Valid("b"));

        Assert.Empty(warnings);
    }

    [Fact]
    public void MissingRelatedId_IsAnErrorOncePerEntry()
    {
        var (errors, warnings) = Run(ChunkFactory.WithRelated("a", "ghost", "ghost"));

        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Contains("a: related id 'ghost' does not exist", e));
        Assert.DoesNotContain(warnings, w => w.Contains("related id"));
    }

    [Fact]
    public void RelatedToAnEmptyIdChunk_IsStillMissing()
    {
        // A chunk with no id is an error and is never added to the set of known ids.
        var (errors, _) = Run(ChunkFactory.WithRelated("a", ""), ChunkFactory.Valid(""));

        Assert.Equal(2, errors.Count); // the empty id, and the related id that points at it
        Assert.Contains(errors, e => e.Contains("a: related id '' does not exist"));
    }

    [Fact]
    public void RelatedIdsAreComparedExactly()
    {
        var (errors, _) = Run(ChunkFactory.WithRelated("a", "B"), ChunkFactory.Valid("b"));

        Assert.Single(errors);
    }

    // ---------- Everything is reported, not just the first problem ----------

    [Fact]
    public void AllProblemsAcrossChunksAreReportedTogether()
    {
        var (errors, warnings) = Run(
            ChunkFactory.Valid("") with { Title = "no id" },
            ChunkFactory.Valid("a") with { Title = "" },
            ChunkFactory.Valid("b") with { Text = "" },
            ChunkFactory.Valid("b"),
            ChunkFactory.WithShortText("c"),
            ChunkFactory.WithRelated("d", "ghost"));

        Assert.Equal(5, errors.Count); // empty id, empty title, empty text, duplicate id, missing related
        Assert.Single(warnings); // short text
    }

    [Fact]
    public void EmptyChunkList_HasNoProblems()
    {
        var (errors, warnings) = Run();

        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Validate_DoesNotClearExistingMessages()
    {
        var errors = new List<string> { "earlier error" };
        var warnings = new List<string> { "earlier warning" };

        Program.Validate([ChunkFactory.Valid("")], errors, warnings);

        Assert.Equal("earlier error", errors[0]);
        Assert.Equal("earlier warning", warnings[0]);
        Assert.Equal(2, errors.Count);
    }
}

public class LoadChunksEdgeCaseTests
{
    private static Options Opts(string dir, string outPath = "ignored") =>
        new(DataDir: dir, OutPath: outPath, Endpoint: null, Deployment: null,
            DryRun: false, Force: false, Help: false, Verbose: false);

    private static (List<Chunk> Chunks, List<string> Errors) Load(string dir, string outPath = "ignored")
    {
        var errors = new List<string>();
        var chunks = Program.LoadChunks(Opts(dir, outPath), errors);
        return (chunks, errors);
    }

    private const string OneChunk = """[{"id": "a", "type": "story", "title": "T", "text": "Body"}]""";

    private static string Chunk(string id) =>
        $$"""[{"id": "{{id}}", "type": "story", "title": "T", "text": "Body"}]""";

    /// <summary>Makes a file unreadable. Returns false when that is not possible here (Windows, or running as root).</summary>
    private static bool TryMakeUnreadable(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            File.ReadAllText(path);
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return false;
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public void EmptyOrNullContent_IsTreatedAsNoChunks(string json)
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "n.json"), json);

            var (chunks, errors) = Load(dir);

            Assert.Empty(chunks);
            Assert.Empty(errors);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void Utf8Bom_IsAccepted()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "bom.json"), OneChunk, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var (chunks, errors) = Load(dir);

            Assert.Empty(errors);
            Assert.Equal("a", Assert.Single(chunks).Id);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Theory]
    [InlineData("""[{"id": "a", "title": "T", "text": "B",}]""")]           // trailing comma in object
    [InlineData("""[{"id": "a", "title": "T", "text": "B"},]""")]           // trailing comma in array
    [InlineData("""[ // note\n {"id": "a", "title": "T", "text": "B"}]""")] // comment
    [InlineData("""[{"id": "a", "title": "T", "text": "B"}""")]             // unterminated
    [InlineData("")]                                                         // empty file
    [InlineData("   \n")]                                                    // whitespace only
    [InlineData("\"just a string\"")]                                        // wrong top-level type
    [InlineData("5")]
    [InlineData("""[{"id": "a", "title": "T", "text": "B", "tags": "not-an-array"}]""")]
    [InlineData("""[{"id": "a", "title": "T", "text": "B", "tags": [1, 2]}]""")]
    [InlineData("""[{"id": "a", "title": "T", "text": "B", "related": {"x": 1}}]""")]
    [InlineData("""[["nested", "array"]]""")]
    [InlineData("{ invalid json }")]                                         // not JSON at all
    [InlineData("""{"id": "1", "title": "Test", "text": "Content"}""")]     // object instead of array
    [InlineData("""[{"id": 123, "title": "Test", "text": "Content"}]""")]   // id is a number
    public void MalformedContent_IsAnErrorNotACrash(string json)
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "bad.json"), json);

            var (chunks, errors) = Load(dir);

            Assert.Empty(chunks);
            Assert.Single(errors);
            Assert.StartsWith("bad.json: invalid JSON", errors[0]);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void OneBadFile_DoesNotStopOtherFilesFromLoading()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a-good.json"), Chunk("good-1"));
            File.WriteAllText(Path.Combine(dir, "b-bad.json"), "{ nope");
            File.WriteAllText(Path.Combine(dir, "c-good.json"), Chunk("good-2"));

            var (chunks, errors) = Load(dir);

            Assert.Equal(["good-1", "good-2"], chunks.Select(c => c.Id));
            Assert.Single(errors);
            Assert.StartsWith("b-bad.json:", errors[0]);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void KeysAreCaseInsensitive_AndUnknownPropertiesAreIgnored()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "k.json"),
                """[{"ID": "a", "Type": "story", "TITLE": "T", "text": "Body", "somethingNew": {"x": 1}}]""");

            var (chunks, errors) = Load(dir);

            Assert.Empty(errors);
            var c = Assert.Single(chunks);
            Assert.Equal(("a", "story", "T", "Body"), (c.Id, c.Type, c.Title, c.Text));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void NullTagsAndRelated_BecomeEmptyArrays()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "k.json"),
                """[{"id": "a", "title": "T", "text": "B", "tags": null, "related": null, "org": null}]""");

            var (chunks, errors) = Load(dir);

            Assert.Empty(errors);
            var c = Assert.Single(chunks);
            Assert.Empty(c.Tags);
            Assert.Empty(c.Related);
            Assert.Null(c.Org);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void OnlyJsonFilesInTheTopLevelFolderAreRead()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "real.json"), Chunk("real"));
            File.WriteAllText(Path.Combine(dir, "notes.txt"), Chunk("txt"));
            File.WriteAllText(Path.Combine(dir, "real.json.bak"), Chunk("bak"));
            File.WriteAllText(Path.Combine(dir, "index.json.tmp"), "not json at all");
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            File.WriteAllText(Path.Combine(dir, "sub", "nested.json"), Chunk("nested"));

            var (chunks, errors) = Load(dir);

            Assert.Empty(errors);
            Assert.Equal(["real"], chunks.Select(c => c.Id));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void FilesAreReadInCaseInsensitiveNameOrder_RegardlessOfCreationOrder()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "c.json"), Chunk("from-c"));
            File.WriteAllText(Path.Combine(dir, "B.json"), Chunk("from-B"));
            File.WriteAllText(Path.Combine(dir, "a.json"), Chunk("from-a"));

            var (chunks, _) = Load(dir);

            Assert.Equal(["from-a", "from-B", "from-c"], chunks.Select(c => c.Id));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void ChunkOrderWithinAFile_IsPreserved()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.json"), """
                [{"id":"z","title":"T","text":"B"},{"id":"a","title":"T","text":"B"},{"id":"m","title":"T","text":"B"}]
                """);

            var (chunks, _) = Load(dir);

            Assert.Equal(["z", "a", "m"], chunks.Select(c => c.Id));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void OutputFileInsideTheDataFolder_IsNotReadAsChunks()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.json"), Chunk("a"));
            var outPath = Path.Combine(dir, "custom-out.json");
            File.WriteAllText(outPath, Chunk("from-the-output-file"));

            var (chunks, errors) = Load(dir, outPath);

            Assert.Empty(errors);
            Assert.Equal(["a"], chunks.Select(c => c.Id));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void OutputPathIsMatchedByFullPath_NotJustByName()
    {
        var dir = TestTempDir.Create();
        var elsewhere = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "same-name.json"), Chunk("a"));

            // Same file name, different folder: the data file must still be read.
            var (chunks, _) = Load(dir, Path.Combine(elsewhere, "same-name.json"));

            Assert.Equal(["a"], chunks.Select(c => c.Id));
        }
        finally
        {
            TestTempDir.Cleanup(dir);
            TestTempDir.Cleanup(elsewhere);
        }
    }

    [Fact]
    public void EmptyFolder_ReturnsNoChunksAndNoErrors()
    {
        var dir = TestTempDir.Create();
        try
        {
            var (chunks, errors) = Load(dir);

            Assert.Empty(chunks);
            Assert.Empty(errors);
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void ExplicitSource_IsKeptAndMissingSourceUsesTheFileName()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "my-file.json"), """
                [{"id":"a","title":"T","text":"B","source":"explicit"},{"id":"b","title":"T","text":"B"}]
                """);

            var (chunks, _) = Load(dir);

            Assert.Equal(["explicit", "my-file"], chunks.Select(c => c.Source));
            Assert.All(chunks, c => Assert.Equal("my-file.json", c.File));
        }
        finally { TestTempDir.Cleanup(dir); }
    }

    [Fact]
    public void UnreadableFile_IsAnErrorNotACrash()
    {
        var dir = TestTempDir.Create();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a-good.json"), Chunk("good"));
            var locked = Path.Combine(dir, "b-locked.json");
            File.WriteAllText(locked, OneChunk);
            if (!TryMakeUnreadable(locked)) return; // cannot simulate here (Windows or root)

            var (chunks, errors) = Load(dir);

            Assert.Equal(["good"], chunks.Select(c => c.Id)); // other files still load
            var error = Assert.Single(errors);
            Assert.StartsWith("b-locked.json: could not be read", error);
        }
        finally { TestTempDir.Cleanup(dir); }
    }
}

public class LoadExistingEdgeCaseTests
{
    private static string WriteTemp(string json)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, json);
        return path;
    }

    private const string Header =
        "\"embeddingDeployment\":\"d\",\"dimensions\":1,\"createdUtc\":\"2024-01-01T00:00:00Z\",";

    private const string Entry =
        """{"id":"a","type":"t","title":"T","text":"B","source":"s","tags":[],"related":[],"file":"f","hash":"H","vector":[1]}""";

    [Theory]
    [InlineData("{" + Header + "\"chunks\":[" + Entry + ", null]}")]         // null entry in the list
    [InlineData("{" + Header + "\"chunks\":[{\"title\":\"no id\",\"vector\":[1]}]}")] // entry without an id
    [InlineData("")]                                                          // empty file
    public void DamagedIndex_WarnsAndReembedsEverything(string content)
    {
        var path = WriteTemp(content);
        var log = new StringWriter();
        try
        {
            Assert.Empty(Program.LoadExisting(path, log));
            Assert.Contains("warning: could not read the existing index", log.ToString());
            Assert.Contains("re-embedding everything", log.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void JsonNull_IsTreatedAsAnEmptyIndexWithoutAWarning()
    {
        var path = WriteTemp("null");
        var log = new StringWriter();
        try
        {
            Assert.Empty(Program.LoadExisting(path, log));
            Assert.Equal("", log.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void KeysAreCaseInsensitive()
    {
        var path = WriteTemp("""
            {"EmbeddingDeployment":"d","Dimensions":1,"CreatedUtc":"2024-01-01T00:00:00Z","Chunks":[
              {"Id":"a","Type":"t","Title":"T","Text":"B","Source":"s","Tags":[],"Related":[],"File":"f","Hash":"H","Vector":[1]}]}
            """);
        try
        {
            var dict = Program.LoadExisting(path, new StringWriter());

            Assert.Equal("H", dict["a"].Hash);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void UnreadableFile_WarnsAndReembedsEverything()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = WriteTemp($$"""{ {{Header}} "chunks":[{{Entry}}] }""");
        var log = new StringWriter();
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            try { File.ReadAllText(path); File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); return; }
            catch (UnauthorizedAccessException) { /* expected: cannot read it */ }

            var dict = Program.LoadExisting(path, log);

            Assert.Empty(dict);
            Assert.Contains("re-embedding everything", log.ToString());
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);
        }
    }
}
