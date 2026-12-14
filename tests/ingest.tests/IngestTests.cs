using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Http;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Moq;
using Xunit;
using IngestTests.Factories;
using IngestTests.Helpers;

namespace IngestTests;

public class OptionsTests
{
    [Fact]
    public void Parse_Defaults_WhenNoArgs()
    {
        var opts = Options.Parse([], _ => null); // no environment variables set

        Assert.Equal("data", opts.DataDir);
        Assert.Equal(Path.Combine("data", "index.json"), opts.OutPath);
        Assert.Null(opts.Endpoint);
        Assert.Null(opts.Deployment);
        Assert.False(opts.DryRun);
        Assert.False(opts.Force);
        Assert.False(opts.Help);
    }

    [Fact]
    public void Parse_CustomDataDir()
    {
        var opts = Options.Parse(["--data", "mydata"]);

        Assert.Equal("mydata", opts.DataDir);
        Assert.Equal(Path.Combine("mydata", "index.json"), opts.OutPath);
    }

    [Fact]
    public void Parse_CustomOutPath()
    {
        var opts = Options.Parse(["--out", "custom.json"]);

        // --out takes the path as-is, doesn't prepend data dir
        Assert.Equal("custom.json", opts.OutPath);
    }

    [Fact]
    public void Parse_EndpointAndDeployment()
    {
        var opts = Options.Parse(["--endpoint", "https://test.openai.azure.com/", "--deployment", "text-embedding-3-small"]);

        Assert.Equal("https://test.openai.azure.com/", opts.Endpoint);
        Assert.Equal("text-embedding-3-small", opts.Deployment);
    }

    [Fact]
    public void Parse_Flags()
    {
        var opts = Options.Parse(["--dry-run", "--force"]);

        Assert.True(opts.DryRun);
        Assert.True(opts.Force);
    }

    [Fact]
    public void Parse_HelpFlags()
    {
        var opts1 = Options.Parse(["--help"]);
        var opts2 = Options.Parse(["-h"]);

        Assert.True(opts1.Help);
        Assert.True(opts2.Help);
    }

    private static readonly Func<string, string?> FakeEnv = name => name switch
    {
        "AZURE_OPENAI_ENDPOINT" => "https://env.openai.azure.com/",
        "AZURE_OPENAI_EMBEDDING_DEPLOYMENT" => "env-deployment",
        _ => null
    };

    [Fact]
    public void Parse_EnvVarsUsedWhenFlagsMissing()
    {
        var opts = Options.Parse([], FakeEnv);

        Assert.Equal("https://env.openai.azure.com/", opts.Endpoint);
        Assert.Equal("env-deployment", opts.Deployment);
    }

    [Fact]
    public void Parse_FlagsOverrideEnvVars()
    {
        var opts = Options.Parse(
            ["--endpoint", "https://flag.openai.azure.com/", "--deployment", "flag-deployment"], FakeEnv);

        Assert.Equal("https://flag.openai.azure.com/", opts.Endpoint);
        Assert.Equal("flag-deployment", opts.Deployment);
    }

    [Fact]
    public void Parse_EnvAndFlagsAreResolvedIndependently()
    {
        var opts = Options.Parse(["--deployment", "flag-deployment"], FakeEnv);

        Assert.Equal("https://env.openai.azure.com/", opts.Endpoint);
        Assert.Equal("flag-deployment", opts.Deployment);
    }

    [Fact]
    public void Parse_VerboseFlags()
    {
        Assert.True(Options.Parse(["--verbose"]).Verbose);
        Assert.True(Options.Parse(["-v"]).Verbose);
        Assert.False(Options.Parse([]).Verbose);
    }

    [Fact]
    public void Parse_EmptyValueIsAccepted_AndLeftForConfigValidation()
    {
        var opts = Options.Parse(["--endpoint", ""], FakeEnv);

        Assert.Equal("", opts.Endpoint); // an explicit empty flag wins over the env var
    }

    [Fact]
    public void Parse_ValueMayContainSpacesAndEquals()
    {
        var opts = Options.Parse(["--data", "my data/dir=1"]);

        Assert.Equal("my data/dir=1", opts.DataDir);
    }

