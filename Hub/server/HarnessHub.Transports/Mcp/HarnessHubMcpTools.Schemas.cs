using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace HarnessHub.Transports.Mcp;

public sealed partial class HarnessHubMcpTools
{
    /// <summary>
    /// Publish equivalent object-form parameter schemas. Some MCP clients (including
    /// MiniMax Code 0.8.2) reject an entire tools/list when a parameter schema is
    /// boolean. The SDK emits true for JsonElement; {} accepts precisely the same
    /// values. Invocation, required fields and strict business validation stay unchanged.
    /// </summary>
    internal static void EnsureObjectParameterSchemas(McpServerOptions options)
    {
        if (options.ToolCollection is null) return;
        foreach (var tool in options.ToolCollection)
        {
            var schema = JsonNode.Parse(tool.ProtocolTool.InputSchema.GetRawText())!.AsObject();
            if (schema["properties"] is not JsonObject properties) continue;
            var changed = false;
            foreach (var property in properties.ToArray())
            {
                if (property.Value is not JsonValue value || !value.TryGetValue<bool>(out var accepts)) continue;
                properties[property.Key] = accepts ? new JsonObject() : new JsonObject { ["not"] = new JsonObject() };
                changed = true;
            }
            if (changed) tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(schema);
        }
    }
}
