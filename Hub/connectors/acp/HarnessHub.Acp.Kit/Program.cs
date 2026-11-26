using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Acp;
using HarnessHub.Acp.Kit;

// ACP conformance kit (acp-participation ACP-P0). In fake-agent mode stdout carries protocol frames
// only; diagnostics go to stderr.
return args.FirstOrDefault() switch
{
    "fake-agent" => await RunFakeAgentAsync(args[1..]),
    "validate" when args.Length == 2 => Validate(args[1]),
    "verify" when args.Length == 4 && args[2] == "--scenario" => Verify(args[1], args[3]),
    "scenarios" => ListScenarios(),
    _ => Usage()
};

static async Task<int> RunFakeAgentAsync(string[] options)
{
    var scenario = "dsh-like";
    string? transcriptPath = null;
    int? delay = null;
    for (var index = 0; index < options.Length; index++)
    {
        switch (options[index])
        {
            case "--scenario" when index + 1 < options.Length:
                scenario = options[++index];
                break;
            case "--transcript" when index + 1 < options.Length:
                transcriptPath = options[++index];
                break;
            case "--prompt-delay-ms" when index + 1 < options.Length && int.TryParse(options[index + 1], out var milliseconds):
                delay = milliseconds;
                index++;
                break;
            default:
                Console.Error.WriteLine($"Unknown fake-agent option '{options[index]}'.");
                return 2;
        }
    }

    var agentOptions = FakeAgentScenarios.Get(scenario);
    if (delay is { } value)
    {
        agentOptions = agentOptions with { PromptDelayMilliseconds = value };
    }

    using var transcript = transcriptPath is null ? null : TranscriptWriter.Open(transcriptPath);
    var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
    var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
    await new FakeAcpAgent(agentOptions, transcript).RunAsync(input, output);
    return 0;
}

// Checks a captured stdout stream line by line. Reports line numbers, codes and sizes, never content.
static int Validate(string path)
{
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    var violations = new JsonArray();
    var number = 0;
    foreach (var line in File.ReadLines(path, new UTF8Encoding(false)))
    {
        number++;
        var check = AcpFrameValidator.Check(line);
        if (check.Frame is { } frame)
        {
            var key = frame.Kind.ToString().ToLowerInvariant();
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        else
        {
            violations.Add(new JsonObject
            {
                ["line"] = number,
                ["code"] = check.Violation!.Code,
                ["bytes"] = Encoding.UTF8.GetByteCount(line)
            });
        }
    }

    var summary = new JsonObject
    {
        ["lines"] = number,
        ["frames"] = JsonSerializer.SerializeToNode(counts),
        ["violations"] = violations,
        ["strict_ok"] = violations.Count == 0
    };
    Console.WriteLine(summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    return violations.Count == 0 ? 0 : 1;
}

static int Verify(string transcriptPath, string scenario)
{
    var findings = TranscriptVerifier.Verify(FakeAgentScenarios.Get(scenario), TranscriptWriter.Read(transcriptPath));
    foreach (var finding in findings)
    {
        Console.WriteLine($"{finding.Rule} @{finding.Seq?.ToString() ?? "-"}: {finding.Message}");
    }

    Console.WriteLine(findings.Count == 0 ? "PASS" : $"FAIL: {findings.Count} finding(s)");
    return findings.Count == 0 ? 0 : 1;
}

static int ListScenarios()
{
    foreach (var (name, (description, _)) in FakeAgentScenarios.All)
    {
        Console.WriteLine($"{name,-24} {description}");
    }

    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("""
        HarnessHub.Acp.Kit fake-agent [--scenario NAME] [--transcript FILE] [--prompt-delay-ms N]
        HarnessHub.Acp.Kit validate <captured-stdout-file>
        HarnessHub.Acp.Kit verify <transcript-file> --scenario NAME
        HarnessHub.Acp.Kit scenarios
        """);
    return 2;
}
