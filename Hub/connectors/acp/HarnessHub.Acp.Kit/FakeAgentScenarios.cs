namespace HarnessHub.Acp.Kit;

/// <summary>How the fake agent behaves. Each flag maps to one ACP capability or failure a receiver must cope with.</summary>
public sealed record FakeAgentOptions
{
    /// <summary>Version answered to initialize; anything but 1 is a mismatch the receiver must refuse.</summary>
    public int ProtocolVersion { get; init; } = 1;

    public bool LoadSession { get; init; }

    public bool Resume { get; init; }

    public bool Close { get; init; }

    public bool List { get; init; }

    public bool McpHttp { get; init; } = true;

    /// <summary>Advertises an auth method and refuses session/new until authenticate succeeded.</summary>
    public bool AuthRequired { get; init; }

    /// <summary>Methods the agent declares but answers with method-not-found (a declared-but-broken capability).</summary>
    public IReadOnlySet<string> BrokenMethods { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>A non-protocol line written to stdout after initialize and before each prompt result (log pollution).</summary>
    public string? NoiseLine { get; init; }

    /// <summary>Each prompt first asks session/request_permission with one-time allow / reject options.</summary>
    public bool Permission { get; init; }

    /// <summary>User / agent message pairs replayed by session/load before it answers.</summary>
    public int HistoryCount { get; init; } = 2;

    public string Reply { get; init; } = "fake agent reply";

    /// <summary>Emits an agent_thought_chunk per prompt; receivers must drop it, never publish it.</summary>
    public bool ThoughtChunk { get; init; } = true;

    public int PromptDelayMilliseconds { get; init; }
}

/// <summary>
/// Named capability combinations from acp-participation acceptance ACP-A13. Point a receiver's
/// launch profile at <c>HarnessHub.Acp.Kit fake-agent --scenario NAME --transcript FILE</c>, then
/// check the transcript with <c>verify</c>.
/// </summary>
public static class FakeAgentScenarios
{
    public static IReadOnlyDictionary<string, (string Description, FakeAgentOptions Options)> All { get; } =
        new Dictionary<string, (string, FakeAgentOptions)>(StringComparer.Ordinal)
        {
            ["dsh-like"] = ("new / prompt / resume / close / list with HTTP MCP, like the measured DeepSeek Harness",
                new FakeAgentOptions { Resume = true, Close = true, List = true }),
            ["new-only"] = ("only session/new and prompt; no restore, no close",
                new FakeAgentOptions()),
            ["load-only"] = ("restore by session/load, which replays history first; no resume",
                new FakeAgentOptions { LoadSession = true, Close = true }),
            ["resume-only"] = ("restore by session/resume without replay; no load",
                new FakeAgentOptions { Resume = true, Close = true }),
            ["no-close"] = ("resume but no session/close",
                new FakeAgentOptions { Resume = true }),
            ["needs-auth"] = ("declares an auth method and refuses session/new until authenticate",
                new FakeAgentOptions { AuthRequired = true, Resume = true, Close = true }),
            ["stdio-mcp-only"] = ("no HTTP MCP: the Hub MCP cannot be attached",
                new FakeAgentOptions { McpHttp = false, Resume = true, Close = true }),
            ["protocol-mismatch"] = ("answers initialize with protocol version 2",
                new FakeAgentOptions { ProtocolVersion = 2 }),
            ["declared-missing-close"] = ("declares session/close but answers it with method-not-found",
                new FakeAgentOptions
                {
                    Resume = true,
                    Close = true,
                    BrokenMethods = new HashSet<string>(StringComparer.Ordinal) { AcpMethods.SessionClose }
                }),
            ["noisy-stdout"] = ("writes a log line to stdout after initialize and before each prompt result",
                new FakeAgentOptions
                {
                    Resume = true,
                    Close = true,
                    NoiseLine = "[fake-llm] model listing loaded 2 model(s), skipped 0 row(s)"
                }),
            ["permission"] = ("asks a one-time permission (allow-once / reject-once, no always-allow) on every prompt",
                new FakeAgentOptions { Resume = true, Close = true, Permission = true })
        };

    public static FakeAgentOptions Get(string name) =>
        All.TryGetValue(name, out var scenario)
            ? scenario.Options
            : throw new ArgumentException($"Unknown scenario '{name}'. Known: {string.Join(", ", All.Keys)}.");
}
