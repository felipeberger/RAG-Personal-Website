// Ingest: reads every chunk file (*.json) in a data folder, validates it, embeds
// "title + text" with an Azure OpenAI embedding deployment, and writes one index.json
// that the API loads at startup.
//
// Re-runs are incremental: a chunk is only re-embedded when its title/text (or the
// embedding deployment) changed. Tags, related ids, org and period are not embedded,
// so editing them is free.

using System.ClientModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;

internal static class Program
{
    private const int BatchSize = 16;

    // Input files use lowercase keys; match case-insensitively.
    private static readonly JsonSerializerOptions JsonIn = new() { PropertyNameCaseInsensitive = true };

    // The index is written with camelCase keys and no indentation (vectors are large).
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static async Task<int> Main(string[] args)
    {
        string? envFile;
        try
        {
            envFile = DotEnv.LoadNearest();
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }

        Options opts;
        try
        {
            opts = Options.Parse(args);
        }
        catch (OptionsException ex)
        {
            foreach (var e in ex.Errors) Console.Error.WriteLine($"error: {e}");
            return 1;
        }

        if (envFile is not null && opts.Verbose)
        {
            Console.WriteLine($"Loaded environment from {envFile}");
        }

        return await RunAsync(opts, CreateAzureEmbedder, Console.Out, Console.Error);
    }

    /// <summary>Creates the real embedding generator (DefaultAzureCredential; never an API key).</summary>
    private static IEmbeddingGenerator<string, Embedding<float>> CreateAzureEmbedder(Uri endpoint, string deployment)
    {
        var client = new AzureOpenAIClient(endpoint, new DefaultAzureCredential());
        return client.GetEmbeddingClient(deployment).AsIEmbeddingGenerator();
    }

    /// <summary>
    /// The whole pipeline: validate, plan, embed, check, write. Returns the process exit code
    /// (0 success, 1 validation or config error, 2 Azure failure). The embedder factory and the
    /// output writers are injected so tests can run it without Azure or global Console state.
    /// </summary>
    internal static async Task<int> RunAsync(
        Options opts,
        Func<Uri, string, IEmbeddingGenerator<string, Embedding<float>>> createEmbedder,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (opts.Help)
        {
            stdout.WriteLine(Options.HelpText);
            return 0;
        }

        if (!Directory.Exists(opts.DataDir))
        {
            stderr.WriteLine($"Data directory not found: {opts.DataDir}");
            return 1;
        }

        // 1. Load and validate (no network needed).
        var errors = new List<string>();
        var warnings = new List<string>();
        var chunks = LoadChunks(opts, errors);
        Validate(chunks, errors, warnings);

        foreach (var w in warnings) stdout.WriteLine($"warning: {w}");
        if (errors.Count > 0)
        {
            foreach (var e in errors) stderr.WriteLine($"error: {e}");
            return 1;
        }
        if (chunks.Count == 0)
        {
            stderr.WriteLine("No chunks found.");
            return 1;
        }

        stdout.WriteLine($"Loaded {chunks.Count} chunks from {chunks.Select(c => c.File).Distinct().Count()} files:");
        foreach (var g in chunks.GroupBy(c => c.Source))
            stdout.WriteLine($"  {g.Key}: {g.Count()}");

        if (opts.Check) return RunCheck(chunks, opts, stdout, stderr);

        if (opts.DryRun)
        {
            stdout.WriteLine("Dry run: validation passed, nothing embedded.");
            return 0;
        }

        // 2. Configuration.
        if (!Uri.TryCreate(opts.Endpoint, UriKind.Absolute, out var endpoint) ||
            string.IsNullOrWhiteSpace(opts.Deployment))
        {
            stderr.WriteLine(
                "Set AZURE_OPENAI_ENDPOINT and AZURE_OPENAI_EMBEDDING_DEPLOYMENT " +
                "(or pass --endpoint and --deployment).");
            return 1;
        }
        var deployment = opts.Deployment!;

        // 3. Work out what actually needs embedding.
        var existing = opts.Force ? new Dictionary<string, IndexedChunk>() : LoadExisting(opts.OutPath, stdout);
        var (indexed, pending) = Plan(chunks, existing, opts.Endpoint!, deployment);

        stdout.WriteLine($"{indexed.Count} unchanged (reused), {pending.Count} to embed.");
        if (opts.Verbose) WriteVerbosePlan(chunks, indexed, pending, stdout);

        // 4. Embed in batches.
        try
        {
            if (pending.Count > 0)
            {
                var embedder = createEmbedder(endpoint, deployment);
                await EmbedAsync(embedder, pending, indexed,
                    (done, total) => stdout.WriteLine($"  embedded {done}/{total}"));
            }
        }
        catch (Exception ex) when (DescribeAzureFailure(ex) is { } lines)
        {
            foreach (var line in lines) stderr.WriteLine(line);
            return 2;
        }
        catch (EmbeddingResponseException ex)
        {
            stderr.WriteLine($"Azure OpenAI returned an unexpected response: {ex.Message}");
            return 2;
        }

        // 5. Assemble in source order and sanity-check dimensions.
        var final = chunks.Select(c => indexed[c.Id]).ToList();
        var (dimensions, dimensionError) = CheckDimensions(final);
        if (dimensionError is not null)
        {
            stderr.WriteLine(dimensionError);
            return 1;
        }

        // With --force the existing index is not used for reuse, but it is still what gets replaced,
        // so read it (quietly) to report what disappears.
        var previous = opts.Force ? LoadExisting(opts.OutPath, TextWriter.Null) : existing;
        var removed = previous.Keys.Except(chunks.Select(c => c.Id)).Count();

        // 6. Write atomically, unless the file on disk already says exactly this.
        if (!opts.Force && pending.Count == 0 && removed == 0 &&
            IsUnchanged(ReadIndexFile(opts.OutPath).Index, deployment, dimensions, final))
        {
            stdout.WriteLine("Index already up to date; nothing written.");
            return 0;
        }

        var index = new IndexFile(deployment, dimensions, DateTime.UtcNow, final);
        var fullOut = WriteIndex(index, opts.OutPath);

        var sizeKb = new FileInfo(fullOut).Length / 1024.0;
        stdout.WriteLine(
            $"Wrote {final.Count} chunks ({dimensions} dimensions, {sizeKb:F0} KB) to {fullOut}");
        if (removed > 0) stdout.WriteLine($"Removed {removed} chunk(s) no longer present in the source files.");
        return 0;
    }

