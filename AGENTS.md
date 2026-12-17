# AGENTS.md: RAG-ingest repo guide

This repo is a small RAG stack for a personal site: the chunk files in `data/`, the ingest tool (`tools/ingest/`) that embeds them into `data/index.json`, the API (`api/`) that loads that index to answer questions, the web app (`web/`), and the tests for all of them. This file is the single source of truth for behavior and contracts; `README.md` is only a quickstart.

The ingest tool is a C# console app that turns the chunk files in `data/` into `data/index.json`: it validates chunks, embeds `title + "\n" + text` with Azure OpenAI, and writes the index.

Reusable task skills for any agent (e.g. `grilling`, triggered by "grill me") are in [`SKILLS.md`](SKILLS.md) at the repo root. Read it when a request matches a skill's triggers.

## Commands

```bash
# From repo root
dotnet run --project tools/ingest -- --data data --dry-run   # validate only, no Azure calls
dotnet run --project tools/ingest -- --data data --check     # is index.json up to date? no Azure calls, exit 1 if stale
dotnet run --project tools/ingest -- --data data             # embed and write index.json
dotnet run --project tools/ingest -- --data data --force     # re-embed everything

# Tests
dotnet test tests/ingest.tests/ingest.tests.csproj                    # ingest tool tests
dotnet test tests/ingest.tests/ingest.tests.csproj --filter "ValidateTests"  # specific class
dotnet test tests/api.tests/api.tests.csproj                          # API + ingest/API contract tests
dotnet test PersonalSite.slnx                                         # everything (.NET)
(cd web && npm test)                                                  # web app tests (Node 20.19+ or 22.12+)
(cd web && npm run build)                                             # web type-check + production build
dotnet format PersonalSite.slnx --verify-no-changes                   # whitespace, style and analyzer check (CI runs it); drop the flag to fix
```

Options: `--data`, `--out`, `--endpoint`, `--deployment`, `--dry-run`, `--force`, `--check`, `-v`/`--verbose`, `-h`/`--help`. `--check` is read-only and cannot be combined with `--dry-run` or `--force`. `-v`/`--verbose` prints one line per chunk (`reuse <id> (<8 hex of hash>)` or `embed <id> (...)`) so you can see why a run costs money. Each flag may appear once. A flag that takes a value (`--data`, `--out`, `--endpoint`, `--deployment`) must be followed by one; stray arguments, unknown, malformed and duplicate flags are errors (exit code 1, all problems listed).

Config comes from `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` (or the matching flags; flags win). The nearest `.env` file, searched upward from the current directory, is loaded first; real environment variables always win over it. A malformed `.env` (invalid or duplicate key) applies nothing and exits with code 1. Copy `.env.sample` to `.env` for local use; `.env` is git-ignored. Authentication is `DefaultAzureCredential` (`az login` locally). The account needs the Cognitive Services OpenAI User role.

## Structure

- `tools/ingest/Ingest.cs`: the tool. `Main` loads `.env` and parses options, then calls `RunAsync`, which orchestrates small internal steps: `LoadChunks`, `Validate`, `LoadExisting`, `Plan` (what to reuse vs embed), `EmbedAsync` (batches), `CheckDimensions`, `IsUnchanged` (skips the write when the index on disk already says exactly this), `WriteIndex` (atomic), `WriteVerbosePlan` (`--verbose`), plus `DescribeAzureFailure` (maps Azure errors to exit code 2). `--check` runs `ReadIndexFile` + `CheckIndex` instead of embedding. The embedder factory and output writers are injected into `RunAsync` so tests run the full pipeline without Azure. Also holds the record types (`RawChunk`, `Chunk`, `PendingChunk`, `IndexedChunk`, `IndexFile`, `Options`).
- `tools/ingest/DotEnv.cs`: minimal `.env` loader. It is also compiled into the API (`api/Api.csproj` links it), so changes affect both.
- `tools/ingest/Ingest.csproj`: SDK-style project. Packages: `Azure.AI.OpenAI`, `Azure.Identity`, `Microsoft.Extensions.AI.OpenAI`. Internals are visible to `ingest.tests`.
- `tests/ingest.tests/`: xUnit project (also uses Moq).
  - `IngestTests.cs`: options, hashing, `EmbedInput`, validation, loading, `LoadExisting` and Azure error mapping.
  - `PipelineTests.cs`: drives `RunAsync` end to end with a fake embedder (incremental reuse, removed chunks, `--force`, batching, dimension and atomic-write checks, exit codes).
  - `CheckTests.cs`: `--check`, including the hash check when an endpoint and deployment are configured.
  - `EdgeCaseTests.cs`: `Validate` thresholds and whitespace/duplicate/related rules, `LoadChunks` (malformed content, BOM, ordering, ignored files, unreadable files) and `LoadExisting` (damaged indexes).
  - `HashAndPlanEdgeCaseTests.cs`: the pinned hash recipe, `EmbedInput`, `Plan`, `Build`, `EmbedAsync` batching, and `.env` parsing edge cases.
  - `DotEnvTests.cs`: the `.env` loader.
  - `SdkIntegrationTests.cs`: runs `RunAsync` with the REAL Azure OpenAI SDK against `Helpers/FakeAzureServer.cs`, a local HTTP server that speaks the embeddings API (no Azure account or network). It checks the real request shape, response parsing, batching, every HTTP error status, an unreachable endpoint, retry wrapping, wrong embedding counts and non-JSON `200` bodies. If an SDK upgrade changes the exception types or the response parsing, these fail where the fake-embedder tests would not.
  - Helpers: `Factories/ChunkFactory.cs`, `Helpers/FakeEmbedder.cs`, `Helpers/FakeAzureServer.cs`, `Helpers/TestTempDir.cs`.
  - `HashRecipe_IsPinned` fixes the exact SHA-256 values. If it fails, the hash recipe changed and every stored vector is invalid: see "Ask first".
