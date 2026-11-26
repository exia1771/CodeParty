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
    [McpServerTool(Name = "decision_evaluate"), Description("Ask the active tenant Decision provider one or more typed questions about explicitly supplied text. No chat history or files are added. Returns structured answers, not generated prose. This may use the user's provider quota.")]
    public static Task<CallToolResult> DecisionEvaluate(
        DecisionService decisions,
        [Description("Project UUID; the authenticated caller must be a current member.")] Guid project_id,
        [Description("Only the text needed to make the requested decisions.")] string input,
        [Description("JSON array of questions: { id, kind: binary|choice|score, instructions, true_description?, false_description?, options?: [{ id, description }], levels?: [string] }. The maximum is 50 questions.")] JsonElement questions,
        [Description("Optional current visible branch UUID.")] Guid? branch_id = null,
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

    [McpServerTool(Name = "decision_route"), Description("Recommend a suitable friend for one planned subtask using the current group's configured Decision rules and visible branch members. Returns matched/no_match/low_confidence/no_candidates and candidate probabilities; it never sends a message or assigns work. The planner remains responsible for deciding and addressing the selected friend.")]
    public static Task<CallToolResult> DecisionRoute(
        DecisionService decisions,
        [Description("Group project UUID.")] Guid project_id,
        [Description("Current conversation branch UUID, from participation_context.")] Guid branch_id,
        [Description("One planned subtask, described clearly.")] string task_text,
        [Description("Optional necessary additional context, not the entire conversation.")] string? context = null,
        [Description("Optional minimum probability and confidence, 0–1 (default 0.60).")] double? min_confidence = null,
        [Description("Optional minimum gap between the best and next option, 0–1 (default 0.15).")] double? min_margin = null,
        CancellationToken cancellationToken = default)
        => RunQueryAsync(() => decisions.RouteAsync(project_id, branch_id, new DecisionRouteRequest
        {
            TaskText = task_text, Context = context, MinConfidence = min_confidence, MinMargin = min_margin
        }, cancellationToken));
}