    // ---------- Pipeline steps ----------

    /// <summary>
    /// --verbose: one line per chunk in source order saying whether its vector is reused or will be
    /// embedded, with the first 8 characters of its hash. Internal for white-box testing.
    /// </summary>
    internal static void WriteVerbosePlan(
        IReadOnlyList<Chunk> chunks,
        IReadOnlyDictionary<string, IndexedChunk> reused,
        IReadOnlyList<PendingChunk> pending,
        TextWriter stdout)
    {
        var pendingHashes = pending.ToDictionary(p => p.Chunk.Id, p => p.Hash);
        foreach (var c in chunks)
        {
            var (action, hash) = reused.TryGetValue(c.Id, out var r) ? ("reuse", r.Hash) : ("embed", pendingHashes[c.Id]);
            stdout.WriteLine($"  {action} {c.Id} ({hash[..Math.Min(8, hash.Length)]})");
        }
    }

    /// <summary>
    /// True when <paramref name="existing"/> already holds exactly what a run would write: the same
    /// deployment, dimensions and chunks (every field, vectors included) in the same order.
    /// A missing or damaged index is never "unchanged". The creation time is deliberately ignored.
    /// Internal for white-box testing.
    /// </summary>
    internal static bool IsUnchanged(
        IndexFile? existing, string deployment, int dimensions, IReadOnlyList<IndexedChunk> final)
    {
        if (existing?.Chunks is null) return false;
        if (!string.Equals(existing.EmbeddingDeployment, deployment, StringComparison.Ordinal)) return false;
        if (existing.Dimensions != dimensions || existing.Chunks.Count != final.Count) return false;

        for (var i = 0; i < final.Count; i++)
        {
            var old = existing.Chunks[i];
            var now = final[i];
            if (old is null ||
                old.Id != now.Id || old.Type != now.Type || old.Title != now.Title || old.Text != now.Text ||
                old.Org != now.Org || old.Period != now.Period || old.Source != now.Source ||
                old.File != now.File || old.Hash != now.Hash ||
                !(old.Tags ?? []).SequenceEqual(now.Tags) || !(old.Related ?? []).SequenceEqual(now.Related) ||
                old.Vector is null || !old.Vector.AsSpan().SequenceEqual(now.Vector))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Splits chunks into those whose stored vector can be reused (same hash, non-empty vector;
    /// metadata is refreshed from the source) and those that must be embedded.
    /// Internal for white-box testing — pure logic.
    /// </summary>
    internal static (Dictionary<string, IndexedChunk> Reused, List<PendingChunk> Pending) Plan(
        IReadOnlyList<Chunk> chunks,
        IReadOnlyDictionary<string, IndexedChunk> existing,
        string endpoint,
        string deployment)
    {
        var reused = new Dictionary<string, IndexedChunk>();
        var pending = new List<PendingChunk>();

        foreach (var c in chunks)
        {
            var input = EmbedInput(c);
            var hash = ComputeHash(endpoint, deployment, input);

            if (existing.TryGetValue(c.Id, out var old) && old.Hash == hash && old.Vector is { Length: > 0 })
                reused[c.Id] = Build(c, hash, old.Vector); // reuse vector, refresh metadata
            else
                pending.Add(new PendingChunk(c, input, hash));
        }

        return (reused, pending);
    }

    /// <summary>
    /// Embeds the pending chunks in batches of <see cref="BatchSize"/> and adds them to
    /// <paramref name="indexed"/>. Throws <see cref="EmbeddingResponseException"/> if the service
    /// returns a different number of embeddings than inputs. Internal for white-box testing.
    /// </summary>
    internal static async Task EmbedAsync(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IReadOnlyList<PendingChunk> pending,
        Dictionary<string, IndexedChunk> indexed,
        Action<int, int>? progress = null)
    {
        for (var i = 0; i < pending.Count; i += BatchSize)
        {
            var batch = pending.Skip(i).Take(BatchSize).ToList();
            var inputs = batch.Select(b => b.Input).ToList();

            GeneratedEmbeddings<Embedding<float>> embeddings;
            try
            {
                embeddings = await embedder.GenerateAsync(inputs);
            }
            catch (JsonException ex)
            {
                // A 200 answer that is not the embeddings API (a captive portal, a proxy error page, an empty body).
                throw new EmbeddingResponseException($"the response could not be parsed ({ex.Message})", ex);
            }

            if (embeddings.Count != batch.Count)
                throw new EmbeddingResponseException(
                    $"Expected {batch.Count} embeddings but received {embeddings.Count}.");

            for (var j = 0; j < batch.Count; j++)
            {
                var (chunk, _, hash) = batch[j];
                indexed[chunk.Id] = Build(chunk, hash, embeddings[j].Vector.ToArray());
            }

            progress?.Invoke(Math.Min(i + BatchSize, pending.Count), pending.Count);
        }
    }

    /// <summary>
    /// All vectors must have the same dimension. Returns the dimension, or an error message
    /// suggesting --force when they differ. Internal for white-box testing.
    /// </summary>
    internal static (int Dimensions, string? Error) CheckDimensions(IReadOnlyList<IndexedChunk> chunks)
    {
        var dimensions = chunks.Select(c => c.Vector.Length).Distinct().ToList();
        if (dimensions.Count == 1) return (dimensions[0], null);

        return (0,
            $"Vectors have inconsistent sizes ({string.Join(", ", dimensions)}). " +
            "Re-run with --force to re-embed everything.");
    }

    /// <summary>
    /// Writes the index to <c>&lt;out&gt;.tmp</c> and moves it over the real file, so a failed run
    /// never leaves a truncated index.json. Returns the full output path. Internal for white-box testing.
    /// </summary>
    internal static string WriteIndex(IndexFile index, string outPath)
    {
        var fullOut = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        var tmp = fullOut + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(index, JsonOut));
            File.Move(tmp, fullOut, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp); // only present if the write or move failed
        }
        return fullOut;
    }

    // ---------- Loading and validation ----------

    /// <summary>
    /// Loads and deserializes all chunk JSON files from the data directory.
    /// Internal for white-box testing — pure logic with no side effects.
    /// </summary>
    internal static List<Chunk> LoadChunks(Options opts, List<string> errors)
    {
        var chunks = new List<Chunk>();
        var outFull = Path.GetFullPath(opts.OutPath);

        var files = Directory.GetFiles(opts.DataDir, "*.json")
            .Where(f => !string.Equals(Path.GetFullPath(f), outFull, StringComparison.OrdinalIgnoreCase))
            .Where(f => !string.Equals(Path.GetFileName(f), "index.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                var items = JsonSerializer.Deserialize<List<RawChunk>>(File.ReadAllText(file), JsonIn)
                            ?? new List<RawChunk>();

                foreach (var r in items)
                {
                    if (r is null)
                    {
                        errors.Add($"{name}: chunk entry is null");
                        continue;
                    }
                    chunks.Add(new Chunk(
                        Id: r.Id ?? "",
                        Type: r.Type ?? "",
                        Title: r.Title ?? "",
                        Text: r.Text ?? "",
                        Org: r.Org,
                        Period: r.Period,
                        Source: r.Source ?? Path.GetFileNameWithoutExtension(file),
                        Tags: r.Tags ?? Array.Empty<string>(),
                        Related: r.Related ?? Array.Empty<string>(),
                        File: name));
                }
            }
            catch (JsonException ex)
            {
                errors.Add($"{name}: invalid JSON ({ex.Message})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: could not be read ({ex.Message})");
            }
        }

        return chunks;
    }

    /// <summary>
    /// Validates chunks for duplicate IDs, empty titles/text, and related ID existence.
    /// Internal for white-box testing — pure logic with no side effects.
    /// </summary>
    internal static void Validate(List<Chunk> chunks, List<string> errors, List<string> warnings)
    {
        var seen = new Dictionary<string, string>();

        foreach (var c in chunks)
        {
            if (string.IsNullOrWhiteSpace(c.Id))
            {
                errors.Add($"{c.File}: chunk with an empty id (title: '{c.Title}')");
                continue;
            }

            if (!seen.TryAdd(c.Id, c.File))
                errors.Add($"Duplicate id '{c.Id}' in {c.File} (first seen in {seen[c.Id]})");
            if (string.IsNullOrWhiteSpace(c.Title)) errors.Add($"{c.Id}: empty title");
            if (string.IsNullOrWhiteSpace(c.Text)) errors.Add($"{c.Id}: empty text");

            var words = c.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words > 0 && words < 15)
                warnings.Add($"{c.Id}: only {words} words; very short chunks retrieve poorly");
            if (words > 200)
                warnings.Add($"{c.Id}: {words} words; consider splitting this chunk");
        }

        var ids = seen.Keys.ToHashSet();
        foreach (var c in chunks)
            foreach (var r in c.Related)
                if (!ids.Contains(r))
                    errors.Add($"{c.Id}: related id '{r}' does not exist");
    }

