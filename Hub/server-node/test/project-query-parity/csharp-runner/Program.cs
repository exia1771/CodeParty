using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length < 2 || args[0] != "--input")
{
    Console.Error.WriteLine("Usage: ParityRunner --input <batch.json>");
    return 2;
}

var currentScenarioId = "(manifest)";
var currentCallId = (string?)null;
var currentStage = "load_manifest";
try
{
    var inputPath = Path.GetFullPath(args[1]);
    var manifestJson = await File.ReadAllTextAsync(inputPath);
    currentStage = "parse_manifest";
    var manifest = JsonSerializer.Deserialize<BatchManifest>(manifestJson, ParityJson.Options)
        ?? throw new InvalidOperationException("Manifest was empty.");

    var results = new List<ScenarioResult>(manifest.Scenarios.Count);
    foreach (var scenario in manifest.Scenarios)
    {
        currentScenarioId = scenario.Id;
        currentCallId = null;
        currentStage = "run_scenario";
        results.Add(await RunScenarioAsync(scenario, callId =>
        {
            currentCallId = callId;
            currentStage = "execute_call";
        }, stage =>
        {
            currentStage = stage;
        }));
    }

    currentScenarioId = "(batch)";
    currentCallId = null;
    currentStage = "serialize_output";
    var output = new BatchResult { Scenarios = results };
    Console.OutputEncoding = Encoding.UTF8;
    Console.WriteLine(JsonSerializer.Serialize(output, ParityJson.Options));
    return 0;
}
catch (Exception ex)
{
    var errorRecord = new RunnerErrorRecord
    {
        Stage = currentStage,
        ScenarioId = currentScenarioId,
        CallId = currentCallId,
        ExceptionType = ex.GetType().FullName ?? ex.GetType().Name,
        FieldPath = ex is JsonException jex ? jex.Path : null,
    };
    Console.Error.WriteLine(JsonSerializer.Serialize(errorRecord, ParityJson.Options));
    return 3;
}

static async Task<ScenarioResult> RunScenarioAsync(ScenarioSpec scenario, Action<string> onCallStart, Action<string> onStage)
{
    const string desktopToken = "desktop-parity-only-5db12e82b5c54234979e60588d23e753";
    onStage("host_setup");
    var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(scenario.DbPath))
        ?? throw new InvalidOperationException("Invalid db_path.");
    var dbFileName = Path.GetFileName(Path.GetFullPath(scenario.DbPath));
    var now = DateTimeOffset.Parse(scenario.NowIso, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    var clock = new FixedClock(now);

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        EnvironmentName = Environments.Development
    });
    builder.WebHost.UseTestServer();
    builder.Logging.ClearProviders();
    builder.Services.AddHarnessHubServer(options =>
    {
        options.AppDataDirectory = dataDirectory;
        options.DatabaseFileName = dbFileName;
        options.AdminPrincipalId = scenario.AdminPrincipalId ?? "desktop-admin";
        options.McpEnabled = false;
        options.TelemetryRateLimitEnabled = false;
    });
    builder.Services.AddSingleton<IClock>(clock);
    builder.Services.AddHarnessHubDesktopServer(desktopToken);

    // Disable background sweeps so read-parity runs never mutate the seeded SQLite file.
    var hosted = builder.Services.Where(d => d.ServiceType == typeof(IHostedService)).ToArray();
    foreach (var descriptor in hosted)
    {
        builder.Services.Remove(descriptor);
    }

    onStage("host_start");
    await using var app = builder.Build();
    app.UseRouting();
    app.MapHarnessHubEndpoints();
    app.MapHarnessHubDesktopEndpoints();
    await app.StartAsync();

    if (scenario.InitializeCsharpDb)
    {
        onStage("initialize_db");
        var initializer = app.Services.GetRequiredService<IStorageInitializer>();
        await initializer.InitializeAsync(CancellationToken.None);
    }

    var client = app.GetTestClient();
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);

    var queries = app.Services.GetRequiredService<IQueryService>();
    var admin = app.Services.GetRequiredService<IAdminService>();
    var accessor = app.Services.GetRequiredService<IPrincipalAccessor>();

    var callResults = new List<CallResult>(scenario.Calls.Count);
    foreach (var call in scenario.Calls)
    {
        onCallStart(call.Id);
        callResults.Add(await ExecuteCallAsync(app, client, queries, admin, accessor, call, scenario.AdminPrincipalId ?? "desktop-admin"));
    }

    onStage("host_stop");
    await app.StopAsync();
    return new ScenarioResult { Id = scenario.Id, Calls = callResults };
}