- `tests/api.tests/`: xUnit project that references the API.
  - `IndexContractTests.cs`: loads the committed `data/index.json` through the API's real `KnowledgeStore` (dimensions, vectors, `related` ids, search, deployment matching `api/appsettings.json`) and pins the API's `IndexFile` / `IndexedChunk` JSON keys.
  - `ChatRequestTests.cs`, `ChatServiceTests.cs` (`BuildQuery`, `BuildQueries` and `SelectHits` with scripted embeddings for the topic-switch and follow-up cases, `BuildSystemPrompt`, `Expand`, `RetrieveAsync`, `StreamAnswerAsync`) and `KnowledgeStoreTests.cs` (including `Find` and the startup validation: `KnowledgeStore` throws `InvalidDataException` naming the file and chunk for an index with no chunks, a non-positive dimension count, a null entry, a duplicate id or a vector whose length differs from `dimensions`): unit tests for the API logic, using `Helpers/Fakes.cs` (`TempIndex`, `FakeEmbedder`, `ScriptedEmbedder` which picks a vector per input, `FakeChatClient`). No Azure access is needed.
  - `ApiHttpTests.cs`: the whole API over HTTP, in-process (`WebApplicationFactory<Program>` via `Helpers/ApiFactory.cs`; test-only package `Microsoft.AspNetCore.Mvc.Testing`). Only the two Azure clients are fakes. Covers `/health`, the exact Server-Sent Events format that `web/src/chat/streamChat.ts` parses (`sources`, `delta`, `done`, `error`), 400 and 502 mapping with no detail leaked, the rate limit (10 requests per minute), CORS, and the startup refusals (deployment mismatch, missing index). Each test builds its own factory, so rate-limit counters and settings never leak between tests. `Program.cs` loads the nearest `.env` only in Development (`Startup.ShouldLoadDotEnv`: `ASPNETCORE_ENVIRONMENT`, else `DOTNET_ENVIRONMENT`, equals `Development`; unset means Production, which App Service and containers use), so a stray `.env` never reaches production. `api/Properties/launchSettings.json` makes `dotnet run --project api` Development on `http://localhost:5000`, the port the Vite proxy uses; `dotnet run --no-launch-profile` behaves like production. The factory's settings take priority over any `.env`, so the tests do not depend on it. `StartupTests.cs` covers this rule and keeps the launch profile and the Vite proxy port in step.
  - `HostingTests.cs`: what the API needs behind a proxy. With `Hosting:TrustForwardedHeaders` off, `X-Forwarded-For` is ignored; on, each address has its own rate limit, only the last address in the list counts (a forged prefix buys nothing), `ip:port` is one visitor, a missing or garbage header does not break requests, and `Startup.ConfigureForwardedHeaders` is pinned. `AllowedHosts` answers `localhost` by default and 400 for any other `Host`, on `/health` and `/api/chat`, and a configured list replaces the default (case and port ignored). `ApiFactory` takes `trustForwardedHeaders` and `allowedHosts`.
  - `RetrievalEvalTests.cs` + `RetrievalEval/questions.json`: about 30 realistic questions, each mapped to the chunk ids that must be in the retrieved context. Two offline tests run in CI (the set is well formed; every expected id exists in the committed index). The real check, `EveryQuestion_RetrievesTheChunksItExpects`, embeds the questions with Azure OpenAI and is skipped unless `RETRIEVAL_EVAL=1`. See "Chat behavior and chunk content".
  - `RetrievalReportTests.cs` + `RetrievalEval/probes.json`: the opt-in retrieval report (`RETRIEVAL_REPORT=1`, writes `TestResults/retrieval-report.txt`, never fails on a score) and two offline tests that keep the probe set well formed and pointing at real chunks. See "Retrieval report" under "Retrieval evaluation".
  - If you change the SSE wire format, update `ApiHttpTests` and `web/src/chat/streamChat.ts` together.
