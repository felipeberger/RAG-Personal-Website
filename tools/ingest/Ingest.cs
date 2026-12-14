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

        var opts = Options.Parse(args);
        
        if (envFile is not null && opts.Verbose)
        {
            Console.WriteLine($"Loaded environment from {envFile}");
        }
        if (opts.Help)
        {
            Console.WriteLine(Options.HelpText);
            return 0;
        }

        if (!Directory.Exists(opts.DataDir))
        {
            Console.Error.WriteLine($"Data directory not found: {opts.DataDir}");
            return 1;
        }

        // 1. Load and validate (no network needed).
        var errors = new List<string>();
        var warnings = new List<string>();
        var chunks = LoadChunks(opts, errors);
        Validate(chunks, errors, warnings);

        foreach (var w in warnings) Console.WriteLine($"warning: {w}");
        if (errors.Count > 0)
        {
            foreach (var e in errors) Console.Error.WriteLine($"error: {e}");
            return 1;
        }
        if (chunks.Count == 0)
        {
            Console.Error.WriteLine("No chunks found.");
            return 1;
        }

        Console.WriteLine($"Loaded {chunks.Count} chunks from {chunks.Select(c => c.File).Distinct().Count()} files:");
        foreach (var g in chunks.GroupBy(c => c.Source))
            Console.WriteLine($"  {g.Key}: {g.Count()}");

        if (opts.DryRun)
        {
            Console.WriteLine("Dry run: validation passed, nothing embedded.");
            return 0;
        }

        // 2. Configuration.
        if (!Uri.TryCreate(opts.Endpoint, UriKind.Absolute, out var endpoint) ||
            string.IsNullOrWhiteSpace(opts.Deployment))
        {
            Console.Error.WriteLine(
                "Set AZURE_OPENAI_ENDPOINT and AZURE_OPENAI_EMBEDDING_DEPLOYMENT " +
                "(or pass --endpoint and --deployment).");
            return 1;
        }
        var deployment = opts.Deployment!;

        // 3. Work out what actually needs embedding.
        var existing = opts.Force ? new Dictionary<string, IndexedChunk>() : LoadExisting(opts.OutPath);
        var indexed = new Dictionary<string, IndexedChunk>();
        var pending = new List<(Chunk Chunk, string Input, string Hash)>();

        foreach (var c in chunks)
        {
            var input = EmbedInput(c);
            var hash = ComputeHash(opts.Endpoint!, deployment, input);

            if (existing.TryGetValue(c.Id, out var old) && old.Hash == hash && old.Vector is { Length: > 0 })
                indexed[c.Id] = Build(c, hash, old.Vector); // reuse vector, refresh metadata
            else
                pending.Add((c, input, hash));
        }

        Console.WriteLine($"{indexed.Count} unchanged (reused), {pending.Count} to embed.");

        // 4. Embed in batches.
        try
        {
            if (pending.Count > 0)
            {
                var client = new AzureOpenAIClient(endpoint, new DefaultAzureCredential());
                IEmbeddingGenerator<string, Embedding<float>> embedder =
                    client.GetEmbeddingClient(deployment).AsIEmbeddingGenerator();

                for (var i = 0; i < pending.Count; i += BatchSize)
                {
                    var batch = pending.Skip(i).Take(BatchSize).ToList();
                    var inputs = batch.Select(b => b.Input).ToList();

                    var embeddings = await embedder.GenerateAsync(inputs);
                    if (embeddings.Count != batch.Count)
                        throw new InvalidOperationException(
                            $"Expected {batch.Count} embeddings but received {embeddings.Count}.");

                    for (var j = 0; j < batch.Count; j++)
                    {
                        var (chunk, _, hash) = batch[j];
                        indexed[chunk.Id] = Build(chunk, hash, embeddings[j].Vector.ToArray());
                    }

                    Console.WriteLine($"  embedded {Math.Min(i + BatchSize, pending.Count)}/{pending.Count}");
                }
            }
        }
        catch (Exception ex) when (DescribeAzureFailure(ex) is { } lines)
        {
            foreach (var line in lines) Console.Error.WriteLine(line);
            return 2;
        }

        // 5. Assemble in source order and sanity-check dimensions.
        var final = chunks.Select(c => indexed[c.Id]).ToList();
        var dimensions = final.Select(c => c.Vector.Length).Distinct().ToList();
        if (dimensions.Count != 1)
        {
            Console.Error.WriteLine(
                $"Vectors have inconsistent sizes ({string.Join(", ", dimensions)}). " +
                "Re-run with --force to re-embed everything.");
            return 1;
        }

        var removed = existing.Keys.Except(chunks.Select(c => c.Id)).Count();

        // 6. Write atomically.
        var index = new IndexFile(deployment, dimensions[0], DateTime.UtcNow, final);
        var fullOut = Path.GetFullPath(opts.OutPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        var tmp = fullOut + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(index, JsonOut));
        File.Move(tmp, fullOut, overwrite: true);

        var sizeKb = new FileInfo(fullOut).Length / 1024.0;
        Console.WriteLine(
            $"Wrote {final.Count} chunks ({dimensions[0]} dimensions, {sizeKb:F0} KB) to {fullOut}");
        if (removed > 0) Console.WriteLine($"Removed {removed} chunk(s) no longer present in the source files.");
        return 0;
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
                    warnings.Add($"{c.Id}: related id '{r}' does not exist");
    }

    /// <summary>