    [Fact]
    public void Parse_SwitchesAndValuesCanBeMixedInAnyOrder()
    {
        var opts = Options.Parse(["--force", "--data", "d", "-v", "--out", "o.json", "--dry-run"]);

        Assert.Equal("d", opts.DataDir);
        Assert.Equal("o.json", opts.OutPath);
        Assert.True(opts.Force);
        Assert.True(opts.DryRun);
        Assert.True(opts.Verbose);
    }

    // ---------- Errors: Parse throws instead of exiting the process ----------

    private static IReadOnlyList<string> ErrorsFor(params string[] args) =>
        Assert.Throws<OptionsException>(() => Options.Parse(args, _ => null)).Errors;

    [Theory]
    [InlineData("--data")]
    [InlineData("--out")]
    [InlineData("--endpoint")]
    [InlineData("--deployment")]
    public void Parse_ValueFlagAtEnd_ReportsMissingValue(string flag)
    {
        var errors = ErrorsFor(flag);

        Assert.Equal([$"Flag '{flag}' requires a value."], errors);
    }

    [Theory]
    [InlineData("--data")]
    [InlineData("--out")]
    [InlineData("--endpoint")]
    [InlineData("--deployment")]
    public void Parse_ValueFlagFollowedByAnotherFlag_DoesNotSwallowIt(string flag)
    {
        // Previously "--data --dry-run" silently used "--dry-run" as the data directory.
        var errors = ErrorsFor(flag, "--dry-run");

        Assert.Equal([$"Flag '{flag}' requires a value."], errors); // --dry-run itself is fine
    }

    [Fact]
    public void Parse_UnknownFlag_Throws()
    {
        var errors = ErrorsFor("--bogus");

        Assert.Single(errors);
        Assert.Contains("Unknown flag: '--bogus'", errors[0]);
    }

    [Theory]
    [InlineData("-")]
    [InlineData("--")]
    [InlineData("---")]
    [InlineData("--da$ta")]
    [InlineData("--data x")]
    public void Parse_MalformedFlag_Throws(string arg)
    {
        var errors = ErrorsFor(arg);

        Assert.Contains(errors, e => e.StartsWith($"Malformed flag: '{arg}'"));
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("--dry-run")]
    [InlineData("-h")]
    public void Parse_DuplicateSwitch_Throws(string flag)
    {
        var errors = ErrorsFor(flag, flag);

        Assert.Single(errors);
        Assert.Contains($"Duplicate flag: '{flag}'", errors[0]);
    }

    [Fact]
    public void Parse_DuplicateValueFlag_Throws()
    {
        var errors = ErrorsFor("--data", "a", "--data", "b");

        Assert.Single(errors);
        Assert.Contains("Duplicate flag: '--data'", errors[0]);
    }

    [Fact]
    public void Parse_StrayPositionalArgument_Throws()
    {
        var errors = ErrorsFor("--force", "oops");

        Assert.Single(errors);
        Assert.Contains("Unexpected argument: 'oops'", errors[0]);
    }

    [Fact]
    public void Parse_ReportsAllProblemsAtOnce()
    {
        var errors = ErrorsFor("--bogus", "--force", "--force", "stray", "--out");

        Assert.Equal(4, errors.Count);
        Assert.Contains(errors, e => e.Contains("Unknown flag: '--bogus'"));
        Assert.Contains(errors, e => e.Contains("Duplicate flag: '--force'"));
        Assert.Contains(errors, e => e.Contains("Unexpected argument: 'stray'"));
        Assert.Contains(errors, e => e.Contains("Flag '--out' requires a value."));
    }

    [Fact]
    public void Parse_ValueAfterAnotherFlagsValue_IsNotMistakenForAFlagValue()
    {
        // "--data a b": "a" belongs to --data, so "b" is a stray argument.
        var errors = ErrorsFor("--data", "a", "b");

        Assert.Single(errors);
        Assert.Contains("Unexpected argument: 'b'", errors[0]);
    }

    [Fact]
    public void Parse_HelpDoesNotHideOtherErrors()
    {
        var errors = ErrorsFor("--help", "--bogus");

        Assert.Contains(errors, e => e.Contains("Unknown flag: '--bogus'"));
    }