    /// <summary>
    /// Loads existing index.json for incremental re-embed comparison.
    /// Internal for white-box testing — pure logic with no side effects.
    /// </summary>
    internal static Dictionary<string, IndexedChunk> LoadExisting(string path, TextWriter? log = null)
    {
        if (!File.Exists(path)) return new Dictionary<string, IndexedChunk>();

        try
        {
            var index = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(path), JsonIn);
            if (index?.Chunks is null) return new Dictionary<string, IndexedChunk>();

            // A null entry means the file is damaged; treat it like any other unreadable index.
            if (index.Chunks.Any(c => c is null)) throw new JsonException("the chunk list contains a null entry");

            return index.Chunks.ToDictionary(c => c.Id);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            (log ?? Console.Out).WriteLine($"warning: could not read the existing index ({ex.Message}); re-embedding everything.");
            return new Dictionary<string, IndexedChunk>();
        }
    }

    // ---------- Stale-index check (--check) ----------

    private const int MaxCheckProblemsShown = 20;

    /// <summary>
    /// Offline check that the committed index still matches the source chunks. Exit code 0 when
    /// up to date, 1 when stale, missing or unreadable. Never touches Azure.
    /// </summary>
    private static int RunCheck(IReadOnlyList<Chunk> chunks, Options opts, TextWriter stdout, TextWriter stderr)
    {
        var (index, readError) = ReadIndexFile(opts.OutPath);
        if (index is null)
        {
            stderr.WriteLine($"error: {readError}");
            stderr.WriteLine(StaleHint);
            return 1;
        }

        var problems = CheckIndex(chunks, index, opts.Deployment, opts.Endpoint);
        if (problems.Count > 0)
        {
            stderr.WriteLine($"error: {opts.OutPath} is out of date ({problems.Count} problem(s)):");
            foreach (var problem in problems.Take(MaxCheckProblemsShown)) stderr.WriteLine($"  {problem}");
            if (problems.Count > MaxCheckProblemsShown)
                stderr.WriteLine($"  ... and {problems.Count - MaxCheckProblemsShown} more");
            stderr.WriteLine(StaleHint);
            return 1;
        }

        stdout.WriteLine(
            $"Index is up to date: {index.Chunks.Count} chunks, {index.Dimensions} dimensions, " +
            $"deployment '{index.EmbeddingDeployment}'.");
        return 0;
    }

    private const string StaleHint =
        "Regenerate it with `dotnet run --project tools/ingest` (needs Azure access) and commit data/index.json.";

    /// <summary>
    /// Compares the index with the source chunks and returns one message per problem (empty when
    /// the index is current). A chunk is stale when any stored field differs from its source, which
    /// covers every field the API serves (title, text, type, org, period, source, tags, related, file).
    /// Also reports entries that no longer exist in the sources and unusable vectors.
    /// When <paramref name="expectedDeployment"/> is given, the index must have been built with it.
    /// When both it and <paramref name="endpoint"/> are given, each stored hash must also be the one
    /// this endpoint and deployment would produce, so a changed endpoint is reported as stale (without
    /// them, as in CI, the hash is not checked).
    /// Internal for white-box testing — pure logic.
    /// </summary>
    internal static List<string> CheckIndex(
        IReadOnlyList<Chunk> chunks, IndexFile index, string? expectedDeployment = null, string? endpoint = null)
    {
        var problems = new List<string>();
        var checkHash = !string.IsNullOrWhiteSpace(expectedDeployment) && !string.IsNullOrWhiteSpace(endpoint);

        if (!string.IsNullOrWhiteSpace(expectedDeployment) &&
            !string.Equals(index.EmbeddingDeployment, expectedDeployment, StringComparison.Ordinal))
            problems.Add(
                $"index was built with deployment '{index.EmbeddingDeployment}', expected '{expectedDeployment}'");

        var entries = new Dictionary<string, IndexedChunk>();
        foreach (var entry in index.Chunks ?? [])
        {
            if (entry is null) { problems.Add("index contains a null entry"); continue; }
            if (!entries.TryAdd(entry.Id, entry)) problems.Add($"{entry.Id}: duplicated in the index");
        }

        foreach (var c in chunks)
        {
            if (!entries.TryGetValue(c.Id, out var e))
            {
                problems.Add($"{c.Id}: missing from the index");
                continue;
            }

            var changed = new List<string>();
            if (c.Type != e.Type) changed.Add("type");
            if (c.Title != e.Title) changed.Add("title");
            if (c.Text != e.Text) changed.Add("text");
            if (c.Org != e.Org) changed.Add("org");
            if (c.Period != e.Period) changed.Add("period");
            if (c.Source != e.Source) changed.Add("source");
            if (c.File != e.File) changed.Add("file");
            if (!c.Tags.SequenceEqual(e.Tags ?? [])) changed.Add("tags");
            if (!c.Related.SequenceEqual(e.Related ?? [])) changed.Add("related");
            if (changed.Count > 0) problems.Add($"{c.Id}: changed since the index was built ({string.Join(", ", changed)})");

            // A changed title or text is already reported above; this catches the same text embedded
            // through another endpoint or deployment, whose vectors are not interchangeable.
            if (checkHash && c.Title == e.Title && c.Text == e.Text &&
                e.Hash != ComputeHash(endpoint!, expectedDeployment!, EmbedInput(c)))
                problems.Add($"{c.Id}: hash does not match the configured endpoint and deployment (re-embed needed)");

            if (e.Vector is not { Length: > 0 })
                problems.Add($"{c.Id}: has no vector");
            else if (e.Vector.Length != index.Dimensions)
                problems.Add($"{c.Id}: vector has {e.Vector.Length} dimensions but the index says {index.Dimensions}");
        }

        var sourceIds = chunks.Select(c => c.Id).ToHashSet();
        foreach (var id in entries.Keys.Where(id => !sourceIds.Contains(id)))
            problems.Add($"{id}: in the index but no longer in the source files");

        return problems;
    }

    /// <summary>
    /// Reads the index file strictly (unlike <see cref="LoadExisting"/>, which forgives problems and
    /// just re-embeds). Returns the index, or an error message. Internal for white-box testing.
    /// </summary>
    internal static (IndexFile? Index, string? Error) ReadIndexFile(string path)
    {
        if (!File.Exists(path)) return (null, $"{path} not found");

        try
        {
            var index = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(path), JsonIn);
            return index is null ? (null, $"{path} is empty") : (index, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, $"could not read {path} ({ex.Message})");
        }
    }

    // ---------- Helpers ----------

    /// <summary>
    /// Maps an Azure authentication or request failure to the lines to print (exit code 2).
    /// Returns null for any other exception so it is not swallowed.
    /// Azure.AI.OpenAI 2.x is built on System.ClientModel, so HTTP and network failures surface as
    /// <see cref="ClientResultException"/> (Status 0 when no response arrived); Azure.Core's
    /// <see cref="RequestFailedException"/> can still come from credentials.
    /// Internal for white-box testing.
    /// </summary>
    internal static string[]? DescribeAzureFailure(Exception ex)
    {
        switch (ex)
        {
            // With the default retry policy, a network failure surfaces as "Retry failed after N tries"
            // wrapping one ClientResultException per attempt. Report the first recognisable cause.
            case AggregateException agg:
                return agg.Flatten().InnerExceptions
                    .Select(DescribeAzureFailure)
                    .FirstOrDefault(d => d is not null);

            case AuthenticationFailedException:
                return
                [
                    $"Azure sign-in failed: {ex.Message}",
                    "Run `az login`, and make sure your account has the " +
                    "'Cognitive Services OpenAI User' role on the Azure OpenAI resource."
                ];

            case ClientResultException { Status: 0 } or HttpRequestException:
                return
                [
                    $"Could not reach Azure OpenAI: {ex.InnerException?.Message ?? ex.Message}",
                    "Check the endpoint URL and your network connection."
                ];

            case ClientResultException cre:
                return RequestFailed(cre.Status, cre.Message);

            case RequestFailedException rfe:
                return RequestFailed(rfe.Status, rfe.Message);

            default:
                return null;
        }

        static string[] RequestFailed(int status, string message) =>
        [
            $"Azure OpenAI request failed ({status}): {message}",
            status switch
            {
                401 or 403 => "Check that your account has the 'Cognitive Services OpenAI User' role on the resource.",
                404 => "Check the endpoint and the deployment name.",
                429 => "The request was rate limited; wait and re-run. Nothing was written to the index.",
                _ => "Check the endpoint, the deployment name, and your role assignment."
            }
        ];
    }

    /// <summary>
    /// Formats title + text for embedding. Internal for white-box testing.
    /// </summary>
    internal static string EmbedInput(Chunk c) => $"{c.Title}\n{c.Text}";

    /// <summary>
    /// Computes SHA256 hash of endpoint + deployment + input for cache invalidation.
    /// Internal for white-box testing — pure function.
    /// </summary>
    internal static string ComputeHash(string endpoint, string deployment, string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint}\n{deployment}\n{input}")));

    /// <summary>
    /// Builds an IndexedChunk from a Chunk, hash, and vector. Internal for white-box testing.
    /// </summary>
    internal static IndexedChunk Build(Chunk c, string hash, float[] vector) =>
        new(c.Id, c.Type, c.Title, c.Text, c.Org, c.Period, c.Source, c.Tags, c.Related, c.File, hash, vector);
}