static async Task<CallResult> ExecuteCallAsync(
    WebApplication app,
    HttpClient desktopClient,
    IQueryService queries,
    IAdminService admin,
    IPrincipalAccessor accessor,
    CallSpec call,
    string defaultAdminId)
{
    if (call.Mode == "desktop_rpc")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/desktop/v1/rpc/{call.Service}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    method = call.Method,
                    arguments = call.Arguments
                }, ParityJson.Options),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.SessionHeader, Guid.NewGuid().ToString("D"));
        if (call.Headers is not null)
        {
            foreach (var (headerName, headerValue) in call.Headers)
            {
                request.Headers.TryAddWithoutValidation(headerName, headerValue);
            }
        }

        using var response = await desktopClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        string? errorCode = null;
        if (!response.IsSuccessStatusCode && doc.RootElement.TryGetProperty("error", out var errorElem)
            && errorElem.TryGetProperty("code", out var codeElem))
        {
            errorCode = codeElem.GetString();
        }
        return new CallResult
        {
            Id = call.Id,
            Status = (int)response.StatusCode,
            ErrorCode = errorCode,
            Body = doc.RootElement.Clone()
        };
    }

    if (call.Mode == "api_http")
    {
        using var apiClient = app.GetTestClient();
        if (!string.IsNullOrEmpty(call.BearerToken))
        {
            apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", call.BearerToken);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, call.Path ?? "/api/v1/projects");
        if (call.Headers is not null)
        {
            foreach (var (headerName, headerValue) in call.Headers)
            {
                request.Headers.TryAddWithoutValidation(headerName, headerValue);
            }
        }

        using var response = await apiClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        string? errorCode = null;
        if (!response.IsSuccessStatusCode && doc.RootElement.TryGetProperty("error", out var errorElem)
            && errorElem.TryGetProperty("code", out var codeElem))
        {
            errorCode = codeElem.GetString();
        }
        return new CallResult
        {
            Id = call.Id,
            Status = (int)response.StatusCode,
            ErrorCode = errorCode,
            Body = doc.RootElement.Clone()
        };
    }

    // Default: "service_call" via IQueryService / IAdminService with explicit ExecutionPrincipal
    var principal = BuildPrincipal(call.Principal, defaultAdminId);
    using var scope = accessor.Push(principal);
    try
    {
        object payload = (call.Service, call.Method) switch
        {
            ("queries", "GetProjectsAsync(System.Boolean)") =>
                await queries.GetProjectsAsync(includeTaskConversations: call.Arguments.Count > 0 && call.Arguments[0].GetBoolean()),
            ("queries", "GetMembersAsync(System.Guid)") =>
                await queries.GetMembersAsync(Guid.Parse(call.Arguments[0].GetString()!)),
            ("queries", "GetBranchMembersAsync(System.Guid,System.Guid)") =>
                await queries.GetBranchMembersAsync(
                    Guid.Parse(call.Arguments[0].GetString()!),
                    Guid.Parse(call.Arguments[1].GetString()!)),
            ("queries", "GetMemberStatusAsync(System.Guid,System.Guid)") =>
                await queries.GetMemberStatusAsync(
                    Guid.Parse(call.Arguments[0].GetString()!),
                    Guid.Parse(call.Arguments[1].GetString()!)),
            ("admin", "GetTeamsAsync()") =>
                await admin.GetTeamsAsync(),
            ("admin", "GetArchivedProjectsAsync(System.Guid)") =>
                await admin.GetArchivedProjectsAsync(Guid.Parse(call.Arguments[0].GetString()!)),
            _ => throw new InvalidOperationException($"Unsupported parity target {call.Service}/{call.Method}")
        };

        var json = JsonSerializer.SerializeToElement(payload, HarnessJson.Options);
        return new CallResult
        {
            Id = call.Id,
            Status = 200,
            ErrorCode = null,
            Body = json
        };
    }
    catch (BusinessException ex)
    {
        return new CallResult
        {
            Id = call.Id,
            Status = BusinessErrorStatus.GetHttpStatus(ex.Code),
            ErrorCode = ex.Code,
            Body = JsonSerializer.SerializeToElement(new
            {
                error = new
                {
                    code = ex.Code,
                    message = ex.Message,
                    retryable = ex.Retryable
                }
            }, HarnessJson.Options)
        };
    }
}