    [Fact]
    public void OptionsException_MessageJoinsAllErrors()
    {
        var ex = Assert.Throws<OptionsException>(() => Options.Parse(["--a", "--b"], _ => null));

        Assert.Contains("--a", ex.Message);
        Assert.Contains("--b", ex.Message);
    }
}

public class ComputeHashTests
{
    [Fact]
    public void ComputeHash_SameInputProducesSameHash()
    {
        var hash1 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment", "input text");
        var hash2 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment", "input text");

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void ComputeHash_DifferentEndpointProducesDifferentHash()
    {
        var hash1 = Program.ComputeHash("https://ep1.openai.azure.com/", "deployment", "input text");
        var hash2 = Program.ComputeHash("https://ep2.openai.azure.com/", "deployment", "input text");

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void ComputeHash_DifferentDeploymentProducesDifferentHash()
    {
        var hash1 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment1", "input text");
        var hash2 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment2", "input text");

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void ComputeHash_DifferentInputProducesDifferentHash()
    {
        var hash1 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment", "input text 1");
        var hash2 = Program.ComputeHash("https://ep.openai.azure.com/", "deployment", "input text 2");

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void ComputeHash_ProducesHexString()
    {
        var hash = Program.ComputeHash("https://ep.openai.azure.com/", "deployment", "input text");

        Assert.Matches("^[0-9A-F]+$", hash);
        Assert.Equal(64, hash.Length); // SHA256 = 32 bytes = 64 hex chars
    }
}

public class DescribeAzureFailureTests
{
    private static ClientResultException ClientError(int status, string message = "boom")
    {
        var response = new Mock<PipelineResponse>();
        response.SetupGet(r => r.Status).Returns(status);
        return new ClientResultException(message, response.Object);
    }

    [Theory]
    [InlineData(401, "Cognitive Services OpenAI User")]
    [InlineData(403, "Cognitive Services OpenAI User")]
    [InlineData(404, "deployment name")]
    [InlineData(429, "rate limited")]
    [InlineData(500, "role assignment")]
    public void ClientResultException_WithStatus_MapsToRequestFailed(int status, string hint)
    {
        var lines = Program.DescribeAzureFailure(ClientError(status, "boom"));

        Assert.NotNull(lines);
        Assert.Contains($"Azure OpenAI request failed ({status}): boom", lines![0]);
        Assert.Contains(hint, lines[1]);
    }

    [Fact]
    public void ClientResultException_WithoutResponse_MapsToCouldNotReach()
    {
        var ex = new ClientResultException("HTTP failure", response: null, new HttpRequestException("Connection refused"));

        var lines = Program.DescribeAzureFailure(ex);

        Assert.NotNull(lines);
        Assert.Contains("Could not reach Azure OpenAI: Connection refused", lines![0]);
        Assert.Contains("network connection", lines[1]);
    }

    [Fact]
    public void HttpRequestException_MapsToCouldNotReach()
    {
        var lines = Program.DescribeAzureFailure(new HttpRequestException("no route"));

        Assert.NotNull(lines);
        Assert.Contains("Could not reach Azure OpenAI: no route", lines![0]);
    }

    [Fact]
    public void AuthenticationFailedException_MapsToSignInFailed()
    {
        var lines = Program.DescribeAzureFailure(new AuthenticationFailedException("no token"));

        Assert.NotNull(lines);
        Assert.Contains("Azure sign-in failed: no token", lines![0]);
        Assert.Contains("az login", lines[1]);
    }

    [Fact]
    public void CredentialUnavailableException_IsTreatedAsSignInFailure()
    {
        // Thrown by DefaultAzureCredential when nothing is signed in; derives from AuthenticationFailedException.
        var lines = Program.DescribeAzureFailure(new CredentialUnavailableException("not signed in"));

        Assert.NotNull(lines);
        Assert.Contains("Azure sign-in failed", lines![0]);
    }

    [Fact]
    public void RequestFailedException_MapsToRequestFailed()
    {
        var lines = Program.DescribeAzureFailure(new RequestFailedException(404, "not found"));

        Assert.NotNull(lines);
        Assert.Contains("Azure OpenAI request failed (404)", lines![0]);
    }

    [Fact]
    public void AggregateException_FromRetries_IsUnwrapped()
    {
        // "Retry failed after 4 tries" wraps one ClientResultException per attempt.
        var attempt = new ClientResultException("Connection refused", response: null, new HttpRequestException("Connection refused"));
        var agg = new AggregateException("Retry failed after 4 tries.", attempt, attempt, attempt, attempt);

        var lines = Program.DescribeAzureFailure(agg);

        Assert.NotNull(lines);
        Assert.Contains("Could not reach Azure OpenAI: Connection refused", lines![0]);
    }

    [Fact]
    public void AggregateException_WithOnlyUnrelatedCauses_IsNotHandled()
    {
        var agg = new AggregateException(new InvalidOperationException("bug"));

        Assert.Null(Program.DescribeAzureFailure(agg));
    }

    [Fact]
    public void UnrelatedException_IsNotHandled()
    {
        Assert.Null(Program.DescribeAzureFailure(new InvalidOperationException("bug")));
        Assert.Null(Program.DescribeAzureFailure(new NullReferenceException()));
    }
}

public class EmbedInputTests
{
    [Fact]
    public void EmbedInput_CombinesTitleAndTextWithNewline()
    {
        var chunk = ChunkFactory.Valid() with { Title = "My Story", Text = "This is the content." };

        var result = Program.EmbedInput(chunk);

        Assert.Equal("My Story\nThis is the content.", result);
    }

    [Fact]
    public void EmbedInput_HandlesEmptyTitle()
    {
        var chunk = ChunkFactory.WithEmptyTitle() with { Text = "Content only" };

        var result = Program.EmbedInput(chunk);

        Assert.Equal("\nContent only", result);
    }

    [Fact]
    public void EmbedInput_HandlesEmptyText()
    {
        var chunk = ChunkFactory.WithEmptyText() with { Title = "Title only" };

        var result = Program.EmbedInput(chunk);

        Assert.Equal("Title only\n", result);
    }
}

public class ValidateTests
{
    [Fact]
    public void Validate_EmptyId_AddsError()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithEmptyId() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(errors, e => e.Contains("empty id"));
    }

    [Fact]
    public void Validate_DuplicateIds_AddsError()
    {
        var chunks = new List<Chunk>
        {
            ChunkFactory.Valid("dup"),
            ChunkFactory.Valid("dup")
        };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(errors, e => e.Contains("Duplicate id 'dup'"));
    }

    [Fact]
    public void Validate_EmptyTitle_AddsError()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithEmptyTitle() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(errors, e => e.Contains("empty title"));
    }

    [Fact]
    public void Validate_EmptyText_AddsError()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithEmptyText() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(errors, e => e.Contains("empty text"));
    }

    [Fact]
    public void Validate_ShortText_AddsWarning()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithShortText() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(warnings, w => w.Contains("very short chunks retrieve poorly"));
    }

