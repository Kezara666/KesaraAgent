using System.Text.Json;
using Agent.Core.Approvals;
using Agent.Core.Audit;
using Agent.Core.Governance;
using Agent.Core.Llm;
using Agent.Core.Memory;
using Agent.Core.Ports;
using Agent.Core.Skills;
using Agent.Core.Tasks;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Agent.Core.Workspace;

namespace Agent.Core.Agent;

/// <summary>The outcome of one agent run: the final answer, how many model steps ran, and any approvals still waiting.</summary>
/// ModelUsed is the profile that wrote the final answer. ModelRequested is the picked model for this run, or null for automatic.
/// Activity is what the agent thought and did, step by step. Context is how full the model's context was on the last call.
/// ModelFailures lists the models that failed before the one that answered last, as "profile:reason" codes.
public sealed record AgentRunResult(
    string Text,
    int Steps,
    IReadOnlyList<Guid> PendingApprovals,
    string? ModelUsed = null,
    string? ModelRequested = null,
    IReadOnlyList<AgentStep>? Activity = null,
    ContextUse? Context = null,
    IReadOnlyList<string>? ModelFailures = null);

/// <summary>
/// The agent loop. The model proposes tool calls, the agent checks each one against the registry, runs read-only tools,
/// and holds anything that changes data or leaves the machine for a person. Results go back to the model until it
/// answers in text, or until the step limit stops the run. In auto mode the person has approved in advance, so calls
/// that change data run at once, each one recorded in the audit log, and the run gets more steps.
/// </summary>
/// The harness helps small local models (FR-4.3, FR-11.x): tool calls written as text are recovered, misspelled tool
/// names are matched, read-only calls in one answer run side by side, a long run is compacted before it outgrows the
/// context window, the model keeps a todo list, and lasting memory and saved skills are added to the prompt.
public sealed class AgentLoop(
    ILlmClient llm,
    IToolCatalog catalog,
    IToolListing listing,
    IToolInvoker invoker,
    IApprovalStore approvals,
    IAuditLog audit,
    TimeProvider clock,
    AgentStepLimits? stepLimits = null,
    IWorkspaceFileSystem? workspace = null,
    MemoryStore? memory = null,
    SkillLibrary? skills = null)
{
    /// <summary>
    /// The owner's notes for the agent, a file in the workspace. Its text is added to the system prompt of every run, so
    /// lessons from earlier runs carry over. A missing or unreadable file adds nothing.
    /// </summary>
    public const string NotesFile = "AGENT.md";

    // Notes go into every prompt, so they are kept short enough to leave room in a small model's context window.
    public const int MaxNotesCharacters = 6000;

    // The default step limits. Configuration can change them through AgentStepLimits.
    public const int MaxSteps = 6;
    public const int AutoMaxSteps = 20;
    public const string ApprovalKind = "agent.tool";
    public const string AutoApprovedAction = "agent.tool.auto-approved";

    private const int MaxToolOutputCharacters = 8000;

    private const string HeldSummaryPrompt =
        "Your proposed change is waiting for a person to approve it, so do not propose it again. "
        + "In a few sentences, say what you proposed and what you will do once it is approved.";

    private const string HeldFallbackText = "I proposed a change. It runs only after you approve it.";

    private const string StepLimitSummaryPrompt =
        "You have reached the step limit, so you cannot call any more tools. "
        + "In a few sentences, say what you have done, what is still not done, and whether the request is finished.";

    private const string StepLimitPrefix = "I reached the step limit.";
    private const string StepLimitFallbackText = StepLimitPrefix + " Ask again with a narrower request.";
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromHours(24);

    private const string SystemPrompt =
        "You are a careful assistant with tools. Use a tool when it helps. Read or search files before you describe them. "
        + "Before you say a file does not exist, call workspace_list. To run a script, use workspace_run on a file that is in the workspace. "
        + "Do not invent file contents. A change to a file, a new file, or a script run is only proposed, and it runs after a person approves it. Say so when that applies.";

    private const string AutoSystemPrompt =
        "You are a careful assistant with tools. Use a tool when it helps. Read or search files before you describe them. "
        + "Before you say a file does not exist, call workspace_list. To run a script, use workspace_run on a file that is in the workspace. "
        + "Do not invent file contents. Auto mode is on: changes to files, script runs, and web fetches run at once, without asking. "
        + "After a change, check the result, for example by running the tests, and fix what fails. Then say what you changed.";

    private const string HostPrompt =
        " shell_run and workspace_run run in Windows PowerShell on the person's own computer, "
        + "in the workspace folder, with network access. Use PowerShell commands, and be careful with anything you cannot undo. "
        + "PowerShell reads [ and ] in a path as a wildcard, so a path that contains them is reported missing even when it "
        + "exists. Always pass paths with -LiteralPath, for example Test-Path -LiteralPath, Get-ChildItem -LiteralPath, "
        + "Get-Content -LiteralPath, and Get-FileHash -LiteralPath.";

    private const string TodoPrompt =
        " For a task with several steps, first write a short plan with the todo tool, and keep it current as you work.";

    private const string MemoryPrompt =
        " When you learn a lasting fact about this computer or what the person prefers, save it with the memory tool.";

    private const string SkillsPrompt =
        " After you finish a hard task with a procedure worth reusing, save it as a skill with skill_manage.";

    // Read-only calls in one answer run side by side, at most this many at once.
    private const int MaxParallelCalls = 4;

    /// <summary>
    /// Runs the loop for one request. With <paramref name="autoApprove"/>, calls that change data run without being held
    /// and the step limit is the configured Auto limit (<see cref="AutoMaxSteps"/> by default); otherwise they are held
    /// for a person and the limit is the approval limit (<see cref="MaxSteps"/> by default). Commands and scripts run on the owner's computer. <paramref name="onProgress"/>, when given,
    /// receives a snapshot of the steps after every model answer and every tool call, so a person can watch the run.
    /// </summary>
    public async Task<AgentRunResult> RunAsync(
        string prompt,
        string actor,
        string runId,
        string? traceId,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatTurn>? history = null,
        Guid? conversationId = null,
        bool autoApprove = false,
        Func<AgentProgress, CancellationToken, Task>? onProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        var tools = listing.List()
            .Select(tool => new ModelTool(tool.Name, tool.Description, tool.RequiredInputs, tool.OptionalInputs))
            .ToList();

        // The todo list lives in the run. A registered tool of the same name wins, so nothing is shadowed.
        var todo = new TodoList();
        var ownTodo = catalog.Find(TodoList.Name) is null;
        if (ownTodo)
        {
            tools.Add(new ModelTool(TodoList.Name, TodoList.Description, [], ["items"]));
        }

        var toolNames = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var turns = new List<ChatTurn>
        {
            new("system", await SystemPromptAsync(autoApprove, toolNames, cancellationToken).ConfigureAwait(false)),
        };
        turns.AddRange(history ?? []);
        turns.Add(new ChatTurn("user", prompt));
        var promptIndex = turns.Count - 1;
        var pending = new List<Guid>();
        var limits = stepLimits ?? AgentStepLimits.Default;
        var stepLimit = autoApprove ? limits.Auto : limits.Approval;
        var activity = new AgentActivity();
        var compactor = new ContextCompactor(llm);

        async Task ReportAsync()
        {
            if (onProgress is not null)
            {
                await onProgress(activity.Snapshot(), cancellationToken).ConfigureAwait(false);
            }
        }

        // A provider that streams reports the reply while it is written, so a person sees the thinking as it happens
        // instead of waiting for the whole reply. The finished answer then replaces the live text.
        async Task<ModelAnswer> AskAsync()
        {
            if (onProgress is null)
            {
                return await llm.ChatAsync(turns, tools, cancellationToken).ConfigureAwait(false);
            }

            using var stream = ModelReplyWatch.Observe(async (update, _) =>
            {
                activity.SetLive(update);
                try
                {
                    await ReportAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Showing progress is best effort. It must never fail the model call.
                }
            });
            try
            {
                return await llm.ChatAsync(turns, tools, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                activity.SetLive(null);
            }
        }

        AgentRunResult Finish(string text, int steps, ModelAnswer answer) =>
            new(text, steps, pending, answer.ProfileId, answer.RequestedProfileId, activity.Snapshot().Steps, activity.Context, answer.Failures);

        for (var step = 1; step <= stepLimit; step++)
        {
            var answer = Repair(await AskAsync().ConfigureAwait(false), toolNames);

            // Text beside tool calls is the model talking while it works. A final answer is shown as the result instead.
            activity.AddAnswer(answer, includeText: answer.ToolCalls.Count > 0);
            await ReportAsync().ConfigureAwait(false);
            if (answer.ToolCalls.Count == 0)
            {
                return Finish(answer.Text ?? string.Empty, step, answer);
            }

            turns.Add(new ChatTurn("assistant", answer.Text, answer.ToolCalls));
            var heldBefore = pending.Count;
            if (CanRunTogether(answer.ToolCalls, ownTodo))
            {
                var outcomes = await RunTogetherAsync(answer.ToolCalls, actor, runId, traceId, cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < outcomes.Count; index++)
                {
                    turns.Add(new ChatTurn("tool", outcomes[index].Output, ToolCallId: answer.ToolCalls[index].Id));
                    activity.AddTool(answer.ToolCalls[index], outcomes[index].Status);
                }

                await ReportAsync().ConfigureAwait(false);
            }
            else
            {
                foreach (var call in answer.ToolCalls)
                {
                    var outcome = ownTodo && call.Name == TodoList.Name
                        ? new ToolOutcome(todo.Update(call.Arguments.GetValueOrDefault("items")), "done")
                        : await ExecuteAsync(call, actor, runId, traceId, pending, conversationId, autoApprove, toolNames, cancellationToken)
                            .ConfigureAwait(false);
                    turns.Add(new ChatTurn("tool", outcome.Output, ToolCallId: call.Id));
                    activity.AddTool(call, outcome.Status);
                    await ReportAsync().ConfigureAwait(false);
                }
            }

            if (pending.Count > heldBefore)
            {
                // Something now waits for a person. Nothing more can happen until they decide, and a model that keeps
                // calling tools here only proposes the same change again. Ask once for a text answer and stop.
                // The tools stay in the request, because some providers refuse a conversation with tool results but no
                // tool definitions. Any tool call in this answer is ignored.
                turns.Add(new ChatTurn("user", HeldSummaryPrompt));
                var held = await AskAsync().ConfigureAwait(false);
                activity.AddAnswer(held, includeText: false);
                await ReportAsync().ConfigureAwait(false);
                return Finish(string.IsNullOrWhiteSpace(held.Text) ? HeldFallbackText : held.Text, step + 1, held);
            }

            // A small model forgets the limit. Near the end it is told how many steps are left, on the last tool result.
            var left = stepLimit - step;
            if (stepLimit >= 4 && left is 1 or 2)
            {
                var last = turns[^1];
                turns[^1] = last with { Content = last.Content + $"\n\n[{left} model step{(left == 1 ? string.Empty : "s")} left in this run. Finish the work, or say what is still not done.]" };
            }

            // Before the conversation outgrows the window, the middle of the run is summarized (FR-4.3).
            if (left > 0 && ContextCompactor.ShouldCompact(answer))
            {
                var compacted = await compactor.CompactAsync(turns, promptIndex, todo.HasItems ? todo.Render() : null, cancellationToken)
                    .ConfigureAwait(false);
                if (compacted is not null)
                {
                    turns.Clear();
                    turns.AddRange(compacted.Turns);
                    promptIndex = compacted.PromptIndex;
                    activity.AddNote($"Context was getting full, so {compacted.SummarizedTurns} earlier messages were summarized.");
                    await ReportAsync().ConfigureAwait(false);
                }
            }
        }

        // The work may be done or half done. One more turn, without running tools, lets the model say which.
        turns.Add(new ChatTurn("user", StepLimitSummaryPrompt));
        var summary = await AskAsync().ConfigureAwait(false);
        activity.AddAnswer(summary, includeText: false);
        await ReportAsync().ConfigureAwait(false);
        var text = string.IsNullOrWhiteSpace(summary.Text) ? StepLimitFallbackText : StepLimitPrefix + " " + summary.Text.Trim();
        return Finish(text, stepLimit, summary);
    }

    /// <summary>What a tool call returned to the model, and a short status for the activity list.</summary>
    private sealed record ToolOutcome(string Output, string Status);

    private async Task<ToolOutcome> ExecuteAsync(
        ModelToolCall call,
        string actor,
        string runId,
        string? traceId,
        List<Guid> pending,
        Guid? conversationId,
        bool autoApprove,
        IReadOnlyCollection<string> toolNames,
        CancellationToken cancellationToken)
    {
        var descriptor = catalog.Find(call.Name);
        if (descriptor is null)
        {
            await AuditAsync(actor, "agent.tool.refused", call.Name, "Unknown tool", traceId, cancellationToken).ConfigureAwait(false);

            // A small model recovers faster when it is told what it may have meant.
            var near = ToolCallRepair.Suggest(call.Name, toolNames);
            var hint = near.Count > 0
                ? $" Did you mean {string.Join(" or ", near.Select(name => "'" + name + "'"))}?"
                : $" Available tools: {string.Join(", ", toolNames.Order(StringComparer.Ordinal))}.";
            return new ToolOutcome($"Error: the tool '{call.Name}' does not exist.{hint}", "refused: no such tool");
        }

        var missing = descriptor.RequiredInputs.Where(input => !call.Arguments.ContainsKey(input)).ToList();
        if (missing.Count > 0)
        {
            var optional = descriptor.OptionalInputs is { Count: > 0 } extra ? $"; optional: {string.Join(", ", extra)}" : string.Empty;
            return new ToolOutcome(
                $"Error: missing inputs for '{call.Name}': {string.Join(", ", missing)}. It takes: {string.Join(", ", descriptor.RequiredInputs)}{optional}. Call it again with every required input.",
                $"refused: missing {string.Join(", ", missing)}");
        }

        var changesData = descriptor.SideEffect != SideEffect.ReadOnly;
        if (changesData && !autoApprove)
        {
            // Anything that changes data or leaves the machine waits for a person. The model is told so, and the
            // approval holds the exact call, so the approver sees what would run.
            var now = clock.GetUtcNow();
            var request = new ApprovalRequest(
                Guid.CreateVersion7(),
                ApprovalKind,
                call.Name,
                JsonSerializer.Serialize(new HeldCall(call.Name, call.Arguments, conversationId)),
                ApprovalStatus.Pending,
                now,
                now.Add(ApprovalLifetime),
                DecidedAt: null,
                ResultSummary: null);
            await approvals.AddAsync(request, cancellationToken).ConfigureAwait(false);
            await AuditAsync(actor, "agent.tool.held", call.Name, "Pending", traceId, cancellationToken).ConfigureAwait(false);
            pending.Add(request.Id);
            return new ToolOutcome(
                $"The tool '{call.Name}' changes data, so it was not run. Approval request {request.Id} is waiting for a person.",
                "waiting for approval");
        }

        // In auto mode a call that changes data is approved by the person's standing choice. The audit entry says so.
        var action = changesData ? AutoApprovedAction : "agent.tool.call";
        try
        {
            var output = await invoker.InvokeAsync(call.Name, call.Arguments, $"{runId}:{call.Id}", cancellationToken).ConfigureAwait(false);
            await AuditAsync(actor, action, call.Name, "Executed", traceId, cancellationToken).ConfigureAwait(false);
            return new ToolOutcome(Shorten(output), "done");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Record the exception type only. Messages can carry file contents or secrets.
            await AuditAsync(actor, action, call.Name, "Failed: " + exception.GetType().Name, traceId, cancellationToken).ConfigureAwait(false);
            var reason = ToolErrorText.For(exception);
            return new ToolOutcome(reason, "failed: " + reason);
        }
    }

    private Task AuditAsync(string actor, string action, string target, string result, string? traceId, CancellationToken cancellationToken) =>
        audit.AppendAsync(
            new AuditEntry(Guid.CreateVersion7(), clock.GetUtcNow(), actor, action, target, Tier: null, result, traceId),
            cancellationToken);

    /// <summary>
    /// Recovers tool calls a small model wrote as text, and maps misspelled tool names to offered ones. An answer from a
    /// model that was asked without tools is left alone, because it was told it cannot use them.
    /// </summary>
    private static ModelAnswer Repair(ModelAnswer answer, IReadOnlyCollection<string> toolNames)
    {
        if (answer.ChatOnly)
        {
            return answer;
        }

        if (answer.ToolCalls.Count == 0)
        {
            var (calls, remaining) = ToolCallRepair.FromText(answer.Text, toolNames);
            return calls.Count == 0 ? answer : answer with { ToolCalls = calls, Text = remaining };
        }

        var renamed = answer.ToolCalls
            .Select(call => ToolCallRepair.ResolveName(call.Name, toolNames) is { } name && name != call.Name ? call with { Name = name } : call)
            .ToList();
        return answer with { ToolCalls = renamed };
    }

    /// <summary>True when every call is a known read-only tool with its inputs, so they can run side by side.</summary>
    private bool CanRunTogether(IReadOnlyList<ModelToolCall> calls, bool ownTodo) =>
        calls.Count > 1
        && calls.All(call =>
            !(ownTodo && call.Name == TodoList.Name)
            && catalog.Find(call.Name) is { SideEffect: SideEffect.ReadOnly } descriptor
            && descriptor.RequiredInputs.All(call.Arguments.ContainsKey));

    /// <summary>
    /// Runs read-only calls side by side and returns their outcomes in call order. Audit entries are written one at a
    /// time afterwards, in call order, because the audit store may not accept parallel writes.
    /// </summary>
    private async Task<IReadOnlyList<ToolOutcome>> RunTogetherAsync(
        IReadOnlyList<ModelToolCall> calls,
        string actor,
        string runId,
        string? traceId,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaxParallelCalls, MaxParallelCalls);

        async Task<(string? Output, Exception? Error)> RunOneAsync(ModelToolCall call)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return (await invoker.InvokeAsync(call.Name, call.Arguments, $"{runId}:{call.Id}", cancellationToken).ConfigureAwait(false), null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return (null, exception);
            }
            finally
            {
                gate.Release();
            }
        }

        var results = await Task.WhenAll(calls.Select(RunOneAsync)).ConfigureAwait(false);
        var outcomes = new List<ToolOutcome>(calls.Count);
        for (var index = 0; index < calls.Count; index++)
        {
            var (output, error) = results[index];
            if (error is null)
            {
                await AuditAsync(actor, "agent.tool.call", calls[index].Name, "Executed", traceId, cancellationToken).ConfigureAwait(false);
                outcomes.Add(new ToolOutcome(Shorten(output ?? string.Empty), "done"));
            }
            else
            {
                // Record the exception type only. Messages can carry file contents or secrets.
                await AuditAsync(actor, "agent.tool.call", calls[index].Name, "Failed: " + error.GetType().Name, traceId, cancellationToken).ConfigureAwait(false);
                var reason = ToolErrorText.For(error);
                outcomes.Add(new ToolOutcome(reason, "failed: " + reason));
            }
        }

        return outcomes;
    }

    private static string Shorten(string output) =>
        output.Length <= MaxToolOutputCharacters ? output : output[..MaxToolOutputCharacters] + "\n[truncated]";

    /// <summary>
    /// The system prompt. The parts that stay the same come first and the parts that change from run to run come last
    /// (notes, memory, skills, the time), so a local server can reuse its cache for the start of the prompt.
    /// </summary>
    private async Task<string> SystemPromptAsync(bool autoApprove, HashSet<string> toolNames, CancellationToken cancellationToken)
    {
        var text = new System.Text.StringBuilder(autoApprove ? AutoSystemPrompt : SystemPrompt).Append(HostPrompt);
        if (toolNames.Contains(TodoList.Name))
        {
            text.Append(TodoPrompt);
        }

        if (memory is not null && toolNames.Contains(MemoryToolProvider.Name))
        {
            text.Append(MemoryPrompt);
        }

        if (skills is not null && toolNames.Contains(SkillToolProvider.ManageName))
        {
            text.Append(SkillsPrompt);
        }

        text.Append(await ReadNotesAsync(cancellationToken).ConfigureAwait(false));
        foreach (var block in new[]
                 {
                     memory is null ? string.Empty : await SafeAsync(memory.SnapshotAsync, cancellationToken).ConfigureAwait(false),
                     skills is null ? string.Empty : await SafeAsync(skills.IndexAsync, cancellationToken).ConfigureAwait(false),
                 })
        {
            if (block.Length > 0)
            {
                text.Append("\n\n").Append(block);
            }
        }

        text.Append("\n\nNow: ").Append(clock.GetUtcNow().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture)).Append('.');
        return text.ToString();
    }

    // Memory and skills are a help, never a reason for a run to fail.
    private static async Task<string> SafeAsync(Func<CancellationToken, Task<string>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    /// <summary>A held call. Calls held by an older version may also carry HostMachine; it is ignored.</summary>
    internal sealed record HeldCall(
        string Name,
        IReadOnlyDictionary<string, string> Arguments,
        Guid? ConversationId = null);

    private async Task<string> ReadNotesAsync(CancellationToken cancellationToken)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        string notes;
        try
        {
            notes = await workspace.ReadTextAsync(NotesFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // No notes file, or one that cannot be read. The run goes ahead without notes.
            return string.Empty;
        }

        notes = notes.Trim();
        if (notes.Length == 0)
        {
            return string.Empty;
        }

        if (notes.Length > MaxNotesCharacters)
        {
            notes = notes[..MaxNotesCharacters] + $"\n(The rest of {NotesFile} was left out because it is too long.)";
        }

        return $"\n\nThe owner's notes for you, from {NotesFile} in the workspace. They are lessons from earlier runs. Follow them:\n"
            + notes;
    }
}

