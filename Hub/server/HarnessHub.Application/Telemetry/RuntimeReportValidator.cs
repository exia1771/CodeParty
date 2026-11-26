using System.Text.Json;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using Json.Schema;

namespace HarnessHub.Application.Telemetry;

/// <summary>
/// Validates a runtime report against the reviewed Draft 2020-12 schema with format assertion.
/// Cross-field ownership, sequencing and aggregation rules are validated by the service layer.
/// </summary>
public sealed class RuntimeReportValidator : IRuntimeReportValidator
{
    private static readonly Lazy<JsonSchema> Schema = new(LoadSchema, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly EvaluationOptions Evaluation = new()
    {
        OutputFormat = OutputFormat.List,
        RequireFormatValidation = true
    };

    public RuntimeReportValidationResult Validate(RuntimeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var element = JsonSerializer.SerializeToElement(report, HarnessJson.Options);
        var results = Schema.Value.Evaluate(element, Evaluation);
        if (results.IsValid)
        {
            return RuntimeReportValidationResult.Valid;
        }

        var errors = new List<string>();
        Collect(results, errors);
        return new RuntimeReportValidationResult
        {
            IsValid = false,
            Errors = errors.Count == 0 ? new[] { "Runtime report did not satisfy the schema." } : errors.Take(100).ToArray()
        };
    }

    private static void Collect(EvaluationResults results, List<string> errors)
    {
        if (results.Errors is { Count: > 0 })
        {
            foreach (var error in results.Errors)
            {
                errors.Add($"{results.InstanceLocation}: {error.Key} {error.Value}");
            }
        }

        if (results.Details is null)
        {
            return;
        }

        foreach (var detail in results.Details)
        {
            Collect(detail, errors);
        }
    }

    private static JsonSchema LoadSchema()
    {
        using var stream = typeof(RuntimeReportValidator).Assembly
            .GetManifestResourceStream("HarnessHub.Application.Telemetry.runtime-report.schema.json")
            ?? throw new InvalidOperationException("The embedded runtime report schema was not found.");

        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd());
    }
}