// ---------- Models ----------

// A chunk that has to be embedded, with the exact text sent to the model and its content hash.
internal sealed record PendingChunk(Chunk Chunk, string Input, string Hash);

// The embedding service answered, but not with one embedding per input.
internal sealed class EmbeddingResponseException(string message, Exception? inner = null) : Exception(message, inner);

// Shape of the source JSON files (all fields optional so validation can report problems clearly).
internal sealed record RawChunk(
    string? Id, string? Type, string? Title, string? Text, string? Org, string? Period,
    string? Source, string[]? Tags, string[]? Related);

internal sealed record Chunk(
    string Id, string Type, string Title, string Text, string? Org, string? Period,
    string Source, string[] Tags, string[] Related, string File);

// One entry in index.json: the chunk plus its content hash and embedding vector.
internal sealed record IndexedChunk(
    string Id, string Type, string Title, string Text, string? Org, string? Period,
    string Source, string[] Tags, string[] Related, string File, string Hash, float[] Vector);

// index.json. The API must embed questions with the same deployment recorded here.
internal sealed record IndexFile(
    string EmbeddingDeployment, int Dimensions, DateTime CreatedUtc, List<IndexedChunk> Chunks);

// Bad command line: carries every problem found so they can all be reported at once.
internal sealed class OptionsException(IReadOnlyList<string> errors) : Exception(string.Join(Environment.NewLine, errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

internal sealed record Options(
    string DataDir, string OutPath, string? Endpoint, string? Deployment,
    bool DryRun, bool Force, bool Help, bool Verbose, bool Check = false)
{
    private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
    {
        "--data", "--out", "--endpoint", "--deployment"
    };

    private static readonly HashSet<string> SwitchFlags = new(StringComparer.Ordinal)
    {
        "--dry-run", "--force", "--check", "--help", "-h", "--verbose", "-v"
    };

    /// <summary>
    /// Parses the command line. Throws <see cref="OptionsException"/> listing every problem found
    /// (malformed, duplicate or unknown flags, missing flag values, stray arguments).
    /// <paramref name="getEnv"/> looks up environment variables (default: the real environment);
    /// it is a parameter so tests need not touch process-wide state.
    /// </summary>
    public static Options Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (!arg.StartsWith('-'))
            {
                errors.Add($"Unexpected argument: '{arg}'. Use --help for usage.");
                continue;
            }

            if (!IsValidFlag(arg))
                errors.Add($"Malformed flag: '{arg}'. Flags must start with - or -- and contain only alphanumeric, hyphen, or underscore.");

            if (!seen.Add(arg))
                errors.Add($"Duplicate flag: '{arg}'. Each flag can only be specified once.");

            if (ValueFlags.Contains(arg))
            {
                // The value belongs to this flag. Never swallow another flag as a value.
                if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    errors.Add($"Flag '{arg}' requires a value.");
                else
                    values.TryAdd(arg, args[++i]);
            }
            else if (SwitchFlags.Contains(arg))
            {
                switches.Add(arg);
            }
            else
            {
                errors.Add($"Unknown flag: '{arg}'. Use --help for usage.");
            }
        }

        if (switches.Contains("--check"))
        {
            // --check only reads: it never embeds or writes, so these make no sense with it.
            foreach (var other in new[] { "--dry-run", "--force" })
                if (switches.Contains(other))
                    errors.Add($"--check cannot be combined with {other}.");
        }

        if (errors.Count > 0) throw new OptionsException(errors);

        var dataDir = values.GetValueOrDefault("--data") ?? "data";
        return new Options(
            DataDir: dataDir,
            OutPath: values.GetValueOrDefault("--out") ?? Path.Combine(dataDir, "index.json"),
            Endpoint: values.GetValueOrDefault("--endpoint") ?? getEnv("AZURE_OPENAI_ENDPOINT"),
            Deployment: values.GetValueOrDefault("--deployment") ?? getEnv("AZURE_OPENAI_EMBEDDING_DEPLOYMENT"),
            DryRun: switches.Contains("--dry-run"),
            Force: switches.Contains("--force"),
            Help: switches.Contains("--help") || switches.Contains("-h"),
            Verbose: switches.Contains("--verbose") || switches.Contains("-v"),
            Check: switches.Contains("--check"));
    }

    /// <summary>
    /// Validates a flag format: must start with - or --, followed by alphanumeric, hyphen, or underscore only.
    /// </summary>
    private static bool IsValidFlag(string flag)
    {
        if (string.IsNullOrWhiteSpace(flag)) return false;
        if (!flag.StartsWith("-", StringComparison.Ordinal)) return false;

        // After leading - or --, only alphanumeric, hyphen, underscore allowed
        var body = flag.TrimStart('-');
        if (string.IsNullOrEmpty(body)) return false; // just "-" or "--"

        foreach (var c in body)
        {
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_')
                return false;
        }
        return true;
    }

    public const string HelpText = """
        Usage: dotnet run -- [options]

          --data <dir>          Folder containing the chunk *.json files (default: data)
          --out <file>          Index file to write (default: <data>/index.json)
          --endpoint <url>      Azure OpenAI endpoint (or env AZURE_OPENAI_ENDPOINT)
          --deployment <name>   Embedding deployment name (or env AZURE_OPENAI_EMBEDDING_DEPLOYMENT)
          --dry-run             Validate the chunk files only; no Azure calls
          --force               Re-embed every chunk, ignoring the existing index
          --check               Verify the index file matches the chunk files; no Azure calls.
                                Exits 1 if it is out of date (for CI).
          -v, --verbose         Verbose output
          -h, --help            Show this help

        Authentication uses DefaultAzureCredential (az login locally, managed identity in Azure).
        """;
}