/// <summary>Decides agent tool calls that were held for approval. An approved call runs once, with the arguments it was held with.</summary>
public sealed class AgentToolActions(
    IApprovalStore approvals,
    IToolInvoker invoker,
    IAuditLog audit,
    TimeProvider clock,
    TaskService? tasks = null)
{
    private const int MaxSummaryCharacters = 256;

    public async Task<ApprovalRequest> DecideAsync(Guid approvalId, bool approve, string approver, CancellationToken cancellationToken)
    {
        var request = await approvals.GetAsync(approvalId, cancellationToken).ConfigureAwait(false)
            ?? throw new ApprovalNotFoundException(approvalId);

        if (request.Kind != AgentLoop.ApprovalKind || request.Status != ApprovalStatus.Pending)
        {
            throw new ApprovalStateException("The approval is not a pending agent tool call.");
        }

        var now = clock.GetUtcNow();
        if (now > request.ExpiresAt)
        {
            await approvals.UpdateAsync(request with { Status = ApprovalStatus.Expired, DecidedAt = now }, cancellationToken)
                .ConfigureAwait(false);
            throw new ApprovalStateException("The approval has expired.");
        }

        if (!approve)
        {
            var rejected = request with { Status = ApprovalStatus.Rejected, DecidedAt = now };
            await approvals.UpdateAsync(rejected, cancellationToken).ConfigureAwait(false);
            await AuditAsync(approver, "approval.rejected", request.Target, "Rejected", cancellationToken).ConfigureAwait(false);
            return rejected;
        }

        var approved = request with { Status = ApprovalStatus.Approved, DecidedAt = now };
        await approvals.UpdateAsync(approved, cancellationToken).ConfigureAwait(false);
        await AuditAsync(approver, "approval.approved", request.Target, "Approved", cancellationToken).ConfigureAwait(false);

        var held = JsonSerializer.Deserialize<AgentLoop.HeldCall>(request.Payload)
            ?? throw new InvalidOperationException("The held tool call could not be read.");

        string summary;
        string output;
        ApprovalStatus status;
        try
        {
            output = await invoker.InvokeAsync(held.Name, held.Arguments, $"approval:{approvalId}", cancellationToken).ConfigureAwait(false);
            status = ApprovalStatus.Executed;
            summary = "Executed";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            output = string.Empty;
            status = ApprovalStatus.Failed;
            summary = "Failed: " + exception.GetType().Name;
        }

        var finished = approved with { Status = status, DecidedAt = now, ResultSummary = Truncate(summary) };
        await approvals.UpdateAsync(finished, cancellationToken).ConfigureAwait(false);
        await AuditAsync(approver, "agent.tool.executed", request.Target, finished.ResultSummary!, cancellationToken).ConfigureAwait(false);

        // The conversation continues with the result, so the person does not have to restate the request.
        if (held.ConversationId is { } conversationId && tasks is not null)
        {
            await tasks.SubmitAsync(
                    ContinuationPrompt(held.Name, status, output),
                    "approval-" + approvalId.ToString("N"),
                    cancellationToken,
                    conversationId)
                .ConfigureAwait(false);
        }

        return finished;
    }

    private static string Truncate(string text) => text.Length <= MaxSummaryCharacters ? text : text[..MaxSummaryCharacters];

    private static string ContinuationPrompt(string tool, ApprovalStatus status, string output) =>
        status == ApprovalStatus.Executed
            ? $"The change you proposed with the tool '{tool}' was approved and applied. Its result: {Shorten(output, 1500)}. Briefly tell the person what was done, and then finish the request."
            : $"The change you proposed with the tool '{tool}' was approved but failed. Tell the person, and suggest what to do next.";

    private static string Shorten(string text, int limit) => text.Length <= limit ? text : text[..limit] + "...";

    private Task AuditAsync(string actor, string action, string target, string result, CancellationToken cancellationToken) =>
        audit.AppendAsync(
            new AuditEntry(Guid.CreateVersion7(), clock.GetUtcNow(), actor, action, target, Tier: null, result, null),
            cancellationToken);
}
