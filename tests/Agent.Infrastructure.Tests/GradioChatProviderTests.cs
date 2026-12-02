using System.Net;
using System.Text;
using Agent.Core.Llm;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class GradioChatProviderTests
{
    private const string TextResult = "{\"content\":\"hi there\",\"tool_calls\":[]}";

    private const string ToolResult =
        "{\"content\":\"\",\"tool_calls\":[{\"id\":\"call_0\",\"name\":\"workspace_list\",\"arguments\":\"{}\"}]}";

    [Fact]
    public async Task ATextReplyIsReturnedAsTheAnswer()
    {
        var handler = new SpaceHandler(CompleteEvent(TextResult));
        var provider = Build(handler);

        var reply = await provider.ChatAsync("model", [new ChatTurn("user", "hello")], [], CancellationToken.None);

        Assert.Equal("hi there", reply.Text);
        Assert.Empty(reply.ToolCalls);
        Assert.Equal("gradio_api/call/chat_tools", handler.PostedPath);
    }

    [Fact]
    public async Task AToolCallReplyIsReturnedWithItsArguments()
    {
        var provider = Build(new SpaceHandler(CompleteEvent(ToolResult)));

        var reply = await provider.ChatAsync("model", [new ChatTurn("user", "list files")], [], CancellationToken.None);

        var call = Assert.Single(reply.ToolCalls);
        Assert.Equal("call_0", call.Id);
        Assert.Equal("workspace_list", call.Name);
        Assert.Empty(call.Arguments);
    }

    [Fact]
    public async Task TheToolListAndMessagesAreSentToTheSpace()
    {
        var handler = new SpaceHandler(CompleteEvent(TextResult));
        var provider = Build(handler);
        var tools = new[] { new ModelTool("workspace_read", "Read a file", ["path"]) };

        await provider.ChatAsync("model", [new ChatTurn("user", "read notes")], tools, CancellationToken.None);

        Assert.Contains("workspace_read", handler.PostedBody, StringComparison.Ordinal);
        Assert.Contains("read notes", handler.PostedBody, StringComparison.Ordinal);
        Assert.Contains("required", handler.PostedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnErrorEventIsReportedWithoutTheSpacesMessage()
    {
        var provider = Build(new SpaceHandler("event: error\ndata: null\n\n"));

        var exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.ChatAsync("model", [new ChatTurn("user", "hi")], [], CancellationToken.None));

        Assert.Equal(ProviderFailureKind.Unavailable, exception.Kind);
    }

    [Fact]
    public async Task AForbiddenSpaceIsRejected()
    {
        var provider = Build(new SpaceHandler(postStatus: HttpStatusCode.Forbidden));

        var exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.ChatAsync("model", [new ChatTurn("user", "hi")], [], CancellationToken.None));

        Assert.Equal(ProviderFailureKind.Rejected, exception.Kind);
    }

    [Fact]
    public async Task APublicSpaceIsCalledWithoutAuthorization()
    {
        var handler = new SpaceHandler(CompleteEvent(TextResult));
        var provider = Build(handler, keyVariable: string.Empty);

        await provider.ChatAsync("model", [new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Null(handler.LastAuthorization);
    }

    private static GradioChatProvider Build(SpaceHandler handler, string keyVariable = "AGENT_TEST_HF_TOKEN_UNSET")
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        return new GradioChatProvider("zerogpu", http, keyVariable);
    }

    private static string CompleteEvent(string resultJson)
    {
        // Gradio streams the outputs as a JSON array with one entry per output (here, one string).
        var encoded = System.Text.Json.JsonSerializer.Serialize(resultJson);
        return $"event: generating\ndata: null\n\nevent: complete\ndata: [{encoded}]\n\n";
    }

    private sealed class SpaceHandler(string stream = "", HttpStatusCode postStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string PostedPath { get; private set; } = string.Empty;

        public string PostedBody { get; private set; } = string.Empty;

        public string? LastAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();

            if (request.Method == HttpMethod.Post)
            {
                PostedPath = request.RequestUri!.AbsolutePath.TrimStart('/');
                PostedBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                if (postStatus != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(postStatus);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"event_id\":\"e1\"}", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
