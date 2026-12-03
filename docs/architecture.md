# KesaraAgent: architecture and file guide

Written for: developers who will read, change, or review this codebase.

This document has two parts:

1. **Hand-written guide** (this section): the architecture, how a request flows through the system, and what each project and folder is for.
2. **Appendix A** (generated, at the end): every tracked file with its line count, its declared types, and its public members. It is produced from the source, so it lists every file. It does not replace reading the code. Line-by-line detail is in the source itself.

Where a claim is not verified from source here, the file is named so you can check it.

---

## 1. What the system is

KesaraAgent is a self-hosted agent that runs on one Windows machine. A user sends a task from a web UI or the API. An LLM plans the work and calls tools: read or search workspace files, edit files, run scripts, or call MCP tools. Anything that changes state (writes, script runs, external calls) is held until a human approves it, unless the owner turns on auto mode for the task (see 3.1). Commands and scripts run on this computer in PowerShell, in the workspace folder (see 3.1). Docker is used only to test generated tools.

Design rules, from `CLAUDE.md` and `docs/standards.md`:

- `src/Agent.Core` has no ASP.NET, EF Core, driver, or SDK references. Architecture tests enforce this (`tests/Agent.Architecture.Tests`).
- Generated tool code is never referenced by a project. It runs only through `Agent.Sandbox`.
- Secrets are never written to code, logs, prompts, or tool output. `.env` (git-ignored) holds them; `.env.example` lists names only.
- Writes and external sends go through the approval policy. Nothing bypasses it. Auto mode is part of that policy: an admin approves every change of one task in advance, and each change is audited as `agent.tool.auto-approved`. Generated tools are tested only in the Docker sandbox and never run on the host.
- Commits and pushes happen only when the owner asks.

---

## 2. Projects (`.NET 10`, `Agent.slnx`)

| Project | Role | Depends on |
|---|---|---|
| `src/Agent.Core` | Domain logic: tasks, the agent loop, LLM routing, tools, workspace, approvals, devices, governance, scheduling, tool forge. Ports (interfaces) for everything external. | Nothing external |
| `src/Agent.Infrastructure` | Adapters for the ports: EF Core persistence, OpenAI-compatible LLM client, MCP client, git checkpoints, Roslyn compiler, DPAPI device vault, HTTP device transport, ntfy notifier, in-memory task queue. | Core, EF Core, Npgsql, MCP SDK, Data Protection |
| `src/Agent.Sandbox` | Runs the tests of generated tools in Docker (`--network none`, `--read-only`, `--cap-drop ALL`, `--user 1000:1000`). | Core |
| `src/Agent.Api` | ASP.NET minimal API, auth, endpoints, background workers, and the Angular app's host. | Core, Infrastructure, Sandbox |
| `src/Agent.Worker` | Generic .NET host (`Host.CreateApplicationBuilder`). Currently a placeholder with no workers registered. | Hosting |
| `apps/web` | Angular 21 single-page app (standalone components, signals). | Talks to the API over HTTP |
| `tests/*` | xUnit tests per project, plus `Agent.Fake.Mcp` (a fake MCP server used by tests) and `Agent.Sandbox.Tests` (needs Docker). | |

Sandbox note: `src/Agent.Sandbox` is referenced by `Agent.Api`, but the tool code it runs is never referenced by any project.

---

## 3. Layers inside `Agent.Core`

Each folder is one concern. Ports are interfaces that Infrastructure implements.

### 3.1 `Agent/`: the agent loop
- `AgentLoop.cs`: the core loop. Sends the conversation and tool list to the model, executes read-only tool calls at once, and holds write or external calls for approval. Runs at most 6 steps by default (`MaxSteps`); `AgentStepLimits` (from `Agent:Steps:Approval` and `Agent:Steps:Auto`, each 1 to 200) can change both limits. Notes (FR-5.3): when the workspace has an `AGENT.md` file, its text (up to 6,000 characters) is added to the system prompt of every run, so lessons from earlier runs carry over. A missing file adds nothing; the agent can propose edits to it like any other workspace file. At the step limit it asks the model once more, with no tools run, to say what it did and what is left, and returns that after "I reached the step limit." Its `SystemPrompt` tells the model to call `workspace_list` before saying a file is missing, and to use `workspace_run` for scripts. Also defines `AgentRunResult`, `HeldCall`, and `AgentToolActions`.
- Auto mode (FR-1.7): a task submitted with `autoApprove: true` (admin scope only; the chat page has an Auto toggle, off by default) runs write and external calls at once instead of holding them. Each one is audited as `agent.tool.auto-approved`, the system prompt tells the model that changes run at once, and the run gets 20 steps by default (`AutoMaxSteps`, or `Agent:Steps:Auto`). The flag is stored on the task (`AutoApprove` column, migration `AddTaskAutoApprove`).
- Commands run on this computer (FR-1.7): `shell_run` and `workspace_run` always run through `Agent.Infrastructure/Shell/HostShellRunner` (Windows PowerShell, working folder = workspace root, network on, 10-minute limit, process tree killed on timeout). `shell_run` takes any PowerShell command, and `workspace_run` runs `.js`, `.py`, `.sh`, and `.ps1`. Environment variables that look like secrets (names with KEY, TOKEN, SECRET, PASSWORD, CREDENTIAL, CONNECTIONSTRING, or starting with `Agent__` / `ConnectionStrings__`) are removed from the command's environment. Both tools are Write side effects, so without auto mode every call is held until a person approves it. The system prompt tells the model it runs PowerShell on the person's computer and to use `-LiteralPath`. The old `RealMachine` task column is kept but no longer read. `GovernedCommandService` (the workspace command API) still applies `CommandPolicy` before it runs a command on the host.
- Harness for small local models (FR-4.3, FR-11.1 to FR-11.3; modeled on the Nous Hermes Agent harness):
  - `ToolCallRepair`: a tool call written as text (`<tool_call>{...}</tool_call>`, a fenced JSON block, or a bare JSON object) becomes a real call, but only when it names an offered tool. Misspelled names (case, dashes, a `functions.` prefix) are matched to the offered tool. An unknown name gets "Did you mean ...", and missing inputs get the tool's full input list. Answers from a chat-only model are left alone.
  - Read-only calls in one answer run side by side (at most 4 at once); results and audit entries keep call order. Anything else runs one at a time as before.
  - `ContextCompactor`: when the last call used half the context window or more, the turns between the request and the newest ~6 turns are replaced by a structured summary (Goal, Progress, Key decisions, Relevant files, Next steps, Critical context) written by one extra model call without tools. The tail never starts on a tool result. A later compaction updates the earlier summary. If the summary call fails, a list of the tool calls made takes its place. The router's own trimming of old tool output (`LlmRouter.FitToContext`) still runs on every call.
  - `TodoList`: the `todo` tool, kept by the loop for one run (no registry entry, no data change). The compactor carries the list through compaction.
  - Step budget: when the limit is 4 or more, the last tool result of the final two rounds says how many steps are left.
  - System prompt order: stable instructions first, then `AGENT.md` notes, memory, the skill index, and the time, so a local server can reuse its prompt cache.
  - `Memory/MemoryStore` and `MemoryToolProvider` (`memory` tool, Write): `.agent/MEMORY.md` (2,200 characters) and `.agent/USER.md` (1,375), entries split by a `§` line, actions add, patch, and remove. A snapshot with a fill gauge goes into the system prompt at the start of each run. Entries with invisible characters or that look like secrets are refused.
  - `Skills/SkillLibrary` and `SkillToolProvider`: skills in `.agent/skills/<name>/SKILL.md` with `name` and `description` front matter. `skills_list` and `skill_view` (optional `file` inside the skill folder) are read-only; `skill_manage` (create, patch, delete) is a Write. Only names and descriptions go into the prompt (up to 3,000 characters).
  - Memory and skill writes are Write side effects, so they are held for approval unless Auto is on.
- `AgentToolActions.DecideAsync`: runs after a human decides on an `agent.tool` approval. On approval it executes the held tool, then posts a continuation task (`approval-<id>` key, same conversation) that tells the model the result. On rejection it posts the continuation with the rejection.

### 3.2 `Tasks/`: chat and background work
- `AgentTask.cs`, `AgentTaskStatus.cs`: a task (prompt, status, result, error, timestamps, `ConversationId`). Statuses: Queued, Running, WaitingApproval, Done, Failed, Cancelled.
- `TaskService.cs`: `SubmitAsync` enforces idempotency (same key returns the existing task). `CancelAsync` stops a task (FR-8.5): a queued task becomes Cancelled at once; a running one is cancelled through `TaskCancellations` (its model call or PowerShell command is stopped) and the processor marks it Cancelled with the result "Stopped.". Also `GetAsync`, `ListAsync`, and a store health check.
- `TaskCancellations.cs`: the stop switch of each running task. `TaskRunGate.cs`: runs tasks from different chats side by side (4 at once by default); tasks of one chat run in order.
- `TaskProcessor.cs`: runs one task. It builds history from completed tasks in the same conversation (`MaxConversationTasks = 100`, `MaxHistoryTurns = 10`, answers cut to `MaxAnswerCharacters = 2000`). It then calls `AgentLoop` and saves the result. If approvals are pending, the reply ends with `Waiting for approval: <ids>`. If the final answer came from the offline fallback (`LlmRouter.OfflineProfileId`), the task is saved as Failed with error `NoModelAnswered`, keeping the offline text as its result, because no model did the work. The result then ends with "What happened:" and one line per model that failed (`ModelAnswer.Failures`, codes such as `ollama-main:Unavailable` or `openrouter-main:budget-exhausted`, turned into sentences by `Llm/ModelFailureText`). Provider messages are never shown.
- `TaskRecovery.cs`: at startup, re-queues tasks left in Queued or Running, so a restart loses nothing.
- `ITaskStore.cs`, `ITaskDispatcher.cs`: ports for storage and for the queue.

