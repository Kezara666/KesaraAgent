using System.Text.Json;
using Agent.Core.Approvals;
using Agent.Core.Audit;
using Agent.Core.Governance;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Agent.Core.Shell;
using Agent.Core.Tasks;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Core.Agent;

/// <summary>The outcome of one agent run: the final answer, how many model steps ran, and any approvals still waiting.</summary>
/// ModelUsed is the profile that wrote the final answer. ModelRequested is the picked model for this run, or null for automatic.
/// Activity is what the agent thought and did, step by step. Context is how full the model's context was on the last call.
public sealed record AgentRunResult(
    string Text,
    int Steps,
    IReadOnlyList<Guid> PendingApprovals,
    string? ModelUsed = null,
    string? ModelRequested = null,
    IReadOnlyList<AgentStep>? Activity = null,
    ContextUse? Context = null);

/// <summary>
/// The agent loop. The model proposes tool calls, the agent checks each one against the registry, runs read-only tools,
/// and holds anything that changes data or leaves the machine for a person. Results go back to the model until it
/// answers in text, or until the step limit stops the run. In auto mode the person has approved in advance, so calls
/// that change data run at once, each one recorded in the audit log, and the run gets more steps.
/// </summary>
public sealed class AgentLoop(
    ILlmClient llm,
    IToolCatalog catalog,
    IToolListing listing,
    IToolInvoker invoker,
    IApprovalStore approvals,
    IAuditLog audit,
    TimeProvider clock)
{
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

    private const string RealMachinePrompt =
        " Real-machine mode is on: shell_run and workspace_run run in Windows PowerShell on the person's own computer, "
        + "in the workspace folder, with network access. Use PowerShell commands, and be careful with anything you cannot undo. "
        + "PowerShell reads [ and ] in a path as a wildcard, so a path that contains them is reported missing even when it "
        + "exists. Always pass paths with -LiteralPath, for example Test-Path -LiteralPath, Get-ChildItem -LiteralPath, "
        + "Get-Content -LiteralPath, and Get-FileHash -LiteralPath.";

    /// <summary>
    /// Runs the loop for one request. With <paramref name="autoApprove"/>, calls that change data run without being held
    /// and the step limit is <see cref="AutoMaxSteps"/>; otherwise they are held for a person and the limit is
    /// <see cref="MaxSteps"/>. With <paramref name="realMachine"/>, commands run on the host computer instead of the
    /// sandbox (<see cref="RunLocation"/>). <paramref name="onProgress"/>, when given, receives a snapshot of the steps
    /// after every model answer and every tool call, so a person can watch the run.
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
        bool realMachine = false,
        Func<AgentProgress, CancellationToken, Task>? onProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        // Every tool listed and run below sees this location. It ends with this run and does not touch other tasks.
        using var location = RunLocation.Use(realMachine);

        var tools = listing.List()
            .Select(tool => new ModelTool(tool.Name, tool.Description, tool.RequiredInputs, tool.OptionalInputs))
            .ToList();
        var turns = new List<ChatTurn>
        {
            new("system", (autoApprove ? AutoSystemPrompt : SystemPrompt) + (realMachine ? RealMachinePrompt : string.Empty)),
        };
        turns.AddRange(history ?? []);
        turns.Add(new ChatTurn("user", prompt));
        var pending = new List<Guid>();
        var stepLimit = autoApprove ? AutoMaxSteps : MaxSteps;
        var activity = new AgentActivity();

        async Task ReportAsync()
        {
            if (onProgress is not null)
            {
                await onProgress(activity.Snapshot(), cancellationToken).ConfigureAwait(false);
            }
        }

        AgentRunResult Finish(string text, int steps, ModelAnswer answer) =>
            new(text, steps, pending, answer.ProfileId, answer.RequestedProfileId, activity.Snapshot().Steps, activity.Context);

        for (var step = 1; step <= stepLimit; step++)
        {
            var answer = await llm.ChatAsync(turns, tools, cancellationToken).ConfigureAwait(false);

            // Text beside tool calls is the model talking while it works. A final answer is shown as the result instead.
            activity.AddAnswer(answer, includeText: answer.ToolCalls.Count > 0);
            await ReportAsync().ConfigureAwait(false);
            if (answer.ToolCalls.Count == 0)
            {
                return Finish(answer.Text ?? string.Empty, step, answer);
            }

            turns.Add(new ChatTurn("assistant", answer.Text, answer.ToolCalls));
            var heldBefore = pending.Count;
            foreach (var call in answer.ToolCalls)
            {
                var outcome = await ExecuteAsync(call, actor, runId, traceId, pending, conversationId, autoApprove, realMachine, cancellationToken)
                    .ConfigureAwait(false);
                turns.Add(new ChatTurn("tool", outcome.Output, ToolCallId: call.Id));
                activity.AddTool(call, outcome.Status);
                await ReportAsync().ConfigureAwait(false);
            }

            if (pending.Count > heldBefore)
            {
                // Something now waits for a person. Nothing more can happen until they decide, and a model that keeps
                // calling tools here only proposes the same change again. Ask once for a text answer and stop.
                // The tools stay in the request, because some providers refuse a conversation with tool results but no
                // tool definitions. Any tool call in this answer is ignored.
                turns.Add(new ChatTurn("user", HeldSummaryPrompt));
                var held = await llm.ChatAsync(turns, tools, cancellationToken).ConfigureAwait(false);
                activity.AddAnswer(held, includeText: false);
                await ReportAsync().ConfigureAwait(false);
                return Finish(string.IsNullOrWhiteSpace(held.Text) ? HeldFallbackText : held.Text, step + 1, held);
            }
        }

        // The work may be done or half done. One more turn, without running tools, lets the model say which.
        turns.Add(new ChatTurn("user", StepLimitSummaryPrompt));
        var summary = await llm.ChatAsync(turns, tools, cancellationToken).ConfigureAwait(false);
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
        bool realMachine,
        CancellationToken cancellationToken)
    {
        var descriptor = catalog.Find(call.Name);
        if (descriptor is null)
        {
            await AuditAsync(actor, "agent.tool.refused", call.Name, "Unknown tool", traceId, cancellationToken).ConfigureAwait(false);
            return new ToolOutcome($"Error: the tool '{call.Name}' does not exist.", "refused: no such tool");
        }

        var missing = descriptor.RequiredInputs.Where(input => !call.Arguments.ContainsKey(input)).ToList();
        if (missing.Count > 0)
        {
            return new ToolOutcome(
                $"Error: missing inputs for '{call.Name}': {string.Join(", ", missing)}.",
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
                JsonSerializer.Serialize(new HeldCall(call.Name, call.Arguments, conversationId, realMachine)),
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
            var shown = output.Length <= MaxToolOutputCharacters ? output : output[..MaxToolOutputCharacters] + "\n[truncated]";
            return new ToolOutcome(shown, "done");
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

    /// <summary>A held call. HostMachine says the call was proposed in real-machine mode, so it runs on the host once approved.</summary>
    internal sealed record HeldCall(
        string Name,
        IReadOnlyDictionary<string, string> Arguments,
        Guid? ConversationId = null,
        bool HostMachine = false);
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
            using var location = RunLocation.Use(held.HostMachine);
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
                    conversationId,
                    realMachine: held.HostMachine)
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
