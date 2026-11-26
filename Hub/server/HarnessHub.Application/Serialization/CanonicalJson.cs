using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Application.Serialization;

/// <summary>Deterministic JSON encoding used for request hashes and telemetry dedupe.</summary>
public static class CanonicalJson
{
    public static string Serialize(object? value)
    {
        var node = value is null ? null : JsonSerializer.SerializeToNode(value, HarnessJson.Options);
        var sorted = Sort(node);
        return sorted?.ToJsonString() ?? "null";
    }

    public static string HashRequest(Guid? projectId, string contractVersion, string operation, object payload)
    {
        var envelope = new JsonObject
        {
            ["project_id"] = projectId?.ToString("D"),
            ["contract_version"] = contractVersion,
            ["operation"] = operation,
            ["payload"] = JsonSerializer.SerializeToNode(payload, HarnessJson.Options)
        };

        var canonical = Sort(envelope)!.ToJsonString();
        return Sha256(canonical);
    }

    public static string Sha256(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes);
    }

    private static JsonNode? Sort(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var property in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    result[property.Key] = Sort(property.Value);
                }

                return result;
            }
            case JsonArray array:
            {
                var result = new JsonArray();
                foreach (var item in array)
                {
                    result.Add(Sort(item));
                }

                return result;
            }
            default:
                return node.DeepClone();
        }
    }
}

/// <summary>Opaque, stable cursors built from (created_at, id). Not an offset.</summary>
public static class CursorCodec
{
    public static string Encode(DateTimeOffset createdAt, Guid id)
    {
        var ticks = createdAt.UtcTicks - (createdAt.UtcTicks % TimeSpan.TicksPerMillisecond);
        var raw = $"{ticks}:{id:D}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <summary>conversation-branches.md §4: message cursors are bound to the branch they were read from.</summary>
    public static string Encode(DateTimeOffset createdAt, Guid id, Guid branchId)
    {
        var ticks = createdAt.UtcTicks - (createdAt.UtcTicks % TimeSpan.TicksPerMillisecond);
        var raw = $"{ticks}:{id:D}:{branchId:D}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static bool TryDecode(string? cursor, out DateTimeOffset createdAt, out Guid id) =>
        TryDecode(cursor, out createdAt, out id, out var branchId) && branchId is null;

    /// <summary>Accepts the old two-part form (branch null: read as the active branch) and the branch-bound form.</summary>
    public static bool TryDecode(string? cursor, out DateTimeOffset createdAt, out Guid id, out Guid? branchId)
    {
        createdAt = default;
        id = default;
        branchId = null;
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var normalized = cursor.Replace('-', '+').Replace('_', '/');
            var padding = normalized.Length % 4;
            if (padding > 0)
            {
                normalized = normalized.PadRight(normalized.Length + (4 - padding), '=');
            }

            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            var separator = raw.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                return false;
            }

            var rest = raw.AsSpan(separator + 1);
            var second = rest.IndexOf(':');
            if (!long.TryParse(raw.AsSpan(0, separator), out var ticks) ||
                !Guid.TryParse(second < 0 ? rest : rest[..second], out id))
            {
                return false;
            }

            if (second >= 0)
            {
                if (!Guid.TryParse(rest[(second + 1)..], out var bound)) return false;
                branchId = bound;
            }

            createdAt = new DateTimeOffset(ticks, TimeSpan.Zero);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