### 3.3 `Llm/`: model access
- `ChatTypes.cs`: `ModelTool`, `ModelToolCall`, `ChatTurn` (role, content, tool calls, tool call id), `ChatReply`.
- `IModelProvider.cs`: one provider (for example NVIDIA NIM). Defines `ProviderReply`, `ProviderFailureKind`, `ProviderException`, and `LlmUnavailableException`.
- `LlmRouter.cs`: the only path to models. For each call it picks an eligible profile (enabled, tool-calling if needed, enough context), checks the daily token budget, and retries transient failures with backoff up to `MaxAttempts` (clamped 1..5). It falls back to the next profile. It raises a quota alert once per profile per day when usage passes 80%. It also estimates tokens (`length / 4`). When a conversation is longer than a profile's context, `FitToContext` replaces older tool results with a short note, oldest first, keeping the newest round of results and every user and assistant turn; if that is still too long, the profile is skipped and `context-too-long` is recorded. When `IModelCapabilities.ContextWindowAsync` reports the model's window (`ProviderModelCapabilities`: for Ollama, `context_length` of the loaded model in `/api/ps`, else a `num_ctx` parameter; for a hosted model, its entry in the provider's `/models` list, which OpenRouter fills as `context_length`), that window replaces the configured size and a quarter of it is kept for the answer. The character estimate is also scaled per profile by the prompt tokens the provider reported on the last call (1x to 3x), because code, paths, and command output take more tokens per character than prose.
- `LlmTypes.cs`: `ModelProfile` (id, provider, model, tool-calling flag, context size, daily budget, enabled, max attempts), `LlmRequest`, `LlmResponse`.
- `IUsageLedger.cs`, `IQuotaAlerts.cs`: ports for usage tracking and alerts. `UnmeteredProviders` lists keyless providers (local Ollama), whose models have no daily budget.
- `../Ports/ILlmClient.cs`: the interface `AgentLoop` uses. `ModelAnswer` carries text, tool calls, token counts, the profile id, the model's reasoning when the provider returns it (`reasoning` or `reasoning_content`), the profile's context size, and whether `FitToContext` had to shorten the conversation.
- `../Agent/AgentActivity.cs`: collects the steps of one run (thinking, text said beside tool calls, and tool calls with their outcome) and the latest context use. Long text is capped, file content is shown only by its length, and at most 150 steps are kept. `AgentLoop.RunAsync` reports a snapshot after each model answer and tool call through `onProgress`; `TaskProcessor` saves it on the task, so the chat page shows the steps and a context bar while the task runs. `GET /api/v1/models` also returns each model's tokens used today and its daily budget (null when unlimited).

### 3.4 `Workflows/`: tool registry and multi-step plans
- `ToolRegistry.cs`: merges every `IToolProvider` (workspace tools, the run tool, MCP tools) into one catalog. `Find`, `List`, and `InvokeAsync`.
- `IWorkflowPorts.cs`: `IToolCatalog`, `IToolListing`, `IToolInvoker`, `IWorkflowStore`.
- `WorkflowTypes.cs`: `WorkflowPlan`, `WorkflowStep`, `ToolDescriptor` (name, side effect, required inputs, description), `RunStatus`, `StepStatus`, `StepRecord`, `WorkflowRun`.
- `PlanValidator.cs`: checks a plan against the catalog. `NeedsApproval` is true if any step is not read-only.
- `WorkflowService.cs` and `WorkflowRunner.cs`: submit, run step by step, pause for approval, resume after decision, cancel. Step inputs can reference earlier steps' outputs (`ResolveInputs`). Output is truncated before it is stored.

### 3.5 `Workspace/`: files the agent can use
- `IWorkspaceFileSystem.cs`: port for file access.
- `PathGuard.cs`: resolves a relative path inside the workspace root and throws `PathOutsideWorkspaceException` for anything that escapes it.
- `WorkspaceService.cs`: `ReadAsync`, `ListFilesAsync`, `SearchAsync` (returns `SearchHit`), `CreateAsync` (never overwrites), and `EditAsync` (search-and-replace, returns a diff, and checkpoints first when checkpoints are configured).
- `PatchApplier.cs`: applies a single search/replace and builds a unified diff. `PatchException` on no match or multiple matches.
- `WorkspaceToolProvider.cs`: exposes `workspace_list`, `workspace_read`, `workspace_search` (ReadOnly), and `workspace_edit`, `workspace_create`, `workspace_delete`, `workspace_move` (Write) as tools. Delete and move take a checkpoint first and report its id. They work on any file type; moving onto a folder (or a path ending in `/`) puts the file inside it. They refuse anything inside `.git`, `bin`, `obj`, `node_modules`, or `.vs` (FR-3.5). The list shows text files only. Output is truncated.
  - `workspace_read` takes optional `offset` and `limit` (lines). A file longer than the output cap comes back in parts of whole lines, with a note such as `[Lines 1-311 of 2000. To read more, call workspace_read with offset 312.]`. `workspace_search` shows the first 20 matches and, when there are more, the total and the match count per file, so a count is never taken from a cut-off list.
  - Tools may declare optional inputs (`ToolDescriptor.OptionalInputs`, `ModelTool.OptionalInputs`); providers list them as properties but not as required.
  - When a tool fails, `AgentLoop` tells the model the reason through `Agent/ToolErrorText`: messages the app writes (a search text that does not match, a file that already exists) are passed on, messages with machine paths are replaced, and the audit log records the exception type only.
- `Tools/GeneralToolProvider.cs`: exposes `time_now` (ReadOnly, UTC clock), `web_fetch` (ExternalSend, fetches a page through `IWebFetcher`), and `shell_run` (Write, runs a PowerShell command on this computer in the workspace folder).
- `Web/IWebFetcher.cs`: port for reading a page as text. The adapter is in Infrastructure (see 4.8).
- `WorkspaceRunToolProvider.cs`: exposes `workspace_run` (Write). `BuildCommand(path)` allows only `.js` (node), `.py` (python3), and `.sh` (sh), with a path matching `^[A-Za-z0-9_][A-Za-z0-9_./-]{0,200}$`, no `..`, and no leading `/`. It runs through `IShellRunner` with a 60-second timeout.
- `IWorkspaceCheckpoints.cs`, `CheckpointRestoreActions.cs`: create, list, and restore git checkpoints. Restoring needs approval (`workspace.restore`), and the current state is checkpointed first.

### 3.6 `Approvals/`: the human gate
- `ApprovalRequest.cs`, `ApprovalStatus.cs` (Pending, Approved, Rejected, Expired, Executed, Failed), `IApprovalStore.cs`.
- `ApprovalDecisionRouter.cs`: the single place a decision is routed. It dispatches by `Kind`: `command`, `workflow.plan`, `tool.promote`, `device.command`, `agent.tool`, `workspace.restore`. Approvals expire after 24 hours.

### 3.7 `Governance/`: shell command policy
- `CommandPolicy.cs` (in `Shell/`): classifies a command as Allowed, Denied, or RequiresApproval. Returns a `CommandDecision` with a reason.
- `GovernedCommandService.cs`: runs a command through the policy. Allowed commands run, denied ones throw `CommandNotAllowedException`, and the rest are held as approvals (`command` kind). `CommandSubmission` is either `CommandExecuted` or `CommandPending`.

### 3.8 `Devices/`: home-network hardware nodes
- `DeviceTypes.cs`: `DeviceManifest` (id, name, endpoint, capabilities), `DeviceCapability` (name, action, `SafetyTier`), `DeviceNotFoundException`, `DeviceTransportException`.
- `DeviceRegistry.cs`: `Validate` checks ids and names against patterns. `NewCredential()` makes 32 random bytes, base64url-encoded.
- `IDevicePorts.cs`: `IDeviceStore` (stores the manifest and the protected secret), `IDeviceVault` (Protect and Unprotect), `IDeviceTransport` (sends a capability call with the credential).
- `DeviceCommandService.cs`: `RequestAsync` and `DecideAsync`. A device call is either executed or held as a `device.command` approval. A device with no credential is refused ("The device has no credential. Register it again."). The credential is unprotected only at the moment of sending.

### 3.9 `ToolForge/`: generated tools
- `ToolTypes.cs`: `SideEffect`, `ToolSpec` (validated), `GeneratedTool` (source and test source), `PromotionTier` (anything not ReadOnly requires approval).
- `LlmToolGenerator.cs`: asks the model for C# source and tests from a spec. `BuildPrompt` is public, and `ToPascalCase` names the class.
- `StaticChecks.cs`: rejects generated code that matches forbidden patterns (`Violations`).
- `ToolForgeService.cs`: `ForgeAsync` generates, checks, tests in the sandbox, and then either holds for approval (`tool.promote`) or promotes. `DecideAsync` promotes or rejects. Outcomes: `Promoted`, `PendingApproval`, `Rejected`.
- `IToolPorts.cs`: `IToolGenerator`, `IToolCompiler`, `IToolTestRunner`, `IToolRepository`, `IToolHistory`.

### 3.10 `Headless/`: running without a person at the screen
- `Scheduling.cs`: `Schedule`, `CronPreview` (parses a cron expression and lists the next runs), `IScheduleStore`, `IScheduledJobRunner`, and `SchedulerService.TickAsync`, which runs due jobs.
- `ScheduleTemplates.cs`: built-in schedule templates (id, name, cron, prompt).
- `SafeMode.cs`: `SafeModeController` counts consecutive model failures. At the threshold it enters safe mode and notifies, which blocks tool promotion (`AllowsPromotion`). It leaves safe mode on success.

### 3.11 `Security/`, `Audit/`, `Notifications/`, `Sandbox/`, `Ports/`
- `Security/ApiTokens.cs`: `ApiTokenRecord`, `IApiTokenStore`, `ApiTokenService` (creates a token and returns the raw value once; stores only a hash, via `Hash`).
- `Audit/AuditEntry.cs`, `IAuditLog.cs`: every action writes an audit row with actor, action, target, result, and trace id.
- `Notifications/INotifier.cs`: port for alerts (ntfy in Infrastructure).
- `Sandbox/ISandboxRunner.cs`: `SandboxRequest` and `SandboxResult` (exit code, stdout, stderr, timed out).
- `Shell/IShellRunner.cs`: `ShellRequest`, `ShellResult`, `ShellKind`.
- `Ports/ILlmClient.cs`: described in 3.3.

---

## 4. `Agent.Infrastructure`: the adapters

- `ServiceCollectionExtensions.cs`: `AddAgentInfrastructure` wires everything. The database is PostgreSQL (Npgsql) or SQLite, chosen by `DatabaseOptions`. Singletons include `EfTaskStore`, `ChannelTaskDispatcher`, `TaskService`, `TaskProcessor`, the LLM router, `LocalWorkspaceFileSystem`, `GitWorkspaceCheckpoints`, the EF stores, `DataProtectionDeviceVault`, `RoslynToolCompiler`, and the tool repository and history. Providers come from `ProviderOptions` (base URL, API key variable). Each model profile comes from `ModelProfileOptions`.
- `HeadlessServiceCollectionExtensions.cs`: `AddAgentHeadless` registers scheduling, safe mode, and the ntfy notifier (or `NullNotifier` when no topic is set).

### 4.1 Persistence (`Persistence/`)
- `AgentDbContext.cs`: DbSets for tasks, usage, audit, approvals, schedules, API tokens, workflow runs, workflow steps, and devices.
- `*Row.cs`: database row shapes, kept separate from the domain records. `TaskRow` has `ConversationId`; `DeviceRow` has `ProtectedSecret`.
- `Ef*Store.cs`: one store per port. `EfTaskStore` handles idempotency and conversation listing.
- `DatabaseInitializer.cs`: on SQLite (dev and tests) it calls `EnsureCreated`. On PostgreSQL the EF migrations in `Persistence/Migrations/` are applied. Migrations include `AddTaskConversation` and `AddDeviceSecret`.
- `DatabaseOptions.cs`: the connection string and provider.
- `AgentDbContextFactory.cs`: design-time factory so `dotnet ef` can create migrations.

Schema change rule (from `CLAUDE.md`): on SQLite, delete the local `agent.db` after a schema change, because `EnsureCreated` does not alter existing tables.

### 4.2 LLM (`Llm/`)
- `OpenAiCompatibleProvider.cs`: one class for every OpenAI-compatible API. Sends a `WireRequest` with lowercase JSON names (the APIs reject PascalCase), `tool_choice: auto`, and tools. Parses `tool_calls` and usage. Wire records and response classes are at the bottom of the file. When a reply stops at the answer limit with no answer (the model thought until the limit) or with a tool call cut off mid-arguments, it asks once more with the end of the model's notes and `AnswerNowPrompt`, and adds both calls' tokens. Any other empty reply, or a second empty one, is an `Unavailable` failure.
- Streaming (FR-5.2): `OpenAiCompatibleProvider` asks for `stream: true` with `stream_options.include_usage` and reads the server-sent events as they arrive (text, thinking, tool call pieces by index, usage). It reports the reply so far about once a second through `Core/Llm/ModelReplyWatch` (an `AsyncLocal` observer). `AgentLoop` shows it as a live step (`AgentActivity.SetLive`) that the finished answer replaces, so a slow model's thinking appears while it works. A server that answers a streamed request with 400 or 422 is asked again without streaming; when that works, streaming stays off for that server. A plain JSON reply is still read as before.
- `OfflineModelProvider.cs`: id `offline`. A last-resort provider that needs no network and no key. It keeps the system finishing tasks when every hosted provider is down or over budget (FR-4.4). It does not reason; it reports. A task that ends with its answer is marked Failed, not Done. `OpenAiCompatibleProvider` also treats a tool call whose arguments are cut off (not valid JSON) as an Unavailable failure, so the router falls back instead of crashing.
- `EfUsageLedger.cs`: daily token totals per profile.
- `ProviderOptions.cs`, `ModelProfileOptions.cs`: configuration shapes bound from `appsettings` or environment variables.

### 4.3 Workspace (`Workspace/`)
- `LocalWorkspaceFileSystem.cs`: reads and writes the real folder. Only files with a known text extension are listed (`TextExtensions` includes `.js .mjs .ts .py .html .css .csv .toml .ini .log`, plus `.md`, `.txt`, and similar). Excluded folders are skipped. `CreateTextAsync` refuses to overwrite.
- `GitWorkspaceCheckpoints.cs`: checkpoints are commits under `refs/agent/checkpoints/*`. It uses a private `GIT_INDEX_FILE`, so the user's own index is untouched. Restore runs `read-tree` and `checkout-index`. `CommitIdPattern` validates ids.

### 4.4 Tool forge (`ToolForge/`)
- `RoslynToolCompiler.cs`: compiles generated source with Roslyn and returns errors.
- `FileToolRepository.cs`: writes promoted tools into the tools folder.
- `GitToolHistory.cs`: commits promoted tools to git.
- `PromotedToolIndex.cs`: lists promoted tools under `tools/generated` (shown in the UI's Tools page).

### 4.5 MCP (`Mcp/`)
- `McpServerOptions.cs`: server name, command, arguments, the environment scopes to pass through, and declared tools (name, side effect, required inputs, description).
- `McpToolGateway.cs`: starts each configured MCP server process, lists its tools, and exposes them as `IToolProvider`. Servers that fail to start are recorded in `UnavailableServers` and skipped. `ServerEnvironment` passes only the scoped environment variables to each server. Disposal stops the processes.

### 4.6 Devices (`Devices/`)
- `DataProtectionDeviceVault.cs`: ASP.NET Data Protection, purpose `Agent.Devices.Credentials`. Credentials are encrypted at rest with DPAPI on Windows.
- `HttpDeviceTransport.cs`: POSTs to `{endpoint}/{action}` with `Authorization: Bearer <credential>`. Errors become `DeviceTransportException` with no response body in the message.

### 4.8 Web (`Web/`)
- `HttpWebFetcher.cs`: implements `IWebFetcher` for the `web_fetch` tool. It accepts only `https` on the default port, and refuses any host that resolves to a loopback, private, link-local, multicast, or CGNAT address (IPv4 and IPv6). It does not follow redirects, accepts only `text/*` and `application/json`, reads at most 1 MB, and strips scripts, styles, and tags from HTML. A DNS check happens before the request, so a hostname that changes its address between the check and the request is not fully covered.

### 4.7 Queue and notifications
- `Queue/ChannelTaskDispatcher.cs`: an in-memory `Channel<Guid>`. Task ids are queued, and the worker dequeues them. Queued tasks survive a restart through `TaskRecovery`, not through the channel.
- `Notifications/NtfyNotifier.cs`: sends alerts to an ntfy topic. `NullNotifier` is used when no topic is set.
- `Notifications/NotifierQuotaAlerts.cs`: turns a quota event into a notification.
- `Notifications/TaskJobRunner.cs`: runs a due schedule by submitting its prompt as a task.

---

## 5. `Agent.Sandbox`

- `DockerSandboxRunner.cs`: runs a container per request with `--network none`, `--read-only`, `--cap-drop ALL`, `--user 1000:1000`, and a timeout. Output is captured and truncated. Cleanup ignores files the container owned (tests hit this on Windows).
- `SandboxToolTestRunner.cs`: runs the tests of a generated tool inside the sandbox before promotion.

---

## 6. `Agent.Api`: the HTTP host

### 6.1 Startup (`Program.cs`)
1. Configuration: `appsettings`, environment variables (prefix `Agent__`), and user secrets.
2. Database: `AddAgentInfrastructure`, plus `AddAgentHeadless`.
3. Auth: `ApiTokenAuthenticationHandler` (bearer tokens, hashed in the database, scoped, revocable).
4. Hosted services: `TaskWorker` (task processing) and `SchedulerWorker` (cron ticks).
5. Middleware: `ApiAuditMiddleware` writes an audit row for each request.
6. Endpoints (section 6.3).
7. Health: `/health/live` (always OK) and `/health/ready` (checks the task store).
8. OpenAPI document (`MapOpenApi`) in development.

### 6.2 Auth
- `Auth/ApiTokenAuthenticationHandler.cs`: reads `Authorization: Bearer`, hashes it, looks it up, and rejects revoked tokens (logged). Defines `ApiScopes` (the scope names) and `ApiPolicies` (scope requirements per endpoint group).
- `Endpoints/TokenEndpoints.cs`: create (returns the raw token once), list, revoke.

### 6.3 Endpoints

| File | Routes |
|---|---|
| `TaskEndpoints.cs` | `POST /api/v1/tasks` (requires `Idempotency-Key`; body `prompt`, optional `conversationId` and `autoApprove`), `GET /api/v1/tasks`, `GET /api/v1/tasks/{id}`, `POST /api/v1/tasks/{id}/cancel` (200 Cancelled, 202 stopping, 404, 409 finished) |
| `ApprovalEndpoints.cs` | `GET /api/v1/approvals?status=`, `GET /api/v1/approvals/{id}`, `POST /api/v1/approvals/{id}/approve`, `POST /api/v1/approvals/{id}/reject` (all decisions go through `ApprovalDecisionRouter`) |
| `WorkspaceEndpoints.cs` | `GET /api/v1/workspace/files/{*path}`, `GET /api/v1/workspace/search`, `POST /api/v1/workspace/edits`, `POST /api/v1/workspace/commands`, `GET /api/v1/workspace/checkpoints`, `POST /api/v1/workspace/checkpoints/{id}/restore` |
| `WorkflowEndpoints.cs` | `POST /api/v1/workflows`, `GET /api/v1/workflows/{runId}`, `POST /api/v1/workflows/{runId}/cancel` |
| `ToolEndpoints.cs` | `GET /api/v1/tools`, `GET /api/v1/tools/generated`, `POST /api/v1/tools/forge` |
| `DeviceEndpoints.cs` | `POST /api/v1/devices` (returns the credential once in `DeviceRegistrationResponse`), `GET /api/v1/devices`, `GET /api/v1/devices/{id}`, `POST /api/v1/devices/{id}/commands` |
| `ScheduleEndpoints.cs` | `POST /api/v1/schedules/preview`, `POST /api/v1/schedules`, `GET /api/v1/schedules`, `GET /api/v1/schedules/templates` |
| `AuditEndpoints.cs` | `GET /api/v1/audit?limit=` |
| `TokenEndpoints.cs` | `POST /api/v1/tokens`, `GET /api/v1/tokens`, `POST /api/v1/tokens/{id}/revoke` |

Request and response records (for example `SubmitTaskRequest`, `TaskResponse`, `ApprovalResponse`) are declared at the bottom of each endpoint file.

### 6.4 Workers
- `Workers/TaskWorker.cs`: on start runs `TaskRecovery`, then loops: dequeue a task id and start it through `TaskRunGate`, so chats run side by side and one chat's tasks stay in order. Failures are logged and the loop continues.
- `Workers/SchedulerWorker.cs`: ticks the scheduler on an interval and logs how many jobs ran.

### 6.5 Observability
- OpenTelemetry metrics and traces, exported to the collector in `deploy/observability/otel-collector.yaml`, scraped by Prometheus (`prometheus.yml`), and shown in Grafana (`grafana/dashboards/agent-overview.json`). Use `dotnet_gc_last_collection_heap_size_bytes` for the GC heap panel and `http_server_request_duration_seconds_*` for latency.

### 6.6 Sync between the API and the web app
- The web app calls `/api/v1/...` with a relative base path. In development, `apps/web/proxy.conf.json` forwards those calls to the API on port 5055.

---

## 7. `apps/web`: the Angular app

- `main.ts`, `app.config.ts`, `app.routes.ts`: bootstrap, providers (HTTP client with the auth interceptor), and routes: login, tasks (chat), approvals, schedules, workspace, tools, audit. `guard.ts` (`authGuard`) protects the routes.
- `app.ts`, `app.html`: the shell. When signed in it shows the sidebar (Chat, Approvals, Schedules, Workspace, Tools, Audit, Sign out). When signed out it shows only the login page.
- `core/api.ts`: the typed `AgentApi` client and the interfaces (`TaskView`, `ApprovalView`, `AuditView`, `ToolView`, `GeneratedToolView`, `ScheduleView`). `describeError` turns HTTP errors into short messages and never shows response bodies.
- `core/auth.ts` (`AuthStore`): stores the token in sessionStorage. It currently has a **temporary local-development token fallback** that must be removed before any real deployment, along with the uncommitted `core/dev-token.ts`.
- `core/auth.interceptor.ts`: adds the bearer token to API calls.
- `core/markdown.ts`: renders model replies as Markdown and sanitizes the HTML with DOMPurify.
- `core/speech.ts`: browser speech recognition and speech synthesis, with feature detection.
- `pages/tasks/tasks.ts` (the chat page):
  - Sidebar of chats, grouped by `ConversationId`, newest first. Titles come from the first prompt (48 characters). The sidebar can be hidden with the ☰ button; the choice is saved in `localStorage` (`agent.history`).
  - Messages of the open chat. User prompts appear as bubbles. Continuation prompts ("The change you proposed...") show as "Approved change applied. The agent is continuing."
  - Approval cards inside the reply. Approve and Reject call the approvals API.
  - "Waiting for approval" lines are removed from the displayed text.
  - The page polls tasks and approvals every 2 seconds.
  - The current conversation id is kept in sessionStorage (`agent.conversation`), so a reload keeps the chat.
- `pages/approvals`, `pages/schedules`, `pages/workspace`, `pages/tools`, `pages/audit`, `pages/login`: one component per page, each calling `AgentApi`.
- `styles.css`: design tokens on `:root` (dark by default, light with `data-theme="light"`), the app shell grid, panels, buttons, the approval card, and Markdown styles. Responsive below 720px.
- Tests: `*.spec.ts` (Vitest) for the core helpers and the speech code. `e2e/agent.spec.ts` is a Playwright test.

---

## 8. Data flow: one chat message

1. **Browser.** `tasks.ts` `submit()` calls `AgentApi.submitTask(prompt, Idempotency-Key, conversationId)`.
2. **API.** `TaskEndpoints.SubmitAsync` calls `TaskService.SubmitAsync`. A new task is saved as Queued with its `ConversationId`. The same idempotency key returns the existing task.
3. **Queue.** `ChannelTaskDispatcher` queues the id. `TaskWorker` dequeues it.
4. **Processing.** `TaskProcessor` marks the task Running, loads up to 10 earlier exchanges from the same conversation, and calls `AgentLoop.RunAsync`.
5. **Model.** `AgentLoop` sends: system prompt, history, prompt, and the tool list from `ToolRegistry`. `LlmRouter` picks a profile (NIM first, then OpenRouter), checks budget, and calls `OpenAiCompatibleProvider`.
6. **Tool calls.**
   - ReadOnly: executed now. The result is added as a tool message and the loop continues (up to 6 steps by default, 20 in Auto).
   - Write or external: held. An `agent.tool` approval is created (24-hour expiry), and the reply says `Waiting for approval: <id>`.
7. **Reply.** No more tool calls means the final text. `TaskProcessor` saves it as Done. Any pending approval ids are appended to the text.
8. **Approval.** The chat page shows an approval card. Approve calls `ApprovalDecisionRouter` → `AgentToolActions.DecideAsync`, which runs the tool (for example `workspace_create` writes the file, or `workspace_run` runs the script on this computer).
9. **Continuation.** `AgentToolActions` submits a task with key `approval-<id>` in the same conversation. The model writes a short follow-up, which appears in the chat.
10. **Audit.** Every step writes to the `audit` table with the trace id. Token counts go to `usage`. Decisions go to `approvals`.

### Script run (`workspace_run`)
Path check (`BuildCommand`) → approval (Write side effect, skipped in auto mode) → `HostShellRunner` → PowerShell in the workspace folder (10-minute limit) → output "Exit code N." plus stdout and stderr → result returned to the model.

---

## 9. Configuration

| Setting | Where | Notes |
|---|---|---|
| Providers and keys | `.env` → `scripts/dev/run-local-api.ps1` | `NIM_API_KEY`, `NIM_MODEL`, `OPENROUTER_API_KEY`, `AGENT_MODEL`. Keys are read from environment variables, not stored in config. |
| Model tool calling | `SUPPORTS_TOOLS` (default true) | Sets `Agent__ModelProfiles__<n>__SupportsToolCalling` |
| Workspace folder | `AGENT_WORKSPACE` (default `workspace/`) | `Agent__WorkspaceRoot` |
| Agent step limits | `AGENT_MAX_STEPS` (default 6), `AGENT_AUTO_MAX_STEPS` (default 20) | `Agent__Steps__Approval`, `Agent__Steps__Auto`. Values are kept between 1 and 200. |
| API token | `API_TOKEN_HASH` | `Agent__ApiTokenSha256`. Only the hash is configured; the raw token is never stored. |
| Database | `DatabaseOptions` | PostgreSQL in production, SQLite in development and tests |
| Notifications | ntfy topic (headless options) | Empty topic means no alerts are sent |
| Tool and model budgets | `ModelProfileOptions` | `DailyTokenBudget` (when not set: 100,000 for a provider with an API key; unlimited for a provider with no key, such as local Ollama), `ContextTokens` (default 8000), `MaxAttempts` (default 1) |
| MCP servers | `McpServerOptions` | Command, arguments, scopes, declared tools |

`.env.example` lists the names only. Never put values in it.

---

## 10. Tests

- `tests/Agent.Core.Tests`: domain logic. Uses fakes in `Fakes/` (in-memory stores, fake LLM, fake shell).
- `tests/Agent.Infrastructure.Tests`: adapters, including git checkpoints (real git repo in a temp folder), the OpenAI wire format, and the file system.
- `tests/Agent.Api.Tests`: endpoints through `WebApplicationFactory`.
- `tests/Agent.Architecture.Tests`: NetArchTest rules (Core has no framework references).
- `tests/Agent.Sandbox.Tests`: needs Docker. Skipped on Windows CI, along with `PostgresParityTests` and a few shell-dependent tests (see `.github/workflows/ci.yml`).
- `tests/Agent.Fake.Mcp`: a small MCP server for gateway tests.
- Requirement ids (`FR-x.y`, `NFR-x`) appear in test names and commit messages.

Commands (from `CLAUDE.md`): `dotnet restore`, `dotnet build` (warnings are errors), `dotnet test`, `dotnet format --verify-no-changes`, `dotnet list package --vulnerable --include-transitive`. Web: `npm test` and `ng build --configuration production` in `apps/web`.

---

## 11. CI, security, and operations

- `.github/workflows/ci.yml`: build and test on Linux (full suite) and Windows (filtered). Pre-pulls sandbox images with retries.
- `.github/workflows/security.yml`: Gitleaks (secrets), Trivy (dependencies and Dockerfiles), SBOM.
- `.github/workflows/codeql.yml`: CodeQL analysis.
- `.github/pull_request_template.md`: PR checklist.
- `renovate.json`: dependency update bot. Package versions are pinned in `Directory.Packages.props`.
- `deploy/cloudflared/config.example.yml`: tunnel example. Public access is off by default.
- `deploy/observability/docker-compose.yml`: the collector, Prometheus, and Grafana stack.
- `scripts/ops/backup.sh`, `prune-backups.sh`, `restore-drill.sh`: backup and restore. See `docs/runbooks/backup-restore.md`.
- `docs/runbooks/windows-service.md`: running the API as a Windows service.
- `docs/runbooks/web-ui.md`, `public-access.md`: UI and access notes.
- `docs/adr/0001-dotnet-stack.md`: why .NET.
- `docs/status.md`: branch table, test results, and open items. `docs/branches.md`: the branching plan.
- `scripts/eval/run-evals.ps1` with `evals/cases.json` and `evals/workspace/`: scripted behaviour checks against the running API. Method notes are in `evals/README.md`.

---

## 12. Known gaps (as of this writing)

- The model sometimes says it cannot run code, even though `workspace_run` exists. The system prompt needs to be stronger about using it.
- Some `workspace_create` results show "approved but failed" in chat history, although the file was created. Result reporting needs a check.
- The approval decision logic for plans and promotions should be unified (`ApprovalDecisionRouter` already handles all kinds; the workflow and tool forge paths still need checking).
- The Windows service still runs an older build (see the runbook).
- Gmail integration is blocked on OAuth credentials.
- The temporary dev-login token must be removed before real deployment.
- `Agent.Worker` has no workers registered yet.

---

## Appendix A: generated file inventory

Generated from the tracked and new files of the repository on this date. Regenerate after changing files.

### A.1 Every tracked file

Line counts are from `wc -l`. Declarations are the first top-level types and components found in each file (empty when a file declares none).

| File | Lines | Declares |
|---|---:|---|
| `.editorconfig` | 21 |  |
| `.env.example` | 19 |  |
| `.gitattributes` | 6 |  |
| `.github/pull_request_template.md` | 17 |  |
| `.github/workflows/ci.yml` | 56 |  |
| `.github/workflows/codeql.yml` | 29 |  |
| `.github/workflows/security.yml` | 47 |  |
| `.gitignore` | 40 |  |
| `Agent.slnx` | 17 |  |
| `CLAUDE.md` | 32 |  |
| `Directory.Build.props` | 15 |  |
| `Directory.Packages.props` | 34 |  |
| `README.md` | 46 |  |
| `apps/web/.editorconfig` | 17 |  |
| `apps/web/.gitignore` | 44 |  |
| `apps/web/.prettierrc` | 12 |  |
| `apps/web/README.md` | 59 |  |
| `apps/web/angular.json` | 76 |  |
| `apps/web/e2e/agent.spec.ts` | 67 |  |
| `apps/web/package.json` | 35 |  |
| `apps/web/playwright.config.ts` | 18 |  |
| `apps/web/proxy.conf.json` | 7 |  |
| `apps/web/src/app/app.config.ts` | 14 | export const appConfig: ApplicationConfig = {;  |
| `apps/web/src/app/app.css` | 0 |  |
| `apps/web/src/app/app.html` | 23 |  |
| `apps/web/src/app/app.routes.ts` | 21 | export const routes: Routes = [;  |
| `apps/web/src/app/app.ts` | 19 | @Component({; export class App {;  |
| `apps/web/src/app/core/api.ts` | 137 | export type TaskStatus = 'Queued'  |
| `apps/web/src/app/core/auth.interceptor.ts` | 12 | export const authInterceptor: HttpInterceptorFn = (request, next) => {;  |
| `apps/web/src/app/core/auth.ts` | 51 | @Injectable({ providedIn: 'root' }); export class AuthStore {;  |
| `apps/web/src/app/core/core.spec.ts` | 181 | class FakeRecognition {;  |
| `apps/web/src/app/core/dev-token.ts` | 2 | export const DEV_TOKEN: string  |
| `apps/web/src/app/core/guard.ts` | 9 | export const authGuard: CanActivateFn = () => {;  |
| `apps/web/src/app/core/markdown.spec.ts` | 18 |  |
| `apps/web/src/app/core/markdown.ts` | 10 | export function renderMarkdown(text: string): string {;  |
| `apps/web/src/app/core/speech.ts` | 49 | export interface SpeechSupport {; export interface SpeechRecognitionLike {; export function detectSpeech(scope: Record<string, unknown>): SpeechSupport {; export function createRecognizer(scope: Record<string, unknown>, lang = 'en-US'): SpeechRecognitionLike  |
| `apps/web/src/app/pages/approvals/approvals.ts` | 60 | @Component({; export class ApprovalsComponent implements OnInit {;  |
| `apps/web/src/app/pages/audit/audit.ts` | 47 | @Component({; export class AuditComponent implements OnInit {;  |
| `apps/web/src/app/pages/login/login.ts` | 40 | @Component({; export class LoginComponent {;  |
| `apps/web/src/app/pages/schedules/schedules.ts` | 98 | @Component({; export class SchedulesComponent implements OnInit {;  |
| `apps/web/src/app/pages/tasks/tasks.ts` | 631 | interface ChatSummary {; @Component({; class="chat-item"; class="icon-button history-toggle";  |
| `apps/web/src/app/pages/tools/tools.ts` | 84 | @Component({; export class ToolsComponent implements OnInit {;  |
| `apps/web/src/app/pages/workspace/workspace.ts` | 69 | interface EditResponse {; @Component({; export class WorkspaceComponent {;  |
| `apps/web/src/index.html` | 13 |  |
| `apps/web/src/main.ts` | 6 |  |
| `apps/web/src/styles.css` | 338 |  |
| `apps/web/tsconfig.app.json` | 15 |  |
| `apps/web/tsconfig.json` | 33 |  |
| `apps/web/tsconfig.spec.json` | 15 |  |
| `deploy/cloudflared/config.example.yml` | 13 |  |
| `deploy/observability/docker-compose.yml` | 39 |  |
| `deploy/observability/grafana/dashboards/agent-overview.json` | 72 |  |
| `deploy/observability/grafana/provisioning/dashboards/dashboards.yml` | 10 |  |
| `deploy/observability/grafana/provisioning/datasources/prometheus.yml` | 10 |  |
| `deploy/observability/otel-collector.yaml` | 22 |  |
| `deploy/observability/prometheus.yml` | 7 |  |
| `deploy/sandbox/README.md` | 20 |  |
| `docs/SRS.md` | 7 |  |
| `docs/adr/0001-dotnet-stack.md` | 25 |  |
| `docs/branches.md` | 28 |  |
| `docs/runbooks/backup-restore.md` | 53 |  |
| `docs/runbooks/public-access.md` | 44 |  |
| `docs/runbooks/web-ui.md` | 46 |  |
| `docs/runbooks/windows-service.md` | 38 |  |
| `docs/stack.md` | 47 |  |
| `docs/standards.md` | 59 |  |
| `docs/status.md` | 67 |  |
| `dotnet-tools.json` | 12 |  |
| `evals/README.md` | 17 |  |
| `evals/cases.json` | 24 |  |
| `evals/workspace/README.md` | 3 |  |
| `evals/workspace/notes.md` | 2 |  |
| `evals/workspace/todo.md` | 2 |  |
| `global.json` | 6 |  |
| `renovate.json` | 16 |  |
| `scripts/dev/run-local-api.ps1` | 53 |  |
| `scripts/eval/run-evals.ps1` | 76 |  |
| `scripts/ops/backup.sh` | 27 |  |
| `scripts/ops/prune-backups.sh` | 42 |  |
| `scripts/ops/restore-drill.sh` | 26 |  |
| `src/Agent.Api/Agent.Api.csproj` | 25 |  |
| `src/Agent.Api/Auditing/ApiAuditMiddleware.cs` | 34 | public sealed class ApiAuditMiddleware(RequestDelegate next, TimeProvider clock);  |
| `src/Agent.Api/Auth/ApiTokenAuthenticationHandler.cs` | 90 | public sealed partial class ApiTokenAuthenticationHandler(; public static class ApiScopes; public static class ApiPolicies;  |
| `src/Agent.Api/Endpoints/ApprovalEndpoints.cs` | 120 | public static class ApprovalEndpoints; public sealed record ApprovalResponse(;  |
| `src/Agent.Api/Endpoints/AuditEndpoints.cs` | 33 | public static class AuditEndpoints;  |
| `src/Agent.Api/Endpoints/DeviceEndpoints.cs` | 162 | public static class DeviceEndpoints; public sealed record RegisterDeviceRequest(string? Id, string? Name, string? Endpoint, IReadOnlyList<CapabilityRequest>? Capabilities); ; public sealed record CapabilityRequest(string? Name, string? Action, string? Tier); ; publ |
| `src/Agent.Api/Endpoints/ScheduleEndpoints.cs` | 93 | public static class ScheduleEndpoints; public sealed record PreviewRequest(string? Cron, int? Count); ; public sealed record PreviewResponse(string Cron, IReadOnlyList<DateTimeOffset> NextRuns); ; public sealed record CreateScheduleRequest(string? Name, string? Cro |
| `src/Agent.Api/Endpoints/TaskEndpoints.cs` | 121 | public static class TaskEndpoints; public sealed record SubmitTaskRequest(string? Prompt, Guid? ConversationId = null); ; public sealed record TaskResponse(;  |
| `src/Agent.Api/Endpoints/TokenEndpoints.cs` | 85 | public static class TokenEndpoints; public sealed record CreateTokenRequest(string? Name, IReadOnlyList<string>? Scopes); ; public sealed record CreatedTokenResponse(Guid Id, string Name, string Scopes, string Token); ; public sealed record TokenResponse(Guid Id, s |
| `src/Agent.Api/Endpoints/ToolEndpoints.cs` | 96 | public static class ToolEndpoints; public sealed record ToolResponse(string Name, string SideEffect, IReadOnlyList<string> RequiredInputs); ; public sealed record ForgeRequest(string? Name, string? Domain, string? Purpose, string? SideEffect, bool NeedsNetwork); ;  |
| `src/Agent.Api/Endpoints/WorkflowEndpoints.cs` | 116 | public static class WorkflowEndpoints; public sealed record WorkflowRequest(IReadOnlyList<WorkflowStepRequest>? Steps); ; public sealed record WorkflowStepRequest(string? Id, string? Tool, IReadOnlyDictionary<string, string>? Inputs); ; public sealed record Workflo |
| `src/Agent.Api/Endpoints/WorkspaceEndpoints.cs` | 198 | public static class WorkspaceEndpoints; public sealed record EditRequest(string? Path, string? Search, string? Replace); ; public sealed record CommandRequest(string? Command, string? Shell, int? TimeoutSeconds); ;  |
| `src/Agent.Api/Program.cs` | 171 | public partial class Program { };  |
| `src/Agent.Api/Workers/SchedulerWorker.cs` | 39 | public sealed partial class SchedulerWorker(SchedulerService scheduler, ILogger<SchedulerWorker> logger) : BackgroundService;  |
| `src/Agent.Api/Workers/TaskWorker.cs` | 64 | public sealed partial class TaskWorker(;  |
| `src/Agent.Core/Agent.Core.csproj` | 21 |  |
| `src/Agent.Core/Agent/AgentLoop.cs` | 240 | public sealed record AgentRunResult(string Text, int Steps, IReadOnlyList<Guid> PendingApprovals); ; public sealed class AgentLoop(; internal sealed record HeldCall(string Name, IReadOnlyDictionary<string, string> Arguments, Guid? ConversationId = null); ; public s |
| `src/Agent.Core/Approvals/ApprovalDecisionRouter.cs` | 61 | public sealed class ApprovalDecisionRouter(;  |
| `src/Agent.Core/Approvals/ApprovalRequest.cs` | 24 | public sealed record ApprovalRequest(;  |
| `src/Agent.Core/Approvals/ApprovalStatus.cs` | 11 | public enum ApprovalStatus;  |
| `src/Agent.Core/Approvals/IApprovalStore.cs` | 13 | public interface IApprovalStore;  |
| `src/Agent.Core/Audit/AuditEntry.cs` | 20 | public sealed record AuditEntry(;  |
| `src/Agent.Core/Audit/IAuditLog.cs` | 12 | public interface IAuditLog;  |
| `src/Agent.Core/BannedSymbols.txt` | 5 |  |
| `src/Agent.Core/CoreInfo.cs` | 7 | public static class CoreInfo;  |
| `src/Agent.Core/Devices/DeviceCommandService.cs` | 157 | public sealed class DeviceCommandService(; private sealed record HeldCommand(string DeviceId, string Capability, IReadOnlyDictionary<string, string> Parameters); ; public abstract record DeviceCommandOutcome; public sealed record Executed(string Answer) : DeviceCo |
| `src/Agent.Core/Devices/DeviceRegistry.cs` | 66 | public static partial class DeviceRegistry;  |
| `src/Agent.Core/Devices/DeviceTypes.cs` | 27 | public enum SafetyTier; public sealed record DeviceCapability(string Name, string Action, SafetyTier Tier); ; public sealed record DeviceManifest(string Id, string Name, string Endpoint, IReadOnlyList<DeviceCapability> Capabilities); ; public sealed class DeviceNot |
| `src/Agent.Core/Devices/IDevicePorts.cs` | 34 | public interface IDeviceStore; public interface IDeviceVault; public interface IDeviceTransport;  |
| `src/Agent.Core/Governance/CommandNotAllowedException.cs` | 10 | public sealed class CommandNotAllowedException(CommandDecision decision);  |
| `src/Agent.Core/Governance/CommandSubmission.cs` | 12 | public abstract record CommandSubmission; ; public sealed record CommandExecuted(ShellResult Result) : CommandSubmission; ; public sealed record CommandPending(Guid ApprovalId, DateTimeOffset ExpiresAt) : CommandSubmission; ;  |
| `src/Agent.Core/Governance/GovernedCommandService.cs` | 175 | public sealed class GovernedCommandService(; private sealed record CommandPayload(string Command, string Shell, double TimeoutSeconds); ; public sealed class ApprovalNotFoundException(Guid id) : InvalidOperationException("The approval does not exist."); public sea |
| `src/Agent.Core/Headless/SafeMode.cs` | 39 | public sealed class SafeModeController(INotifier notifier);  |
| `src/Agent.Core/Headless/ScheduleTemplates.cs` | 17 | public sealed record ScheduleTemplate(string Id, string Name, string Cron, string Prompt); ; public static class ScheduleTemplates;  |
| `src/Agent.Core/Headless/Scheduling.cs` | 105 | public sealed record Schedule(Guid Id, string Name, string CronExpression, string Prompt, bool Enabled, DateTimeOffset? LastRunAt); ; public static class CronPreview; public interface IScheduleStore; public interface IScheduledJobRunner;  |
| `src/Agent.Core/Llm/ChatTypes.cs` | 23 | public sealed record ModelTool(string Name, string Description, IReadOnlyList<string> RequiredInputs); ; public sealed record ModelToolCall(string Id, string Name, IReadOnlyDictionary<string, string> Arguments); ; public sealed record ChatTurn(; public sealed recor |
| `src/Agent.Core/Llm/IModelProvider.cs` | 51 | public interface IModelProvider; public sealed record ProviderReply(string Text, long InputTokens, long OutputTokens); ; public enum ProviderFailureKind; public sealed class ProviderException(ProviderFailureKind kind, string message) : Exception(message);  |
| `src/Agent.Core/Llm/IQuotaAlerts.cs` | 10 | public interface IQuotaAlerts;  |
| `src/Agent.Core/Llm/IUsageLedger.cs` | 9 | public interface IUsageLedger;  |
| `src/Agent.Core/Llm/LlmRouter.cs` | 160 | public sealed class LlmRouter(;  |
| `src/Agent.Core/Llm/LlmTypes.cs` | 29 | public sealed record LlmRequest(string Prompt, bool RequiresToolCalling = false); ; public sealed record LlmResponse(string Text, string ProfileId, string Model, long TokensUsed); ; public sealed record ModelProfile(;  |
| `src/Agent.Core/Notifications/INotifier.cs` | 10 | public interface INotifier;  |
| `src/Agent.Core/Ports/ILlmClient.cs` | 23 | public interface ILlmClient; public sealed record ModelAnswer(string? Text, IReadOnlyList<ModelToolCall> ToolCalls, long InputTokens, long OutputTokens, string ProfileId); ;  |
| `src/Agent.Core/Sandbox/ISandboxRunner.cs` | 31 | public interface ISandboxRunner; public sealed record SandboxRequest(; public sealed record SandboxResult(int? ExitCode, string Stdout, string Stderr, bool TimedOut); ;  |
| `src/Agent.Core/Security/ApiTokens.cs` | 66 | public sealed record ApiTokenRecord(Guid Id, string Name, string TokenHash, string Scopes, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt); ; public interface IApiTokenStore; public static class ApiTokenService;  |
| `src/Agent.Core/Shell/CommandPolicy.cs` | 75 | public static class CommandPolicy; public enum CommandOutcome; public sealed record CommandDecision(CommandOutcome Outcome, string Reason);  |
| `src/Agent.Core/Shell/IShellRunner.cs` | 17 | public interface IShellRunner; public enum ShellKind; public sealed record ShellRequest(string Command, ShellKind Shell, TimeSpan Timeout); ; public sealed record ShellResult(int? ExitCode, string Stdout, string Stderr, bool TimedOut); ;  |
| `src/Agent.Core/Tasks/AgentTask.cs` | 22 | public sealed record AgentTask(;  |
| `src/Agent.Core/Tasks/AgentTaskStatus.cs` | 12 | public enum AgentTaskStatus;  |
| `src/Agent.Core/Tasks/ITaskDispatcher.cs` | 9 | public interface ITaskDispatcher;  |
| `src/Agent.Core/Tasks/ITaskStore.cs` | 22 | public interface ITaskStore;  |
| `src/Agent.Core/Tasks/TaskProcessor.cs` | 89 | public sealed class TaskProcessor(ITaskStore store, AgentLoop agent, TimeProvider clock);  |
| `src/Agent.Core/Tasks/TaskRecovery.cs` | 29 | public static class TaskRecovery;  |
| `src/Agent.Core/Tasks/TaskService.cs` | 62 | public sealed class TaskService(ITaskStore store, ITaskDispatcher queue, TimeProvider clock); public sealed record SubmitResult(AgentTask Task, bool Created); ;  |
| `src/Agent.Core/ToolForge/IToolPorts.cs` | 37 | public interface IToolGenerator; public interface IToolCompiler; public sealed record CompileResult(bool Succeeded, IReadOnlyList<string> Errors); ; public interface IToolTestRunner;  |
| `src/Agent.Core/ToolForge/LlmToolGenerator.cs` | 62 | public sealed class LlmToolGenerator(ILlmClient llm) : IToolGenerator;  |
| `src/Agent.Core/ToolForge/StaticChecks.cs` | 34 | public static class StaticChecks;  |
| `src/Agent.Core/ToolForge/ToolForgeService.cs` | 187 | public sealed class ToolForgeService(; public abstract record ForgeOutcome; public sealed record Promoted(string Name, string Path, string Commit) : ForgeOutcome; ; public sealed record PendingApproval(Guid ApprovalId, DateTimeOffset ExpiresAt) : ForgeOutcome; ;  |
| `src/Agent.Core/ToolForge/ToolTypes.cs` | 46 | public enum SideEffect; public sealed record ToolSpec(; public sealed record GeneratedTool(string Source, string TestSource); ; public static class PromotionTier;  |
| `src/Agent.Core/Tools/GeneralToolProvider.cs` | 84 | public sealed class GeneralToolProvider(IShellRunner shell, IWebFetcher web, TimeProvider clock) : IToolProvider;  |
| `src/Agent.Core/Web/IWebFetcher.cs` | 11 | public interface IWebFetcher;  |
| `src/Agent.Core/Workflows/IWorkflowPorts.cs` | 31 | public interface IToolCatalog; public interface IToolListing; public interface IToolInvoker; public interface IWorkflowStore;  |
| `src/Agent.Core/Workflows/PlanValidator.cs` | 69 | public static class PlanValidator;  |
| `src/Agent.Core/Workflows/ToolRegistry.cs` | 47 | public interface IToolProvider : IToolCatalog, IToolListing, IToolInvoker; public sealed class ToolRegistry(IEnumerable<IToolProvider> providers) : IToolCatalog, IToolListing, IToolInvoker;  |
| `src/Agent.Core/Workflows/WorkflowRunner.cs` | 155 | public sealed class WorkflowRunner(;  |
| `src/Agent.Core/Workflows/WorkflowService.cs` | 131 | public sealed class WorkflowService(;  |
| `src/Agent.Core/Workflows/WorkflowTypes.cs` | 48 | public sealed record WorkflowStep(string Id, string Tool, IReadOnlyDictionary<string, string> Inputs); ; public sealed record WorkflowPlan(IReadOnlyList<WorkflowStep> Steps); ; public sealed record ToolDescriptor(string Name, SideEffect SideEffect, IReadOnlyList<s |
| `src/Agent.Core/Workspace/CheckpointRestoreActions.cs` | 103 | public sealed class CheckpointRestoreActions(;  |
| `src/Agent.Core/Workspace/IWorkspaceCheckpoints.cs` | 20 | public interface IWorkspaceCheckpoints;  |
| `src/Agent.Core/Workspace/IWorkspaceFileSystem.cs` | 24 | public interface IWorkspaceFileSystem;  |
| `src/Agent.Core/Workspace/PatchApplier.cs` | 69 | public static class PatchApplier; public sealed class PatchException(string message) : InvalidOperationException(message); ;  |
| `src/Agent.Core/Workspace/PathGuard.cs` | 40 | public static class PathGuard; public sealed class PathOutsideWorkspaceException(string requestedPath);  |
| `src/Agent.Core/Workspace/WorkspaceRunToolProvider.cs` | 77 | public sealed partial class WorkspaceRunToolProvider(IShellRunner shell) : IToolProvider;  |
| `src/Agent.Core/Workspace/WorkspaceService.cs` | 92 | public sealed class WorkspaceService(IWorkspaceFileSystem files, IWorkspaceCheckpoints? checkpoints = null); public sealed record SearchHit(string Path, int Line, string Text); ; public sealed record EditResult(string Path, string Diff, string? CheckpointId = nul |
| `src/Agent.Core/Workspace/WorkspaceToolProvider.cs` | 109 | public sealed class WorkspaceToolProvider(WorkspaceService workspace) : IToolProvider;  |
| `src/Agent.Infrastructure/Agent.Infrastructure.csproj` | 21 |  |
| `src/Agent.Infrastructure/Devices/DataProtectionDeviceVault.cs` | 19 | public sealed class DataProtectionDeviceVault(IDataProtectionProvider provider) : IDeviceVault;  |
| `src/Agent.Infrastructure/Devices/HttpDeviceTransport.cs` | 46 | public sealed class HttpDeviceTransport(HttpClient http) : IDeviceTransport;  |
| `src/Agent.Infrastructure/HeadlessServiceCollectionExtensions.cs` | 35 | public static class HeadlessServiceCollectionExtensions;  |
| `src/Agent.Infrastructure/Llm/EfUsageLedger.cs` | 39 | public sealed class EfUsageLedger(IDbContextFactory<AgentDbContext> factory) : IUsageLedger;  |
| `src/Agent.Infrastructure/Llm/ModelProfileOptions.cs` | 22 | public sealed class ModelProfileOptions;  |
| `src/Agent.Infrastructure/Llm/OfflineModelProvider.cs` | 20 | public sealed class OfflineModelProvider : IModelProvider;  |
| `src/Agent.Infrastructure/Llm/OpenAiCompatibleProvider.cs` | 232 | public sealed class OpenAiCompatibleProvider(string providerId, HttpClient http, string apiKeyVariable) : IModelProvider; public sealed record WireRequest(; public sealed record WireMessage(; public sealed record WireToolCall(;  |
| `src/Agent.Infrastructure/Llm/ProviderOptions.cs` | 11 | public sealed class ProviderOptions;  |
| `src/Agent.Infrastructure/Mcp/McpServerOptions.cs` | 35 | public sealed class McpServerOptions; public sealed class McpToolOptions;  |
| `src/Agent.Infrastructure/Mcp/McpToolGateway.cs` | 138 | public sealed class McpToolGateway : IToolProvider, IAsyncDisposable; private sealed record Registration(ToolDescriptor Descriptor, McpClient Client, string RemoteName); ;  |
| `src/Agent.Infrastructure/Notifications/NotifierQuotaAlerts.cs` | 18 | public sealed class NotifierQuotaAlerts(INotifier notifier) : IQuotaAlerts;  |
| `src/Agent.Infrastructure/Notifications/NtfyNotifier.cs` | 31 | public sealed class NtfyNotifier(HttpClient http, string topic) : INotifier; public sealed class NullNotifier : INotifier;  |
| `src/Agent.Infrastructure/Notifications/TaskJobRunner.cs` | 18 | public sealed class TaskJobRunner(TaskService tasks, TimeProvider clock) : IScheduledJobRunner;  |
| `src/Agent.Infrastructure/Persistence/AgentDbContext.cs` | 139 | public sealed class AgentDbContext(DbContextOptions<AgentDbContext> options) : DbContext(options);  |
| `src/Agent.Infrastructure/Persistence/AgentDbContextFactory.cs` | 19 | public sealed class AgentDbContextFactory : IDesignTimeDbContextFactory<AgentDbContext>;  |
| `src/Agent.Infrastructure/Persistence/ApiTokenRow.cs` | 16 | public sealed class ApiTokenRow;  |
| `src/Agent.Infrastructure/Persistence/ApprovalRow.cs` | 22 | public sealed class ApprovalRow;  |
| `src/Agent.Infrastructure/Persistence/AuditRow.cs` | 20 | public sealed class AuditRow;  |
| `src/Agent.Infrastructure/Persistence/DatabaseInitializer.cs` | 78 | public static class DatabaseInitializer;  |
| `src/Agent.Infrastructure/Persistence/DatabaseOptions.cs` | 17 | public sealed class DatabaseOptions;  |
| `src/Agent.Infrastructure/Persistence/DeviceRow.cs` | 16 | public sealed class DeviceRow;  |
| `src/Agent.Infrastructure/Persistence/EfApiTokenStore.cs` | 52 | public sealed class EfApiTokenStore(IDbContextFactory<AgentDbContext> factory) : IApiTokenStore;  |
| `src/Agent.Infrastructure/Persistence/EfApprovalStore.cs` | 68 | public sealed class EfApprovalStore(IDbContextFactory<AgentDbContext> factory) : IApprovalStore;  |
| `src/Agent.Infrastructure/Persistence/EfAuditLog.cs` | 38 | public sealed class EfAuditLog(IDbContextFactory<AgentDbContext> factory) : IAuditLog;  |
| `src/Agent.Infrastructure/Persistence/EfDeviceStore.cs` | 61 | public sealed class EfDeviceStore(IDbContextFactory<AgentDbContext> factory) : IDeviceStore;  |
| `src/Agent.Infrastructure/Persistence/EfScheduleStore.cs` | 46 | public sealed class EfScheduleStore(IDbContextFactory<AgentDbContext> factory) : IScheduleStore;  |
| `src/Agent.Infrastructure/Persistence/EfTaskStore.cs` | 105 | public sealed class EfTaskStore(IDbContextFactory<AgentDbContext> factory) : ITaskStore;  |
| `src/Agent.Infrastructure/Persistence/EfWorkflowStore.cs` | 97 | public sealed class EfWorkflowStore(IDbContextFactory<AgentDbContext> factory) : IWorkflowStore;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261105162254_InitialPostgres.Designer.cs` | 214 | partial class InitialPostgres;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261105162254_InitialPostgres.cs` | 142 | public partial class InitialPostgres : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261105163005_AddApiTokens.Designer.cs` | 249 | partial class AddApiTokens;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261105163005_AddApiTokens.cs` | 42 | public partial class AddApiTokens : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261106070017_AddWorkflows.Designer.cs` | 309 | partial class AddWorkflows;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261106070017_AddWorkflows.cs` | 54 | public partial class AddWorkflows : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261106074807_AddDevices.Designer.cs` | 334 | partial class AddDevices;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261106074807_AddDevices.cs` | 34 | public partial class AddDevices : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261107070117_AddTaskConversation.Designer.cs` | 337 | partial class AddTaskConversation;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261107070117_AddTaskConversation.cs` | 27 | public partial class AddTaskConversation : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261107074526_AddDeviceSecret.Designer.cs` | 340 | partial class AddDeviceSecret;  |
| `src/Agent.Infrastructure/Persistence/Migrations/20261107074526_AddDeviceSecret.cs` | 27 | public partial class AddDeviceSecret : Migration;  |
| `src/Agent.Infrastructure/Persistence/Migrations/AgentDbContextModelSnapshot.cs` | 337 | partial class AgentDbContextModelSnapshot : ModelSnapshot;  |
| `src/Agent.Infrastructure/Persistence/ScheduleRow.cs` | 17 | public sealed class ScheduleRow;  |
| `src/Agent.Infrastructure/Persistence/TaskRow.cs` | 23 | public sealed class TaskRow;  |
| `src/Agent.Infrastructure/Persistence/UsageRow.cs` | 11 | public sealed class UsageRow;  |
| `src/Agent.Infrastructure/Persistence/WorkflowRows.cs` | 31 | public sealed class WorkflowRunRow; public sealed class WorkflowStepRow;  |
| `src/Agent.Infrastructure/Queue/ChannelTaskDispatcher.cs` | 20 | public sealed class ChannelTaskDispatcher : ITaskDispatcher;  |
| `src/Agent.Infrastructure/ServiceCollectionExtensions.cs` | 128 | public static class ServiceCollectionExtensions;  |
| `src/Agent.Infrastructure/ToolForge/FileToolRepository.cs` | 73 | public sealed class FileToolRepository(string toolsRoot) : IToolRepository;  |
| `src/Agent.Infrastructure/ToolForge/GitToolHistory.cs` | 49 | public sealed class GitToolHistory(string repositoryRoot) : IToolHistory;  |
| `src/Agent.Infrastructure/ToolForge/PromotedToolIndex.cs` | 51 | public sealed record PromotedTool(string Name, string Domain, string SideEffect, string Purpose, DateTimeOffset PromotedAt); ; public sealed class PromotedToolIndex(string toolsRoot);  |
| `src/Agent.Infrastructure/ToolForge/RoslynToolCompiler.cs` | 54 | public sealed class RoslynToolCompiler : IToolCompiler;  |
| `src/Agent.Infrastructure/Web/HttpWebFetcher.cs` | 143 | public sealed partial class HttpWebFetcher(HttpClient http) : IWebFetcher;  |
| `src/Agent.Infrastructure/Workspace/GitWorkspaceCheckpoints.cs` | 193 | public sealed partial class GitWorkspaceCheckpoints(string repositoryRoot) : IWorkspaceCheckpoints;  |
| `src/Agent.Infrastructure/Workspace/LocalWorkspaceFileSystem.cs` | 176 | public sealed class LocalWorkspaceFileSystem : IWorkspaceFileSystem;  |
| `src/Agent.Sandbox/Agent.Sandbox.csproj` | 12 |  |
| `src/Agent.Sandbox/DockerSandboxRunner.cs` | 184 | public sealed class DockerSandboxRunner(IReadOnlySet<string> allowedImages, string dockerExecutable = "docker") : ISandboxRunner;  |
| `src/Agent.Sandbox/SandboxToolTestRunner.cs` | 108 | public sealed class SandboxToolTestRunner(ISandboxRunner sandbox, string image, string scratchRoot) : IToolTestRunner;  |
| `src/Agent.Worker/Agent.Worker.csproj` | 19 |  |
| `src/Agent.Worker/Program.cs` | 7 |  |
| `tests/Agent.Api.Tests/Agent.Api.Tests.csproj` | 23 |  |
| `tests/Agent.Api.Tests/ApiFactory.cs` | 68 | public sealed class ApiFactory : WebApplicationFactory<Program>;  |
| `tests/Agent.Api.Tests/ApprovalAuditApiTests.cs` | 81 | public sealed class ApprovalAuditApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/DeviceApiTests.cs` | 128 | public sealed class DeviceApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/ScheduleApiTests.cs` | 77 | public sealed class ScheduleApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/TaskApiTests.cs` | 151 | public sealed class TaskApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/TokenApiTests.cs` | 100 | public sealed class TokenApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/WorkflowToolApiTests.cs` | 108 | public sealed class WorkflowToolApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Api.Tests/WorkspaceApiTests.cs` | 105 | public sealed class WorkspaceApiTests(ApiFactory factory) : IClassFixture<ApiFactory>;  |
| `tests/Agent.Architecture.Tests/Agent.Architecture.Tests.csproj` | 27 |  |
| `tests/Agent.Architecture.Tests/LayerRulesTests.cs` | 41 | public class LayerRulesTests;  |
| `tests/Agent.Core.Tests/Agent.Core.Tests.csproj` | 22 |  |
| `tests/Agent.Core.Tests/Agent/AgentLoopTests.cs` | 172 | public sealed class AgentLoopTests; private sealed class ScriptedModel(Func<IReadOnlyList<ChatTurn>, ModelAnswer> respond) : ILlmClient; private sealed class FakeTools : IToolProvider;  |
| `tests/Agent.Core.Tests/Approvals/ApprovalDecisionRouterTests.cs` | 188 | public sealed class ApprovalDecisionRouterTests; private sealed class CountingShell : IShellRunner; private sealed class RouterCatalog(params ToolDescriptor[] tools) : IToolCatalog; private sealed class RouterInvoker : IToolInvoker;  |
| `tests/Agent.Core.Tests/CoreInfoTests.cs` | 12 | public class CoreInfoTests;  |
| `tests/Agent.Core.Tests/Devices/DeviceCommandServiceTests.cs` | 215 | public sealed class DeviceCommandServiceTests; private sealed class PrefixVault : IDeviceVault; private sealed class RecordingTransport(string answer = "ok", string? failWith = null) : IDeviceTransport; private sealed class InMemoryDeviceStore : IDeviceStore;  |
| `tests/Agent.Core.Tests/Fakes/FakeClock.cs` | 10 | internal sealed class FakeClock(DateTimeOffset start) : TimeProvider;  |
| `tests/Agent.Core.Tests/Fakes/FakeProvider.cs` | 24 | internal sealed class FakeProvider(string providerId, Func<string, ProviderReply>? answer = null, ProviderFailureKind? failWith = null);  |
| `tests/Agent.Core.Tests/Fakes/InMemoryApprovalStore.cs` | 29 | internal sealed class InMemoryApprovalStore : IApprovalStore;  |
| `tests/Agent.Core.Tests/Fakes/InMemoryAuditLog.cs` | 19 | internal sealed class InMemoryAuditLog : IAuditLog;  |
| `tests/Agent.Core.Tests/Fakes/InMemoryTaskDispatcher.cs` | 17 | internal sealed class InMemoryTaskDispatcher : ITaskDispatcher;  |
| `tests/Agent.Core.Tests/Fakes/InMemoryTaskStore.cs` | 44 | internal sealed class InMemoryTaskStore : ITaskStore;  |
| `tests/Agent.Core.Tests/Fakes/InMemoryUsageLedger.cs` | 19 | internal sealed class InMemoryUsageLedger : IUsageLedger;  |
| `tests/Agent.Core.Tests/Fakes/ScriptedLlmClient.cs` | 10 | internal sealed class ScriptedLlmClient(Func<string, string> respond) : ILlmClient;  |
| `tests/Agent.Core.Tests/Governance/GovernedCommandServiceTests.cs` | 164 | public sealed class GovernedCommandServiceTests; private sealed class RecordingShell : IShellRunner;  |
| `tests/Agent.Core.Tests/Headless/HeadlessTests.cs` | 151 | public sealed class HeadlessTests; private sealed class FixedClock(DateTimeOffset now) : TimeProvider; private sealed class InMemorySchedules(params Schedule[] initial) : IScheduleStore; private sealed class RecordingJobs : IScheduledJobRunner;  |
| `tests/Agent.Core.Tests/Llm/LlmRouterTests.cs` | 245 | public sealed class LlmRouterTests; private sealed class FlakyProvider(string providerId, int failures, ProviderFailureKind kind) : IModelProvider; private sealed class RecordingAlerts : IQuotaAlerts;  |
| `tests/Agent.Core.Tests/Security/ApiTokenServiceTests.cs` | 69 | public sealed class ApiTokenServiceTests; private sealed class InMemoryTokenStore : IApiTokenStore;  |
| `tests/Agent.Core.Tests/Shell/CommandPolicyTests.cs` | 72 | public sealed class CommandPolicyTests;  |
| `tests/Agent.Core.Tests/Tasks/ConversationHistoryTests.cs` | 132 | public sealed class ConversationHistoryTests; private sealed class ProposingModel : ILlmClient; private sealed class NoteTool : IToolProvider; private sealed class CapturingModel : ILlmClient;  |
| `tests/Agent.Core.Tests/Tasks/TaskProcessorTests.cs` | 75 | public sealed class TaskProcessorTests;  |
| `tests/Agent.Core.Tests/Tasks/TaskRecoveryTests.cs` | 55 | public sealed class TaskRecoveryTests;  |
| `tests/Agent.Core.Tests/Tasks/TaskServiceTests.cs` | 59 | public sealed class TaskServiceTests;  |
| `tests/Agent.Core.Tests/ToolForge/LlmToolGeneratorTests.cs` | 57 | public sealed class LlmToolGeneratorTests; private sealed class FixedLlm(string text) : ILlmClient;  |
| `tests/Agent.Core.Tests/ToolForge/ToolForgeFakes.cs` | 70 | internal sealed class QueueGenerator(params GeneratedTool?[] responses) : IToolGenerator; internal sealed class FakeCompiler(bool succeeds) : IToolCompiler; internal sealed class FakeTestRunner(bool passes) : IToolTestRunner; internal sealed class InMemoryToolRep |
| `tests/Agent.Core.Tests/ToolForge/ToolForgeServiceTests.cs` | 152 | public sealed class ToolForgeServiceTests;  |
| `tests/Agent.Core.Tests/Tools/GeneralToolProviderTests.cs` | 111 | public sealed class GeneralToolProviderTests; private sealed class RecordingShell : IShellRunner; private sealed class RecordingWeb : IWebFetcher;  |
| `tests/Agent.Core.Tests/Workflows/WorkflowTests.cs` | 308 | public sealed class WorkflowTests; private sealed class Harness; private sealed class FakeCatalog(IEnumerable<ToolDescriptor> tools) : IToolCatalog; private sealed class ScriptedInvoker(Func<string, IReadOnlyDictionary<string, string>, string> respond, int failFi |
| `tests/Agent.Core.Tests/Workspace/CheckpointRestoreActionsTests.cs` | 72 | public sealed class CheckpointRestoreActionsTests; private sealed class FakeCheckpoints : IWorkspaceCheckpoints;  |
| `tests/Agent.Core.Tests/Workspace/PatchApplierTests.cs` | 45 | public sealed class PatchApplierTests;  |
| `tests/Agent.Core.Tests/Workspace/PathGuardTests.cs` | 37 | public sealed class PathGuardTests;  |
| `tests/Agent.Core.Tests/Workspace/WorkspaceRunToolProviderTests.cs` | 61 | public sealed class WorkspaceRunToolProviderTests; private sealed class RecordingShell : IShellRunner;  |
| `tests/Agent.Core.Tests/Workspace/WorkspaceServiceTests.cs` | 146 | public sealed class WorkspaceServiceTests; private sealed class InMemoryWorkspaceFiles(IDictionary<string, string> initial) : IWorkspaceFileSystem;  |
| `tests/Agent.Fake.Mcp/Agent.Fake.Mcp.csproj` | 14 |  |
| `tests/Agent.Fake.Mcp/FakeTools.cs` | 17 | public static class FakeTools;  |
| `tests/Agent.Fake.Mcp/Program.cs` | 15 |  |
| `tests/Agent.Infrastructure.Tests/Agent.Infrastructure.Tests.csproj` | 24 |  |
| `tests/Agent.Infrastructure.Tests/AuditAppendOnlyTests.cs` | 92 | public sealed class AuditAppendOnlyTests : IAsyncLifetime; private sealed class TestFactory(DbContextOptions<AgentDbContext> options) : IDbContextFactory<AgentDbContext>;  |
| `tests/Agent.Infrastructure.Tests/GitWorkspaceCheckpointsTests.cs` | 112 | public sealed class GitWorkspaceCheckpointsTests : IDisposable;  |
| `tests/Agent.Infrastructure.Tests/HttpWebFetcherTests.cs` | 34 | public sealed class HttpWebFetcherTests;  |
| `tests/Agent.Infrastructure.Tests/LocalWorkspaceFileSystemTests.cs` | 65 | public sealed class LocalWorkspaceFileSystemTests : IDisposable;  |
| `tests/Agent.Infrastructure.Tests/McpToolGatewayTests.cs` | 123 | public sealed class McpToolGatewayTests;  |
| `tests/Agent.Infrastructure.Tests/NotifierQuotaAlertsTests.cs` | 34 | public sealed class NotifierQuotaAlertsTests; private sealed class CapturingNotifier : INotifier;  |
| `tests/Agent.Infrastructure.Tests/NtfyNotifierTests.cs` | 57 | public sealed class NtfyNotifierTests; private sealed class CapturingHandler(HttpStatusCode status) : HttpMessageHandler;  |
| `tests/Agent.Infrastructure.Tests/OpenAiCompatibleProviderTests.cs` | 153 | public sealed class OpenAiCompatibleProviderTests; private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler;  |
| `tests/Agent.Infrastructure.Tests/PostgresParityTests.cs` | 97 | public sealed class PostgresParityTests : IAsyncLifetime; private sealed class TestFactory(DbContextOptions<AgentDbContext> options) : IDbContextFactory<AgentDbContext>;  |
| `tests/Agent.Infrastructure.Tests/PromotedToolIndexTests.cs` | 47 | public sealed class PromotedToolIndexTests : IDisposable;  |
| `tests/Agent.Infrastructure.Tests/ToolForgeAdapterTests.cs` | 130 | public sealed class ToolForgeAdapterTests : IDisposable;  |
| `tests/Agent.Sandbox.Tests/Agent.Sandbox.Tests.csproj` | 23 |  |
| `tests/Agent.Sandbox.Tests/SandboxEscapeTests.cs` | 157 | public sealed class SandboxEscapeTests : IDisposable;  |
| `tests/Agent.Sandbox.Tests/SandboxToolTestRunnerTests.cs` | 97 | public sealed class SandboxToolTestRunnerTests : IDisposable; public class EchoToolTests; public class EchoToolTests;  |
| `tools/builtin/.gitkeep` | 0 |  |
| `tools/generated/.gitkeep` | 0 |  |

### A.2 Public and internal members of source files

Each entry lists the file, its line count, and the members with line numbers. Test projects are not listed here; see A.1.

```text
## src/Agent.Api/Auditing/ApiAuditMiddleware.cs (34 lines)
10:public sealed class ApiAuditMiddleware(RequestDelegate next, TimeProvider clock)
  L12: public async Task InvokeAsync(HttpContext context, IAuditLog audit)
## src/Agent.Api/Auth/ApiTokenAuthenticationHandler.cs (90 lines)
17:public sealed partial class ApiTokenAuthenticationHandler(
  L30: protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
  L65: private static AuthenticateResult Success(string name, IEnumerable<string> scopes)
  L75: private static partial void LogRevokedToken(ILogger logger, string name);
78:public static class ApiScopes
85:public static class ApiPolicies
## src/Agent.Api/Endpoints/ApprovalEndpoints.cs (120 lines)
10:public static class ApprovalEndpoints
  L15: public static IEndpointRouteBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
  L42: private static async Task<Ok<IReadOnlyList<ApprovalResponse>>> ListAsync(
  L54: private static async Task<Results<Ok<ApprovalResponse>, ProblemHttpResult>> GetAsync(
  L65: private static Task<IResult> ApproveAsync(Guid id, HttpContext httpContext, ApprovalDecisionRouter router, CancellationToken cancellationToken) =>
  L68: private static Task<IResult> RejectAsync(Guid id, HttpContext httpContext, ApprovalDecisionRouter router, CancellationToken cancellationToken) =>
  L71: private static async Task<IResult> Decide(
101:public sealed record ApprovalResponse(
  L111: public static ApprovalResponse From(ApprovalRequest request) => new(
## src/Agent.Api/Endpoints/AuditEndpoints.cs (33 lines)
8:public static class AuditEndpoints
  L13: public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
  L15: app.MapGet("/api/v1/audit", ListAsync)
  L24: private static async Task<Ok<IReadOnlyList<AuditEntry>>> ListAsync(
## src/Agent.Api/Endpoints/DeviceEndpoints.cs (162 lines)
6:public static class DeviceEndpoints
  L11: public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app)
  L36: private static async Task<IResult> RegisterAsync(
  L80: private static async Task<IResult> ListAsync(IDeviceStore store, CancellationToken cancellationToken)
  L86: private static async Task<IResult> GetAsync(string id, IDeviceStore store, CancellationToken cancellationToken)
  L94: private static async Task<IResult> CommandAsync(
142:public sealed record RegisterDeviceRequest(string? Id, string? Name, string? Endpoint, IReadOnlyList<CapabilityRequest>? Capabilities);
144:public sealed record CapabilityRequest(string? Name, string? Action, string? Tier);
146:public sealed record DeviceCommandRequest(string? Capability, IReadOnlyDictionary<string, string>? Parameters);
148:public sealed record DeviceResponse(string Id, string Name, string Endpoint, IReadOnlyList<CapabilityResponse> Capabilities)
  L150: public static DeviceResponse From(DeviceManifest device) => new(
157:public sealed record CapabilityResponse(string Name, string Tier);
160:public sealed record DeviceRegistrationResponse(DeviceResponse Device, string Credential);
162:public sealed record DeviceCommandResponse(string Status, string? Answer, Guid? ApprovalId);
## src/Agent.Api/Endpoints/ScheduleEndpoints.cs (93 lines)
7:public static class ScheduleEndpoints
  L11: public static IEndpointRouteBuilder MapScheduleEndpoints(this IEndpointRouteBuilder app)
  L37: private static Ok<IReadOnlyList<ScheduleTemplate>> Templates() => TypedResults.Ok(ScheduleTemplates.All);
  L39: private static Results<Ok<PreviewResponse>, ProblemHttpResult> Preview(PreviewRequest request)
  L52: private static async Task<Results<Created<ScheduleResponse>, ProblemHttpResult>> Create(
  L79: private static async Task<Ok<IReadOnlyList<ScheduleResponse>>> List(IScheduleStore store, CancellationToken cancellationToken)
87:public sealed record PreviewRequest(string? Cron, int? Count);
89:public sealed record PreviewResponse(string Cron, IReadOnlyList<DateTimeOffset> NextRuns);
91:public sealed record CreateScheduleRequest(string? Name, string? Cron, string? Prompt, bool? Confirm);
93:public sealed record ScheduleResponse(Guid Id, string Name, string Cron, bool Enabled);
## src/Agent.Api/Endpoints/TaskEndpoints.cs (121 lines)
8:public static class TaskEndpoints
  L14: public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
  L36: private static async Task<IResult> SubmitAsync(
  L69: private static async Task<Results<Ok<TaskResponse>, ProblemHttpResult>> GetAsync(
  L85: private static async Task<Ok<IReadOnlyList<TaskResponse>>> ListAsync(
99:public sealed record SubmitTaskRequest(string? Prompt, Guid? ConversationId = null);
102:public sealed record TaskResponse(
  L112: public static TaskResponse From(AgentTask task) => new(
## src/Agent.Api/Endpoints/TokenEndpoints.cs (85 lines)
7:public static class TokenEndpoints
  L9: public static IEndpointRouteBuilder MapTokenEndpoints(this IEndpointRouteBuilder app)
  L30: private static async Task<Results<Created<CreatedTokenResponse>, ProblemHttpResult>> Create(
  L55: private static async Task<Ok<IReadOnlyList<TokenResponse>>> List(IApiTokenStore store, CancellationToken cancellationToken)
  L63: private static async Task<Results<NoContent, ProblemHttpResult>> Revoke(
81:public sealed record CreateTokenRequest(string? Name, IReadOnlyList<string>? Scopes);
83:public sealed record CreatedTokenResponse(Guid Id, string Name, string Scopes, string Token);
85:public sealed record TokenResponse(Guid Id, string Name, string Scopes, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
## src/Agent.Api/Endpoints/ToolEndpoints.cs (96 lines)
8:public static class ToolEndpoints
  L10: public static IEndpointRouteBuilder MapToolEndpoints(this IEndpointRouteBuilder app)
  L32: private static async Task<IResult> ListGeneratedAsync(PromotedToolIndex index, CancellationToken cancellationToken) =>
  L35: private static IResult ListAsync(IToolListing listing) =>
  L40: private static async Task<IResult> ForgeAsync(
86:public sealed record ToolResponse(string Name, string SideEffect, IReadOnlyList<string> RequiredInputs);
88:public sealed record ForgeRequest(string? Name, string? Domain, string? Purpose, string? SideEffect, bool NeedsNetwork);
90:public sealed record ForgeResponse(
## src/Agent.Api/Endpoints/WorkflowEndpoints.cs (116 lines)
7:public static class WorkflowEndpoints
  L9: public static IEndpointRouteBuilder MapWorkflowEndpoints(this IEndpointRouteBuilder app)
  L31: private static async Task<IResult> SubmitAsync(
  L62: private static async Task<IResult> GetAsync(
  L77: private static async Task<IResult> CancelAsync(
99:public sealed record WorkflowRequest(IReadOnlyList<WorkflowStepRequest>? Steps);
101:public sealed record WorkflowStepRequest(string? Id, string? Tool, IReadOnlyDictionary<string, string>? Inputs);
103:public sealed record WorkflowRunResponse(
  L109: public static WorkflowRunResponse From(WorkflowRun run, IReadOnlyList<StepRecord> steps) => new(
116:public sealed record WorkflowStepResponse(string StepId, string Status, int Attempts, string Output);
## src/Agent.Api/Endpoints/WorkspaceEndpoints.cs (198 lines)
10:public static class WorkspaceEndpoints
  L16: public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
  L52: private static async Task<IResult> ListCheckpointsAsync(IWorkspaceCheckpoints checkpoints, CancellationToken cancellationToken) =>
  L55: private static async Task<IResult> RestoreCheckpointAsync(
  L75: private static Task<IResult> ReadFileAsync(string path, WorkspaceService service, CancellationToken cancellationToken) =>
  L82: private static Task<IResult> SearchAsync(
  L99: private static Task<IResult> EditAsync(EditRequest request, WorkspaceService service, CancellationToken cancellationToken) =>
  L114: private static Task<IResult> RunCommandAsync(
  L149: private static async Task<IResult> Guard(Func<Task<IResult>> action)
195:public sealed record EditRequest(string? Path, string? Search, string? Replace);
198:public sealed record CommandRequest(string? Command, string? Shell, int? TimeoutSeconds);
## src/Agent.Api/Program.cs (171 lines)
143:app.MapOpenApi();
150:app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).AllowAnonymous();
152:app.MapGet("/health/ready", async (TaskService service, CancellationToken cancellationToken) =>
158:app.MapTaskEndpoints();
159:app.MapWorkspaceEndpoints();
160:app.MapApprovalEndpoints();
161:app.MapWorkflowEndpoints();
162:app.MapToolEndpoints();
163:app.MapDeviceEndpoints();
164:app.MapAuditEndpoints();
165:app.MapScheduleEndpoints();
166:app.MapTokenEndpoints();
171:public partial class Program { }
## src/Agent.Api/Workers/SchedulerWorker.cs (39 lines)
6:public sealed partial class SchedulerWorker(SchedulerService scheduler, ILogger<SchedulerWorker> logger) : BackgroundService
  L10: protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  L35: private static partial void LogSubmitted(ILogger logger, int count);
  L38: private static partial void LogTickFailed(ILogger logger, Exception exception);
## src/Agent.Api/Workers/TaskWorker.cs (64 lines)
9:public sealed partial class TaskWorker(
  L17: protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  L60: private static partial void LogRecovered(ILogger logger, int count);
  L63: private static partial void LogProcessingFailure(ILogger logger, Exception exception, Guid taskId);
## src/Agent.Core/Agent/AgentLoop.cs (240 lines)
14:public sealed record AgentRunResult(string Text, int Steps, IReadOnlyList<Guid> PendingApprovals);
21:public sealed class AgentLoop(
  L41: public async Task<AgentRunResult> RunAsync(
  L85: private async Task<string> ExecuteAsync(
  L142: private Task AuditAsync(string actor, string action, string target, string result, string? traceId, CancellationToken cancellationToken) =>
  L147: internal sealed record HeldCall(string Name, IReadOnlyDictionary<string, string> Arguments, Guid? ConversationId = null);
151:public sealed class AgentToolActions(
  L160: public async Task<ApprovalRequest> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
  L227: private static string Truncate(string text) => text.Length <= MaxSummaryCharacters ? text : text[..MaxSummaryCharacters];
  L229: private static string ContinuationPrompt(string tool, ApprovalStatus status, string output) =>
  L234: private static string Shorten(string text, int limit) => text.Length <= limit ? text : text[..limit] + "...";
  L236: private Task AuditAsync(string actor, string action, string target, string result, CancellationToken cancellationToken) =>
## src/Agent.Core/Approvals/ApprovalDecisionRouter.cs (61 lines)
14:public sealed class ApprovalDecisionRouter(
  L25: public async Task<ApprovalRequest> DecideAsync(
## src/Agent.Core/Approvals/ApprovalRequest.cs (24 lines)
15:public sealed record ApprovalRequest(
## src/Agent.Core/Approvals/ApprovalStatus.cs (11 lines)
3:public enum ApprovalStatus
## src/Agent.Core/Approvals/IApprovalStore.cs (13 lines)
4:public interface IApprovalStore
## src/Agent.Core/Audit/AuditEntry.cs (20 lines)
12:public sealed record AuditEntry(
## src/Agent.Core/Audit/IAuditLog.cs (12 lines)
7:public interface IAuditLog
## src/Agent.Core/CoreInfo.cs (7 lines)
4:public static class CoreInfo
## src/Agent.Core/Devices/DeviceCommandService.cs (157 lines)
12:public sealed class DeviceCommandService(
  L26: public async Task<DeviceCommandOutcome> RequestAsync(
  L64: public async Task<ApprovalRequest> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
  L121: private async Task<string> Send(
  L136: private static string Target(DeviceManifest device, DeviceCapability capability) =>
  L141: private static string Truncate(string text) => text.Length <= 256 ? text : text[..256];
  L143: private Task AuditAsync(string actor, string action, string target, string result, string? traceId, CancellationToken cancellationToken) =>
  L148: private sealed record HeldCommand(string DeviceId, string Capability, IReadOnlyDictionary<string, string> Parameters);
152:public abstract record DeviceCommandOutcome
  L154: public sealed record Executed(string Answer) : DeviceCommandOutcome;
  L156: public sealed record PendingApproval(Guid ApprovalId, DateTimeOffset ExpiresAt) : DeviceCommandOutcome;
## src/Agent.Core/Devices/DeviceRegistry.cs (66 lines)
7:public static partial class DeviceRegistry
  L12: public static string NewCredential() =>
  L16: private static partial Regex IdPattern();
  L19: private static partial Regex NamePattern();
  L22: public static IReadOnlyList<string> Validate(DeviceManifest device)
## src/Agent.Core/Devices/DeviceTypes.cs (27 lines)
7:public enum SafetyTier
15:public sealed record DeviceCapability(string Name, string Action, SafetyTier Tier);
18:public sealed record DeviceManifest(string Id, string Name, string Endpoint, IReadOnlyList<DeviceCapability> Capabilities);
21:public sealed class DeviceNotFoundException(string id) : InvalidOperationException("The device does not exist.")
  L23: public string Id { get; } = id;
27:public sealed class DeviceTransportException(string message) : InvalidOperationException(message);
## src/Agent.Core/Devices/IDevicePorts.cs (34 lines)
4:public interface IDeviceStore
18:public interface IDeviceVault
26:public interface IDeviceTransport
## src/Agent.Core/Governance/CommandNotAllowedException.cs (10 lines)
6:public sealed class CommandNotAllowedException(CommandDecision decision)
  L9: public CommandDecision Decision { get; } = decision;
## src/Agent.Core/Governance/CommandSubmission.cs (12 lines)
8:public abstract record CommandSubmission;
10:public sealed record CommandExecuted(ShellResult Result) : CommandSubmission;
12:public sealed record CommandPending(Guid ApprovalId, DateTimeOffset ExpiresAt) : CommandSubmission;
## src/Agent.Core/Governance/GovernedCommandService.cs (175 lines)
12:public sealed class GovernedCommandService(
  L22: public async Task<CommandSubmission> SubmitAsync(
  L52: public async Task<ApprovalRequest> DecideAsync(
  L119: private async Task<CommandSubmission> HoldForApprovalAsync(
  L148: private Task AuditAsync(string actor, string action, string target, string result, string? traceId, CancellationToken cancellationToken) =>
  L153: private static string ProgramOf(string command)
  L159: private static string Summarize(ShellResult result)
  L167: private sealed record CommandPayload(string Command, string Shell, double TimeoutSeconds);
170:public sealed class ApprovalNotFoundException(Guid id) : InvalidOperationException("The approval does not exist.")
  L172: public Guid Id { get; } = id;
175:public sealed class ApprovalStateException(string message) : InvalidOperationException(message);
## src/Agent.Core/Headless/SafeMode.cs (39 lines)
9:public sealed class SafeModeController(INotifier notifier)
  L13: private int consecutiveFailures;
  L15: public bool IsSafeMode { get; private set; }
  L17: public bool AllowsPromotion => !IsSafeMode;
  L19: public async Task RecordModelFailureAsync(CancellationToken cancellationToken)
  L34: public void RecordModelSuccess()
## src/Agent.Core/Headless/ScheduleTemplates.cs (17 lines)
4:public sealed record ScheduleTemplate(string Id, string Name, string Cron, string Prompt);
6:public static class ScheduleTemplates
  L8: public static IReadOnlyList<ScheduleTemplate> All { get; } =
## src/Agent.Core/Headless/Scheduling.cs (105 lines)
12:public sealed record Schedule(Guid Id, string Name, string CronExpression, string Prompt, bool Enabled, DateTimeOffset? LastRunAt);
14:public static class CronPreview
  L17: public static (CronExpression? Expression, string? Error) Parse(string cron)
  L30: public static IReadOnlyList<DateTimeOffset> NextOccurrences(string cron, DateTimeOffset from, int count)
52:public interface IScheduleStore
62:public interface IScheduledJobRunner
71:public sealed class SchedulerService(IScheduleStore store, IScheduledJobRunner jobs, TimeProvider clock)
  L73: public async Task<IReadOnlyList<string>> TickAsync(CancellationToken cancellationToken)
## src/Agent.Core/Llm/ChatTypes.cs (23 lines)
7:public sealed record ModelTool(string Name, string Description, IReadOnlyList<string> RequiredInputs);
10:public sealed record ModelToolCall(string Id, string Name, IReadOnlyDictionary<string, string> Arguments);
16:public sealed record ChatTurn(
23:public sealed record ChatReply(string? Text, IReadOnlyList<ModelToolCall> ToolCalls, long InputTokens, long OutputTokens);
## src/Agent.Core/Llm/IModelProvider.cs (51 lines)
7:public interface IModelProvider
26:public sealed record ProviderReply(string Text, long InputTokens, long OutputTokens);
28:public enum ProviderFailureKind
41:public sealed class ProviderException(ProviderFailureKind kind, string message) : Exception(message)
  L43: public ProviderFailureKind Kind { get; } = kind;
47:public sealed class LlmUnavailableException(IReadOnlyList<string> attempts)
  L50: public IReadOnlyList<string> Attempts { get; } = attempts;
## src/Agent.Core/Llm/IQuotaAlerts.cs (10 lines)
7:public interface IQuotaAlerts
## src/Agent.Core/Llm/IUsageLedger.cs (9 lines)
4:public interface IUsageLedger
## src/Agent.Core/Llm/LlmRouter.cs (160 lines)
11:public sealed class LlmRouter(
  L29: public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
  L38: public async Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
  L45: private async Task<(ChatReply Reply, ModelProfile Profile)> RouteAsync(
  L105: private static bool IsTransient(ProviderFailureKind kind) =>
  L108: private async Task MaybeAlertAsync(ModelProfile profile, DateOnly today, long usedAfterCall, CancellationToken cancellationToken)
  L133: private static bool IsEligible(ModelProfile profile, bool requiresToolCalling, int estimatedPromptTokens) =>
  L139: public static int EstimateTokens(string text) => Math.Max(1, text.Length / 4);
  L141: private static int EstimateTurns(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools)
## src/Agent.Core/Llm/LlmTypes.cs (29 lines)
4:public sealed record LlmRequest(string Prompt, bool RequiresToolCalling = false);
7:public sealed record LlmResponse(string Text, string ProfileId, string Model, long TokensUsed);
21:public sealed record ModelProfile(
## src/Agent.Core/Notifications/INotifier.cs (10 lines)
7:public interface INotifier
## src/Agent.Core/Ports/ILlmClient.cs (23 lines)
6:public interface ILlmClient
23:public sealed record ModelAnswer(string? Text, IReadOnlyList<ModelToolCall> ToolCalls, long InputTokens, long OutputTokens, string ProfileId);
## src/Agent.Core/Sandbox/ISandboxRunner.cs (31 lines)
8:public interface ISandboxRunner
22:public sealed record SandboxRequest(
31:public sealed record SandboxResult(int? ExitCode, string Stdout, string Stderr, bool TimedOut);
## src/Agent.Core/Security/ApiTokens.cs (66 lines)
13:public sealed record ApiTokenRecord(Guid Id, string Name, string TokenHash, string Scopes, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
16:public interface IApiTokenStore
28:public static class ApiTokenService
  L33: public static async Task<(ApiTokenRecord Record, string RawToken)> CreateAsync(
  L64: public static string Hash(string rawToken) =>
## src/Agent.Core/Shell/CommandPolicy.cs (75 lines)
7:public static class CommandPolicy
  L29: public static CommandDecision Evaluate(string command)
61:public enum CommandOutcome
68:public sealed record CommandDecision(CommandOutcome Outcome, string Reason)
  L70: public static CommandDecision Allow() => new(CommandOutcome.Allowed, "Allowed by policy.");
  L72: public static CommandDecision Deny(string reason) => new(CommandOutcome.Denied, reason);
  L74: public static CommandDecision RequireApproval(string reason) => new(CommandOutcome.RequiresApproval, reason);
## src/Agent.Core/Shell/IShellRunner.cs (17 lines)
4:public interface IShellRunner
9:public enum ShellKind
15:public sealed record ShellRequest(string Command, ShellKind Shell, TimeSpan Timeout);
17:public sealed record ShellResult(int? ExitCode, string Stdout, string Stderr, bool TimedOut);
## src/Agent.Core/Tasks/AgentTask.cs (22 lines)
13:public sealed record AgentTask(
## src/Agent.Core/Tasks/AgentTaskStatus.cs (12 lines)
4:public enum AgentTaskStatus
## src/Agent.Core/Tasks/ITaskDispatcher.cs (9 lines)
4:public interface ITaskDispatcher
## src/Agent.Core/Tasks/ITaskStore.cs (22 lines)
4:public interface ITaskStore
## src/Agent.Core/Tasks/TaskProcessor.cs (89 lines)
10:public sealed class TaskProcessor(ITaskStore store, AgentLoop agent, TimeProvider clock)
  L16: public async Task ProcessAsync(Guid taskId, CancellationToken cancellationToken)
  L65: private async Task<IReadOnlyList<ChatTurn>> BuildHistoryAsync(AgentTask task, CancellationToken cancellationToken)
  L88: private static string Shorten(string text) => text.Length <= MaxAnswerCharacters ? text : text[..MaxAnswerCharacters] + "\n[shortened]";
## src/Agent.Core/Tasks/TaskRecovery.cs (29 lines)
8:public static class TaskRecovery
  L12: public static async Task<int> RecoverAsync(ITaskStore store, ITaskDispatcher dispatcher, TimeProvider clock, CancellationToken cancellationToken)
## src/Agent.Core/Tasks/TaskService.cs (62 lines)
4:public sealed class TaskService(ITaskStore store, ITaskDispatcher queue, TimeProvider clock)
  L12: public async Task<SubmitResult> SubmitAsync(string prompt, string? idempotencyKey, CancellationToken cancellationToken, Guid? conversationId = null)
  L51: public Task<AgentTask?> GetAsync(Guid id, CancellationToken cancellationToken) =>
  L54: public Task<IReadOnlyList<AgentTask>> ListAsync(int limit, CancellationToken cancellationToken) =>
  L57: public Task<bool> IsStoreAvailableAsync(CancellationToken cancellationToken) =>
62:public sealed record SubmitResult(AgentTask Task, bool Created);
## src/Agent.Core/ToolForge/IToolPorts.cs (37 lines)
4:public interface IToolGenerator
10:public interface IToolCompiler
15:public sealed record CompileResult(bool Succeeded, IReadOnlyList<string> Errors);
18:public interface IToolTestRunner
23:public sealed record TestRunResult(bool Passed, string Summary);
26:public interface IToolRepository
34:public interface IToolHistory
## src/Agent.Core/ToolForge/LlmToolGenerator.cs (62 lines)
11:public sealed class LlmToolGenerator(ILlmClient llm) : IToolGenerator
  L16: public async Task<GeneratedTool?> GenerateAsync(ToolSpec spec, string? previousFeedback, CancellationToken cancellationToken)
  L31: public static string BuildPrompt(ToolSpec spec, string? previousFeedback)
  L59: private static string ToPascalCase(string name) =>
## src/Agent.Core/ToolForge/StaticChecks.cs (34 lines)
9:public static class StaticChecks
  L11: private static readonly (Regex Pattern, string Reason)[] Rules =
  L21: public static IReadOnlyList<string> Violations(GeneratedTool tool)
## src/Agent.Core/ToolForge/ToolForgeService.cs (187 lines)
11:public sealed class ToolForgeService(
  L26: public async Task<ForgeOutcome> ForgeAsync(ToolSpec spec, string actor, CancellationToken cancellationToken)
  L67: public async Task<ForgeOutcome> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
  L108: private async Task<List<string>> CheckAsync(ToolSpec spec, GeneratedTool tool, CancellationToken cancellationToken)
  L131: private async Task<ForgeOutcome> HoldForApprovalAsync(ToolSpec spec, string actor, CancellationToken cancellationToken)
  L150: private async Task<ForgeOutcome> PromoteAsync(ToolSpec spec, string reason, string actor, CancellationToken cancellationToken)
  L159: private Task AuditAsync(string actor, string action, string target, string result, CancellationToken cancellationToken) =>
166:public abstract record ForgeOutcome
  L168: public sealed record Promoted(string Name, string Path, string Commit) : ForgeOutcome;
  L170: public sealed record PendingApproval(Guid ApprovalId, DateTimeOffset ExpiresAt) : ForgeOutcome;
  L172: public sealed record Rejected(IReadOnlyList<string> Reasons) : ForgeOutcome;
176:public static class ToolSpecCodec
  L178: public static string Encode(ToolSpec spec) => System.Text.Json.JsonSerializer.Serialize(spec);
  L180: public static ToolSpec Decode(string payload)
## src/Agent.Core/ToolForge/ToolTypes.cs (46 lines)
6:public enum SideEffect
14:public sealed record ToolSpec(
  L25: public void Validate()
40:public sealed record GeneratedTool(string Source, string TestSource);
43:public static class PromotionTier
  L45: public static bool RequiresApproval(SideEffect effect) => effect != SideEffect.ReadOnly;
## src/Agent.Core/Tools/GeneralToolProvider.cs (84 lines)
14:public sealed class GeneralToolProvider(IShellRunner shell, IWebFetcher web, TimeProvider clock) : IToolProvider
  L30: public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);
  L32: public IReadOnlyList<ToolDescriptor> List() => Tools;
  L34: public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
  L77: private static string Required(IReadOnlyDictionary<string, string> inputs, string key) =>
  L82: private static string Truncate(string text) =>
## src/Agent.Core/Web/IWebFetcher.cs (11 lines)
7:public interface IWebFetcher
## src/Agent.Core/Workflows/IWorkflowPorts.cs (31 lines)
4:public interface IToolCatalog
10:public interface IToolListing
16:public interface IToolInvoker
22:public interface IWorkflowStore
## src/Agent.Core/Workflows/PlanValidator.cs (69 lines)
7:public static class PlanValidator
  L12: public static IReadOnlyList<string> Validate(WorkflowPlan plan, IToolCatalog catalog)
  L67: public static bool NeedsApproval(WorkflowPlan plan, IToolCatalog catalog) =>
## src/Agent.Core/Workflows/ToolRegistry.cs (47 lines)
4:public interface IToolProvider : IToolCatalog, IToolListing, IToolInvoker
12:public sealed class ToolRegistry(IEnumerable<IToolProvider> providers) : IToolCatalog, IToolListing, IToolInvoker
  L16: public ToolDescriptor? Find(string name)
  L30: public IReadOnlyList<ToolDescriptor> List() => sources
  L35: public Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
## src/Agent.Core/Workflows/WorkflowRunner.cs (155 lines)
10:public sealed class WorkflowRunner(
  L20: public async Task<WorkflowRun> RunAsync(string runId, CancellationToken cancellationToken)
  L69: private async Task<bool> RunStepAsync(
  L117: private static Dictionary<string, string> ResolveInputs(WorkflowStep step, Dictionary<string, StepRecord> done)
  L140: private async Task<WorkflowRun> FinishAsync(WorkflowRun run, RunStatus status, string? failedStep, CancellationToken cancellationToken)
  L148: private Task AuditAsync(WorkflowRun run, string action, string target, string result, CancellationToken cancellationToken) =>
  L153: private static string Truncate(string output) =>
## src/Agent.Core/Workflows/WorkflowService.cs (131 lines)
12:public sealed class WorkflowService(
  L24: public async Task<WorkflowRun> SubmitAsync(WorkflowPlan plan, string traceId, CancellationToken cancellationToken)
  L69: public async Task<WorkflowRun> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
  L113: public async Task<WorkflowRun?> CancelAsync(string runId, string actor, CancellationToken cancellationToken)
  L127: private Task AuditAsync(WorkflowRun run, string action, string target, CancellationToken cancellationToken) =>
## src/Agent.Core/Workflows/WorkflowTypes.cs (48 lines)
9:public sealed record WorkflowStep(string Id, string Tool, IReadOnlyDictionary<string, string> Inputs);
12:public sealed record WorkflowPlan(IReadOnlyList<WorkflowStep> Steps);
15:public sealed record ToolDescriptor(string Name, SideEffect SideEffect, IReadOnlyList<string> RequiredInputs, string Description = "");
17:public enum RunStatus
27:public enum StepStatus
34:public sealed record StepRecord(
43:public sealed record WorkflowRun(
## src/Agent.Core/Workspace/CheckpointRestoreActions.cs (103 lines)
11:public sealed class CheckpointRestoreActions(
  L22: public async Task<ApprovalRequest> RequestAsync(string checkpointId, string actor, CancellationToken cancellationToken)
  L47: public async Task<ApprovalRequest> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
  L97: private static string Truncate(string text) => text.Length <= MaxSummaryCharacters ? text : text[..MaxSummaryCharacters];
  L99: private Task AuditAsync(string actor, string action, string target, string result, CancellationToken cancellationToken) =>
## src/Agent.Core/Workspace/IWorkspaceCheckpoints.cs (20 lines)
8:public interface IWorkspaceCheckpoints
## src/Agent.Core/Workspace/IWorkspaceFileSystem.cs (24 lines)
7:public interface IWorkspaceFileSystem
## src/Agent.Core/Workspace/PatchApplier.cs (69 lines)
11:public static class PatchApplier
  L13: public static string ApplySingle(string original, string search, string replace)
  L33: public static string UnifiedDiff(string path, string before, string after)
69:public sealed class PatchException(string message) : InvalidOperationException(message);
## src/Agent.Core/Workspace/PathGuard.cs (40 lines)
7:public static class PathGuard
  L10: public static string Resolve(string root, string relativePath)
36:public sealed class PathOutsideWorkspaceException(string requestedPath)
  L39: public string RequestedPath { get; } = requestedPath;
## src/Agent.Core/Workspace/WorkspaceRunToolProvider.cs (77 lines)
12:public sealed partial class WorkspaceRunToolProvider(IShellRunner shell) : IToolProvider
  L33: private static partial Regex SafePath();
  L35: public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);
  L37: public IReadOnlyList<ToolDescriptor> List() => Tools;
  L39: public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
  L62: public static string BuildCommand(string path)
## src/Agent.Core/Workspace/WorkspaceService.cs (92 lines)
4:public sealed class WorkspaceService(IWorkspaceFileSystem files, IWorkspaceCheckpoints? checkpoints = null)
  L8: public Task<string> ReadAsync(string relativePath, CancellationToken cancellationToken) =>
  L12: public Task<IReadOnlyList<string>> ListFilesAsync(CancellationToken cancellationToken) =>
  L15: public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
  L45: public async Task<string> CreateAsync(string relativePath, string content, CancellationToken cancellationToken)
  L52: public async Task<string?> DeleteAsync(string relativePath, CancellationToken cancellationToken)
  L63: public async Task<string?> MoveAsync(string fromRelativePath, string toRelativePath, CancellationToken cancellationToken)
  L74: public async Task<EditResult> EditAsync(string relativePath, string search, string replace, CancellationToken cancellationToken)
90:public sealed record SearchHit(string Path, int Line, string Text);
92:public sealed record EditResult(string Path, string Diff, string? CheckpointId = null);
## src/Agent.Core/Workspace/WorkspaceToolProvider.cs (109 lines)
10:public sealed class WorkspaceToolProvider(WorkspaceService workspace) : IToolProvider
  L34: public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);
  L36: public IReadOnlyList<ToolDescriptor> List() => Tools;
  L38: public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
  L99: private static string Required(IReadOnlyDictionary<string, string> inputs, string key) =>
  L104: private static string CheckpointNote(string? checkpointId) =>
  L107: private static string Truncate(string text) =>
## src/Agent.Infrastructure/Devices/DataProtectionDeviceVault.cs (19 lines)
10:public sealed class DataProtectionDeviceVault(IDataProtectionProvider provider) : IDeviceVault
  L16: public string Protect(string plaintext) => protector.Protect(plaintext);
  L18: public string Unprotect(string protectedText) => protector.Unprotect(protectedText);
## src/Agent.Infrastructure/Devices/HttpDeviceTransport.cs (46 lines)
12:public sealed class HttpDeviceTransport(HttpClient http) : IDeviceTransport
  L14: public async Task<string> SendAsync(
## src/Agent.Infrastructure/HeadlessServiceCollectionExtensions.cs (35 lines)
10:public static class HeadlessServiceCollectionExtensions
  L13: public static IServiceCollection AddAgentHeadless(this IServiceCollection services, string? ntfyBaseUrl, string? ntfyTopic)
## src/Agent.Infrastructure/Llm/EfUsageLedger.cs (39 lines)
8:public sealed class EfUsageLedger(IDbContextFactory<AgentDbContext> factory) : IUsageLedger
  L10: public async Task<long> GetUsedAsync(string profileId, DateOnly day, CancellationToken cancellationToken)
  L20: public async Task AddAsync(string profileId, DateOnly day, long tokens, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Llm/ModelProfileOptions.cs (22 lines)
4:public sealed class ModelProfileOptions
  L6: public string Id { get; set; } = string.Empty;
  L8: public string ProviderId { get; set; } = string.Empty;
  L10: public string Model { get; set; } = string.Empty;
  L12: public bool SupportsToolCalling { get; set; }
  L14: public int ContextTokens { get; set; } = 8000;
  L16: public long? DailyTokenBudget { get; set; } (null: 100,000 with a key, unlimited without)
  L18: public bool Enabled { get; set; } = true;
  L21: public int MaxAttempts { get; set; } = 1;
## src/Agent.Infrastructure/Llm/OfflineModelProvider.cs (20 lines)
9:public sealed class OfflineModelProvider : IModelProvider
  L13: public string ProviderId => Id;
  L15: public Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Llm/OpenAiCompatibleProvider.cs (232 lines)
15:public sealed class OpenAiCompatibleProvider(string providerId, HttpClient http, string apiKeyVariable) : IModelProvider
  L17: public string ProviderId { get; } = providerId;
  L19: public async Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken)
  L25: public async Task<ChatReply> ChatAsync(
  L100: private static WireMessage ToWire(ChatTurn turn) => new(
  L111: private static WireTool ToWireTool(ModelTool tool)
  L125: private static ModelToolCall ToModelCall(ResponseToolCall call)
  L143: private static long EstimateTokens(string text) => LlmRouter.EstimateTokens(text);
  L146: public sealed record WireRequest(
  L152: public sealed record WireMessage(
  L158: public sealed record WireToolCall(
  L163: public sealed record WireFunctionCall(
  L167: public sealed record WireTool(
  L171: public sealed record WireFunction(
  L176: public sealed record WireParameters(
  L182: public sealed class ChatResponse
  L185: public List<Choice> Choices { get; init; } = [];
  L188: public Usage? Usage { get; init; }
  L191: public sealed class Choice
  L194: public ChoiceMessage? Message { get; init; }
  L197: public sealed class ChoiceMessage
  L200: public string? Content { get; init; }
  L203: public List<ResponseToolCall>? ToolCalls { get; init; }
  L206: public sealed class ResponseToolCall
  L209: public string? Id { get; init; }
  L212: public ResponseFunctionCall? Function { get; init; }
  L215: public sealed class ResponseFunctionCall
  L218: public string? Name { get; init; }
  L221: public string? Arguments { get; init; }
  L224: public sealed class Usage
  L227: public long PromptTokens { get; init; }
  L230: public long CompletionTokens { get; init; }
## src/Agent.Infrastructure/Llm/ProviderOptions.cs (11 lines)
4:public sealed class ProviderOptions
  L6: public string Id { get; set; } = string.Empty;
  L8: public string BaseUrl { get; set; } = string.Empty;
  L10: public string ApiKeyVariable { get; set; } = string.Empty;
## src/Agent.Infrastructure/Mcp/McpServerOptions.cs (35 lines)
7:public sealed class McpServerOptions
  L9: public string Name { get; set; } = string.Empty;
  L11: public string Command { get; set; } = string.Empty;
  L13: public List<string> Arguments { get; set; } = [];
  L19: public string Scopes { get; set; } = string.Empty;
  L21: public List<McpToolOptions> Tools { get; set; } = [];
24:public sealed class McpToolOptions
  L26: public string Name { get; set; } = string.Empty;
  L29: public string SideEffect { get; set; } = string.Empty;
  L31: public List<string> RequiredInputs { get; set; } = [];
  L34: public string? Description { get; set; }
## src/Agent.Infrastructure/Mcp/McpToolGateway.cs (138 lines)
11:public sealed class McpToolGateway : IToolProvider, IAsyncDisposable
  L17: private McpToolGateway()
  L22: public IReadOnlyList<string> UnavailableServers => unavailableServers;
  L24: public static async Task<McpToolGateway> ConnectAsync(IEnumerable<McpServerOptions> servers, CancellationToken cancellationToken)
  L36: public ToolDescriptor? Find(string name) => tools.TryGetValue(name, out var registration) ? registration.Descriptor : null;
  L38: public IReadOnlyList<ToolDescriptor> List() => tools.Values.Select(registration => registration.Descriptor)
  L42: public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
  L61: public async ValueTask DisposeAsync()
  L69: private async Task ConnectOneAsync(McpServerOptions server, CancellationToken cancellationToken)
  L114: internal static Dictionary<string, string?> ServerEnvironment(string scopes)
  L137: private sealed record Registration(ToolDescriptor Descriptor, McpClient Client, string RemoteName);
## src/Agent.Infrastructure/Notifications/NotifierQuotaAlerts.cs (18 lines)
7:public sealed class NotifierQuotaAlerts(INotifier notifier) : IQuotaAlerts
  L9: public Task RaiseAsync(string profileId, long usedTokens, long budgetTokens, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Notifications/NtfyNotifier.cs (31 lines)
11:public sealed class NtfyNotifier(HttpClient http, string topic) : INotifier
  L13: public async Task NotifyAsync(string title, string message, CancellationToken cancellationToken)
28:public sealed class NullNotifier : INotifier
  L30: public Task NotifyAsync(string title, string message, CancellationToken cancellationToken) => Task.CompletedTask;
## src/Agent.Infrastructure/Notifications/TaskJobRunner.cs (18 lines)
10:public sealed class TaskJobRunner(TaskService tasks, TimeProvider clock) : IScheduledJobRunner
  L12: public async Task RunAsync(Schedule schedule, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Persistence/AgentDbContext.cs (139 lines)
6:public sealed class AgentDbContext(DbContextOptions<AgentDbContext> options) : DbContext(options)
  L15: public DbSet<TaskRow> Tasks => Set<TaskRow>();
  L17: public DbSet<UsageRow> Usage => Set<UsageRow>();
  L19: public DbSet<AuditRow> Audit => Set<AuditRow>();
  L21: public DbSet<ApprovalRow> Approvals => Set<ApprovalRow>();
  L23: public DbSet<ScheduleRow> Schedules => Set<ScheduleRow>();
  L25: public DbSet<ApiTokenRow> ApiTokens => Set<ApiTokenRow>();
  L27: public DbSet<WorkflowRunRow> WorkflowRuns => Set<WorkflowRunRow>();
  L29: public DbSet<WorkflowStepRow> WorkflowSteps => Set<WorkflowStepRow>();
  L31: public DbSet<DeviceRow> Devices => Set<DeviceRow>();
  L33: protected override void OnModelCreating(ModelBuilder modelBuilder)
## src/Agent.Infrastructure/Persistence/AgentDbContextFactory.cs (19 lines)
10:public sealed class AgentDbContextFactory : IDesignTimeDbContextFactory<AgentDbContext>
  L12: public AgentDbContext CreateDbContext(string[] args)
## src/Agent.Infrastructure/Persistence/ApiTokenRow.cs (16 lines)
3:public sealed class ApiTokenRow
  L5: public Guid Id { get; set; }
  L7: public string Name { get; set; } = string.Empty;
  L9: public string TokenHash { get; set; } = string.Empty;
  L11: public string Scopes { get; set; } = string.Empty;
  L13: public DateTimeOffset CreatedAt { get; set; }
  L15: public DateTimeOffset? RevokedAt { get; set; }
## src/Agent.Infrastructure/Persistence/ApprovalRow.cs (22 lines)
3:public sealed class ApprovalRow
  L5: public Guid Id { get; set; }
  L7: public string Kind { get; set; } = string.Empty;
  L9: public string Target { get; set; } = string.Empty;
  L11: public string Payload { get; set; } = string.Empty;
  L13: public string Status { get; set; } = string.Empty;
  L15: public DateTimeOffset CreatedAt { get; set; }
  L17: public DateTimeOffset ExpiresAt { get; set; }
  L19: public DateTimeOffset? DecidedAt { get; set; }
  L21: public string? ResultSummary { get; set; }
## src/Agent.Infrastructure/Persistence/AuditRow.cs (20 lines)
3:public sealed class AuditRow
  L5: public Guid Id { get; set; }
  L7: public DateTimeOffset Time { get; set; }
  L9: public string Actor { get; set; } = string.Empty;
  L11: public string Action { get; set; } = string.Empty;
  L13: public string Target { get; set; } = string.Empty;
  L15: public string? Tier { get; set; }
  L17: public string Result { get; set; } = string.Empty;
  L19: public string? TraceId { get; set; }
## src/Agent.Infrastructure/Persistence/DatabaseInitializer.cs (78 lines)
11:public static class DatabaseInitializer
  L15: public static async Task EnsureSchemaAsync(IDbContextFactory<AgentDbContext> factory, CancellationToken cancellationToken)
  L41: private static async Task MigrateWithLockAsync(AgentDbContext db, CancellationToken cancellationToken)
  L62: private static async Task ApplyPostgresAppendOnlyAsync(AgentDbContext db, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Persistence/DatabaseOptions.cs (17 lines)
7:public sealed class DatabaseOptions
  L12: public string Provider { get; set; } = SqliteProvider;
  L14: public string ConnectionString { get; set; } = "Data Source=agent.db";
  L16: public bool IsPostgres => string.Equals(Provider, PostgresProvider, StringComparison.OrdinalIgnoreCase);
## src/Agent.Infrastructure/Persistence/DeviceRow.cs (16 lines)
4:public sealed class DeviceRow
  L6: public string Id { get; set; } = string.Empty;
  L8: public string Name { get; set; } = string.Empty;
  L10: public string Endpoint { get; set; } = string.Empty;
  L12: public string CapabilitiesJson { get; set; } = string.Empty;
  L15: public string? ProtectedSecret { get; set; }
## src/Agent.Infrastructure/Persistence/EfApiTokenStore.cs (52 lines)
6:public sealed class EfApiTokenStore(IDbContextFactory<AgentDbContext> factory) : IApiTokenStore
  L8: public async Task AddAsync(ApiTokenRecord token, CancellationToken cancellationToken)
  L15: public async Task<ApiTokenRecord?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken)
  L24: public async Task<IReadOnlyList<ApiTokenRecord>> ListAsync(CancellationToken cancellationToken)
  L31: public async Task RevokeAsync(Guid id, DateTimeOffset revokedAt, CancellationToken cancellationToken)
  L40: private static ApiTokenRow ToRow(ApiTokenRecord token) => new()
  L50: private static ApiTokenRecord ToRecord(ApiTokenRow row) => new(
## src/Agent.Infrastructure/Persistence/EfApprovalStore.cs (68 lines)
6:public sealed class EfApprovalStore(IDbContextFactory<AgentDbContext> factory) : IApprovalStore
  L8: public async Task AddAsync(ApprovalRequest request, CancellationToken cancellationToken)
  L15: public async Task UpdateAsync(ApprovalRequest request, CancellationToken cancellationToken)
  L22: public async Task<ApprovalRequest?> GetAsync(Guid id, CancellationToken cancellationToken)
  L30: public async Task<IReadOnlyList<ApprovalRequest>> ListAsync(ApprovalStatus? status, int limit, CancellationToken cancellationToken)
  L45: private static ApprovalRow ToRow(ApprovalRequest request) => new()
  L58: private static ApprovalRequest ToRecord(ApprovalRow row) => new(
## src/Agent.Infrastructure/Persistence/EfAuditLog.cs (38 lines)
7:public sealed class EfAuditLog(IDbContextFactory<AgentDbContext> factory) : IAuditLog
  L9: public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken)
  L26: public async Task<IReadOnlyList<AuditEntry>> ListRecentAsync(int limit, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Persistence/EfDeviceStore.cs (61 lines)
7:public sealed class EfDeviceStore(IDbContextFactory<AgentDbContext> factory) : IDeviceStore
  L9: public async Task<bool> AddAsync(DeviceManifest device, string protectedSecret, CancellationToken cancellationToken)
  L29: public async Task<DeviceManifest?> GetAsync(string id, CancellationToken cancellationToken)
  L37: public async Task<IReadOnlyList<DeviceManifest>> ListAsync(CancellationToken cancellationToken)
  L45: public async Task<string?> GetProtectedSecretAsync(string id, CancellationToken cancellationToken)
  L55: private static DeviceManifest ToRecord(DeviceRow row) => new(
## src/Agent.Infrastructure/Persistence/EfScheduleStore.cs (46 lines)
6:public sealed class EfScheduleStore(IDbContextFactory<AgentDbContext> factory) : IScheduleStore
  L8: public async Task AddAsync(Schedule schedule, CancellationToken cancellationToken)
  L15: public async Task UpdateAsync(Schedule schedule, CancellationToken cancellationToken)
  L22: public async Task<IReadOnlyList<Schedule>> ListAsync(CancellationToken cancellationToken)
  L29: private static ScheduleRow ToRow(Schedule schedule) => new()
  L39: private static Schedule ToRecord(ScheduleRow row) => new(
## src/Agent.Infrastructure/Persistence/EfTaskStore.cs (105 lines)
7:public sealed class EfTaskStore(IDbContextFactory<AgentDbContext> factory) : ITaskStore
  L9: public async Task AddAsync(AgentTask task, CancellationToken cancellationToken)
  L16: public async Task UpdateAsync(AgentTask task, CancellationToken cancellationToken)
  L23: public async Task<AgentTask?> GetAsync(Guid id, CancellationToken cancellationToken)
  L31: public async Task<AgentTask?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
  L40: public async Task<IReadOnlyList<AgentTask>> ListAsync(int limit, CancellationToken cancellationToken)
  L51: public async Task<IReadOnlyList<AgentTask>> ListConversationAsync(Guid conversationId, int limit, CancellationToken cancellationToken)
  L63: public async Task<IReadOnlyList<AgentTask>> ListByStatusAsync(AgentTaskStatus status, int limit, CancellationToken cancellationToken)
  L76: public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
  L82: private static TaskRow ToRow(AgentTask task) => new()
  L95: private static AgentTask ToTask(TaskRow row) => new(
## src/Agent.Infrastructure/Persistence/EfWorkflowStore.cs (97 lines)
8:public sealed class EfWorkflowStore(IDbContextFactory<AgentDbContext> factory) : IWorkflowStore
  L10: public async Task SaveRunAsync(WorkflowRun run, CancellationToken cancellationToken)
  L30: public async Task<WorkflowRun?> GetRunAsync(string runId, CancellationToken cancellationToken)
  L38: public async Task SaveStepAsync(StepRecord record, CancellationToken cancellationToken)
  L65: public async Task<IReadOnlyList<StepRecord>> GetStepsAsync(string runId, CancellationToken cancellationToken)
  L82: private static WorkflowRunRow ToRow(WorkflowRun run) => new()
  L91: private static WorkflowRun ToRecord(WorkflowRunRow row) => new(
## src/Agent.Infrastructure/Persistence/ScheduleRow.cs (17 lines)
3:public sealed class ScheduleRow
  L5: public Guid Id { get; set; }
  L7: public string Name { get; set; } = string.Empty;
  L9: public string CronExpression { get; set; } = string.Empty;
  L11: public string Prompt { get; set; } = string.Empty;
  L13: public bool Enabled { get; set; }
  L16: public long? LastRunTicks { get; set; }
## src/Agent.Infrastructure/Persistence/TaskRow.cs (23 lines)
4:public sealed class TaskRow
  L6: public Guid Id { get; set; }
  L8: public string Prompt { get; set; } = string.Empty;
  L10: public string Status { get; set; } = string.Empty;
  L12: public string? IdempotencyKey { get; set; }
  L14: public string? Result { get; set; }
  L16: public string? Error { get; set; }
  L18: public DateTimeOffset CreatedAt { get; set; }
  L20: public DateTimeOffset UpdatedAt { get; set; }
  L22: public Guid? ConversationId { get; set; }
## src/Agent.Infrastructure/Persistence/UsageRow.cs (11 lines)
4:public sealed class UsageRow
  L6: public string ProfileId { get; set; } = string.Empty;
  L8: public string Day { get; set; } = string.Empty;
  L10: public long Tokens { get; set; }
## src/Agent.Infrastructure/Persistence/WorkflowRows.cs (31 lines)
4:public sealed class WorkflowRunRow
  L6: public string RunId { get; set; } = string.Empty;
  L8: public string PlanJson { get; set; } = string.Empty;
  L10: public string Status { get; set; } = string.Empty;
  L12: public string? TraceId { get; set; }
  L14: public string? FailedStep { get; set; }
18:public sealed class WorkflowStepRow
  L20: public string RunId { get; set; } = string.Empty;
  L22: public string StepId { get; set; } = string.Empty;
  L24: public string Status { get; set; } = string.Empty;
  L26: public string Output { get; set; } = string.Empty;
  L28: public string? IdempotencyKey { get; set; }
  L30: public int Attempts { get; set; }
## src/Agent.Infrastructure/Queue/ChannelTaskDispatcher.cs (20 lines)
7:public sealed class ChannelTaskDispatcher : ITaskDispatcher
  L15: public ValueTask EnqueueAsync(Guid taskId, CancellationToken cancellationToken) =>
  L18: public ValueTask<Guid> DequeueAsync(CancellationToken cancellationToken) =>
## src/Agent.Infrastructure/ServiceCollectionExtensions.cs (128 lines)
23:public static class ServiceCollectionExtensions
  L31: public static IServiceCollection AddAgentInfrastructure(
  L87: private static List<ModelProfile> BuildProfiles(IReadOnlyList<ModelProfileOptions> options)
  L112: private static List<IModelProvider> BuildProviders(IReadOnlyList<ProviderOptions> options)
## src/Agent.Infrastructure/ToolForge/FileToolRepository.cs (73 lines)
10:public sealed class FileToolRepository(string toolsRoot) : IToolRepository
  L16: public async Task StageAsync(ToolSpec spec, GeneratedTool tool, CancellationToken cancellationToken)
  L26: public async Task<string> PromoteAsync(ToolSpec spec, string reason, CancellationToken cancellationToken)
  L65: private static void EnsureInside(string root, string candidate)
## src/Agent.Infrastructure/ToolForge/GitToolHistory.cs (49 lines)
10:public sealed class GitToolHistory(string repositoryRoot) : IToolHistory
  L14: public async Task<string> CommitAsync(string relativePath, string message, CancellationToken cancellationToken)
  L22: private async Task<string> RunGitAsync(CancellationToken cancellationToken, params string[] arguments)
## src/Agent.Infrastructure/ToolForge/PromotedToolIndex.cs (51 lines)
6:public sealed record PromotedTool(string Name, string Domain, string SideEffect, string Purpose, DateTimeOffset PromotedAt);
12:public sealed class PromotedToolIndex(string toolsRoot)
  L16: public Task<IReadOnlyList<PromotedTool>> ListAsync(int limit, CancellationToken cancellationToken)
## src/Agent.Infrastructure/ToolForge/RoslynToolCompiler.cs (54 lines)
11:public sealed class RoslynToolCompiler : IToolCompiler
  L15: public CompileResult Compile(GeneratedTool tool)
  L43: private static List<MetadataReference> LoadFrameworkReferences()
## src/Agent.Infrastructure/Web/HttpWebFetcher.cs (143 lines)
14:public sealed partial class HttpWebFetcher(HttpClient http) : IWebFetcher
  L18: public async Task<string> FetchTextAsync(Uri url, CancellationToken cancellationToken)
  L62: private static async Task EnsurePublicAddressAsync(string host, CancellationToken cancellationToken)
  L80: private static bool IsNonPublic(IPAddress address)
  L107: private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
  L127: private static string ToReadableText(string html)
  L136: private static partial Regex ScriptsAndStyles();
  L139: private static partial Regex Tags();
  L142: private static partial Regex Spaces();
## src/Agent.Infrastructure/Workspace/GitWorkspaceCheckpoints.cs (193 lines)
12:public sealed partial class GitWorkspaceCheckpoints(string repositoryRoot) : IWorkspaceCheckpoints
  L21: private static partial Regex CommitIdPattern();
  L23: public async Task<IReadOnlyList<string>> ListAsync(int limit, CancellationToken cancellationToken)
  L35: public async Task RestoreAsync(string checkpointId, CancellationToken cancellationToken)
  L65: private bool IsRepository() =>
  L68: private static void TryDelete(string path)
  L80: public async Task<string?> CreateAsync(string label, CancellationToken cancellationToken)
  L128: private async Task<string?> TryRunGitAsync(string[] arguments, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken)
  L140: private async Task<string> RunGitAsync(IEnumerable<string> arguments, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken)
## src/Agent.Infrastructure/Workspace/LocalWorkspaceFileSystem.cs (176 lines)
9:public sealed class LocalWorkspaceFileSystem : IWorkspaceFileSystem
  L25: private readonly string root;
  L27: public LocalWorkspaceFileSystem(string root)
  L33: public async Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken)
  L39: public async Task CreateTextAsync(string relativePath, string content, CancellationToken cancellationToken)
  L51: public async Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken)
  L62: public Task DeleteTextAsync(string relativePath, CancellationToken cancellationToken)
  L75: public Task MoveTextAsync(string fromRelativePath, string toRelativePath, CancellationToken cancellationToken)
  L96: public Task<IReadOnlyList<string>> ListTextFilesAsync(CancellationToken cancellationToken)
  L139: private string ResolveTextFile(string relativePath)
  L150: private string ResolveSafe(string relativePath)
  L171: private static bool IsLink(string path)
## src/Agent.Sandbox/DockerSandboxRunner.cs (184 lines)
11:public sealed class DockerSandboxRunner(IReadOnlySet<string> allowedImages, string dockerExecutable = "docker") : ISandboxRunner
  L19: public async Task<SandboxResult> RunAsync(SandboxRequest request, CancellationToken cancellationToken)
  L82: public static IReadOnlyList<string> BuildRunArguments(SandboxRequest request, string name, string workspace)
  L117: private async Task RemoveContainerAsync(string name)
  L144: private static void TryKill(Process process)
  L159: private static void CopyIfPresent(ProcessStartInfo startInfo, string name)
  L168: private static async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken cancellationToken)
## src/Agent.Sandbox/SandboxToolTestRunner.cs (108 lines)
11:public sealed class SandboxToolTestRunner(ISandboxRunner sandbox, string image, string scratchRoot) : IToolTestRunner
  L32: public async Task<TestRunResult> RunAsync(ToolSpec spec, GeneratedTool tool, CancellationToken cancellationToken)
  L81: private static Dictionary<string, string> Variables() => new(StringComparer.Ordinal)
  L90: private static string Tail(string text)
  L97: private static void TryDeleteFolder(string folder)
## src/Agent.Worker/Program.cs (7 lines)
```
