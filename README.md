# KesaraAgent

A self-hosted AI agent that runs on your own Windows PC. You chat with it in a web app or call its REST API. It reads
and edits files in a workspace folder, runs PowerShell commands and scripts on your computer, fetches web pages, and
calls MCP tools. Every change waits for your approval, unless you turn on Auto for a task.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Angular 21](https://img.shields.io/badge/Angular-21-DD0031)
![Warnings are errors](https://img.shields.io/badge/build-warnings%20as%20errors-success)

## Features

| Area | What it does |
|---|---|
| Chat | Conversations with history, live activity (the model's thinking, messages, and each tool step), a context bar per task, a Stop button, and voice input and read-aloud. Chats run side by side; one chat's messages run in order. |
| Tools | Read, search, create, and edit workspace files. Run PowerShell commands (`shell_run`) and `.js`, `.py`, `.sh`, or `.ps1` scripts (`workspace_run`) on this computer. Fetch public web pages. Call tools from configured MCP servers. Keep a per-run `todo` plan, lasting `memory` (`.agent/MEMORY.md`, `.agent/USER.md`), and reusable skills (`.agent/skills/`). |
| Small models | Tool calls written as text are recovered, misspelled tool names are matched, read-only calls run side by side, and a long run is summarized before it outgrows the context window. |
| Approvals | Anything that writes, runs, or sends is held as an approval card. Approve runs it once with the exact arguments, and the agent continues the chat with the result. Auto mode (admin only) runs changes at once and audits each one. |
| Models | Any OpenAI-compatible provider: NVIDIA NIM, OpenRouter, Google Gemini, Ollama (local or tunnelled), and a Hugging Face ZeroGPU Space. Pick a model per chat or let the router choose. Falls back to the next provider on rate limits and errors. Daily token budgets per model. |
| Context | Uses each model's real context window (from Ollama or the provider's model list), trims old turns to fit, and asks once for an answer when a model thinks until the output limit. |
| Tool Forge | Generates a new tool from a description, checks it, and runs its tests in a Docker sandbox with no network. A tool is promoted only after approval. |
| Workflows and schedules | Multi-step plans with retry, resume, and cancel. Cron schedules with templates and a preview of the next runs. |
| Safety | Git checkpoint before every file edit, with restore. Secret-looking environment variables are removed before a command runs. Scoped, revocable API tokens stored as hashes. Append-only audit log of every request and tool call. |
| Operations | Runs with no browser attached. OpenTelemetry traces and metrics with a Grafana dashboard. ntfy alerts. Backups with a restore drill. Windows service runbook. |

## How commands run

Agent commands and scripts run on your computer in Windows PowerShell, in the workspace folder, with network access
and a 10-minute limit. Write the workspace path you want in `AGENT_WORKSPACE`. Without Auto, each command waits for an
Approve click. With Auto on, it runs at once. Turn on Auto only for tasks you trust.

Docker is used for one thing: testing tools that the Tool Forge generated. That code never runs on the host.

## Requirements

- Windows 11
- .NET 10 SDK (pinned in `global.json`)
- Node.js 22 or later, for the web app
- An API key for at least one model provider, or a running Ollama server
- Optional: Docker Desktop, for Tool Forge tests and PostgreSQL

## Quick start

1. Copy `.env.example` to `.env` and fill in at least one provider. For example `OPENROUTER_API_KEY` and
   `AGENT_MODEL`, or `OLLAMA_BASE_URL`. `.env` is git-ignored. Never commit it.
2. Make a login password hash and put it in `.env` with `AGENT_USERNAME`:

   ```powershell
   python scripts/dev/make-password-hash.py
   ```

3. Build the web app. The API serves it from `apps/web/dist`:

   ```powershell
   cd apps/web; npm install; npm run build; cd ../..
   ```

4. Start the API on `http://127.0.0.1:5055`:

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts/dev/run-local-api.ps1
   ```

5. Open `http://127.0.0.1:5055` and sign in.

For web development with live reload, run `npm start` in `apps/web` and open `http://localhost:4200`. It forwards
`/api` to port 5055.

## Configuration

All settings are environment variables. `.env.example` lists every name with a short note.

| Setting | Variables |
|---|---|
| Model providers | `NIM_API_KEY`, `NIM_MODEL`, `OPENROUTER_API_KEY`, `AGENT_MODEL`, `GEMINI_API_KEY`, `GEMINI_MODEL`, `OLLAMA_BASE_URL`, `OLLAMA_MODEL`, `ZEROGPU_SPACE_URL` |
| Context windows | `NIM_CONTEXT_TOKENS`, `OPENROUTER_CONTEXT_TOKENS`, `GEMINI_CONTEXT_TOKENS`, `OLLAMA_CONTEXT_TOKENS` (used only when the provider does not report one) |
| Ollama limits | `OLLAMA_TIMEOUT_SECONDS`, `OLLAMA_MAX_OUTPUT_TOKENS` |
| Agent notes | `workspace/AGENT.md` (lessons added to every run's system prompt, up to 6,000 characters) |
| Agent step limits | `AGENT_MAX_STEPS` (default 6, with approvals), `AGENT_AUTO_MAX_STEPS` (default 20, Auto on); each 1 to 200 |
| Login and API | `AGENT_USERNAME`, `AGENT_PASSWORD_HASH`, `API_TOKEN_HASH` |
| Storage | `AGENT_WORKSPACE` (default `workspace/`), `DATABASE_CONNECTION` (PostgreSQL; SQLite is used when empty) |
| Alerts | `NTFY_TOPIC` |

## API

One versioned REST API under `/api/v1`, with an OpenAPI document in development. Main routes:

| Route | Purpose |
|---|---|
| `POST /api/v1/tasks` | Send a prompt. Needs an `Idempotency-Key` header. Optional `conversationId` and `autoApprove`. |
| `GET /api/v1/tasks/{id}` | Status, answer, activity, and context use. |
| `POST /api/v1/tasks/{id}/cancel` | Stop a queued or running task. |
| `GET /api/v1/approvals`, `POST /api/v1/approvals/{id}/approve` | Review and decide held actions. |
| `GET /api/v1/models` | Models the providers offer, with context size and today's usage. |
| `/api/v1/workspace/*` | Files, search, edits, checkpoints, and restore. |
| `/api/v1/tools`, `/api/v1/workflows`, `/api/v1/schedules` | Tools, plans, and schedules. |
| `/api/v1/audit`, `/api/v1/tokens` | Audit log and API tokens. |

Health checks: `/health/live` and `/health/ready`.

## Project layout

| Path | Purpose |
|---|---|
| `src/Agent.Core` | Domain logic with no framework dependencies: agent loop, tasks, LLM routing, tools, approvals, workflows, Tool Forge. |
| `src/Agent.Infrastructure` | Adapters: EF Core (SQLite and PostgreSQL), OpenAI-compatible client, MCP client, PowerShell runner, git checkpoints, notifications. |
| `src/Agent.Sandbox` | Docker runner for testing generated tools. |
| `src/Agent.Api` | ASP.NET minimal API, auth, background workers, and host for the web app. |
| `src/Agent.Worker` | Generic host for background jobs. |
| `apps/web` | Angular app: chat, approvals, schedules, workspace, tools, and audit pages. |
| `tests/` | xUnit tests per project, architecture rules, and a fake MCP server. |
| `evals/`, `scripts/eval/` | Scripted behaviour checks against a running API. |
| `deploy/` | Observability stack, Cloudflare tunnel example, sandbox notes. |
| `docs/` | Architecture, standards, status, runbooks, and decisions. |

## Development

```powershell
dotnet restore
dotnet build
dotnet test
dotnet format --verify-no-changes
```

The build treats warnings as errors. Web tests: `npm test` in `apps/web`. `Agent.Sandbox.Tests` and the PostgreSQL
parity tests need Docker. Requirement IDs (`FR-x.y`, `NFR-x`) appear in test names and commit messages.

Before you write code, read [docs/standards.md](docs/standards.md). `src/Agent.Core` must not reference ASP.NET,
EF Core, drivers, or SDKs; the architecture tests enforce this.

## Documentation

- [Architecture](docs/architecture.md): every project, layer, data flow, and setting
- [Status](docs/status.md): branches, test results, and open items
- [Standards](docs/standards.md): how code is written and reviewed
- [Stack](docs/stack.md): tools used and their free-tier limits
- [Branch plan](docs/branches.md): build order and gates
- Runbooks: [web UI](docs/runbooks/web-ui.md), [Windows service](docs/runbooks/windows-service.md),
  [backup and restore](docs/runbooks/backup-restore.md), [public access](docs/runbooks/public-access.md)
- [ADRs](docs/adr/): recorded decisions

## Security

- Keys and passwords live only in `.env`. They are never written to code, logs, prompts, or tool output.
- Commands run with your user's rights. Keep Auto off unless you trust the task, and review each approval card.
- Public access is off by default. See the public access runbook before you expose the app.

## License

To be decided before the first public release.
