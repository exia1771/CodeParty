using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Acp.Kit;

namespace HarnessHub.Acp.Tests;

/// <summary>Plays a receiver against an in-process fake agent over pipes, line by line.</summary>
internal sealed class AgentHarness : IAsyncDisposable
{
    private readonly Pipe toAgent = new();
    private readonly Pipe fromAgent = new();
    private readonly StreamWriter writer;
    private readonly StreamReader reader;
    private readonly Task running;
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
    private readonly object sync = new();
    private readonly Dictionary<string, JsonElement> pendingResponses = new(StringComparer.Ordinal);
    private readonly HashSet<string> consumedResponses = new(StringComparer.Ordinal);
    private readonly HashSet<string> activeResponseWaits = new(StringComparer.Ordinal);
    private TaskCompletionSource stateChangedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? pumpFailure;
    private bool pumping;
    private int nextId;

    private AgentHarness(FakeAgentOptions options)
    {
        Transcript = new TranscriptWriter(new StringWriter());
        writer = new StreamWriter(toAgent.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        reader = new StreamReader(fromAgent.Reader.AsStream(), new UTF8Encoding(false));
        var agentInput = new StreamReader(toAgent.Reader.AsStream(), new UTF8Encoding(false));
        var agentOutput = new StreamWriter(fromAgent.Writer.AsStream(), new UTF8Encoding(false));
        running = Task.Run(async () =>
        {
            await new FakeAcpAgent(options, Transcript).RunAsync(agentInput, agentOutput, lifetime.Token);
            await fromAgent.Writer.CompleteAsync();
        });
    }

    public TranscriptWriter Transcript { get; }

    /// <summary>Notifications and agent-initiated requests seen while waiting for responses, in order.</summary>
    public List<JsonElement> Inbound { get; } = [];

    /// <summary>Raw lines that were not valid frames (log pollution).</summary>
    public List<string> Noise { get; } = [];

    public static AgentHarness Start(string scenario) => new(FakeAgentScenarios.Get(scenario));

    public static AgentHarness Start(FakeAgentOptions options) => new(options);

    public Task<JsonElement> InitializeAsync() => RequestAsync(AcpMethods.Initialize, new JsonObject
    {
        ["protocolVersion"] = 1,
        ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false },
        ["clientInfo"] = new JsonObject { ["name"] = "harness-test", ["version"] = "0" }
    });

    public static JsonObject SessionParams(string? sessionId = null, string mcpType = "http") => new()
    {
        ["sessionId"] = sessionId,
        ["cwd"] = OperatingSystem.IsWindows() ? @"C:\receiver\empty" : "/receiver/empty",
        ["mcpServers"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = mcpType,
                ["name"] = "hub",
                ["url"] = "http://127.0.0.1:5617/mcp",
                ["headers"] = new JsonArray { new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer super-secret-token" } }
            }
        }
    };

