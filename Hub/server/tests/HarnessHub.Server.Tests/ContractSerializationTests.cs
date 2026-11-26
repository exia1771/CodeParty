using System.Text.Json;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ContractSerializationTests
{
    [Fact]
    public void Unknown_command_members_are_rejected()
    {
        const string json = """
            {"body":"hello","client_message_id":"m-1","actor_id":"forged","role":"lead"}
            """;

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<SendMessageCommand>(json, HarnessJson.Options));
    }

    [Fact]
    public void Missing_required_members_are_rejected()
    {
        const string json = """{"body":"hello"}""";

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<SendMessageCommand>(json, HarnessJson.Options));
    }

    [Fact]
    public void Numeric_strings_are_not_coerced()
    {
        var json = ExampleJson().Replace("\"seq\": 7", "\"seq\": \"7\"");

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<RuntimeReport>(json, HarnessJson.Options));
    }

    [Fact]
    public void Runtime_report_example_is_schema_valid()
    {
        var report = JsonSerializer.Deserialize<RuntimeReport>(ExampleJson(), HarnessJson.Options)
            ?? throw new InvalidOperationException("Example report did not deserialize.");

        var validator = new HarnessHub.Application.Telemetry.RuntimeReportValidator();
        var result = validator.Validate(report);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
    }

    [Fact]
    public void Runtime_report_with_wrong_contract_version_is_invalid()
    {
        var report = JsonSerializer.Deserialize<RuntimeReport>(ExampleJson(), HarnessJson.Options)!;
        var validator = new HarnessHub.Application.Telemetry.RuntimeReportValidator();

        var result = validator.Validate(report with { ContractVersion = "2.0" });

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Reported_cost_without_amount_is_invalid()
    {
        var report = JsonSerializer.Deserialize<RuntimeReport>(ExampleJson(), HarnessJson.Options)!;
        var validator = new HarnessHub.Application.Telemetry.RuntimeReportValidator();

        var result = validator.Validate(report with
        {
            Cost = report.Cost with { Amount = null, Currency = null }
        });

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Runtime_report_enum_fields_use_contract_names()
    {
        var report = JsonSerializer.Deserialize<RuntimeReport>(ExampleJson(), HarnessJson.Options)!;
        var json = JsonSerializer.Serialize(report, HarnessJson.Options);

        Assert.Contains("\"basis\":\"effective\"", json, StringComparison.Ordinal);
        Assert.Contains("\"quality\":\"reported\"", json, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"working\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Timestamps_are_serialized_as_utc_milliseconds()
    {
        var report = JsonSerializer.Deserialize<RuntimeReport>(ExampleJson(), HarnessJson.Options)!;
        var json = JsonSerializer.Serialize(report, HarnessJson.CreateOptions());

        Assert.Contains("\"observed_at\":\"2026-10-21T02:00:00.000Z\"", json, StringComparison.Ordinal);
    }

    private static string ExampleJson()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Contracts", "runtime-report.example.json");
        return File.ReadAllText(path);
    }
}
