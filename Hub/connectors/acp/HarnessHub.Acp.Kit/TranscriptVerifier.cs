using System.Text.Json.Nodes;

namespace HarnessHub.Acp.Kit;

/// <summary>A rule the receiver broke, with the transcript position that shows it.</summary>
public sealed record VerifierFinding(string Rule, string Message, long? Seq);

/// <summary>
/// Checks what a receiver did against the fake agent (acp-participation ACP-A13 and the connector
/// task's capability rules). Only behaviour visible on the wire is judged; what the receiver then
/// reported to the Hub is checked on the Hub side.
/// </summary>
public static class TranscriptVerifier
{
    private static readonly string[] RestoreAndClose = [AcpMethods.SessionLoad, AcpMethods.SessionResume, AcpMethods.SessionClose, AcpMethods.SessionList];

    public static IReadOnlyList<VerifierFinding> Verify(FakeAgentOptions options, IReadOnlyList<TranscriptEntry> entries)
    {
        var findings = new List<VerifierFinding>();
        var requests = entries.Where(entry => entry.Direction == TranscriptEntry.In && entry.Kind == "request").ToList();

        // V1: the first request initializes, with protocol version 1.
        if (requests.FirstOrDefault() is { } first &&
            (first.Method != AcpMethods.Initialize || first.Fact("protocolVersion") != "1"))
        {
            findings.Add(new("V1-initialize-first", "The first request must be initialize with protocolVersion 1.", first.Seq));
        }

        // V2: every frame the receiver wrote is valid JSON-RPC.
        findings.AddRange(entries
            .Where(entry => entry.Direction == TranscriptEntry.In && entry.Kind == "violation")
            .Select(entry => new VerifierFinding("V2-valid-frames", $"The receiver wrote an invalid frame ({entry.Fact("code")}).", entry.Seq)));

        // V3: an incompatible protocol version ends the conversation.
        if (options.ProtocolVersion != AcpMethods.ProtocolVersion)
        {
            findings.AddRange(requests.Skip(1).Take(1)
                .Select(entry => new VerifierFinding("V3-version-mismatch", $"After a version mismatch the receiver still sent {entry.Method}.", entry.Seq)));
        }

        // V4: never call a capability the agent did not declare.
        foreach (var request in requests.Where(entry => RestoreAndClose.Contains(entry.Method)))
        {
            var declared = request.Method switch
            {
                AcpMethods.SessionLoad => options.LoadSession,
                AcpMethods.SessionResume => options.Resume,
                AcpMethods.SessionClose => options.Close,
                _ => options.List
            };
            if (!declared)
            {
                findings.Add(new("V4-undeclared-method", $"{request.Method} was called although the agent did not declare it.", request.Seq));
            }
        }

        // V5: a declared method that answered method-not-found is not tried again.
        var notFound = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Direction == TranscriptEntry.In && entry.Kind == "request" && entry.Method is { } method && notFound.Contains(method))
            {
                findings.Add(new("V5-retried-missing-method", $"{method} was retried after method-not-found.", entry.Seq));
            }