    public static JsonObject PromptParams(string sessionId) => new()
    {
        ["sessionId"] = sessionId,
        ["prompt"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "private prompt text" } }
    };

    /// <summary>Sends a request and returns its response, collecting everything that arrives first.</summary>
    public async Task<JsonElement> RequestAsync(string method, JsonObject parameters)
    {
        var id = (++nextId).ToString();
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        return await ResponseAsync(id);
    }

    public async Task<string> SendRequestAsync(string method, JsonObject parameters)
    {
        var id = (++nextId).ToString();
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        return id;
    }

    public Task NotifyAsync(string method, JsonObject parameters) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    public Task AnswerAsync(string id, JsonObject result) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    public Task SendAsync(JsonObject message) => writer.WriteLineAsync(message.ToJsonString());

    public Task SendRawAsync(string line) => writer.WriteLineAsync(line);

    public async Task<JsonElement> ResponseAsync(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var key = StringResponseKey(id);

        lock (sync)
        {
            if (consumedResponses.Contains(key) || !activeResponseWaits.Add(key))
            {
                throw new InvalidOperationException($"Response for request id '{id}' is already being awaited or has already been consumed.");
            }
        }

        try
        {
            return await WaitForFrameAsync((out JsonElement match) =>
            {
                if (pendingResponses.Remove(key, out match))
                {
                    consumedResponses.Add(key);
                    return true;
                }

                return false;
            });
        }
        finally
        {
            lock (sync)
            {
                activeResponseWaits.Remove(key);
            }
        }
    }

    /// <summary>Waits for the next agent-initiated request (e.g. a permission request).</summary>
    public Task<JsonElement> AgentRequestAsync(string method) =>
        WaitForFrameAsync((out JsonElement match) =>
        {
            for (var index = 0; index < Inbound.Count; index++)
            {
                var candidate = Inbound[index];
                if (candidate.TryGetProperty("id", out _) &&
                    candidate.TryGetProperty("method", out var name) &&
                    name.GetString() == method)
                {
                    Inbound.RemoveAt(index);
                    match = candidate;
                    return true;
                }
            }

            match = default;
            return false;
        });

    private delegate bool FramePredicate(out JsonElement match);

    private async Task<JsonElement> WaitForFrameAsync(FramePredicate tryConsumeLocked)
    {
        while (true)
        {
            bool isPump;
            Task waitSignal;
            lock (sync)
            {
                if (tryConsumeLocked(out var match))
                {
                    return match;
                }

                if (pumpFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(pumpFailure).Throw();
                }

                waitSignal = stateChangedSignal.Task;
                isPump = !pumping;
                if (isPump)
                {
                    pumping = true;
                }
            }

            if (!isPump)
            {
                await waitSignal;
                continue;
            }

            try
            {
                var frame = await NextFrameAsync();
                lock (sync)
                {
                    RouteFrameLocked(frame);
                }
            }
            catch (Exception exception)
            {
                lock (sync)
                {
                    pumpFailure = exception;
                }

                throw;
            }
            finally
            {
                TaskCompletionSource signal;
                lock (sync)
                {
                    pumping = false;
                    signal = stateChangedSignal;
                    stateChangedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                signal.TrySetResult();
            }
        }
    }

    private void RouteFrameLocked(JsonElement frame)
    {
        if (frame.TryGetProperty("method", out _))
        {
            Inbound.Add(frame);
            return;
        }

        if (!TryGetResponseKey(frame, out var key))
        {
            return;
        }

        if (consumedResponses.Contains(key) || pendingResponses.ContainsKey(key))
        {
            throw new InvalidOperationException($"Duplicate response frame received for id '{frame.GetProperty("id")}'.");
        }

        pendingResponses[key] = frame;
    }

    private static string StringResponseKey(string id) => "s:" + id;

    private static bool TryGetResponseKey(JsonElement frame, out string key)
    {
        if (!frame.TryGetProperty("id", out var frameId))
        {
            key = string.Empty;
            return false;
        }

        switch (frameId.ValueKind)
        {
            case JsonValueKind.String:
                key = StringResponseKey(frameId.GetString()!);
                return true;
            case JsonValueKind.Number:
                key = "n:" + frameId.GetRawText();
                return true;
            default:
                key = string.Empty;
                return false;
        }
    }

    private async Task<JsonElement> NextFrameAsync()
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(lifetime.Token) ?? throw new EndOfStreamException("The agent closed its output.");
            var check = AcpFrameValidator.Check(line);
            if (check.Frame is { } frame)
            {
                lock (sync)
                {
                    return frame.Root;
                }
            }

            lock (sync)
            {
                Noise.Add(line);
            }
        }
    }

    public IReadOnlyList<TranscriptEntry> Entries => Transcript.Entries;

    public async ValueTask DisposeAsync()
    {
        await toAgent.Writer.CompleteAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        lifetime.Dispose();
    }
}
