using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace HarnessHub.Transports.Mcp;

/// <summary>
/// Separates the full legacy Hub MCP surface (<c>/mcp</c>) from the reduced model-facing surface
/// (<c>/mcp/model</c>) on the same stateless ASP.NET Core MCP server and business services.
/// </summary>
internal static class HarnessHubMcpSurfaces
{
    public const string LegacyPath = "/mcp";
    public const string ModelPath = "/mcp/model";

    /// <summary>Explicit allowlist of model-facing Hub MCP tools exposed on <c>/mcp/model</c>.</summary>
    public static IReadOnlySet<string> ModelAllowlist { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "projects_list",
        "participation_context",
        "team_list_members",
        "messages_send",
        "messages_get",
        "attachments_get",
        "messages_branch_context",
        "interactions_create",
        "interactions_get",
        "interactions_list",
        "interactions_withdraw",
        "friends_clone_preview",
        "friends_clone",
        "session_tasks_set",
        "decision_evaluate",
        "decision_route",
        "tool_help"
    };

    /// <summary>Receiver-owned control/telemetry tools retained on <c>/mcp</c> and omitted on <c>/mcp/model</c>.</summary>
    public static IReadOnlySet<string> MachineControlTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "participation_receipt",
        "inbox_read",
        "inbox_ack",
        "interactions_report_delivery",
        "connections_heartbeat",
        "runs_started",
        "runs_finish",
        "spans_create",
        "telemetry_report"
    };

    public static bool IsModelSurface(PathString path) =>
        path.StartsWithSegments(ModelPath, StringComparison.OrdinalIgnoreCase, out var remaining) &&
        (!remaining.HasValue || remaining.Value == "/");
}

/// <summary>
/// Per-host catalog that builds and caches the immutable <c>/mcp/model</c> tool collection from the
/// registered <see cref="HarnessHubMcpTools"/> primitives without mutating shared server state.
/// </summary>
internal sealed class HarnessHubMcpSurfaceCatalog
{
    private readonly object gate = new();
    private McpServerPrimitiveCollection<McpServerTool>? modelTools;

    public Task ConfigureSessionOptionsAsync(
        HttpContext httpContext,
        McpServerOptions mcpOptions,
        CancellationToken cancellationToken)
    {
        if (!HarnessHubMcpSurfaces.IsModelSurface(httpContext.Request.Path))
        {
            return Task.CompletedTask;
        }

        mcpOptions.ToolCollection = GetOrBuildModelTools(mcpOptions.ToolCollection);
        return Task.CompletedTask;
    }

    private McpServerPrimitiveCollection<McpServerTool> GetOrBuildModelTools(
        McpServerPrimitiveCollection<McpServerTool>? allTools)
    {
        if (allTools is null)
        {
            throw new InvalidOperationException("MCP tools have not been registered on the server.");
        }

        var existing = Volatile.Read(ref modelTools);
        if (existing is not null)
        {
            return existing;
        }

        lock (gate)
        {
            if (modelTools is not null)
            {
                return modelTools;
            }

            var filtered = new McpServerPrimitiveCollection<McpServerTool>();
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in allTools)
            {
                var name = tool.ProtocolTool.Name;
                if (HarnessHubMcpSurfaces.ModelAllowlist.Contains(name))
                {
                    filtered.Add(tool);
                    matched.Add(name);
                }
                else if (!HarnessHubMcpSurfaces.MachineControlTools.Contains(name))
                {
                    throw new InvalidOperationException(
                        $"Unclassified MCP tool '{name}' must be assigned to ModelAllowlist or MachineControlTools.");
                }
            }

            if (matched.Count != HarnessHubMcpSurfaces.ModelAllowlist.Count)
            {
                var missing = HarnessHubMcpSurfaces.ModelAllowlist.Where(name => !matched.Contains(name));
                throw new InvalidOperationException(
                    $"ModelAllowlist contains unregistered MCP tools: {string.Join(", ", missing)}.");
            }

            Volatile.Write(ref modelTools, filtered);
            return filtered;
        }
    }
}