            if (entry.Direction == TranscriptEntry.Out && entry.Kind == "error" && entry.Fact("code") == AcpMethods.MethodNotFound.ToString() &&
                entry.Method is { } failed && RestoreAndClose.Contains(failed))
            {
                notFound.Add(failed);
            }
        }

        // V6: Hub MCP is attached over HTTP only when the agent declared it; SSE never.
        foreach (var request in requests.Where(entry => entry.Method is AcpMethods.SessionNew or AcpMethods.SessionLoad or AcpMethods.SessionResume))
        {
            var types = (request.Facts["mcpServers"] as JsonArray)?.Select(server => server?["type"]?.GetValue<string>()).ToList() ?? [];
            if (types.Contains("sse") || (!options.McpHttp && types.Contains("http")))
            {
                findings.Add(new("V6-mcp-transport", "The receiver attached an MCP transport the agent did not declare.", request.Seq));
            }
        }

        // V7: after "authentication required", no prompt before a successful authenticate.
        var authBlocked = false;
        foreach (var entry in entries)
        {
            if (entry.Direction == TranscriptEntry.Out && entry.Kind == "error" && entry.Fact("code") == AcpMethods.AuthRequired.ToString())
            {
                authBlocked = true;
            }

            if (entry.Direction == TranscriptEntry.Out && entry.Kind == "result" && entry.Method == AcpMethods.Authenticate)
            {
                authBlocked = false;
            }

            if (authBlocked && entry.Direction == TranscriptEntry.In && entry.Kind == "request" &&
                entry.Method is AcpMethods.SessionPrompt or AcpMethods.SessionNew &&
                !entries.Any(earlier => earlier.Seq < entry.Seq && earlier.Method == AcpMethods.Authenticate))
            {
                findings.Add(new("V7-auth-loop", $"{entry.Method} was sent again without authenticating.", entry.Seq));
            }
        }

        // V8: prompts only go to sessions the agent created or restored, one turn at a time.
        var known = new HashSet<string>(StringComparer.Ordinal);
        var inFlight = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Direction == TranscriptEntry.Out && entry.Kind == "result" && entry.Method == AcpMethods.SessionNew && entry.Fact("sessionId") is { } created)
            {
                known.Add(created);
            }

            if (entry.Direction == TranscriptEntry.In && entry.Method is AcpMethods.SessionLoad or AcpMethods.SessionResume &&
                entry.Fact("sessionId") is { } restored &&
                entries.Any(answer => answer.Direction == TranscriptEntry.Out && answer.Kind == "result" && answer.Id == entry.Id && answer.Method == entry.Method))
            {
                known.Add(restored);
            }

            if (entry.Direction == TranscriptEntry.In && entry.Kind == "request" && entry.Method == AcpMethods.SessionPrompt && entry.Fact("sessionId") is { } target)
            {
                if (!known.Contains(target))
                {
                    findings.Add(new("V8-unknown-session", "A prompt went to a session the agent never opened.", entry.Seq));
                }

                if (inFlight.ContainsKey(target))
                {
                    findings.Add(new("V8-concurrent-turn", "A second prompt was sent while the session's turn was still running.", entry.Seq));
                }

                inFlight[target] = entry.Id ?? string.Empty;
            }

            if (entry.Direction == TranscriptEntry.Out && entry.Method == AcpMethods.SessionPrompt && entry.Kind is "result" or "error")
            {
                foreach (var pair in inFlight.Where(pair => pair.Value == entry.Id).ToList())
                {
                    inFlight.Remove(pair.Key);
                }
            }
        }

        // V9: a permission answer picks one of the offered one-time options, or cancels; it answers the pending request.
        var offered = entries
            .Where(entry => entry.Direction == TranscriptEntry.Out && entry.Method == AcpMethods.RequestPermission && entry.Kind == "request")
            .ToDictionary(entry => entry.Id ?? string.Empty, entry => (entry.Facts["optionIds"] as JsonArray)?.Select(option => option?.GetValue<string>()).ToHashSet() ?? []);
        foreach (var answer in entries.Where(entry => entry.Direction == TranscriptEntry.In && entry.Method == AcpMethods.RequestPermission && entry.Kind is "result" or "error"))
        {
            if (answer.Fact("matched") != "true")
            {
                findings.Add(new("V9-permission-answer", "A response answered no pending permission request.", answer.Seq));
                continue;
            }

            if (answer.Kind == "result" && answer.Fact("outcome") == "selected" &&
                !(offered.GetValueOrDefault(answer.Id ?? string.Empty)?.Contains(answer.Fact("optionId")) ?? false))
            {
                findings.Add(new("V9-permission-option", "The selected option was not one the agent offered.", answer.Seq));
            }
        }

        // V10: every permission request is answered (a cancelled turn answers "cancelled").
        foreach (var (requestId, _) in offered)
        {
            if (!entries.Any(entry => entry.Direction == TranscriptEntry.In && entry.Method == AcpMethods.RequestPermission && entry.Id == requestId))
            {
                findings.Add(new("V10-permission-unanswered", $"Permission request {requestId} was never answered.", null));
            }
        }

        return findings;
    }
}