static ExecutionPrincipal BuildPrincipal(PrincipalSpec? spec, string defaultAdminId)
{
    if (spec is null || spec.Kind == "admin")
    {
        return new ExecutionPrincipal(
            spec?.PrincipalId ?? defaultAdminId,
            PrincipalKind.UserAdmin,
            null,
            null,
            null,
            null,
            new HashSet<Guid>(),
            new HashSet<string>(PermissionNames.All, StringComparer.Ordinal));
    }

    if (spec.Kind == "receiver_credential")
    {
        return new ExecutionPrincipal(
            spec.PrincipalId ?? "cred-1",
            PrincipalKind.ReceiverCredential,
            spec.TeamId,
            null,
            null,
            null,
            new HashSet<Guid>(),
            new HashSet<string>(StringComparer.Ordinal));
    }

    var allowed = new HashSet<Guid>((spec.AllowedProjectIds ?? []).Select(Guid.Parse));
    var perms = new HashSet<string>(spec.Permissions ?? [], StringComparer.Ordinal);
    return new ExecutionPrincipal(
        spec.PrincipalId ?? spec.ConnectorId ?? "connector-1",
        PrincipalKind.Connector,
        spec.TeamId,
        spec.AgentId is null ? null : Guid.Parse(spec.AgentId),
        spec.ConnectorId is null ? null : Guid.Parse(spec.ConnectorId),
        spec.TokenId is null ? null : Guid.Parse(spec.TokenId),
        allowed,
        perms);
}

internal static class ParityJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal sealed class FixedClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; } = now;
}

internal sealed record BatchManifest
{
    public required IReadOnlyList<ScenarioSpec> Scenarios { get; init; }
}

internal sealed record ScenarioSpec
{
    public required string Id { get; init; }
    public required string DbPath { get; init; }
    public required string NowIso { get; init; }
    public string? AdminPrincipalId { get; init; }
    public bool InitializeCsharpDb { get; init; }
    public required IReadOnlyList<CallSpec> Calls { get; init; }
}

internal sealed record PrincipalSpec
{
    public required string Kind { get; init; }
    public string? PrincipalId { get; init; }
    public Guid? TeamId { get; init; }
    public string? AgentId { get; init; }
    public string? ConnectorId { get; init; }
    public string? TokenId { get; init; }
    public IReadOnlyList<string>? AllowedProjectIds { get; init; }
    public IReadOnlyList<string>? Permissions { get; init; }
}

internal sealed record CallSpec
{
    public required string Id { get; init; }
    public required string Mode { get; init; }
    public required string Service { get; init; }
    public required string Method { get; init; }
    public IReadOnlyList<JsonElement> Arguments { get; init; } = [];
    public PrincipalSpec? Principal { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? BearerToken { get; init; }
    public string? Path { get; init; }
}

internal sealed record BatchResult
{
    public required IReadOnlyList<ScenarioResult> Scenarios { get; init; }
}

internal sealed record ScenarioResult
{
    public required string Id { get; init; }
    public required IReadOnlyList<CallResult> Calls { get; init; }
}

internal sealed record CallResult
{
    public required string Id { get; init; }
    public required int Status { get; init; }
    public string? ErrorCode { get; init; }
    public required JsonElement Body { get; init; }
}

internal sealed record RunnerErrorRecord
{
    public required string Stage { get; init; }
    public required string ScenarioId { get; init; }
    public string? CallId { get; init; }
    public required string ExceptionType { get; init; }
    public string? FieldPath { get; init; }
}