- `web/src/**/*.test.ts(x)`: Vitest unit tests for the web app (the only added dev dependency is `vitest`; components are rendered with `react-dom/server`, so no DOM library is needed).
  - `chat/streamChat.test.ts`: the request, event delivery, chunk splitting (including multi-byte characters), the error event, HTTP status mapping to visitor-safe messages, network failure and cancellation.
  - `chat/streamChat.contract.test.ts`: parses `tests/shared/chat-stream.sample.txt` whole, one byte at a time and cut at every position.
  - `chat/MessageContent.test.tsx`: auto-linking of emails and URLs (trailing punctuation and markdown characters such as `**` or a backtick around a URL, `@` inside URLs, `www.`, many links, escaping, no `javascript:` links).
  - `cv/cv.test.ts`: structural sanity of the CV data.
  - `cv/cv.chunks.test.ts`: the CV page and `data/*-chunks.json` must not drift apart. Every employer, school and certification on the page must be named in a chunk, every year of its period must appear in the chunks about it, and the email, GitHub and LinkedIn links must be in a chunk. A visitor must never see something on the CV that the assistant says it has no information about. When you change a role, change both.
  - `chat/cvRequests.test.ts`: which messages count as "show/download the CV" (answered locally, no API call). A message qualifies only if it is made entirely of request words (`show me his CV`, `can I get the resume as a PDF`); `What does his CV say about Rust?` goes to the assistant.
  - `chat/history.test.ts`: only the real conversation is sent to the API (`toApiTurns`): local exchanges (the CV shortcut, the visitor's request and the page's reply), empty placeholders and blank messages are dropped, and at most the last 12 turns are kept.
  - `chat/ChatMessage.test.tsx`, `chat/AiNotice.test.tsx`: each message has a visually hidden "You" or "Assistant" label, answers streamed from the model carry an "AI" badge (fixed replies from the page do not), and an always-visible notice under the composer says the answers come from an AI assistant, can be wrong or incomplete, and offers a "View CV" button. Do not remove the notice: the CV shortcut means a visitor can see the page without ever reading an AI answer.
  - `cv/CvView.test.tsx`: the CV renders all its sections at once (no staged reveal) and reports a failed PDF build inline with `role="status"`, never with `alert()`.
  - `styles.test.ts`: the stylesheet's colour tokens meet WCAG AA contrast for text (4.5:1) and the composer border meets 3:1 against the page and its own fill; the composer shows a 3 px focus ring; there are no staged animations, and reduced motion turns transitions off.
  - `chat/streamChat.test.ts` also pins the error messages: a stream that ends without a `done` event, or whose connection drops while reading, is "The answer was cut off. Try again." (the partial text stays on screen and the typed question is put back in the composer); the "unavailable" and "couldn't reach" messages end with the owner's email (taken from `cv.ts`), the rate-limit and too-long messages do not.
  - `hosting/staticWebAppConfig.test.ts`: the generated `staticwebapp.config.json` (see "Security headers and CSP"): the API origin is reduced to scheme, host and port, plain http is only accepted for localhost, `default-src 'none'`, no `'unsafe-inline'`/`'unsafe-eval'`/`*`, `connect-src` is this site plus the API origin, no directive appears twice, and the hardening headers are present.
  - `hosting/siteMeta.test.ts`: `VITE_SITE_URL` becomes the canonical link and `og:url` at build time (origin only; nothing when unset; a bad value fails the build); `hosting/origin.ts` is the shared origin check for it and `VITE_API_URL`.
  - `index.html.test.ts`: the head tags (title, description repeated in `og:description`, `twitter:card` is `summary` because there is no preview image, no hard-coded public address), the favicon link points to a shipped file, `robots.txt` lets crawlers in, the `<noscript>` page carries the same email, GitHub and LinkedIn as `cv.ts`, and `index.html` has no inline script, style or event handler (the CSP would block them in production but not in `vite dev`).
  - `chat/PrivacyNotice.test.tsx`: the closed-by-default `<details>` privacy panel under the AI notice. Each claim in it (Azure OpenAI run by Microsoft, which may keep requests briefly; questions not logged apart from short debugging sessions; no cookies, analytics or advertising; the address held in memory only for the rate limit; the owner email from `cv.ts`) must stay true of the code, so change the text when the behavior changes (for example if analytics or persistent logging is ever added).
  - `cv/CvPdf.test.tsx`: renders the real PDF in Node and reads its bytes: title, author, subject, `/Lang (en-AU)`, `/DisplayDocTitle true`, and that it still uses built-in Helvetica (nothing embedded). The properties live in `pdfMetadata` in `CvPdf.tsx`.
  - `fonts.test.ts`: the page loads nothing from a third-party host and ships the font files its stylesheet points to (Instrument Sans, self-hosted in `web/public/fonts` with its OFL license).
  - Web test policy: plain logic, server-side rendering and the shared wire-format sample. There is deliberately no browser end-to-end framework (Playwright and the like): it is a heavy dev dependency for a one-page app. Put logic you want tested in its own module (as `cvRequests.ts`) rather than inside a component.
