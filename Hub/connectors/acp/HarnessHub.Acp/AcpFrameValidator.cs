using System.Text;
using System.Text.Json;

namespace HarnessHub.Acp;

public enum AcpFrameKind
{
    Request,
    Notification,
    Result,
    Error
}

/// <summary>One well-formed JSON-RPC 2.0 message read from an ACP stdio line.</summary>
public sealed record AcpFrame(AcpFrameKind Kind, string? Method, JsonElement? Id, JsonElement Root);

/// <summary>Why a line is not a valid ACP frame. Codes are stable; messages never echo the line's content.</summary>
public sealed record AcpFrameViolation(string Code, string Message);

public sealed record AcpFrameCheck(AcpFrame? Frame, AcpFrameViolation? Violation)
{
    public bool IsValid => Violation is null;
}

/// <summary>
/// Strict validation of ACP's stdio transport: each line is exactly one JSON-RPC 2.0 object
/// (docs/contracts/acp-participation.md, ACP-P0). Anything else — log lines, blank lines, batches,
/// extra members — is a protocol violation, never silently skipped.
/// </summary>
public static class AcpFrameValidator
{
    public const int DefaultMaxBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> TopLevelMembers =
        new(StringComparer.Ordinal) { "jsonrpc", "id", "method", "params", "result", "error" };

    public static AcpFrameCheck Check(string line, int maxBytes = DefaultMaxBytes)
    {
        if (Encoding.UTF8.GetByteCount(line) > maxBytes)
        {
            return Fail("too_large", $"The line exceeds {maxBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            return Fail("empty_line", "A blank line is not a JSON-RPC message.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 128 });
        }
        catch (JsonException)
        {
            return Fail("not_json", "The line is not JSON.");
        }

        var root = document.RootElement.Clone();
        document.Dispose();

        if (root.ValueKind == JsonValueKind.Array)
        {
            return Fail("batch_not_supported", "ACP does not use JSON-RPC batches.");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return Fail("not_object", "A JSON-RPC message must be an object.");
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!TopLevelMembers.Contains(property.Name))
            {
                return Fail("unknown_member", $"Unexpected top-level member '{property.Name}'.");
            }
        }

        if (!root.TryGetProperty("jsonrpc", out var version) ||
            version.ValueKind != JsonValueKind.String ||
            version.GetString() != "2.0")
        {
            return Fail("bad_jsonrpc", "jsonrpc must be the string \"2.0\".");
        }

        var hasId = root.TryGetProperty("id", out var id);
        var hasResult = root.TryGetProperty("result", out _);
        var hasError = root.TryGetProperty("error", out var error);

        if (root.TryGetProperty("method", out var method))
        {
            if (method.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(method.GetString()))
            {
                return Fail("bad_method", "method must be a non-empty string.");
            }

            if (hasResult || hasError)
            {
                return Fail("mixed_message", "A request or notification cannot carry result or error.");
            }

            if (root.TryGetProperty("params", out var parameters) && parameters.ValueKind != JsonValueKind.Object)
            {
                return Fail("bad_params", "ACP params must be an object.");
            }

            if (hasId && !IsValidId(id, allowNull: false))
            {
                return Fail("bad_id", "id must be a string or an integer.");
            }

            return Ok(hasId ? AcpFrameKind.Request : AcpFrameKind.Notification, method.GetString(), hasId ? id : null, root);
        }

        if (root.TryGetProperty("params", out _))
        {
            return Fail("bad_params", "A response cannot carry params.");
        }

        if (!hasId)
        {
            return Fail("missing_id", "A response must carry the id of its request.");
        }

        if (hasResult == hasError)
        {
            return Fail("bad_response", "A response carries exactly one of result or error.");
        }

        if (hasResult)
        {
            return IsValidId(id, allowNull: false)
                ? Ok(AcpFrameKind.Result, null, id, root)
                : Fail("bad_id", "id must be a string or an integer.");
        }

        if (!IsValidId(id, allowNull: true))
        {
            return Fail("bad_id", "id must be a string, an integer or null.");
        }

        if (error.ValueKind != JsonValueKind.Object ||
            !error.TryGetProperty("code", out var code) ||
            code.ValueKind != JsonValueKind.Number ||
            !code.TryGetInt32(out _) ||
            !error.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.String)
        {
            return Fail("bad_error", "error must be an object with an integer code and a string message.");
        }

        return Ok(AcpFrameKind.Error, null, id, root);
    }

    private static bool IsValidId(JsonElement id, bool allowNull) => id.ValueKind switch
    {
        JsonValueKind.String => true,
        JsonValueKind.Number => id.TryGetInt64(out _),
        JsonValueKind.Null => allowNull,
        _ => false
    };

    private static AcpFrameCheck Ok(AcpFrameKind kind, string? method, JsonElement? id, JsonElement root) =>
        new(new AcpFrame(kind, method, id, root), null);

    private static AcpFrameCheck Fail(string code, string message) => new(null, new AcpFrameViolation(code, message));
}
