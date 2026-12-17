# RAG-ingest

[![CI](https://github.com/felipeberger/RAG-Personal-Website/actions/workflows/ci.yml/badge.svg)](https://github.com/felipeberger/RAG-Personal-Website/actions/workflows/ci.yml)

A small RAG stack for a personal site. The chunk files in `data/` are embedded with Azure OpenAI into `data/index.json` by the ingest tool (`tools/ingest/`). The API (`api/`) loads that index to answer visitor questions, and the web app (`web/`) is the chat UI.

This README only gets you running. **[`AGENTS.md`](AGENTS.md) is the source of truth** for behavior and contracts: validation rules, how re-embedding is decided (the hash), exit codes, the `index.json` format, the API/ingest contract, CI and the test layout.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (LTS).
- For the web app: Node `^20.19 || >=22.12` (see `web/.nvmrc`).
- For embedding (not for validating or checking): an Azure OpenAI resource with an embedding deployment, and the **Cognitive Services OpenAI User** role on it. Authentication is `DefaultAzureCredential`, so `az login` locally; no API keys.

## Configure

Copy `.env.sample` to `.env` (git-ignored) and fill it in, or export the variables yourself:

```bash
az login
export AZURE_OPENAI_ENDPOINT="https://<your-resource>.openai.azure.com/"
export AZURE_OPENAI_EMBEDDING_DEPLOYMENT="<your-embedding-deployment-name>"
```

Use the same endpoint value everywhere you run ingest: it is part of the hash, so changing it re-embeds every chunk.

## Run

```bash
# From the repo root
dotnet run --project tools/ingest -- --dry-run     # validate the chunk files only, no Azure calls
dotnet run --project tools/ingest -- --check       # is data/index.json up to date? no Azure calls, exit 1 if stale
dotnet run --project tools/ingest                  # embed what changed and write data/index.json
dotnet run --project tools/ingest -- --force       # re-embed everything
dotnet run --project tools/ingest -- --verbose     # also list, per chunk, whether it is reused or embedded
```

Options: `--data <dir>`, `--out <file>`, `--endpoint <url>`, `--deployment <name>`, `--dry-run`, `--force`, `--check`, `-v`/`--verbose`, `-h`/`--help`.

`data/index.json` is committed. After editing any chunk file, run ingest and commit the regenerated index in the same change; CI fails until you do. Edits to a chunk's `tags`, `related`, `org` or `period` need the regenerated index but cost no Azure calls.

## Test

```bash
dotnet test PersonalSite.slnx          # ingest tool, API and the ingest/API contract
(cd web && npm test)                   # web app
(cd web && npm run build)              # web type-check and production build
```

## Deploying

Regenerate the index locally whenever the chunk files change, then deploy `data/index.json` with the API. The API needs only the chat and embedding deployments, not the ingest tool, and it refuses to start if its configured embedding deployment differs from the one recorded in the index or if the index is damaged.
