using System.ComponentModel;
using System.Text.Json;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HarnessHub.Transports.Mcp;

public sealed partial class HarnessHubMcpTools
{
    [McpServerTool(Name = "decision_evaluate"), Description("Run typed Decision questions on explicitly supplied text (no auto history/files; may use quota). See tool_help(\"decision\").")]
    public static Task<CallToolResult> DecisionEvaluate(
        DecisionService decisions,
        [Description("Project UUID.")] Guid project_id,
        [Description("Explicit input text to evaluate.")] string input,
        [Description("JSON array (1..50): { id, kind: binary|choice|score, instructions, ... }.")] JsonElement questions,
        [Description("Optional visible branch UUID.")] Guid? branch_id = null,
        CancellationToken cancellationToken = default)
        => RunQueryAsync(async () =>
        {
            DecisionQuestion[] list;
            try
            {
                if (questions.ValueKind != JsonValueKind.Array) throw new JsonException();
                list = questions.Deserialize<DecisionQuestion[]>(HarnessJson.Options) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw Fail.Validation("questions must be a JSON array of typed Decision questions.", "questions");
            }
            return await decisions.EvaluateAsync(project_id, branch_id,
                new DecisionEvaluationRequest { Input = input, Questions = list }, cancellationToken);
        });

    [McpServerTool(Name = "decision_route"), Description("Recommend a visible branch friend for one subtask using group Decision rules (never sends or assigns). See tool_help(\"decision\").")]
    public static Task<CallToolResult> DecisionRoute(
        DecisionService decisions,
        [Description("Project UUID.")] Guid project_id,
        [Description("Current branch UUID.")] Guid branch_id,
        [Description("Planned subtask description.")] string task_text,
        [Description("Optional minimal extra context.")] string? context = null,
        [Description("Min probability/confidence, 0-1 (default 0.60).")] double? min_confidence = null,
        [Description("Min best-vs-next gap, 0-1 (default 0.15).")] double? min_margin = null,
        CancellationToken cancellationToken = default)
        => RunQueryAsync(() => decisions.RouteAsync(project_id, branch_id, new DecisionRouteRequest
        {
            TaskText = task_text, Context = context, MinConfidence = min_confidence, MinMargin = min_margin
        }, cancellationToken));
}
