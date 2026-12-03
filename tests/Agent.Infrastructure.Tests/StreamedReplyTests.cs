using System.Net;
using System.Text;
using Agent.Core.Llm;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class StreamedReplyTests
{
    private const string KeyVariable = "AGENT_TEST_STREAM_KEY";

    public StreamedReplyTests()
    {
        Environment.SetEnvironmentVariable(KeyVariable, "test-key-not-real");
    }

    [Fact]
    public async Task FR52AStreamedReplyIsJoinedIntoTextThinkingToolCallsAndUsage()
    {
        var handler = new ScriptedHandler(Sse(
            """{"choices":[{"delta":{"reasoning":"I should "}}]}""",
            """{"choices":[{"delta":{"reasoning":"look it up."}}]}""",
            """{"choices":[{"delta":{"content":"Checking."}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"lookup","arguments":"{\"ke"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"y\":\"answer\"}"}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            """{"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":30}}"""));
        var provider = Provider(handler);

        var reply = await provider.ChatAsync("m", [new ChatTurn("user", "what is the answer?")], [new ModelTool("lookup", "Look up.", ["key"])], CancellationToken.None);

        Assert.Equal("Checking.", reply.Text);
        Assert.Equal("I should look it up.", reply.Reasoning);
        var call = Assert.Single(reply.ToolCalls);
        Assert.Equal(("c1", "lookup", "answer"), (call.Id, call.Name, call.Arguments["key"]));
        Assert.Equal((120, 30), (reply.InputTokens, reply.OutputTokens));
        Assert.Contains("\"stream\":true", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"include_usage\":true", handler.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR52TheReplySoFarIsReportedToWhoeverWatches()
    {
        var handler = new ScriptedHandler(Sse(
            """{"choices":[{"delta":{"reasoning":"Thinking hard."}}]}""",
            """{"choices":[{"delta":{"content":"Done."},"finish_reason":"stop"}]}"""));
        var updates = new List<ModelStreamUpdate>();

        using (ModelReplyWatch.Observe((update, _) =>
        {
            updates.Add(update);
            return Task.CompletedTask;
        }))
        {
            await Provider(handler).ChatAsync("m", [new ChatTurn("user", "hi")], [], CancellationToken.None);
        }

        Assert.NotEmpty(updates);
        Assert.Equal(new ModelStreamUpdate("Thinking hard.", "Done."), updates[^1]);
        Assert.False(ModelReplyWatch.IsObserved);
    }

    [Fact]
    public async Task FR52AServerThatRefusesStreamingIsAskedForTheWholeReplyAndNotStreamedAgain()
    {
        var handler = new ScriptedHandler(
            (HttpStatusCode.BadRequest, "application/json", """{"error":"stream not supported"}"""),
            (HttpStatusCode.OK, "application/json", """{"choices":[{"message":{"content":"first"}}]}"""),
            (HttpStatusCode.OK, "application/json", """{"choices":[{"message":{"content":"second"}}]}"""));
        var provider = Provider(handler);

        var first = await provider.ChatAsync("m", [new ChatTurn("user", "hi")], [], CancellationToken.None);
        var second = await provider.ChatAsync("m", [new ChatTurn("user", "again")], [], CancellationToken.None);

        Assert.Equal(("first", "second"), (first.Text, second.Text));
        Assert.Contains("\"stream\":true", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"stream\"", handler.Bodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\"stream\"", handler.Bodies[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR42ARequestRefusedWithAndWithoutStreamingIsStillRejected()
    {
        var handler = new ScriptedHandler(
            (HttpStatusCode.BadRequest, "application/json", "{}"),
            (HttpStatusCode.BadRequest, "application/json", "{}"),
            (HttpStatusCode.OK, "application/json", """{"choices":[{"message":{"content":"ok"}}]}"""));
        var provider = Provider(handler);

        var error = await Assert.ThrowsAsync<ProviderException>(() => provider.ChatAsync("m", [new ChatTurn("user", "hi")], [], CancellationToken.None));
        await provider.ChatAsync("m", [new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Equal(ProviderFailureKind.Rejected, error.Kind);
        // The failure was not about streaming, so the next call streams again.
        Assert.Contains("\"stream\":true", handler.Bodies[2], StringComparison.Ordinal);
    }

    private static OpenAiCompatibleProvider Provider(ScriptedHandler handler) =>
        new("p", new HttpClient(handler) { BaseAddress = new Uri("https://example.test/v1/") }, KeyVariable);

    private static (HttpStatusCode, string, string) Sse(params string[] chunks) =>
        (HttpStatusCode.OK, "text/event-stream", string.Concat(chunks.Select(chunk => $"data: {chunk}\n\n")) + "data: [DONE]\n\n");

    private sealed class ScriptedHandler(params (HttpStatusCode Status, string MediaType, string Body)[] replies) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, mediaType, body) = replies[Math.Min(Bodies.Count, replies.Length) - 1];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        }
    }
}