- `tests/shared/chat-stream.sample.txt`: the exact bytes the API sends for a fixed question. `ApiHttpTests` asserts the API produces it byte for byte and the web contract test asserts the client understands it, so the wire format cannot change on one side only. It is marked `-text` in `.gitattributes`: never let line endings be converted.
- The web app needs Node `^20.19 || >=22.12` (Vite 7; see `engines` in `web/package.json`). `web/.nvmrc` pins `20.20.2` (`nvm use` in `web/`) and `web/.npmrc` sets `engine-strict=true`, so `npm install`/`npm ci` refuse to run on an older Node instead of failing later with confusing module errors.
- `tests/shared/IndexContract.cs`: the JSON keys of `index.json` (`RootKeys`, `ChunkKeys`). Compiled into both test projects, so changing the shape on either side without the other, or without updating this file, fails a test.

Testing conventions: tests must not depend on or change process-wide state. Inject environment lookups (`Options.Parse(args, getEnv)`) and `TextWriter`s instead of using `Environment.SetEnvironmentVariable` on real variables or `Console.SetOut`. The one exception is `DotEnvTests`, which uses unique random variable names.

## Data

Source chunks live in `data/` (every `*.json` file except `index.json` and the `--out` file is loaded):
- `cv-chunks.json` (source `software-cv`)
- `story-chunks.json` (source `software-projects`)
- `consulting-projects-chunks.json`
- `consulting-cv-chunks.json`
- `personal-project-chunks.json` (source `personal-projects`)
- `personal-chunks.json` (source `personal-info`)

Each chunk's `source` defaults to its file name without extension when omitted.

Output: `data/index.json` (committed; regenerate after editing chunks)

## CI

