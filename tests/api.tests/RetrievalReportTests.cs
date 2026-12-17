using System.Globalization;
using System.Text;
using System.Text.Json;
using ApiTests.Helpers;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;
using Xunit;
using Xunit.Abstractions;

namespace ApiTests;

/// <summary>
/// One extra retrieval probe. <c>Kind</c> is "paraphrase", "vague", "offtopic" (no expectation), "followup" (a short
/// question after <c>Previous</c>) or "topic-switch" (a short NEW question after an unrelated <c>Previous</c>).
/// </summary>
internal sealed record ProbeCase(string Kind, string Question, string[]? Expect = null, string? Previous = null);

/// <summary>
/// Runs only when RETRIEVAL_REPORT=1. A measurement, not a test of quality: it never fails because of a score. It needs
/// `az login` like the evaluation and embeds about 100 short strings in one request.
/// </summary>
internal sealed class RetrievalReportFactAttribute : FactAttribute
{
    public const string EnableVariable = "RETRIEVAL_REPORT";

    public RetrievalReportFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = $"Opt-in: set {EnableVariable}=1 to measure retrieval against real Azure OpenAI (needs `az login`). Not run in CI.";
    }
}

/// <summary>
/// Measures how retrieval behaves, to tune it from numbers instead of guesses (minimum score, TopK, the follow-up rule,
/// chunk granularity). For every question in <c>questions.json</c> and every probe in <c>probes.json</c> it ranks ALL
/// chunks by cosine similarity, exactly as the API does, and writes <c>TestResults/retrieval-report.txt</c> (git-ignored).
/// It changes nothing. See "Retrieval evaluation" in AGENTS.md.
/// </summary>
public class RetrievalReportTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static readonly string[] AllKinds = ["paraphrase", "vague", "offtopic", "followup", "topic-switch"];

    internal static List<ProbeCase> LoadProbes() =>
        JsonSerializer.Deserialize<List<ProbeCase>>(
            File.ReadAllText(RepoPaths.Combine("tests", "api.tests", "RetrievalEval", "probes.json")), Json)!;

    // ---------- Offline: keeps probes.json in step with the committed index (runs in CI) ----------

    [Fact]
    public void Probes_AreWellFormed()
    {
        var probes = LoadProbes();

        Assert.NotEmpty(probes);
        Assert.All(probes, p =>
        {
            Assert.Contains(p.Kind, AllKinds);
            Assert.False(string.IsNullOrWhiteSpace(p.Question));
            if (p.Kind == "offtopic")
                Assert.Null(p.Expect);
            else
                Assert.NotEmpty(p.Expect ?? []);
            if (p.Kind is "followup" or "topic-switch")
                Assert.False(string.IsNullOrWhiteSpace(p.Previous), $"'{p.Question}' needs a previous question");
            else
                Assert.Null(p.Previous);
        });
        // Every kind is represented, so the report is never silently missing a section.
        Assert.Equal(AllKinds.Order(), probes.Select(p => p.Kind).Distinct().Order());
        Assert.Equal(probes.Count, probes.Select(p => (p.Previous, p.Question)).Distinct().Count());
    }

    [Fact]
    public void Probes_OnlyExpectChunksThatExistInTheCommittedIndex()
    {
        var store = new KnowledgeStore(RepoPaths.Combine("data", "index.json"));

        var unknown = LoadProbes()
            .SelectMany(p => (p.Expect ?? []).Select(id => (p.Question, Id: id)))
            .Where(x => store.Find(x.Id) is null)
            .Select(x => $"'{x.Question}' expects unknown chunk '{x.Id}'")
            .ToList();

        Assert.Empty(unknown);
    }

    // ---------- Opt-in: real Azure OpenAI ----------

    private const string NowLabel = "as the API retrieves now";
    private const string PrefixOnlyLabel = "previous rule: prefixed only";
    private const string AloneLabel = "latest question only";

    /// <summary>The row that is what the API really does; the others are for comparison.</summary>
    private static bool IsPrimary(Outcome o) => o.Label is "" or NowLabel;

    private sealed record Found(string Id, int Rank, float Score, string How);

    private sealed record Outcome(
        string Kind, string Label, string Question, string Query,
        IReadOnlyList<(string Id, float Score)> Top, IReadOnlyList<Found> Expected,
        int CutLinks, string? Evicted)
    {
        public float Top1 => Top[0].Score;
        public bool AllHit => Expected.All(e => e.How is "hit" or "pinned");
        public bool AnyMiss => Expected.Any(e => e.How == "MISS");
    }

    [RetrievalReportFact]
    public async Task Report_RanksEveryExpectedChunkAndShowsTheScoresBehindThem()
    {
        var (endpoint, deployment) = RetrievalEvalTests.AzureSettings();
        var store = new KnowledgeStore(RepoPaths.Combine("data", "index.json"));
        Assert.True(
            store.EmbeddingDeployment == deployment,
            $"The index was built with '{store.EmbeddingDeployment}' but this run would embed with '{deployment}'.");
        var embedder = new AzureOpenAIClient(new Uri(endpoint), new DefaultAzureCredential())
            .GetEmbeddingClient(deployment)
            .AsIEmbeddingGenerator();
        var service = new ChatService(store, embedder, null!);

        // What to embed: every evaluation question and probe. A follow-up or topic-switch probe is measured three ways:
        // exactly as the API retrieves it now (the standalone and prefixed searches merged), with the previous rule
        // (prefixed only), and with the latest question alone. A job is a list of queries: one search each, merged by
        // ChatService.SelectHits when there are two, which is what RetrieveAsync does.
        var jobs = new List<(string Kind, string Label, string Question, string[] Queries, string[] Expect)>();
        foreach (var c in LoadCasesForReport())
            jobs.Add(("question", "", c.Question, [c.Question], c.Expect));
        foreach (var p in LoadProbes())
        {
            if (p.Previous is null)
            {
                jobs.Add((p.Kind, "", p.Question, [p.Question], p.Expect ?? []));
                continue;
            }
            var turns = new[] { new ChatTurn("user", p.Previous), new ChatTurn("assistant", "(answer)"), new ChatTurn("user", p.Question) };
            jobs.Add((p.Kind, NowLabel, p.Question, [.. ChatService.BuildQueries(turns)], p.Expect ?? []));
            jobs.Add((p.Kind, PrefixOnlyLabel, p.Question, [ChatService.BuildQuery(turns)], p.Expect ?? []));
            jobs.Add((p.Kind, AloneLabel, p.Question, [p.Question], p.Expect ?? []));
        }

        // One request per batch; identical texts are embedded once.
        var texts = jobs.SelectMany(j => j.Queries).Distinct(StringComparer.Ordinal).ToList();
        var vectorOf = new Dictionary<string, ReadOnlyMemory<float>>(StringComparer.Ordinal);
        foreach (var batch in texts.Chunk(64))
        {
            var embedded = await embedder.GenerateAsync(batch);
            for (var i = 0; i < batch.Length; i++) vectorOf[batch[i]] = embedded[i].Vector;
        }

        var outcomes = new List<Outcome>();
        foreach (var (kind, label, question, queries, expect) in jobs)
        {
            var searches = queries.Select(q => store.Search(vectorOf[q], store.Count)).ToList(); // every chunk, best first
            var ranking = (searches.Count == 1 ? searches[0] : ChatService.SelectHits(searches, store.Count)).ToList();
            var query = string.Join("  ||  ", queries.Select(q => q.ReplaceLineEndings(" / ")));
            var hits = ranking.Take(ChatService.TopK).Select(h => h.Chunk).ToList();

            // The context exactly as RetrieveAsync builds it: the linked chunks, then the contact pin, which can evict
            // the last linked chunk when the 8-chunk cap is reached. "link" below therefore means "really in the context".
            var expanded = service.Expand(hits);
            var pinned = service.PinContact(expanded);
            var context = pinned.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var wantedLinks = hits.Take(ChatService.ExpandFromTop)
                .SelectMany(store.Related).Select(c => c.Id)
                .Where(id => hits.All(h => h.Id != id)).Distinct(StringComparer.Ordinal).Count();
            var cutLinks = Math.Max(0, wantedLinks - (expanded.Count - hits.Count));
            var evicted = expanded.Select(c => c.Id).Except(context, StringComparer.Ordinal).FirstOrDefault();

            var found = expect.Select(id =>
            {
                var rank = ranking.FindIndex(r => r.Chunk.Id == id) + 1;
                var how = rank <= ChatService.TopK ? "hit"
                    : context.Contains(id) ? "link"
                    : id == ChatService.ContactChunkId ? "pinned"
                    : "MISS";
                return new Found(id, rank, ranking[rank - 1].Score, how);
            }).ToList();

            outcomes.Add(new Outcome(kind, label, question, query,
                [.. ranking.Take(ChatService.TopK + 1).Select(r => (r.Chunk.Id, r.Score))], found, cutLinks, evicted));
        }

        var report = BuildReport(outcomes, store.Count);
        var path = Path.Combine(RepoPaths.Root(), "TestResults", "retrieval-report.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, report);
        output.WriteLine(report);
        output.WriteLine($"Report written to {path}");

        Assert.True(outcomes.Count >= jobs.Count, "Every query should have produced an outcome.");
    }

    private static List<EvalCase> LoadCasesForReport() =>
        JsonSerializer.Deserialize<List<EvalCase>>(
            File.ReadAllText(RepoPaths.Combine("tests", "api.tests", "RetrievalEval", "questions.json")), Json)!;

    // ---------- Formatting ----------

    private static string F(float score) => score.ToString("F3", CultureInfo.InvariantCulture);

    private static string BuildReport(List<Outcome> outcomes, int chunkCount)
    {
        var sb = new StringBuilder();
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine(ci, $"RETRIEVAL REPORT: {chunkCount} chunks, TopK={ChatService.TopK}, cosine similarity (1.0 = identical direction).");
        sb.AppendLine("How an expected chunk was reached: hit = in the vector top-K, link = only through a related link of a top hit,");
        sb.AppendLine("pinned = the contact chunk (always added), MISS = not in the context at all.");
        sb.AppendLine();

        // The weather question in questions.json is a deliberate off-topic probe (it expects only the contact chunk).
        static bool IsOffTopicLike(Outcome o) =>
            o.Kind == "offtopic" || (o.Kind == "question" && o.Expected.All(e => e.Id == ChatService.ContactChunkId) && o.Question.Contains("weather", StringComparison.OrdinalIgnoreCase));

        var groups = new (string Title, Func<Outcome, bool> Pick)[]
        {
            ("Evaluation questions (questions.json)", o => o.Kind == "question" && !IsOffTopicLike(o)),
            ("Paraphrased questions", o => o.Kind == "paraphrase"),
            ("Vague questions", o => o.Kind == "vague"),
            ("Short follow-ups after a related question", o => o.Kind == "followup"),
            ("Short NEW questions after an unrelated one (topic switch)", o => o.Kind == "topic-switch"),
            ("Off-topic (nothing in the index should match well)", IsOffTopicLike),
        };

        foreach (var (title, pick) in groups)
        {
            var rows = outcomes.Where(pick).ToList();
            sb.AppendLine(ci, $"=== {title}: {rows.Count} queries ===");
            foreach (var o in rows) WriteOutcome(sb, o);
            WriteSummary(sb, [.. rows.Where(IsPrimary)]); // the comparison rows would count the same probe three times
            sb.AppendLine();
        }

        WriteFollowUpComparison(sb, outcomes);
        WriteThresholdAnalysis(sb, outcomes, IsOffTopicLike);
        WriteHubs(sb, outcomes);
        WriteContextCap(sb, outcomes);
        return sb.ToString();
    }

    /// <summary>
    /// How tight the context is: the cap of <see cref="ChatService.MaxContextChunks"/> chunks can cut linked chunks, and
    /// the contact pin can evict the last one. Both are invisible in the per-query lines; what matters is whether an
    /// EXPECTED chunk ever falls out that way. The totals make two runs easy to compare.
    /// </summary>
    private static void WriteContextCap(StringBuilder sb, List<Outcome> outcomes)
    {
        var ci = CultureInfo.InvariantCulture;
        var primary = outcomes.Where(IsPrimary).ToList();
        var expected = primary.SelectMany(o => o.Expected).ToList();
        sb.AppendLine();
        sb.AppendLine(ci, $"=== Context cap ({ChatService.MaxContextChunks} chunks) and totals over {primary.Count} queries ===");
        sb.AppendLine(ci, $"  queries where linked chunks were cut by the cap: {primary.Count(o => o.CutLinks > 0)}");
        sb.AppendLine(ci, $"  queries where the contact pin evicted a chunk:   {primary.Count(o => o.Evicted is not null)}");
        foreach (var o in primary.Where(o => o.Evicted is not null && o.Expected.Any(e => e.Id == o.Evicted)))
            sb.AppendLine(ci, $"  EXPECTED CHUNK EVICTED: \"{o.Question}\" lost {o.Evicted}");
        sb.AppendLine(ci, $"  expected chunks in all: {expected.Count(e => e.How == "hit")} hit, {expected.Count(e => e.How == "link")} link-only, {expected.Count(e => e.How == "pinned")} pinned, {expected.Count(e => e.How == "MISS")} MISS");
    }

    private static void WriteOutcome(StringBuilder sb, Outcome o)
    {
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine(ci, $"Q: {o.Question}{(o.Label.Length > 0 ? $"   [{o.Label}]" : "")}");
        if (o.Query != o.Question) sb.AppendLine(ci, $"   embedded: {o.Query.ReplaceLineEndings(" / ")}");
        var shown = o.Top.Select((t, i) => $"{(i == ChatService.TopK ? "| cut | " : "")}{t.Id} {F(t.Score)}");
        sb.AppendLine(ci, $"   top {ChatService.TopK + 1}: {string.Join("  ", shown)}");
        foreach (var e in o.Expected)
            sb.AppendLine(ci, $"   expects {e.Id}: rank {e.Rank}, score {F(e.Score)}, {e.How}");
    }

    private static void WriteSummary(StringBuilder sb, List<Outcome> rows)
    {
        if (rows.Count == 0) return;
        var ci = CultureInfo.InvariantCulture;
        var tops = rows.Select(r => r.Top1).Order().ToList();
        var expected = rows.SelectMany(r => r.Expected).ToList();
        sb.AppendLine(ci, $"  top-1 score: min {F(tops[0])}, median {F(tops[tops.Count / 2])}, max {F(tops[^1])}");
        if (expected.Count == 0) return;

        sb.AppendLine(ci, $"  expected chunks: {expected.Count(e => e.How == "hit")} hit, {expected.Count(e => e.How == "link")} link-only, {expected.Count(e => e.How == "pinned")} pinned, {expected.Count(e => e.How == "MISS")} MISS");
        var hits = expected.Where(e => e.How == "hit").ToList();
        if (hits.Count > 0)
            sb.AppendLine(ci, $"  lowest-scoring direct hit: {F(hits.Min(h => h.Score))}; borderline hits (rank {ChatService.TopK - 1} or {ChatService.TopK}): {hits.Count(h => h.Rank >= ChatService.TopK - 1)}");
        foreach (var o in rows.Where(r => r.Expected.Any(e => e.How is "link" or "MISS")))
            foreach (var e in o.Expected.Where(e => e.How is "link" or "MISS"))
                sb.AppendLine(ci, $"  NOT A DIRECT HIT: \"{o.Question}\" -> {e.Id} is rank {e.Rank} ({F(e.Score)}), {e.How}");
    }

    /// <summary>
    /// For each short question that has a previous one: where the expected chunk lands with what the API does now,
    /// with the previous rule (prefixed only) and with the question alone. "Rank" is the position in the context
    /// ordering; up to TopK means a direct hit. The verdict compares the current behavior with the previous rule.
    /// </summary>
    private static void WriteFollowUpComparison(StringBuilder sb, List<Outcome> outcomes)
    {
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine(ci, $"=== Short questions with a previous one: now vs the previous rule (prefixed only) vs alone; direct hit = rank {ChatService.TopK} or better ===");
        foreach (var pair in outcomes.Where(o => o.Label.Length > 0).GroupBy(o => (o.Kind, o.Question)))
        {
            var now = pair.First(o => o.Label == NowLabel);
            var before = pair.First(o => o.Label == PrefixOnlyLabel);
            var alone = pair.First(o => o.Label == AloneLabel);
            foreach (var e in now.Expected)
            {
                var b = before.Expected.First(x => x.Id == e.Id);
                var a = alone.Expected.First(x => x.Id == e.Id);
                var verdict = e.Rank < b.Rank ? "better than before" : e.Rank > b.Rank ? "WORSE THAN BEFORE" : "same as before";
                sb.AppendLine(ci, $"  [{pair.Key.Kind}] \"{pair.Key.Question}\" -> {e.Id}: now rank {e.Rank} ({e.How}), previous rule {b.Rank}, alone {a.Rank} ({verdict})");
            }
        }
        sb.AppendLine();
    }

    /// <summary>Would a minimum similarity score separate answerable questions from off-topic ones?</summary>
    private static void WriteThresholdAnalysis(StringBuilder sb, List<Outcome> outcomes, Func<Outcome, bool> isOffTopic)
    {
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine("=== Would a minimum score help? (top-1 score of on-topic queries vs off-topic queries) ===");
        var onTopic = outcomes.Where(o => o.Kind is "question" or "paraphrase" or "vague" && !isOffTopic(o) && o.Label.Length == 0).ToList();
        var offTopic = outcomes.Where(isOffTopic).ToList();
        if (onTopic.Count == 0 || offTopic.Count == 0) { sb.AppendLine("  (not enough queries)"); return; }

        var lowOn = onTopic.MinBy(o => o.Top1)!;
        var highOff = offTopic.MaxBy(o => o.Top1)!;
        sb.AppendLine(ci, $"  lowest on-topic top-1:   {F(lowOn.Top1)}  \"{lowOn.Question}\"");
        sb.AppendLine(ci, $"  highest off-topic top-1: {F(highOff.Top1)}  \"{highOff.Question}\"");
        if (lowOn.Top1 > highOff.Top1)
            sb.AppendLine(ci, $"  They do NOT overlap: any minimum between {F(highOff.Top1)} and {F(lowOn.Top1)} separates them (gap {F(lowOn.Top1 - highOff.Top1)}).");
        else
            sb.AppendLine(ci, $"  They OVERLAP by {F(highOff.Top1 - lowOn.Top1)}: no single minimum score separates answerable from off-topic questions.");

        var weak = onTopic.Where(o => o.Top1 <= highOff.Top1).OrderBy(o => o.Top1).ToList();
        foreach (var o in weak)
            sb.AppendLine(ci, $"    on-topic query at or below the best off-topic score: \"{o.Question}\" ({F(o.Top1)})");
        sb.AppendLine();
    }

    /// <summary>Chunks that show up in the top-K for many unrelated queries are candidates for splitting or trimming.</summary>
    private static void WriteHubs(StringBuilder sb, List<Outcome> outcomes)
    {
        var ci = CultureInfo.InvariantCulture;
        var primary = outcomes.Where(IsPrimary).ToList();
        sb.AppendLine(ci, $"=== Chunks most often in the top {ChatService.TopK} (over {primary.Count} queries) ===");
        var counts = primary
            .SelectMany(o => o.Top.Take(ChatService.TopK).Select(t => t.Id))
            .GroupBy(id => id)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(10);
        foreach (var g in counts) sb.AppendLine(ci, $"  {g.Count(),3}x  {g.Key}");
    }
}
