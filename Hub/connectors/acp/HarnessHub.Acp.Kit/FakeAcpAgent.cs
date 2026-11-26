using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HarnessHub.Acp.Kit;

/// <summary>
/// A deterministic ACP v1 agent over line-delimited JSON-RPC. It never calls a model: it answers
/// with fixed content so a receiver can be exercised against every capability combination, and it
/// records what the receiver did in a redacted transcript.
/// </summary>
public sealed class FakeAcpAgent
{
    private readonly FakeAgentOptions options;
    private readonly TranscriptWriter? transcript;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> turns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> permissions = new(StringComparer.Ordinal);
    private readonly List<Task> running = [];
    private TextWriter output = TextWriter.Null;
    private bool authenticated;
    private int nextSession;
    private int nextRequest;

    public FakeAcpAgent(FakeAgentOptions options, TranscriptWriter? transcript = null)
    {
        this.options = options;
        this.transcript = transcript;
    }

    /// <summary>Serves until the input ends (the receiver closed stdin) or the token is cancelled.</summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        this.output = output;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                await HandleLineAsync(line, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var turn in turns.Values)
            {
                turn.Cancel();
            }

            foreach (var pending in permissions.Values)
            {
                pending.TrySetCanceled();
            }

            Task[] tasks;
            lock (running)
            {
                tasks = running.ToArray();
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private async Task HandleLineAsync(string line, CancellationToken cancellationToken)
    {
        var check = AcpFrameValidator.Check(line);
        if (check.Frame is not { } frame)
        {
            var violation = check.Violation!;
            transcript?.Write(TranscriptEntry.In, "violation", null, null, new JsonObject
            {
                ["code"] = violation.Code,
                ["bytes"] = System.Text.Encoding.UTF8.GetByteCount(line)
            });
            if (violation.Code is "not_json" or "empty_line")
            {
                await SendAsync(Error(null, AcpMethods.ParseError, "Parse error"), null);
            }

            return;
        }

        var id = IdText(frame.Id);
        var parameters = frame.Root.TryGetProperty("params", out var p) ? p : default;
        switch (frame.Kind)
        {
            case AcpFrameKind.Notification:
                transcript?.Write(TranscriptEntry.In, "notification", frame.Method, null, InFacts(frame.Method!, parameters));
                if (frame.Method == AcpMethods.SessionCancel && Text(parameters, "sessionId") is { } cancelled &&
                    turns.TryGetValue(cancelled, out var turn))
                {
                    turn.Cancel();
                }

                return;

            case AcpFrameKind.Result:
            case AcpFrameKind.Error:
                // The only requests this agent sends are permission requests.
                TaskCompletionSource<JsonElement>? waiter = null;
                var matched = id is not null && permissions.TryRemove(id, out waiter);
                var facts = new JsonObject { ["matched"] = matched };
                if (frame.Kind == AcpFrameKind.Result &&
                    frame.Root.GetProperty("result") is { ValueKind: JsonValueKind.Object } result &&
                    result.TryGetProperty("outcome", out var outcome))
                {
                    facts["outcome"] = Text(outcome, "outcome");
                    facts["optionId"] = Text(outcome, "optionId");
                }

                transcript?.Write(TranscriptEntry.In, frame.Kind == AcpFrameKind.Result ? "result" : "error",
                    AcpMethods.RequestPermission, id, facts);
                waiter?.TrySetResult(frame.Root.Clone());
                return;
        }

        transcript?.Write(TranscriptEntry.In, "request", frame.Method, id, InFacts(frame.Method!, parameters));
        if (frame.Method == AcpMethods.SessionPrompt)
        {
            var task = PromptAsync(frame.Id!.Value, parameters, cancellationToken);
            lock (running)
            {
                running.Add(task);
            }

            return;
        }

        var (response, method) = await AnswerAsync(frame.Method!, frame.Id!.Value, parameters);
        if (method == AcpMethods.Initialize && options.NoiseLine is not null)
        {
            await SendAsync(response, method);
            await WriteRawAsync(options.NoiseLine);
            return;
        }

        await SendAsync(response, method);
    }

    private async Task<(JsonObject Response, string Method)> AnswerAsync(string method, JsonElement id, JsonElement parameters)
    {
        switch (method)
        {
            case AcpMethods.Initialize:
                if (!parameters.TryGetProperty("protocolVersion", out var version) || !version.TryGetInt32(out _))
                {
                    return (Error(id, AcpMethods.InvalidParams, "protocolVersion must be an integer"), method);
                }

                return (Result(id, InitializeResult()), method);

            case AcpMethods.Authenticate:
                if (options.AuthRequired && Text(parameters, "methodId") == "fake-login")
                {
                    authenticated = true;
                    return (Result(id, new JsonObject()), method);
                }

                return (Error(id, AcpMethods.InvalidParams, "Unknown auth method"), method);

            case AcpMethods.SessionNew:
                if (options.AuthRequired && !authenticated)
                {
                    return (Error(id, AcpMethods.AuthRequired, "Authentication required"), method);
                }

                if (SessionSetupError(parameters) is { } newError)
                {
                    return (Error(id, AcpMethods.InvalidParams, newError), method);
                }

                var sessionId = $"fake_sess_{Interlocked.Increment(ref nextSession)}";
                sessions[sessionId] = Text(parameters, "cwd")!;
                return (Result(id, new JsonObject { ["sessionId"] = sessionId }), method);

            case AcpMethods.SessionLoad:
            case AcpMethods.SessionResume:
                var declared = method == AcpMethods.SessionLoad ? options.LoadSession : options.Resume;
                if (!declared || options.BrokenMethods.Contains(method))
                {
                    return (Error(id, AcpMethods.MethodNotFound, $"{method} is not available"), method);
                }

                if (Text(parameters, "sessionId") is not { } restored || SessionSetupError(parameters) is { } restoreError)
                {
                    return (Error(id, AcpMethods.InvalidParams, "sessionId, cwd and mcpServers are required"), method);
                }

                sessions[restored] = Text(parameters, "cwd")!;
                if (method == AcpMethods.SessionLoad)
                {
                    // Load streams the whole history before it answers; resume must not.
                    for (var index = 1; index <= options.HistoryCount; index++)
                    {
                        await SendAsync(Update(restored, "user_message_chunk", $"history question {index}", $"hist_user_{index}"), null);
                        await SendAsync(Update(restored, "agent_message_chunk", $"history answer {index}", $"hist_agent_{index}"), null);
                    }
                }

                return (Result(id, new JsonObject()), method);

            case AcpMethods.SessionClose:
                if (!options.Close || options.BrokenMethods.Contains(method))
                {
                    return (Error(id, AcpMethods.MethodNotFound, "session/close is not available"), method);
                }

                return Text(parameters, "sessionId") is { } closing && sessions.TryRemove(closing, out _)
                    ? (Result(id, new JsonObject()), method)
                    : (Error(id, AcpMethods.InvalidParams, "Unknown session"), method);

            case AcpMethods.SessionList:
                if (!options.List)
                {
                    return (Error(id, AcpMethods.MethodNotFound, "session/list is not available"), method);
                }

                var list = new JsonArray();
                foreach (var (key, cwd) in sessions)
                {
                    list.Add(new JsonObject { ["sessionId"] = key, ["cwd"] = cwd });
                }

                return (Result(id, new JsonObject { ["sessions"] = list }), method);

            default:
                return (Error(id, AcpMethods.MethodNotFound, $"Method '{method}' not found"), method);
        }
    }

    private async Task PromptAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        var sessionId = Text(parameters, "sessionId");
        if (sessionId is null || !sessions.ContainsKey(sessionId) ||
            !parameters.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.Array)
        {
            await SendAsync(Error(id, AcpMethods.InvalidParams, "Unknown session or missing prompt"), AcpMethods.SessionPrompt);
            return;
        }

        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        turns[sessionId] = turn;
        var stopReason = "end_turn";
        try
        {
            if (options.ThoughtChunk)
            {
                await SendAsync(Update(sessionId, "agent_thought_chunk", "fake private reasoning", null), null);
            }

            if (options.Permission)
            {
                stopReason = await AskPermissionAsync(sessionId, turn.Token);
            }
            else
            {
                await SendAsync(Update(sessionId, "agent_message_chunk", options.Reply, $"msg_{IdText(id)}"), null);
            }

            if (options.PromptDelayMilliseconds > 0 && stopReason != "cancelled")
            {
                await Task.Delay(options.PromptDelayMilliseconds, turn.Token);
            }
        }
        catch (OperationCanceledException)
        {
            stopReason = "cancelled";
        }
        finally
        {
            turns.TryRemove(new KeyValuePair<string, CancellationTokenSource>(sessionId, turn));
        }

        if (options.NoiseLine is not null)
        {
            await WriteRawAsync(options.NoiseLine);
        }

        await SendAsync(Result(id, new JsonObject { ["stopReason"] = stopReason }), AcpMethods.SessionPrompt);
    }