GitHub Actions workflow at `.github/workflows/ci.yml` (no Azure credentials are needed or available):
- Every workflow job is read-only (`permissions: contents: read`, no secrets), has a 10-minute timeout, and a new push to a pull request cancels that PR's older run (runs on `main` are never cancelled). Actions are pinned to commit SHAs with the tag in a comment; Dependabot updates both.
- `build-and-test`: one solution-level restore, check formatting (`dotnet format PersonalSite.slnx --verify-no-changes`, driven by `.editorconfig`), one solution-level build (Release, with code-analysis warnings as errors via `-p:CodeAnalysisTreatWarningsAsErrors=true`) and test `ingest.tests` and `api.tests`. There is deliberately no NuGet cache, path filter, artifact upload or coverage step: the whole pipeline takes about a minute.
- Dependabot (`.github/dependabot.yml`) opens weekly PRs for NuGet (all four projects), npm (`web/`), GitHub Actions and the SDK pinned in `global.json`, with minor and patch updates grouped. Each PR goes through this CI; Azure SDK bumps still need a human look (see "Ask first").
- `web`: a matrix of the Node version pinned in `web/.nvmrc` and Node 22 (both are allowed by `engines`; `fail-fast` is off), `npm ci`, `npm test`, then `npm run build` (type-checks the app and the tests, then builds).
- `validate-ingest`: runs in parallel; `--dry-run` validates the chunk files, then `--check` fails if `data/index.json` no longer matches them (edited, added or removed chunks, changed tags/related/org/period/source/file, or unusable vectors). The fix is to run ingest and commit the regenerated index. CI runs `--check` with no endpoint or deployment configured, on purpose: it therefore does not verify the deployment name or the stored hashes. The deployment match is covered by `IndexContractTests.CommittedIndex_DeploymentMatchesTheApiDefaultConfiguration` (against `api/appsettings.json`, the single place the name lives). Locally, with `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` set, `--check` also reports hashes that do not match them (for example after changing the endpoint).
- Runs on push/PR to main, uses .NET 10 on ubuntu-24.04
- Repository rulesets (GitHub settings, not in the repo). "Protection" applies to every branch (no delete, no force push, linear history, `creation`/`update` limited to the admin bypass). "Main requires CI" applies to the default branch only: changes arrive through a pull request (0 approvals) and `build-and-test`, `validate-ingest`, `web (pinned in .nvmrc)` and `web (node 22)` must pass; admins can bypass it only through a pull request. These four names are the job names in `ci.yml`: renaming a job (or changing the Node pin's label) makes the check unsatisfiable, so update the ruleset in the same change. CodeQL is shown on the PR but deliberately not required. Required checks must not be put on a rule that covers feature branches: a branch could never be pushed before CI has run.

## How it behaves (keep these properties)

- **Validate before spending money.** Errors (duplicate or empty ids, empty title or text, a `related` id that does not exist or is empty, invalid JSON, a chunk file that cannot be read) stop the run with exit code 1 before any Azure call, and also fail `--dry-run` and `--check`. A dangling `related` id is an error because the API silently drops it at query time and nobody reads CI warnings. A damaged existing `index.json` (invalid JSON, a null or duplicate entry, unreadable) is never fatal: it is reported as a warning and everything is re-embedded. Warnings (very short or very long text) do not stop it.
- **Incremental.** A chunk is re-embedded only when its hash changes. The hash covers the endpoint, the deployment name and the embedded input (`title + text`). Changing `tags`, `related`, `org` or `period` must not trigger re-embedding.
  - The endpoint is included on purpose: a deployment name only identifies a model within one Azure resource, and two resources can back the same name with different models whose vectors are incompatible but have the same dimensions (the dimension check would not catch that).
  - The endpoint is compared as the raw string, so changing it (even a trailing slash or letter case) re-embeds every chunk. Use the same endpoint value everywhere you run ingest.
- **Removed chunks disappear** from the index on the next run, and the run reports how many (also with `--force`).
- **No-op runs write nothing.** When nothing is embedded or removed and the index on disk already holds exactly what would be written (deployment, dimensions, every chunk field and vector, same order), the run prints "Index already up to date; nothing written." and leaves the file byte-identical, `createdUtc` included. Any metadata or order change still rewrites it. `--force` always writes.
- **Atomic write.** Write to `index.json.tmp`, then move over the real file. A failed run leaves the existing index untouched and no `.tmp` behind; the index is only written once every embedding succeeded.
- **Consistent vectors.** All vectors must have the same dimension, otherwise fail with exit code 1 and suggest `--force`.
- **Exit codes:** `0` success, `1` validation, config or command-line error (including an inconsistent vector size), `2` Azure failure: authentication, a request error (HTTP status), an unreachable endpoint, a response with the wrong number of embeddings, or a `200` response that is not valid embeddings JSON (for example a captive-portal page). Any other exception is a bug and is not swallowed.
- **Azure errors:** `Azure.AI.OpenAI` 2.x throws `System.ClientModel.ClientResultException` (with an `AggregateException` wrapper after retries), not `Azure.RequestFailedException`. `DescribeAzureFailure` handles both; keep it in sync if the SDK changes.

## Chat behavior and chunk content

How a visitor's question becomes an answer (`api/ChatService.cs`): embed the latest question (a question under 6 words that has an earlier user message is embedded twice in ONE request, alone and prefixed with that message, and the two searches are merged: standalone hits scoring at least `ChatService.StandaloneMinScore` 0.40 first, the prefixed hits fill the rest; see "Retrieval report"), take the 4 nearest chunks, follow the `related` links of the top 2 (cap 8 chunks), then make sure the contact chunk is present, and send the last 8 turns plus the chunks to the chat model (temperature 0.3, at most 800 output tokens).

- **The contact chunk is always in context.** `ChatService.ContactChunkId` (`contact-links`) is added to every context, replacing the last linked chunk if the context is full, and does nothing if the index has no such chunk. It must keep the email address and the GitHub and LinkedIn links: the prompt says to share an email only if it appears word for word in the context and to suggest those links when it cannot answer. Do not rename the id without changing the constant.
- **Chunks reach the model with their metadata.** Each chunk is rendered as `[id] Title`, then `Org:` and `Period:` lines when set, then the text. Org, period, tags and type are not embedded (`EmbedInput` is still `title + "\n" + text`); changing that is an "ask first" item and should wait until the retrieval evaluation shows date or employer questions failing.
- **Stories link to their reflection.** Every `story-*` chunk that has a reflection lists it in `related` (the reflection links back), so a story hit always brings the "what he would do differently" content. Keep that when adding stories.
- **Retrieval is logged for tuning, without the question.** Each chat request logs one Information line: `Chat retrieval: messages=<n> hits=<ids> scores=<cosine scores>`. Set `AzureOpenAI:LogQuestionText=true` (default `false`, env `AzureOpenAI__LogQuestionText`) to append `question="..."` as a JSON-escaped string. Questions can hold personal details, so leave it off in production unless you are debugging.
- **Accepted trade-offs.** The API trusts the `assistant` turns the client sends as history (a visitor can forge them). The context is all public information and a visitor only affects their own session, so there is no signing. The API has no daily cost cap: set an Azure budget alert and a tokens-per-minute quota on the chat and embedding deployments. The per-IP rate limit (10 a minute) is in memory only.
- **Answers are plain text.** The prompt asks the model for no Markdown and `- ` bullets, because the web UI shows text with `white-space: pre-wrap` and only auto-links emails and URLs; `**bold**` would show its asterisks. A guardrail test keeps that rule in the prompt.
- **Requests are capped at 256 KB** (`ChatRequest.MaxBodyBytes`). Kestrel enforces it in production (413), and a Content-Length check answers 413 before anything is parsed, which is also what the in-process tests see. The largest valid request is about 165 KB (tested). The web client shows its "too long" message for both 400 and 413.
- **The CV PDF engine is loaded on demand.** `@react-pdf/renderer` (about 1.2 MB) lives only in `web/src/cv/CvPdf.tsx`, which is imported dynamically by `web/src/cv/downloadCv.ts`; the main bundle is about 240 kB (77 kB gzipped). Never import `CvPdf` statically (`npm run build` shows a separate `CvPdf-*.js` chunk when it is right).
- **The `sources` event is sent but the web client ignores it** (`Chat` passes no `onSources`). It is kept because it is pinned by the shared wire-format sample, costs a few bytes and is handy when debugging retrieval. Showing citations to visitors would be a product decision for later.
- **Chunk text must be true and current.** Do not describe things the repo or the CV does not back (for example infrastructure that does not exist yet). Review the chunks that say "currently", "4+ years" or describe availability, learning or the personal projects whenever your situation changes, and when you change a project they describe (`project-personal-website`, `project-ingest-tool`).

### Retrieval evaluation

`tests/api.tests/RetrievalEval/questions.json` lists questions and the chunk ids they must retrieve. Run it after editing chunks or changing retrieval settings (`TopK`, expansion, the follow-up rule, the embedded text):

```bash
az login
RETRIEVAL_EVAL=1 dotnet test tests/api.tests/api.tests.csproj --filter RetrievalEvalTests
```

It reads `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` from the environment or `.env` (read only, never applied to the process), needs the Cognitive Services OpenAI User role, and embeds about 30 short questions. It fails with every question that missed and what it got instead. When you add a chunk, add a question for it; when you rename or remove one, update the file (the offline test fails until you do).

### Retrieval report (measure before tuning)

The evaluation only says whether a chunk made it into the context, not by how much. To tune retrieval from numbers, run the report. It never fails because of a score and changes nothing:

```bash
az login
RETRIEVAL_REPORT=1 dotnet test tests/api.tests/api.tests.csproj --filter "FullyQualifiedName~RetrievalReportTests.Report"
# then read TestResults/retrieval-report.txt (git-ignored)
```

It embeds the 31 evaluation questions plus the probes in `RetrievalEval/probes.json` (paraphrases, vague questions, off-topic questions, short follow-ups and short NEW questions after an unrelated one; about 100 strings in a few batches), ranks every chunk by cosine similarity exactly as the API does, and prints per query the top 5 with scores, how each expected chunk was reached (`hit` = vector top-K, `link` = only through a `related` link, `pinned`, `MISS`), whether prefixing a short question with the previous one helps, whether a minimum score could separate answerable from off-topic questions, and which chunks fill the top-K most often. Two offline tests keep `probes.json` well formed and its ids real. Re-run it after changing chunks, `TopK`, expansion, the follow-up rule or the embedded text, and add a probe for any new failure you find.

**Measured on 2026-12-17 (text-embedding-3-small, 69 chunks, TopK 4); status of each finding is in the note after it:**

- Evaluation questions: 30 of 31 are direct vector hits (lowest score 0.48); 5 sit at rank 3 or 4. `project-rise-world-bank` (World Bank question) is rank 9 and only reaches the context through a `related` link, so it depends on that link.
- **Short NEW question after an unrelated one: found and FIXED.** `BuildQuery` alone prefixes any question under 6 words with the previous user message. That helps real follow-ups ("and the team?" rank 10 to 1) but buried short new questions: "Where is he based?", "Is he available?", "What are his salary expectations?" and "Does he have a PMP?" asked after a Rust or CardCastle question fell to rank 16, 5, 7 and 4. Now `BuildQueries` embeds both versions in one request and `SelectHits` merges them (confident standalone hits first, prefixed hits fill the rest). Re-measured: all four are rank 1 and the five real follow-ups are unchanged. A plain interleave of the two searches was rejected: for "any examples?" the standalone search is junk (top score 0.21) and would have pushed the real answer out of the top 4, which is why standalone hits need the 0.40 score. That number is specific to text-embedding-3-small, so re-run the report (the "Short questions with a previous one" section must show no "WORSE THAN BEFORE") after changing the deployment, the chunks or the value.
- A minimum similarity score does NOT separate the cases: the lowest legitimate top-1 score is 0.247 ("Tell me about him") and the highest off-topic one is 0.321, so a cut-off would refuse real vague questions. The system prompt already declines off-topic requests, and the rate limit bounds the cost. Decision pending; do not add one without new data.
- Vague questions ("What are his strengths?", "What can he do?") used to miss `profile-summary` (rank 6, 36). Fixed with a dedicated chunk, `what-can-he-do` (`data/cv-chunks.json`), which now ranks 1 for both ("What can he do?" 0.42, "What are his strengths?" 0.46). Its text is deliberately generic, with no technology names: a first draft that named Rust, PostgreSQL, Stripe and so on became a magnet for every technical question and pushed `cardcastle-rust-migration` out of the context for the Rust question (the evaluation failed). Even the generic version lands in the top 4 for about a third of queries (the "Felipe can ..." wording is close to everything), which cost one direct hit: the Rust question's answer is now rank 5 and reaches the context through a `related` link. Keep this chunk generic; put detail in the chunks it links to. "Why should we hire him?" still ranks `profile-summary` 6th (it is in the context through the new chunk's link).
- `personal-availability` (17 of 67 queries), `personal-salary` (12) and `learning-dotnet-azure` (11) fill the top-K for many unrelated questions because they are short and name "Felipe" directly. They are harmless but take slots from real answers.
- "Who did he work for before CardCastle?" misses `relive-digital` (rank 27): there is no chunk that lists his software roles in order, as `consulting-cv-career-progression` does for consulting.

