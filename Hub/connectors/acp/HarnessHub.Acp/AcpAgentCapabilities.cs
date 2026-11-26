using System.Text.Json;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Acp;

/// <summary>A malformed or incompatible message from the agent; receivers report it as protocol_violation / protocol_version_mismatch.</summary>
public sealed class AcpProtocolException(string message) : Exception(message);

/// <summary>ACP method names and the protocol version this kit speaks.</summary>
public static class AcpMethods
{
    public const int ProtocolVersion = 1;

    public const string Initialize = "initialize";
    public const string Authenticate = "authenticate";
    public const string SessionNew = "session/new";
    public const string SessionLoad = "session/load";
    public const string SessionResume = "session/resume";
    public const string SessionClose = "session/close";
    public const string SessionList = "session/list";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionUpdate = "session/update";
    public const string RequestPermission = "session/request_permission";

    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int ParseError = -32700;

    /// <summary>ACP's "authentication required" error.</summary>
    public const int AuthRequired = -32000;
}

/// <summary>
/// What an agent declared in its initialize result (ACP v1). Optional capabilities that are absent
/// or null are unsupported; wrongly typed values are protocol errors, not guesses.
/// </summary>
public sealed record AcpAgentCapabilities(
    int ProtocolVersion,
    bool LoadSession,
    bool Resume,
    bool Close,
    bool List,
    bool McpHttp,
    bool McpSse,
    bool Image,
    bool Audio,
    bool EmbeddedContext,
    IReadOnlyList<string> AuthMethodIds,
    string? AgentName,
    string? AgentVersion)
{
    public bool IsCompatible => ProtocolVersion == AcpMethods.ProtocolVersion;

    public static AcpAgentCapabilities Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            throw new AcpProtocolException("The initialize result must be an object.");
        }

        if (!result.TryGetProperty("protocolVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var protocolVersion))
        {
            throw new AcpProtocolException("initialize.protocolVersion must be an integer.");
        }

        var capabilities = OptionalObject(result, "agentCapabilities", "initialize");
        var prompt = capabilities is { } c ? OptionalObject(c, "promptCapabilities", "agentCapabilities") : null;
        var mcp = capabilities is { } m ? OptionalObject(m, "mcpCapabilities", "agentCapabilities") : null;
        var session = capabilities is { } s ? OptionalObject(s, "sessionCapabilities", "agentCapabilities") : null;
        var info = OptionalObject(result, "agentInfo", "initialize");

        return new AcpAgentCapabilities(
            protocolVersion,
            OptionalBool(capabilities, "loadSession"),
            Present(session, "resume"),
            Present(session, "close"),
            Present(session, "list"),
            OptionalBool(mcp, "http"),
            OptionalBool(mcp, "sse"),
            OptionalBool(prompt, "image"),
            OptionalBool(prompt, "audio"),
            OptionalBool(prompt, "embeddedContext"),
            AuthMethods(result),
            OptionalString(info, "name"),
            OptionalString(info, "version"));
    }

    /// <summary>
    /// The honest starting point for a receiver report (acp-participation §4.6): a declared
    /// capability is "unverified" until the receiver has actually used it; an undeclared one is
    /// "unsupported". A handshake never makes anything "supported".
    /// </summary>
    public IReadOnlyDictionary<string, ReceiverCapability> ToReceiverBaseline() => new Dictionary<string, ReceiverCapability>
    {
        [ReceiverCapabilityKeys.Chat] = Untested(),
        [ReceiverCapabilityKeys.HubPublish] = Declared(McpHttp),
        [ReceiverCapabilityKeys.Resume] = Declared(Resume),
        [ReceiverCapabilityKeys.Load] = Declared(LoadSession),
        [ReceiverCapabilityKeys.Close] = Declared(Close),
        [ReceiverCapabilityKeys.Cancel] = Untested(),
        [ReceiverCapabilityKeys.MultiSession] = Untested(),
        [ReceiverCapabilityKeys.NativePermission] = Untested(),
        [ReceiverCapabilityKeys.StructuredQuestion] = new()
        {
            State = ReceiverCapabilityStates.Unsupported,
            Reason = ReceiverCapabilityReasons.NotImplemented
        },
        [ReceiverCapabilityKeys.RichContent] = Declared(Image || EmbeddedContext)
    };

    private static ReceiverCapability Untested() => new()
    {
        State = ReceiverCapabilityStates.Unverified,
        Reason = ReceiverCapabilityReasons.Untested
    };

    private static ReceiverCapability Declared(bool declared) => declared
        ? Untested()
        : new ReceiverCapability { State = ReceiverCapabilityStates.Unsupported, Reason = ReceiverCapabilityReasons.NotDeclared };

    private static JsonElement? OptionalObject(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Object
            ? value
            : throw new AcpProtocolException($"{path}.{name} must be an object.");
    }

    private static bool OptionalBool(JsonElement? parent, string name)
    {
        if (parent is not { } element || !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new AcpProtocolException($"{name} must be a boolean.")
        };
    }

    /// <summary>Session capabilities are objects: present and non-null means supported.</summary>
    private static bool Present(JsonElement? parent, string name)
    {
        if (parent is not { } element || !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return value.ValueKind == JsonValueKind.Object
            ? true
            : throw new AcpProtocolException($"sessionCapabilities.{name} must be an object.");
    }

    private static string? OptionalString(JsonElement? parent, string name) =>
        parent is { } element && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> AuthMethods(JsonElement result)
    {
        if (!result.TryGetProperty("authMethods", out var methods) || methods.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (methods.ValueKind != JsonValueKind.Array)
        {
            throw new AcpProtocolException("initialize.authMethods must be an array.");
        }

        return methods.EnumerateArray()
            .Select(method => method.ValueKind == JsonValueKind.Object &&
                              method.TryGetProperty("id", out var id) &&
                              id.ValueKind == JsonValueKind.String
                ? id.GetString()!
                : throw new AcpProtocolException("Each auth method needs a string id."))
            .ToList();
    }
}
