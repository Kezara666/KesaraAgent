using Agent.Core.Llm;
using Agent.Core.Ports;

namespace Agent.Core.Tests.Fakes;

internal sealed class ScriptedLlmClient(Func<string, string> respond, string profileId = "scripted") : ILlmClient
{
    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new LlmResponse(respond(request.Prompt), profileId, profileId, TokensUsed: 0));
}
