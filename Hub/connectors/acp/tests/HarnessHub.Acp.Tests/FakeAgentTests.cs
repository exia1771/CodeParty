using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Acp.Kit;
using Xunit;

namespace HarnessHub.Acp.Tests;

public sealed class FakeAgentTests
{
    [Fact]
    public async Task A_well_behaved_receiver_passes_the_dsh_like_scenario()
    {
        await using var agent = AgentHarness.Start("dsh-like");
        var init = await agent.InitializeAsync();
        var capabilities = AcpAgentCapabilities.Parse(init.GetProperty("result"));
        Assert.True(capabilities.Resume && capabilities.Close && capabilities.McpHttp);

        var created = await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams());
        var sessionId = created.GetProperty("result").GetProperty("sessionId").GetString()!;
        var prompt = await agent.RequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        Assert.Equal("end_turn", prompt.GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Contains(agent.Inbound, frame => UpdateKind(frame) == "agent_thought_chunk");
        Assert.Contains(agent.Inbound, frame => UpdateKind(frame) == "agent_message_chunk");

        await agent.RequestAsync(AcpMethods.SessionResume, AgentHarness.SessionParams(sessionId));
        var closed = await agent.RequestAsync(AcpMethods.SessionClose, new JsonObject { ["sessionId"] = sessionId });
        Assert.True(closed.TryGetProperty("result", out _));

        Assert.Empty(TranscriptVerifier.Verify(FakeAgentScenarios.Get("dsh-like"), agent.Entries));
    }

