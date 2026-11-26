using System.Text.Json;
using HarnessHub.Contracts.Receivers;
using Xunit;

namespace HarnessHub.Acp.Tests;

public sealed class FrameValidatorTests
{
    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""", AcpFrameKind.Request)]
    [InlineData("""{"jsonrpc":"2.0","id":"perm_1","method":"session/request_permission","params":{}}""", AcpFrameKind.Request)]
    [InlineData("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s"}}""", AcpFrameKind.Notification)]
    [InlineData("""{"jsonrpc":"2.0","id":7,"result":{"stopReason":"end_turn"}}""", AcpFrameKind.Result)]
    [InlineData("""{"jsonrpc":"2.0","id":7,"result":null}""", AcpFrameKind.Result)]
    [InlineData("""{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}""", AcpFrameKind.Error)]
    public void Valid_frames_are_classified(string line, AcpFrameKind kind)
    {
        var check = AcpFrameValidator.Check(line);
        Assert.True(check.IsValid, check.Violation?.Code);
        Assert.Equal(kind, check.Frame!.Kind);
    }

    [Theory]
    [InlineData("[llm-deepseek-account] model listing loaded 2 model(s)", "not_json")]
    [InlineData("", "empty_line")]
    [InlineData("   ", "empty_line")]
    [InlineData("""[{"jsonrpc":"2.0","method":"x"}]""", "batch_not_supported")]
    [InlineData("42", "not_object")]
    [InlineData("""{"id":1,"method":"initialize"}""", "bad_jsonrpc")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"","params":{}}""", "bad_method")]
    [InlineData("""{"jsonrpc":"2.0","id":1.5,"method":"x"}""", "bad_id")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"x","params":[1]}""", "bad_params")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"x","result":{}}""", "mixed_message")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{},"error":{"code":1,"message":"m"}}""", "bad_response")]
    [InlineData("""{"jsonrpc":"2.0","result":{}}""", "missing_id")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":"x","message":"m"}}""", "bad_error")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{},"log":"extra"}""", "unknown_member")]
    public void Anything_but_one_json_rpc_object_per_line_is_a_violation(string line, string code)
    {
        var check = AcpFrameValidator.Check(line);
        Assert.False(check.IsValid);
        Assert.Equal(code, check.Violation!.Code);
        Assert.DoesNotContain("deepseek", check.Violation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Oversized_lines_are_rejected_before_parsing()
    {
        var check = AcpFrameValidator.Check("""{"jsonrpc":"2.0","method":"x","params":{"a":"0123456789"}}""", maxBytes: 16);
        Assert.Equal("too_large", check.Violation!.Code);
    }
}

public sealed class AgentCapabilitiesTests
{
    /// <summary>The initialize result measured from DeepSeek Harness 0.2.1-rc.2 (2026-10-23 DS-H1).</summary>
    private const string DeepSeekInitialize = """
        {"protocolVersion":1,"agentCapabilities":{"loadSession":false,
         "promptCapabilities":{"image":false,"audio":false,"embeddedContext":false},
         "mcpCapabilities":{"http":true},
         "sessionCapabilities":{"close":{},"list":{},"resume":{}}},
         "authMethods":[],"agentInfo":{"name":"deepseek-harness-acp","version":"0.0.1"}}
        """;

    [Fact]
    public void A_measured_initialize_result_parses_into_declared_capabilities()
    {
        var capabilities = AcpAgentCapabilities.Parse(JsonDocument.Parse(DeepSeekInitialize).RootElement);

        Assert.True(capabilities.IsCompatible);
        Assert.False(capabilities.LoadSession);
        Assert.True(capabilities.Resume);
        Assert.True(capabilities.Close);
        Assert.True(capabilities.List);
        Assert.True(capabilities.McpHttp);
        Assert.False(capabilities.McpSse);
        Assert.Empty(capabilities.AuthMethodIds);
        Assert.Equal("0.0.1", capabilities.AgentVersion);
    }

    [Fact]
    public void A_handshake_never_reports_anything_as_supported()
    {
        var baseline = AcpAgentCapabilities.Parse(JsonDocument.Parse(DeepSeekInitialize).RootElement).ToReceiverBaseline();

        Assert.DoesNotContain(baseline.Values, capability => capability.State == ReceiverCapabilityStates.Supported);
        Assert.Equal(ReceiverCapabilityStates.Unverified, baseline[ReceiverCapabilityKeys.Resume].State);
        Assert.Equal(ReceiverCapabilityStates.Unsupported, baseline[ReceiverCapabilityKeys.Load].State);
        Assert.Equal(ReceiverCapabilityReasons.NotDeclared, baseline[ReceiverCapabilityKeys.Load].Reason);
        Assert.Equal(ReceiverCapabilityStates.Unverified, baseline[ReceiverCapabilityKeys.HubPublish].State);
        Assert.Equal(ReceiverCapabilityStates.Unsupported, baseline[ReceiverCapabilityKeys.RichContent].State);
    }

    [Fact]
    public void Missing_optional_capabilities_are_unsupported_and_wrong_types_are_errors()
    {
        var bare = AcpAgentCapabilities.Parse(JsonDocument.Parse("""{"protocolVersion":1}""").RootElement);
        Assert.False(bare.Resume || bare.Close || bare.LoadSession || bare.McpHttp);
        Assert.Equal(ReceiverCapabilityStates.Unsupported, bare.ToReceiverBaseline()[ReceiverCapabilityKeys.HubPublish].State);

        Assert.Throws<AcpProtocolException>(() =>
            AcpAgentCapabilities.Parse(JsonDocument.Parse("""{"protocolVersion":"1"}""").RootElement));
        Assert.Throws<AcpProtocolException>(() =>
            AcpAgentCapabilities.Parse(JsonDocument.Parse("""{"protocolVersion":1,"agentCapabilities":{"loadSession":"yes"}}""").RootElement));
        Assert.Throws<AcpProtocolException>(() =>
            AcpAgentCapabilities.Parse(JsonDocument.Parse("""{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":true}}}""").RootElement));

        Assert.False(AcpAgentCapabilities.Parse(JsonDocument.Parse("""{"protocolVersion":2}""").RootElement).IsCompatible);
    }
}