    private async Task<string> AskPermissionAsync(string sessionId, CancellationToken cancellationToken)
    {
        var requestId = $"perm_{Interlocked.Increment(ref nextRequest)}";
        var toolCallId = $"call_{requestId}";
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        permissions[requestId] = waiter;

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = AcpMethods.RequestPermission,
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["toolCall"] = new JsonObject
                {
                    ["toolCallId"] = toolCallId,
                    ["title"] = "Write fake.txt",
                    ["kind"] = "edit",
                    ["status"] = "pending"
                },
                ["options"] = new JsonArray
                {
                    new JsonObject { ["optionId"] = "allow-once", ["kind"] = "allow_once", ["name"] = "Allow once" },
                    new JsonObject { ["optionId"] = "reject-once", ["kind"] = "reject_once", ["name"] = "Reject" }
                }
            }
        };
        await SendAsync(request, AcpMethods.RequestPermission);

        JsonElement answer;
        try
        {
            answer = await waiter.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The client must still answer the pending request with "cancelled"; the turn ends either way.
            return "cancelled";
        }

        var outcome = answer.TryGetProperty("result", out var result) && result.TryGetProperty("outcome", out var o) ? o : default;
        var chosen = Text(outcome, "outcome") == "selected" ? Text(outcome, "optionId") : null;
        if (Text(outcome, "outcome") == "cancelled")
        {
            return "cancelled";
        }

        var status = chosen switch
        {
            "allow-once" => "completed",
            "reject-once" => "failed",
            _ => "failed"
        };
        await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = AcpMethods.SessionUpdate,
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolCallId,
                    ["status"] = status
                }
            }
        }, null);
        await SendAsync(Update(sessionId, "agent_message_chunk", chosen == "allow-once" ? "allowed once" : "not allowed", null), null);
        return "end_turn";
    }

    private JsonObject InitializeResult()
    {
        var sessionCapabilities = new JsonObject();
        if (options.Resume)
        {
            sessionCapabilities["resume"] = new JsonObject();
        }

        if (options.Close)
        {
            sessionCapabilities["close"] = new JsonObject();
        }

        if (options.List)
        {
            sessionCapabilities["list"] = new JsonObject();
        }

        var authMethods = new JsonArray();
        if (options.AuthRequired)
        {
            authMethods.Add(new JsonObject { ["id"] = "fake-login", ["name"] = "Fake login" });
        }

        return new JsonObject
        {
            ["protocolVersion"] = options.ProtocolVersion,
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = options.LoadSession,
                ["promptCapabilities"] = new JsonObject { ["image"] = false, ["audio"] = false, ["embeddedContext"] = false },
                ["mcpCapabilities"] = new JsonObject { ["http"] = options.McpHttp, ["sse"] = false },
                ["sessionCapabilities"] = sessionCapabilities
            },
            ["authMethods"] = authMethods,
            ["agentInfo"] = new JsonObject { ["name"] = "harnesshub-fake-acp", ["title"] = "HarnessHub fake ACP agent", ["version"] = "0.1.0" }
        };
    }

    /// <summary>cwd must be absolute; MCP entries must be ones this agent declared (stdio always, HTTP only when advertised).</summary>
    private string? SessionSetupError(JsonElement parameters)
    {
        if (Text(parameters, "cwd") is not { } cwd || !(Path.IsPathFullyQualified(cwd) || cwd.StartsWith('/')))
        {
            return "cwd must be an absolute path";
        }

        if (!parameters.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Array)
        {
            return "mcpServers must be an array";
        }

        foreach (var server in servers.EnumerateArray())
        {
            var type = Text(server, "type");
            if (type == "http" && !options.McpHttp)
            {
                return "HTTP MCP servers are not supported by this agent";
            }

            if (type is "sse")
            {
                return "SSE MCP servers are not supported by this agent";
            }

            if (type is null && Text(server, "command") is null)
            {
                return "A stdio MCP server needs a command";
            }
        }

        return null;
    }

    /// <summary>Only shapes and identifiers; prompt text, URLs and header values never reach the transcript.</summary>
    private static JsonObject InFacts(string method, JsonElement parameters)
    {
        var facts = new JsonObject();
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return facts;
        }

        switch (method)
        {
            case AcpMethods.Initialize:
                facts["protocolVersion"] = parameters.TryGetProperty("protocolVersion", out var version) && version.TryGetInt32(out var v) ? v : null;
                break;
            case AcpMethods.Authenticate:
                facts["methodId"] = Text(parameters, "methodId");
                break;
            case AcpMethods.SessionNew:
            case AcpMethods.SessionLoad:
            case AcpMethods.SessionResume:
                facts["sessionId"] = Text(parameters, "sessionId");
                var servers = new JsonArray();
                if (parameters.TryGetProperty("mcpServers", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var server in list.EnumerateArray())
                    {
                        var headers = new JsonArray();
                        if (server.ValueKind == JsonValueKind.Object &&
                            server.TryGetProperty("headers", out var headerList) && headerList.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var header in headerList.EnumerateArray())
                            {
                                headers.Add(Text(header, "name"));
                            }
                        }

                        servers.Add(new JsonObject
                        {
                            ["type"] = Text(server, "type") ?? "stdio",
                            ["headerNames"] = headers
                        });
                    }
                }

                facts["mcpServers"] = servers;
                break;
            case AcpMethods.SessionPrompt:
                facts["sessionId"] = Text(parameters, "sessionId");
                var blocks = new JsonArray();
                if (parameters.TryGetProperty("prompt", out var prompt) && prompt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in prompt.EnumerateArray())
                    {
                        blocks.Add(Text(block, "type"));
                    }
                }

                facts["blockTypes"] = blocks;
                break;
            case AcpMethods.SessionClose:
            case AcpMethods.SessionCancel:
                facts["sessionId"] = Text(parameters, "sessionId");
                break;
        }

        return facts;
    }

    private static JsonObject OutFacts(JsonObject message, string? method)
    {
        var facts = new JsonObject();
        if (message["error"] is JsonObject error)
        {
            facts["code"] = error["code"]?.DeepClone();
            return facts;
        }

        if (message["result"] is JsonObject result)
        {
            switch (method)
            {
                case AcpMethods.Initialize:
                    facts["protocolVersion"] = result["protocolVersion"]?.DeepClone();
                    break;
                case AcpMethods.SessionNew:
                    facts["sessionId"] = result["sessionId"]?.DeepClone();
                    break;
                case AcpMethods.SessionPrompt:
                    facts["stopReason"] = result["stopReason"]?.DeepClone();
                    break;
            }

            return facts;
        }

        if (message["params"] is JsonObject parameters)
        {
            facts["sessionId"] = parameters["sessionId"]?.DeepClone();
            if (parameters["update"] is JsonObject update)
            {
                facts["sessionUpdate"] = update["sessionUpdate"]?.DeepClone();
            }

            if (parameters["options"] is JsonArray offered)
            {
                facts["optionIds"] = new JsonArray(offered.Select(option => (JsonNode?)option?["optionId"]?.DeepClone()).ToArray());
            }
        }

        return facts;
    }

    private async Task SendAsync(JsonObject message, string? method)
    {
        var kind = message.ContainsKey("error") ? "error"
            : message.ContainsKey("result") ? "result"
            : message.ContainsKey("id") ? "request"
            : "notification";
        var messageMethod = message["method"]?.GetValue<string>() ?? method;
        var id = message["id"] is JsonValue value ? value.ToString() : null;

        await writeGate.WaitAsync();
        try
        {
            transcript?.Write(TranscriptEntry.Out, kind, messageMethod, id, OutFacts(message, method));
            await output.WriteAsync(message.ToJsonString() + "\n");
            await output.FlushAsync();
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task WriteRawAsync(string line)
    {
        await writeGate.WaitAsync();
        try
        {
            transcript?.Write(TranscriptEntry.Out, "noise", null, null, new JsonObject { ["bytes"] = line.Length });
            await output.WriteAsync(line + "\n");
            await output.FlushAsync();
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static JsonObject Update(string sessionId, string kind, string text, string? messageId)
    {
        var update = new JsonObject
        {
            ["sessionUpdate"] = kind,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
        };
        if (messageId is not null)
        {
            update["messageId"] = messageId;
        }

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = AcpMethods.SessionUpdate,
            ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update }
        };
    }

    private static JsonObject Result(JsonElement id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = JsonNode.Parse(id.GetRawText()),
        ["result"] = result
    };

    private static JsonObject Error(JsonElement? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id is { } value ? JsonNode.Parse(value.GetRawText()) : null,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static string? IdText(JsonElement? id) => id switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