    [Fact]
    public void Validate_LongText_AddsWarning()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithLongText() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(warnings, w => w.Contains("consider splitting this chunk"));
    }

    [Fact]
    public void Validate_RelatedIdNotExists_AddsWarning()
    {
        var chunks = new List<Chunk> { ChunkFactory.WithRelated("id-1", "missing-id") };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Contains(warnings, w => w.Contains("related id 'missing-id' does not exist"));
    }

    [Fact]
    public void Validate_ValidChunk_NoErrorsOrWarnings()
    {
        var chunks = new List<Chunk> { ChunkFactory.Valid() };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Validate_RelatedIdExists_NoWarning()
    {
        var chunks = new List<Chunk>
        {
            ChunkFactory.WithRelated("id-1", "id-2"),
            ChunkFactory.Valid("id-2")
        };
        var errors = new List<string>();
        var warnings = new List<string>();

        Program.Validate(chunks, errors, warnings);

        Assert.Empty(warnings);
    }
}

public class LoadChunksTests
{
    [Fact]
    public void LoadChunks_ReadsValidJsonFile()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "test.json");

        var json = """
            [
              {
                "id": "chunk-1",
                "type": "story",
                "title": "Test Title",
                "text": "Test text content",
                "org": "Acme",
                "period": "2024",
                "source": "custom-source",
                "tags": ["tag1", "tag2"],
                "related": ["chunk-2"]
              }
            ]
            """;
        File.WriteAllText(file, json);

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Empty(errors);
            Assert.Single(chunks);
            var c = chunks[0];
            Assert.Equal("chunk-1", c.Id);
            Assert.Equal("story", c.Type);
            Assert.Equal("Test Title", c.Title);
            Assert.Equal("Test text content", c.Text);
            Assert.Equal("Acme", c.Org);
            Assert.Equal("2024", c.Period);
            Assert.Equal("custom-source", c.Source);
            Assert.Equal(["tag1", "tag2"], c.Tags);
            Assert.Equal(["chunk-2"], c.Related);
            Assert.Equal("test.json", c.File);
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_UsesFilenameAsSourceWhenMissing()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "my-chunks.json");

        var json = """
            [
              { "id": "chunk-1", "type": "story", "title": "Test", "text": "Content" }
            ]
            """;
        File.WriteAllText(file, json);

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Single(chunks);
            Assert.Equal("my-chunks", chunks[0].Source); // filename without extension
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_InvalidJson_AddsError()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "bad.json");

        File.WriteAllText(file, "{ invalid json }");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Empty(chunks);
            Assert.Contains(errors, e => e.Contains("bad.json: invalid JSON"));
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_ObjectInsteadOfArray_AddsError()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "bad.json");

        // Valid JSON but object instead of array
        File.WriteAllText(file, """{"id": "1", "title": "Test", "text": "Content"}""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Empty(chunks);
            Assert.Contains(errors, e => e.Contains("bad.json: invalid JSON"));
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_NullElementInArray_AddsError()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "bad.json");

        // Array with one valid element and one null element
        File.WriteAllText(file, """[{"id": "1", "title": "T", "text": "T"}, null]""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            // Valid element is processed, null element adds error
            Assert.Single(chunks);
            Assert.Equal("1", chunks[0].Id);
            Assert.Contains(errors, e => e.Contains("bad.json: chunk entry is null"));
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_MissingRequiredFields_DeserializesWithEmptyValues()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "bad.json");

        // Array with object missing required fields (id, title, text)
        // These become empty strings after deserialization
        File.WriteAllText(file, """[{"type": "story"}]""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            // Chunk is created with empty Id/Title/Text - Validate will catch this
            Assert.Single(chunks);
            Assert.Equal("", chunks[0].Id);
            Assert.Equal("", chunks[0].Title);
            Assert.Equal("", chunks[0].Text);
            // No errors from LoadChunks itself (deserialization succeeds)
            Assert.Empty(errors);

            // Now validate - Validate skips title/text checks when id is empty (continue after empty id)
            var validateErrors = new List<string>();
            var warnings = new List<string>();
            Program.Validate(chunks, validateErrors, warnings);

            // Only empty id error is produced (Validate uses continue after empty id)
            Assert.Contains(validateErrors, e => e.Contains("chunk with an empty id"));
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_WrongFieldTypes_AddsError()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "bad.json");

        // Valid JSON but id is a number instead of string
        File.WriteAllText(file, """[{"id": 123, "title": "Test", "text": "Content"}]""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Empty(chunks);
            Assert.Contains(errors, e => e.Contains("bad.json: invalid JSON"));
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_EmptyArray_ReturnsEmptyList()
    {
        var tempDir = TestTempDir.Create();
        var file = Path.Combine(tempDir, "empty.json");

        File.WriteAllText(file, "[]");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Empty(chunks);
            Assert.Empty(errors);
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_MultipleFiles_CombinesChunks()
    {
        var tempDir = TestTempDir.Create();

        File.WriteAllText(Path.Combine(tempDir, "a.json"), """[{"id": "a1", "type": "story", "title": "A", "text": "Text A"}]""");
        File.WriteAllText(Path.Combine(tempDir, "b.json"), """[{"id": "b1", "type": "project", "title": "B", "text": "Text B"}]""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "ignored", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Equal(2, chunks.Count);
            Assert.Contains(chunks, c => c.Id == "a1" && c.Type == "story");
            Assert.Contains(chunks, c => c.Id == "b1" && c.Type == "project");
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }

    [Fact]
    public void LoadChunks_ExcludesIndexJsonFile()
    {
        var tempDir = TestTempDir.Create();

        File.WriteAllText(Path.Combine(tempDir, "data.json"), """[{"id": "d1", "type": "story", "title": "D", "text": "Text"}]""");
        File.WriteAllText(Path.Combine(tempDir, "index.json"), """{"embeddingDeployment": "test", "dimensions": 1536, "createdUtc": "2024-01-01T00:00:00Z", "chunks": []}""");

        try
        {
            var opts = new Options(DataDir: tempDir, OutPath: "index.json", Endpoint: null, Deployment: null, DryRun: false, Force: false, Help: false, Verbose: false);
            var errors = new List<string>();
            var chunks = Program.LoadChunks(opts, errors);

            Assert.Single(chunks);
            Assert.Equal("d1", chunks[0].Id);
        }
        finally
        {
            TestTempDir.Cleanup(tempDir);
        }
    }
}

public class LoadExistingTests
{
    [Fact]
    public void LoadExisting_NonExistentFile_ReturnsEmptyDictionary()
    {
        var dict = Program.LoadExisting("/nonexistent/path/index.json");

        Assert.NotNull(dict);
        Assert.Empty(dict);
    }

    [Fact]
    public void LoadExisting_ValidIndexFile_ReturnsChunks()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var json = """
                {
                  "embeddingDeployment": "text-embedding-3-small",
                  "dimensions": 1536,
                  "createdUtc": "2024-01-01T00:00:00Z",
                  "chunks": [
                    {
                      "id": "existing-1",
                      "type": "story",
                      "title": "Existing",
                      "text": "Content",
                      "org": null,
                      "period": null,
                      "source": "test",
                      "tags": [],
                      "related": [],
                      "file": "test.json",
                      "hash": "ABC123",
                      "vector": [0.1, 0.2, 0.3]
                    }
                  ]
                }
                """;
            File.WriteAllText(tempFile, json);

            var dict = Program.LoadExisting(tempFile);

            Assert.Single(dict);
            Assert.Contains("existing-1", dict.Keys);
            Assert.Equal("ABC123", dict["existing-1"].Hash);
            Assert.Equal(3, dict["existing-1"].Vector.Length);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadExisting_CorruptedJson_ReturnsEmptyDictionaryAndWarns()
    {
        var tempFile = Path.GetTempFileName();
        var log = new StringWriter(); // injected, so no global Console state is touched

        try
        {
            File.WriteAllText(tempFile, "{ invalid json }");

            var dict = Program.LoadExisting(tempFile, log);

            var output = log.ToString();

            Assert.NotNull(dict);
            Assert.Empty(dict);
            Assert.Contains("warning: could not read the existing index", output);
            Assert.Contains("re-embedding everything", output);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadExisting_DuplicateIds_ReturnsEmptyDictionaryAndWarns()
    {
        var tempFile = Path.GetTempFileName();
        var log = new StringWriter();
        try
        {
            File.WriteAllText(tempFile, """
                {"embeddingDeployment":"d","dimensions":1,"createdUtc":"2024-01-01T00:00:00Z","chunks":[
                  {"id":"x","type":"t","title":"a","text":"b","source":"s","tags":[],"related":[],"file":"f","hash":"h","vector":[1]},
                  {"id":"x","type":"t","title":"a","text":"b","source":"s","tags":[],"related":[],"file":"f","hash":"h","vector":[1]}
                ]}
                """);

            var dict = Program.LoadExisting(tempFile, log);

            Assert.Empty(dict);
            Assert.Contains("re-embedding everything", log.ToString());
        }
        finally { File.Delete(tempFile); }
    }

    [Fact]
    public void LoadExisting_NullChunksList_ReturnsEmptyDictionary()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """{"embeddingDeployment":"d","dimensions":1,"createdUtc":"2024-01-01T00:00:00Z","chunks":null}""");

            Assert.Empty(Program.LoadExisting(tempFile, new StringWriter()));
        }
        finally { File.Delete(tempFile); }
    }

    [Fact]
    public void LoadExisting_ValidIndex_DoesNotWarn()
    {
        var tempFile = Path.GetTempFileName();
        var log = new StringWriter();
        try
        {
            File.WriteAllText(tempFile, """{"embeddingDeployment":"d","dimensions":1,"createdUtc":"2024-01-01T00:00:00Z","chunks":[]}""");

            Program.LoadExisting(tempFile, log);

            Assert.Equal("", log.ToString());
        }
        finally { File.Delete(tempFile); }
    }
}