## Deployment (planned: nothing here is defined in the repo yet)

**Agreed decisions** (the infrastructure is not written yet; do not describe any of it as existing, in code, docs or chunks):

- **Topology:** the web app on Azure Static Web Apps (Free plan) and the API on its own origin, with CORS (`AzureOpenAI__AllowedOrigins__0` = the site's origin, `VITE_API_URL` at web build time). Leaving `VITE_API_URL` unset keeps the Static Web Apps linked-backend option open, but that needs the Standard plan, caps a request at 45 seconds and has not been checked for SSE streaming.
- **API compute:** Azure App Service on Linux, B1, one instance with Always On, HTTPS Only, zip deploy and a system-assigned managed identity holding *Cognitive Services OpenAI User* on the Azure OpenAI resource (so `DefaultAzureCredential` needs no client id). No deployment slots. Because the index and the rate limiter live in memory, a second instance would multiply the limit; stay on one.
- **Index and rollback:** ingest stays manual and local, `data/index.json` is committed, and a deploy runs only after the CI jobs (including `--check`) pass. There is no Azure OpenAI identity in CI. Roll back by re-deploying an earlier commit through a manual `workflow_dispatch`. When the Azure subscription changes, regenerate once with `--force` and commit (the endpoint is part of every hash).
- **Telemetry:** App Service console logs to a Log Analytics workspace (30 days); no Application Insights package. `AzureOpenAI__LogQuestionText` is never set in infrastructure, only switched on by hand while debugging.
- **Public origin:** the site's domain is `https://felipeberger.dev` (the contact email uses the same domain). It is passed to the web build as a build-time value, `VITE_SITE_URL=https://felipeberger.dev`, and is never written in the code: `vite build` adds `<link rel="canonical">` and `og:url` from it (`web/src/hosting/siteMeta.ts`) and leaves them out when it is unset. The DNS and the Static Web Apps custom domain do not exist yet.

The intended pipeline is Bicep and `azd`, deployed from GitHub Actions through OIDC. There is no `infra/`, `azure.yaml` or deploy workflow yet. Whatever the final setup, production needs:

- `data/index.json` shipped with the API (`Api.csproj` copies it next to the binary), built with the same embedding deployment the API is configured with. The API refuses to start otherwise.
- `AzureOpenAI__Endpoint`, `AzureOpenAI__EmbeddingDeployment`, `AzureOpenAI__ChatDeployment`, and `AzureOpenAI__AllowedOrigins__0` set to the site's origin (CORS).
- `VITE_API_URL` set when building `web/`, pointing at the API (https, or http for localhost only: it also becomes the CSP's `connect-src`), and `VITE_SITE_URL` set to the site's origin (canonical link and `og:url`).
- `Hosting__TrustForwardedHeaders=true` when the API sits behind a proxy (App Service). Without it every visitor shares the proxy's address and the whole site is limited to 10 questions a minute. It is off by default on purpose: on a directly exposed server `X-Forwarded-For` is visitor input and would let anyone dodge the limit. When on, `Startup.ConfigureForwardedHeaders` reads only `X-Forwarded-For` and `X-Forwarded-Proto` (never `X-Forwarded-Host`), uses only the LAST address in the list (the one the proxy appended, so a forged header cannot choose the address; an `ip:port` form is fine) and lists no known proxies, since App Service has no stable proxy address. The older `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` does the same in the host and still works, but is not the documented way.
- `AllowedHosts` set to the API's host name(s), semicolon-separated (for example `api.example.com`). `appsettings.json` ships `localhost`, so a deploy that forgets it fails closed (every request answers 400 "hostname is invalid") instead of accepting any `Host` header; the post-deploy smoke check must hit the real host name. Locally, call `http://localhost:5000`, not `127.0.0.1` (the Vite proxy already sends `localhost`).
- An Azure budget alert and tokens-per-minute quotas on the two deployments (see "Accepted trade-offs").

**Security headers and CSP (done in code, not deployed).** `vite build` writes `dist/staticwebapp.config.json` (`web/src/hosting/staticWebAppConfig.ts`, wired as a small Vite plugin in `web/vite.config.ts`; generated, never committed). It sets a strict Content-Security-Policy plus `Strict-Transport-Security`, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Permissions-Policy` and `Cross-Origin-Opener-Policy` as `globalHeaders`. It is generated because `connect-src` names the API's origin taken from `VITE_API_URL` (only `https`, or `http` for localhost; anything else fails the build; unset means `'self'` only). The policy starts from `default-src 'none'`: scripts `'self'` and `'wasm-unsafe-eval'` (the PDF engine compiles WebAssembly), `worker-src blob:` (its compression worker), `style-src`/`font-src` `'self'`, `img-src 'self' data:`, `connect-src` `'self' data:` plus the API origin (the engine fetches its inlined wasm from a `data:` URL, which reaches no other host). The app has no inline script or style and uses no `eval`; keep it that way, and if you add something the policy blocks, widen the single directive, never `'unsafe-inline'`/`'unsafe-eval'` (tests forbid both). It was checked once in headless Chromium against the built site: the page renders, the PDF builds with no violations, and without `'wasm-unsafe-eval'` the PDF engine fails. There is deliberately no browser test in the repo, so re-check this by hand when upgrading `@react-pdf/renderer`.

**Visitor-facing basics (done in code).** `web/index.html` has the favicon (`web/public/favicon.svg`, an "FB" monogram in the page colours; there is no PNG or `apple-touch-icon` yet), Open Graph tags without an image (`twitter:card` is `summary`; add `og:image` and switch to `summary_large_image` when a preview image exists), `web/public/robots.txt` (allow all) and a `<noscript>` page with the contact links. The chat page has a closed-by-default privacy panel (`PrivacyNotice`), and the CV PDF sets its title, author, subject and language `en-AU` while keeping the built-in Helvetica on purpose (using the site's font would mean embedding a font file in the PDF).

Still to decide (not yet agreed): the deploy workflow with OIDC, and health and smoke checks after a deploy.

## Conventions

- Target the SDK version in the csproj; nullable reference types and implicit usings are on.
- The .NET SDK is pinned in `global.json` (`10.0.405`, roll forward to later patches of the same feature band only), and CI installs exactly that file's version (`setup-dotnet` with `global-json-file`). Each SDK ships its own analyzer rules (for example `CA2026` appeared after 10.0.116), so an unpinned SDK made CI fail on code that built locally. Any other local SDK now refuses to build. To install the pinned one: `curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --version 10.0.405` (installs to `~/.dotnet`; then `export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH`) or use your package manager. To upgrade, change `global.json`, run `dotnet format PersonalSite.slnx --verify-no-changes` and a Release build with `-p:CodeAnalysisTreatWarningsAsErrors=true`, fix any new findings, and commit it all together.
- Keep it dependency-light. Do not add a CLI-parsing or DI framework for this tool.
- Code style is enforced by `.editorconfig` plus the analyzers enabled in `Directory.Build.props` (`AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild`). Local builds only warn; CI fails on any code-analysis (CA) warning, so the build should have none. Style (IDE) preferences are suggestions, not errors.
  - Tune a single rule in `.editorconfig` with a comment saying why; do not disable rules in bulk. Two are off for `tests/**` on purpose: `CA1707` (tests are named `Method_Scenario_Expectation`) and `IDE0130` (test namespaces are short names such as `IngestTests`).
  - Pass an explicit `StringComparison` to `StartsWith`/`EndsWith`/`IndexOf` (`CA1310`), an `IFormatProvider` for interpolated text appended to a `StringBuilder` (`CA1305`), and use cached `LoggerMessage` delegates in `api/` (`ChatLog` in `Program.cs`) instead of calling `LogError` directly (`CA1848`).
  - `tests/shared/*.sample.txt` and `data/index.json` are excluded from formatting in `.editorconfig`: never let tools reformat them.
- Never accept or log an API key. Use `DefaultAzureCredential` only.
- Use the same JSON conventions as the API loader: camelCase keys on write, case-insensitive on read.

## Ask first

- Changing what gets embedded (`EmbedInput`) or what goes into the hash (`ComputeHash`: endpoint, deployment, input): it invalidates every stored vector and changes retrieval quality.
- Changing the `index.json` shape: the API loader has a matching `IndexFile` / `IndexedChunk` model that must change in the same pull request.
- Changing `BatchSize` or retry behaviour, because Azure quotas are involved.
- Upgrading `Azure.AI.OpenAI` or `Microsoft.Extensions.AI.OpenAI` (including from a Dependabot PR): `DescribeAzureFailure` and the exit codes depend on the SDK's exception types, and `SdkIntegrationTests` must still pass without being edited to fit.

## Before finishing

Run `dotnet build PersonalSite.slnx --configuration Release -p:CodeAnalysisTreatWarningsAsErrors=true` (the exact build CI runs: a plain `dotnet build` only warns on analyzer rules that CI treats as errors, which is how "fix CI" commits happen), `dotnet format PersonalSite.slnx --verify-no-changes`, `dotnet test PersonalSite.slnx`, and `--dry-run` and `--check` against `data/`. If you touched `web/`, also run `npm test` and `npm run build` there. If you changed the index format, also run the tool for real and confirm the API still loads the result (`tests/api.tests` does this for the committed index).
If `title`, `text`, `tags`, `related`, `org`, `period`, `source` or `type` of any chunk changed, or a chunk file was renamed, added or removed, re-run ingest and commit `data/index.json` in the same commit. `--check` (and CI) fails until you do. Only chunks whose title or text changed are re-embedded, so metadata-only edits cost no Azure calls but still need the regenerated index.
