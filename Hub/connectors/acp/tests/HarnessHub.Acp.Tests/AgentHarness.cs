using System.IO.Pipelines;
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
        while (true)
        {
            var frame = await NextFrameAsync();
            if (frame.TryGetProperty("method", out _))
            {
                Inbound.Add(frame);
                continue;
            }

            if (frame.GetProperty("id").ToString() == id)
            {
                return frame;
            }
        }
    }

    /// <summary>Waits for the next agent-initiated request (e.g. a permission request).</summary>
    public async Task<JsonElement> AgentRequestAsync(string method)
    {
        if (Inbound.FirstOrDefault(frame => frame.TryGetProperty("id", out _) && frame.GetProperty("method").GetString() == method) is
            { ValueKind: JsonValueKind.Object } seen)
        {
            Inbound.Remove(seen);
            return seen;
        }

        while (true)
        {
            var frame = await NextFrameAsync();
            if (frame.TryGetProperty("id", out _) && frame.TryGetProperty("method", out var name) && name.GetString() == method)
            {
                return frame;
            }

            Inbound.Add(frame);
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
                return frame.Root;
            }

            Noise.Add(line);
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
