using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Agent.Infrastructure.Voice;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class GeminiLiveToolsTests
{
    [Fact]
    public void OnlyReadOnlyToolsAreOfferedToVoice()
    {
        var tools = new[]
        {
            new ToolDescriptor("workspace_list", SideEffect.ReadOnly, [], "List files"),
            new ToolDescriptor("workspace_read", SideEffect.ReadOnly, ["path"], "Read a file"),
            new ToolDescriptor("workspace_edit", SideEffect.Write, ["path", "search", "replace"], "Edit a file"),
            new ToolDescriptor("web_fetch", SideEffect.ExternalSend, ["url"], "Fetch a page"),
        };

        var declarations = GeminiLiveSession.BuildFunctionDeclarations(tools);

        var names = declarations.Select(declaration => declaration!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["workspace_list", "workspace_read"], names);
    }

    [Fact]
    public void EachDeclarationListsItsRequiredInputsAsStrings()
    {
        var tools = new[] { new ToolDescriptor("workspace_read", SideEffect.ReadOnly, ["path"], "Read a file") };

        var parameters = GeminiLiveSession.BuildFunctionDeclarations(tools)[0]!["parameters"]!;

        Assert.Equal("OBJECT", parameters["type"]!.GetValue<string>());
        Assert.Equal("STRING", parameters["properties"]!["path"]!["type"]!.GetValue<string>());
        Assert.Equal("path", parameters["required"]![0]!.GetValue<string>());
    }

    [Fact]
    public void TheSetupWaitsForALongerPauseBeforeEndingATurn()
    {
        var setup = GeminiLiveSession.BuildSetup("gemini-3.1-flash-live-preview", "prompt", [])["setup"]!;

        var detection = setup["realtimeInputConfig"]!["automaticActivityDetection"]!;
        Assert.Equal("END_SENSITIVITY_LOW", detection["endOfSpeechSensitivity"]!.GetValue<string>());
        Assert.Equal(GeminiLiveSession.SilenceDurationMs, detection["silenceDurationMs"]!.GetValue<int>());
        Assert.True(GeminiLiveSession.SilenceDurationMs >= 1000);
        Assert.Equal("models/gemini-3.1-flash-live-preview", setup["model"]!.GetValue<string>());
    }

    [Fact]
    public void TheSetupKeepsLongSessionsAndKeepsReplyingFast()
    {
        var setup = GeminiLiveSession.BuildSetup("gemini-3.1-flash-live-preview", "prompt", [])["setup"]!;

        Assert.Equal("MINIMAL", setup["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        Assert.Equal("Zephyr", setup["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]!.GetValue<string>());
        Assert.True(setup["contextWindowCompression"]!["slidingWindow"]!["targetTokens"]!.GetValue<int>() > 0);
    }
}