/// Loads existing index.json for incremental re-embed comparison.
/// Internal for white-box testing — pure logic with no side effects.
/// </summary>
internal static Dictionary<string, IndexedChunk> LoadExisting(string path)
    {
        if (!File.Exists(path)) return new Dictionary<string, IndexedChunk>();

        try
        {
            var index = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(path), JsonIn);
            return index?.Chunks?.ToDictionary(c => c.Id) ?? new Dictionary<string, IndexedChunk>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException)
        {
            Console.WriteLine($"warning: could not read the existing index ({ex.Message}); re-embedding everything.");
            return new Dictionary<string, IndexedChunk>();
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

internal sealed record Options(
    string DataDir, string OutPath, string? Endpoint, string? Deployment,
    bool DryRun, bool Force, bool Help, bool Verbose)
{
    public static Options Parse(string[] args)
    {
        // Validate args first: check for malformed flags and duplicates
        var knownFlags = new HashSet<string>(StringComparer.Ordinal)
        {
            "--data", "--out", "--endpoint", "--deployment", "--dry-run", "--force", "--help", "-h", "--verbose", "-v"
        };

        var seenFlags = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("-", StringComparison.Ordinal)) continue;

            // Check for malformed flag: whitespace or invalid characters
            if (!IsValidFlag(arg))
            {
                errors.Add($"Malformed flag: '{arg}'. Flags must start with - or -- and contain only alphanumeric, hyphen, or underscore.");
            }

            // Check for duplicates
            if (!seenFlags.Add(arg))
            {
                errors.Add($"Duplicate flag: '{arg}'. Each flag can only be specified once.");
            }

            // Check for unknown flags
            if (!knownFlags.Contains(arg))
            {
                errors.Add($"Unknown flag: '{arg}'. Use --help for usage.");
            }
        }

        if (errors.Count > 0)
        {
            foreach (var e in errors) Console.Error.WriteLine($"error: {e}");
            Environment.Exit(1);
        }

        string? Get(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        bool Has(string name) => Array.IndexOf(args, name) >= 0;

        var dataDir = Get("--data") ?? "data";
        return new Options(
            DataDir: dataDir,
            OutPath: Get("--out") ?? Path.Combine(dataDir, "index.json"),
            Endpoint: Get("--endpoint") ?? Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT"),
            Deployment: Get("--deployment") ?? Environment.GetEnvironmentVariable("AZURE_OPENAI_EMBEDDING_DEPLOYMENT"),
            DryRun: Has("--dry-run"),
            Force: Has("--force"),
            Help: Has("--help") || Has("-h"),
            Verbose: Has("--verbose") || Has("-v"));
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
          -v, --verbose         Verbose output
          -h, --help            Show this help

        Authentication uses DefaultAzureCredential (az login locally, managed identity in Azure).
        """;
}