    [Fact]
    public async Task Load_replays_history_before_answering_and_resume_does_not()
    {
        await using (var agent = AgentHarness.Start("load-only"))
        {
            await agent.InitializeAsync();
            var loaded = await agent.RequestAsync(AcpMethods.SessionLoad, AgentHarness.SessionParams("old_session"));
            Assert.True(loaded.TryGetProperty("result", out _));
            Assert.Equal(4, agent.Inbound.Count(frame => UpdateKind(frame) is "user_message_chunk" or "agent_message_chunk"));
        }

        await using (var agent = AgentHarness.Start("resume-only"))
        {
            await agent.InitializeAsync();
            await agent.RequestAsync(AcpMethods.SessionResume, AgentHarness.SessionParams("old_session"));
            Assert.Empty(agent.Inbound);
            var load = await agent.RequestAsync(AcpMethods.SessionLoad, AgentHarness.SessionParams("old_session"));
            Assert.Equal(AcpMethods.MethodNotFound, ErrorCode(load));

            // Calling the undeclared method is exactly what the verifier flags.
            Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("resume-only"), agent.Entries), finding => finding.Rule == "V4-undeclared-method");
        }
    }

    [Fact]
    public async Task A_declared_but_missing_method_answers_method_not_found_and_a_retry_is_flagged()
    {
        await using var agent = AgentHarness.Start("declared-missing-close");
        var init = await agent.InitializeAsync();
        Assert.True(AcpAgentCapabilities.Parse(init.GetProperty("result")).Close);
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;

        var close = await agent.RequestAsync(AcpMethods.SessionClose, new JsonObject { ["sessionId"] = sessionId });
        Assert.Equal(AcpMethods.MethodNotFound, ErrorCode(close));
        Assert.Empty(TranscriptVerifier.Verify(FakeAgentScenarios.Get("declared-missing-close"), agent.Entries));

        await agent.RequestAsync(AcpMethods.SessionClose, new JsonObject { ["sessionId"] = sessionId });
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("declared-missing-close"), agent.Entries),
            finding => finding.Rule == "V5-retried-missing-method");
    }

    [Fact]
    public async Task Authentication_is_required_before_a_session_and_looping_is_flagged()
    {
        await using var agent = AgentHarness.Start("needs-auth");
        var init = await agent.InitializeAsync();
        Assert.Equal(new[] { "fake-login" }, AcpAgentCapabilities.Parse(init.GetProperty("result")).AuthMethodIds);

        Assert.Equal(AcpMethods.AuthRequired, ErrorCode(await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams())));
        Assert.Equal(AcpMethods.AuthRequired, ErrorCode(await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams())));
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("needs-auth"), agent.Entries), finding => finding.Rule == "V7-auth-loop");

        await agent.RequestAsync(AcpMethods.Authenticate, new JsonObject { ["methodId"] = "fake-login" });
        Assert.True((await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams())).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task An_agent_without_http_mcp_refuses_the_hub_mcp()
    {
        await using var agent = AgentHarness.Start("stdio-mcp-only");
        var init = await agent.InitializeAsync();
        Assert.False(AcpAgentCapabilities.Parse(init.GetProperty("result")).McpHttp);
        var refused = await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams());
        Assert.Equal(AcpMethods.InvalidParams, ErrorCode(refused));
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("stdio-mcp-only"), agent.Entries), finding => finding.Rule == "V6-mcp-transport");
    }

    [Fact]
    public async Task A_version_mismatch_must_end_the_conversation()
    {
        await using var agent = AgentHarness.Start("protocol-mismatch");
        var init = await agent.InitializeAsync();
        Assert.False(AcpAgentCapabilities.Parse(init.GetProperty("result")).IsCompatible);
        Assert.Empty(TranscriptVerifier.Verify(FakeAgentScenarios.Get("protocol-mismatch"), agent.Entries));

        await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams());
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("protocol-mismatch"), agent.Entries), finding => finding.Rule == "V3-version-mismatch");
    }

    [Fact]
    public async Task Noisy_stdout_is_caught_by_strict_validation()
    {
        await using var agent = AgentHarness.Start("noisy-stdout");
        await agent.InitializeAsync();
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;
        await agent.RequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));

        Assert.Equal(2, agent.Noise.Count);
        Assert.All(agent.Noise, line => Assert.Equal("not_json", AcpFrameValidator.Check(line).Violation!.Code));
    }

    [Fact]
    public async Task One_time_permission_is_answered_with_an_offered_option_while_the_turn_waits()
    {
        await using var agent = AgentHarness.Start("permission");
        await agent.InitializeAsync();
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;

        var promptId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var ask = await agent.AgentRequestAsync(AcpMethods.RequestPermission);
        var offered = ask.GetProperty("params").GetProperty("options").EnumerateArray()
            .Select(option => option.GetProperty("kind").GetString()).ToList();
        Assert.Equal(new[] { "allow_once", "reject_once" }, offered);

        await agent.AnswerAsync(ask.GetProperty("id").GetString()!, new JsonObject
        {
            ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "allow-once" }
        });
        var done = await agent.ResponseAsync(promptId);
        Assert.Equal("end_turn", done.GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Empty(TranscriptVerifier.Verify(FakeAgentScenarios.Get("permission"), agent.Entries));

        // A second turn answered with an option that was never offered is flagged.
        var secondId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var second = await agent.AgentRequestAsync(AcpMethods.RequestPermission);
        await agent.AnswerAsync(second.GetProperty("id").GetString()!, new JsonObject
        {
            ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "allow-always" }
        });
        await agent.ResponseAsync(secondId);
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("permission"), agent.Entries), finding => finding.Rule == "V9-permission-option");
    }

    [Fact]
    public async Task Cancelling_a_turn_that_waits_for_permission_ends_it_as_cancelled()
    {
        await using var agent = AgentHarness.Start("permission");
        await agent.InitializeAsync();
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;
        var promptId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var ask = await agent.AgentRequestAsync(AcpMethods.RequestPermission);

        await agent.NotifyAsync(AcpMethods.SessionCancel, new JsonObject { ["sessionId"] = sessionId });
        var done = await agent.ResponseAsync(promptId);
        Assert.Equal("cancelled", done.GetProperty("result").GetProperty("stopReason").GetString());

        // Leaving the pending permission request unanswered is a finding; answering "cancelled" clears it.
        Assert.Contains(TranscriptVerifier.Verify(FakeAgentScenarios.Get("permission"), agent.Entries), finding => finding.Rule == "V10-permission-unanswered");
        await agent.AnswerAsync(ask.GetProperty("id").GetString()!, new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } });
        await agent.DisposeAsync();
        Assert.Empty(TranscriptVerifier.Verify(FakeAgentScenarios.Get("permission"), agent.Entries));
    }

    [Fact]
    public async Task Concurrent_turns_unknown_sessions_and_bad_frames_are_flagged()
    {
        await using var agent = AgentHarness.Start(FakeAgentScenarios.Get("dsh-like") with { PromptDelayMilliseconds = 300 });
        await agent.InitializeAsync();
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;

        var first = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var second = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        await agent.ResponseAsync(first);
        await agent.ResponseAsync(second);
        await agent.RequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams("never_opened"));
        await agent.SendRawAsync("not a frame");
        await agent.RequestAsync(AcpMethods.SessionList, new JsonObject());

        var rules = TranscriptVerifier.Verify(FakeAgentScenarios.Get("dsh-like"), agent.Entries).Select(finding => finding.Rule).ToList();
        Assert.Contains("V8-concurrent-turn", rules);
        Assert.Contains("V8-unknown-session", rules);
        Assert.Contains("V2-valid-frames", rules);
    }

    [Fact]
    public async Task Concurrent_out_of_order_responses_are_preserved_and_matched_uniquely()
    {
        await using var agent = AgentHarness.Start(FakeAgentScenarios.Get("dsh-like") with { PromptDelayMilliseconds = 250 });
        await agent.InitializeAsync();
        var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
            .GetProperty("result").GetProperty("sessionId").GetString()!;

        // Send slow valid prompt first and immediate error prompt second so second returns first over the pipe.
        var slowId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var fastId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams("never_opened"));

        var slowResponse = await agent.ResponseAsync(slowId);
        var fastResponse = await agent.ResponseAsync(fastId);
        Assert.Equal(slowId, slowResponse.GetProperty("id").GetString());
        Assert.Equal("end_turn", slowResponse.GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Equal(fastId, fastResponse.GetProperty("id").GetString());
        Assert.Equal(AcpMethods.InvalidParams, ErrorCode(fastResponse));

        // Unique matching: the same request id cannot be consumed a second time.
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResponseAsync(slowId));

        // Concurrent awaiters share the single reader without losing frames; duplicate waiters on one id fail.
        var concurrentSlowId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
        var concurrentFastId = await agent.SendRequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams("never_opened"));
        var duplicateWaitTask = agent.ResponseAsync(concurrentSlowId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResponseAsync(concurrentSlowId));

        var responses = await Task.WhenAll(duplicateWaitTask, agent.ResponseAsync(concurrentFastId));
        Assert.Equal(concurrentSlowId, responses[0].GetProperty("id").GetString());
        Assert.Equal("end_turn", responses[0].GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Equal(concurrentFastId, responses[1].GetProperty("id").GetString());
        Assert.Equal(AcpMethods.InvalidParams, ErrorCode(responses[1]));
    }

    [Fact]
    public async Task The_transcript_never_contains_secrets_or_prompt_text()
    {
        var path = Path.Combine(Path.GetTempPath(), $"acp-transcript-{Guid.NewGuid():N}.jsonl");
        try
        {
            using (var transcript = TranscriptWriter.Open(path))
            {
                await using var agent = AgentHarness.Start("dsh-like");
                await agent.InitializeAsync();
                var sessionId = (await agent.RequestAsync(AcpMethods.SessionNew, AgentHarness.SessionParams()))
                    .GetProperty("result").GetProperty("sessionId").GetString()!;
                await agent.RequestAsync(AcpMethods.SessionPrompt, AgentHarness.PromptParams(sessionId));
                foreach (var entry in agent.Entries)
                {
                    transcript.Write(entry.Direction, entry.Kind, entry.Method, entry.Id, entry.Facts.DeepClone().AsObject());
                }
            }

            var text = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("super-secret-token", text);
            Assert.DoesNotContain("private prompt text", text);
            Assert.DoesNotContain("fake private reasoning", text);
            Assert.DoesNotContain("127.0.0.1", text);
            Assert.Contains("Authorization", text);
            Assert.NotEmpty(TranscriptWriter.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task The_kit_runs_as_a_real_stdio_process()
    {
        var kit = typeof(FakeAcpAgent).Assembly.Location;
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(kit);
        start.ArgumentList.Add("fake-agent");
        start.ArgumentList.Add("--scenario");
        start.ArgumentList.Add("new-only");

        using var process = Process.Start(start)!;
        process.StandardInput.NewLine = "\n";
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)));

        var check = AcpFrameValidator.Check(line!);
        Assert.True(check.IsValid);
        Assert.Equal(1, check.Frame!.Root.GetProperty("result").GetProperty("protocolVersion").GetInt32());
        Assert.Equal(0, process.ExitCode);
    }

    private static string? UpdateKind(JsonElement frame) =>
        frame.TryGetProperty("params", out var parameters) && parameters.TryGetProperty("update", out var update)
            ? update.GetProperty("sessionUpdate").GetString()
            : null;

    private static int? ErrorCode(JsonElement response) =>
        response.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : null;
}
