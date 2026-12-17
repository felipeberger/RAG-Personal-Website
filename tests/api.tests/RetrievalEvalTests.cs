using System.Text.Json;
using ApiTests.Helpers;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;
using Xunit;

namespace ApiTests;

/// <summary>One evaluation question and the chunk ids that must be in the retrieved context for it.</summary>
internal sealed record EvalCase(string Question, string[] Expect, string? Note = null);

/// <summary>
/// Runs only when RETRIEVAL_EVAL=1 (otherwise it is reported as skipped, never as passed). It embeds each question
/// with the REAL Azure OpenAI deployment, so it needs `az login` and costs a few embeddings per run. It is not part of
/// CI. See "Retrieval evaluation" in AGENTS.md.
/// </summary>
internal sealed class RetrievalEvalFactAttribute : FactAttribute
{
    public const string EnableVariable = "RETRIEVAL_EVAL";

    public RetrievalEvalFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = $"Opt-in: set {EnableVariable}=1 to run against real Azure OpenAI (needs `az login`). Not run in CI.";
    }
}

public class RetrievalEvalTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static List<EvalCase> LoadCases() =>
        JsonSerializer.Deserialize<List<EvalCase>>(
            File.ReadAllText(RepoPaths.Combine("tests", "api.tests", "RetrievalEval", "questions.json")), Json)!;

    // ---------- Offline: keeps the question set in step with the committed index (runs in CI) ----------

    [Fact]
    public void QuestionSet_IsWellFormed()
    {
        var cases = LoadCases();

        Assert.True(cases.Count >= 25, "Keep at least 25 questions so one bad chunk edit shows up.");
        Assert.All(cases, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Question));
            Assert.NotEmpty(c.Expect);
        });
        Assert.Equal(cases.Count, cases.Select(c => c.Question).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void QuestionSet_OnlyExpectsChunksThatExistInTheCommittedIndex()
    {
        var store = new KnowledgeStore(RepoPaths.Combine("data", "index.json"));

        var unknown = LoadCases()
            .SelectMany(c => c.Expect.Select(id => (c.Question, Id: id)))
            .Where(x => store.Find(x.Id) is null)
            .Select(x => $"'{x.Question}' expects unknown chunk '{x.Id}'")
            .ToList();

        Assert.Empty(unknown);
    }

    // ---------- Opt-in: real Azure OpenAI ----------

    [RetrievalEvalFact]
    public async Task EveryQuestion_RetrievesTheChunksItExpects()
    {
        var (endpoint, deployment) = AzureSettings();
        var store = new KnowledgeStore(RepoPaths.Combine("data", "index.json"));
        Assert.True(
            store.EmbeddingDeployment == deployment,
            $"The index was built with '{store.EmbeddingDeployment}' but this run would embed with '{deployment}'.");

        var embedder = new AzureOpenAIClient(new Uri(endpoint), new DefaultAzureCredential())
            .GetEmbeddingClient(deployment)
            .AsIEmbeddingGenerator();
        var service = new ChatService(store, embedder, null!);

        var misses = new List<string>();
        foreach (var c in LoadCases())
        {
            var context = await service.RetrieveAsync([new ChatTurn("user", c.Question)], CancellationToken.None);
            var ids = context.Select(x => x.Id).ToList();
            var missing = c.Expect.Where(e => !ids.Contains(e)).ToList();
            if (missing.Count > 0)
                misses.Add($"\"{c.Question}\"\n    missing: {string.Join(", ", missing)}\n    got:     {string.Join(", ", ids)}");
        }

        Assert.True(misses.Count == 0, $"{misses.Count} question(s) did not retrieve what they expect:\n" + string.Join("\n", misses));
    }

    /// <summary>
    /// The endpoint and deployment come from the environment, or from the nearest .env file. The file is only
    /// read, never applied to the process, so this test changes no global state.
    /// </summary>
    internal static (string Endpoint, string Deployment) AzureSettings()
    {
        var envFile = Path.Combine(RepoPaths.Root(), ".env");
        var fromFile = File.Exists(envFile)
            ? DotEnv.Parse(File.ReadLines(envFile)).ToDictionary(x => x.Key, x => x.Value)
            : [];

        string? Setting(string key) =>
            Environment.GetEnvironmentVariable(key) is { Length: > 0 } real ? real : fromFile.GetValueOrDefault(key);

        var endpoint = Setting("AZURE_OPENAI_ENDPOINT");
        var deployment = Setting("AZURE_OPENAI_EMBEDDING_DEPLOYMENT");
        Assert.True(
            !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(deployment),
            "Set AZURE_OPENAI_ENDPOINT and AZURE_OPENAI_EMBEDDING_DEPLOYMENT (environment or .env).");
        return (endpoint!, deployment!);
    }
}
