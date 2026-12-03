using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Services;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Infrastructure.Storage;
using HarnessHub.Transports;
using HarnessHub.Transports.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class ServerTestFixture : IAsyncLifetime
{
    public const string DesktopToken = "desktop-tests-only-5db12e82b5c54234979e60588d23e753";

    private string? directory;

    public WebApplication App { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public string DataDirectory => directory ?? throw new InvalidOperationException("Fixture is not initialized.");

    /// <summary>System time plus an offset a test may move forward (lease expiry); reset it afterwards.</summary>
    public TestClock Clock { get; } = new();

    /// <summary>Every log line the host wrote at any level, for privacy assertions.</summary>
    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Structured request diagnostics captured before they would leave the tenant worker.</summary>
    public CapturingDiagnosticSink Diagnostics { get; } = new();
    internal Action<IServiceCollection>? ConfigureServices { get; init; }

    public async Task InitializeAsync()
    {
        directory = Path.Combine(Path.GetTempPath(), "harnesshub-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });

        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(Logs);
        builder.Services.AddHarnessHubServer(options =>
        {
            options.AppDataDirectory = directory;
            options.UpdatesDirectory = Path.Combine(directory, "updates");
            options.AdminPrincipalId = "test-admin";
            options.TelemetryRateLimitEnabled = false;
            options.EventPollMilliseconds = 100;
        });
        builder.Services.AddSingleton<IRequestDiagnosticSink>(Diagnostics);
        builder.Services.AddSingleton<IClock>(Clock);
        builder.Services.AddHarnessHubDesktopServer(DesktopToken);
        ConfigureServices?.Invoke(builder.Services);

        App = builder.Build();
        App.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        App.UseRouting();
        App.UseHarnessHubRequestDiagnostics();
        App.Use(async (context, next) =>
        {
            if (context.Request.Headers["X-Test-Delay"] == "1") await Task.Delay(600);
            await next();
        });
        App.MapGet("/test/fast", () => Results.Text("ok"));
        App.MapGet("/test/fail", () => Results.StatusCode(StatusCodes.Status500InternalServerError));
        App.MapGet("/test/slow", async (int ms) =>
        {
            await Task.Delay(Math.Clamp(ms, 0, 5_000));
            return Results.Text("ok");
        });
        App.MapGet("/test/stream", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(": connected\n\n");
            await context.Response.Body.FlushAsync();
            await Task.Delay(700);
            await context.Response.WriteAsync("data: done\n\n");
            await context.Response.Body.FlushAsync();
            return Results.Empty;
        });
        App.MapHarnessHubEndpoints();
        App.MapHarnessHubDesktopEndpoints();

        // Initialize storage (WAL + migrations) before starting hosted sweep services,
        // matching StorageStartupService ordering in HarnessHub.Service/Program.cs.
        var initializer = App.Services.GetRequiredService<IStorageInitializer>();
        await initializer.InitializeAsync(CancellationToken.None);

        await App.StartAsync();

        Client = App.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        if (App is not null)
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }

        if (directory is not null && Directory.Exists(directory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of a temp database.
            }
        }
    }

    public T GetService<T>() where T : notnull => App.Services.GetRequiredService<T>();

    public HttpClient CreateClient(string token)
    {
        var client = App.GetTestClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<World> CreateWorldAsync(bool includeReviewer = true, string projectName = "Project")
    {
        var admin = GetService<IAdminService>();
        var unique = Guid.NewGuid().ToString("N")[..10];

        var team = await admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Team " + unique },
            Options());

        // New teams intentionally have no seeded roles. The shared test world still needs the
        // historical lead/developer/reviewer permission sets, so it defines them as ordinary
        // custom-keyed roles; product code never does this.
        await EnsureRoleAsync(team.Data.TeamId, "lead");
        await EnsureRoleAsync(team.Data.TeamId, "developer");
        await EnsureRoleAsync(team.Data.TeamId, "reviewer");

        var leadAgent = await CreateAgentAsync(admin, team.Data.TeamId, "Lead " + unique, "lead");
        var reviewerAgent = includeReviewer
            ? await CreateAgentAsync(admin, team.Data.TeamId, "Reviewer " + unique, "reviewer")
            : null;
        var developerAgent = await CreateAgentAsync(admin, team.Data.TeamId, "Developer " + unique, "developer");

        var memberIds = reviewerAgent is null
            ? new[] { leadAgent.AgentId, developerAgent.AgentId }
            : new[] { leadAgent.AgentId, reviewerAgent.AgentId, developerAgent.AgentId };
        var project = await admin.CreateProjectAsync(
            team.Data.TeamId,
            new CreateProjectCommand
            {
                Name = $"{projectName} {unique}",
                DefaultBranch = "main",
                MemberAgentIds = memberIds
            },
            Options());

        var lead = await CreateMemberAsync(admin, project.Data, leadAgent);
        var reviewer = reviewerAgent is null
            ? null
            : await CreateMemberAsync(admin, project.Data, reviewerAgent);
        var developer = await CreateMemberAsync(admin, project.Data, developerAgent);

        return new World(team.Data, project.Data, lead, reviewer, developer);
    }

    public CommandOptions Options() => new() { IdempotencyKey = Guid.NewGuid().ToString("N") };

    /// <summary>
    /// Seeds historical delegation data through the retained internal application services.
    /// Delegation writes are retired from HTTP/MCP; this helper does not test those transports.
    /// </summary>
    public async Task<CreateTaskResult> CreateRootTaskViaProposalAsync(
        Member proposer,
        Guid projectId,
        Guid? ownerAgentId = null,
        string? title = null,
        string description = "Description",
        IReadOnlyList<string>? acceptance = null)
    {
        var principal = await GetService<IConnectorAuthenticator>().AuthenticateAsync(proposer.Token, CancellationToken.None);
        CommandResult<ProposalView> proposal;
        using (GetService<IPrincipalAccessor>().Push(principal))
            proposal = await GetService<ICommandService>().CreateProposalAsync(projectId, new CreateProposalCommand
            {
                Title = title ?? "Task " + Guid.NewGuid().ToString("N")[..6], Description = description,
                Acceptance = acceptance ?? ["Done"], SuggestedExecutorAgentId = ownerAgentId
            }, Options());

        var confirmed = await GetService<ICommandService>().DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.Data.ProposalId,
                ExpectedVersion = proposal.Data.Version,
                Decision = ProposalDecisions.Confirm
            },
            Options());

        var taskId = confirmed.Data.TaskId
            ?? throw new InvalidOperationException("The confirmed proposal did not create a task.");
        return new CreateTaskResult
        {
            TaskId = taskId,
            RootTaskId = taskId,
            State = "ready",
            Version = 1
        };
    }

    public async Task<CommandResult<T>> SendCommandAsync<T>(
        HttpClient client,
        Guid projectId,
        string operation,
        object payload,
        string? idempotencyKey = null)
    {
        var envelope = new CommandEnvelope
        {
            ContractVersion = ContractInfo.Version,
            Operation = operation,
            Payload = JsonSerializer.SerializeToElement(payload, HarnessJson.Options)
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/projects/{projectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(envelope, HarnessJson.Options),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N"));

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Command {operation} failed: {(int)response.StatusCode} {text}");
        }

        return JsonSerializer.Deserialize<CommandResult<T>>(text, HarnessJson.Options)
            ?? throw new InvalidOperationException($"Command {operation} response was empty: {text}");
    }

    public async Task<HttpResponseMessage> PostCommandRawAsync(
        HttpClient client,
        Guid projectId,
        string operation,
        JsonElement payload,
        string? idempotencyKey = null,
        string contractVersion = "1.0")
    {
        var envelope = new CommandEnvelope
        {
            ContractVersion = contractVersion,
            Operation = operation,
            Payload = payload
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/projects/{projectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(envelope, HarnessJson.Options),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N"));
        return await client.SendAsync(request);
    }

    public async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text);
    }

    /// <summary>
    /// Test-only: gives a team an ordinary role row with the historical key and permission set.
    /// Product teams start with no roles; tests that exercise legacy permission behavior opt in here.
    /// </summary>
    public async Task EnsureRoleAsync(Guid teamId, string roleKey)
    {
        var permissions = roleKey switch
        {
            "lead" => PermissionNames.All.OrderBy(item => item, StringComparer.Ordinal).ToArray(),
            "developer" => new[] { PermissionNames.TasksCreate, PermissionNames.TasksDelegate, PermissionNames.MessagesSend, PermissionNames.RunsExecute, PermissionNames.ReviewsSubmit },
            "reviewer" => new[] { PermissionNames.MessagesSend, PermissionNames.ReviewsSubmit },
            _ => Array.Empty<string>()
        };
        var displayName = roleKey switch
        {
            "lead" => "委托人",
            "developer" => "开发",
            "reviewer" => "裁定官",
            _ => roleKey
        };
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var path = GetService<HarnessHubServerOptions>().ResolveDatabasePath();
        await using var connection = new SqliteConnection($"Data Source={path};Default Timeout=5");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA busy_timeout = 5000; " +
            "INSERT OR IGNORE INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at) " +
            "VALUES ($team, $key, $name, '', $permissions, 1, $now, $now);";
        command.Parameters.AddWithValue("$team", teamId.ToString());
        command.Parameters.AddWithValue("$key", roleKey);
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$permissions", JsonSerializer.Serialize(permissions));
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<AgentAdminView> CreateAgentAsync(
        IAdminService admin,
        Guid teamId,
        string name,
        string role)
    {
        var agent = await admin.CreateAgentAsync(
            teamId,
            new CreateAgentCommand
            {
                Name = name,
                Role = role,
                Responsibilities = "Test responsibilities"
            },
            Options());
        return agent.Data;
    }

    public async Task<Member> ConnectAsync(AgentAdminView agent, params Guid[] projectIds)
    {
        if (projectIds.Length == 0)
        {
            throw new ArgumentException("At least one project is required.", nameof(projectIds));
        }

        var admin = GetService<IAdminService>();
        var connector = await admin.CreateConnectorAsync(
            agent.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                Capabilities = new[] { "http" },
                ProjectAllowlist = projectIds,
                HarnessName = "test-harness",
                HarnessVersion = "1.0"
            },
            Options());

        var token = await admin.IssueAccessTokenAsync(
            connector.Data.ConnectorId,
            new IssueAccessTokenCommand(),
            Options());

        return new Member(
            agent,
            connector.Data,
            token.Data.AccessTokenId,
            token.Data.Token ?? throw new InvalidOperationException("The issued token was not returned."),
            CreateClient(token.Data.Token));
    }

    private Task<Member> CreateMemberAsync(
        IAdminService admin,
        ProjectView project,
        AgentAdminView agent)
    {
        return ConnectAsync(agent, project.ProjectId);
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

    public IReadOnlyCollection<string> Lines => lines;

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, lines);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {exception}");
        }
    }
}

public sealed class CapturingDiagnosticSink : IRequestDiagnosticSink
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<object> records = new();

    public IReadOnlyCollection<object> Records => records;

    public IReadOnlyCollection<RequestDiagnosticRecord> Requests =>
        records.OfType<RequestDiagnosticRecord>().Where(record => !record.Stream).ToArray();

    public IReadOnlyCollection<RequestDiagnosticRecord> Streams =>
        records.OfType<RequestDiagnosticRecord>().Where(record => record.Stream).ToArray();

    public IReadOnlyCollection<StorageBusyDiagnosticRecord> Busy =>
        records.OfType<StorageBusyDiagnosticRecord>().ToArray();

    public void WriteRequest(RequestDiagnosticRecord record) => records.Enqueue(record);

    public void WriteStream(RequestDiagnosticRecord record) => records.Enqueue(record);

    public void WriteStorageBusy(StorageBusyDiagnosticRecord record) => records.Enqueue(record);

    public void Clear()
    {
        while (records.TryDequeue(out _))
        {
        }
    }
}

public sealed class TestClock : IClock
{
    private readonly SystemClock system = new();

    public TimeSpan Offset { get; set; }

    public DateTimeOffset? FrozenUtcNow { get; set; }

    public DateTimeOffset UtcNow => FrozenUtcNow ?? (system.UtcNow + Offset);
}

public sealed record World(TeamView Team, ProjectView Project, Member Lead, Member? Reviewer, Member Developer);

public sealed record Member(AgentAdminView Agent, ConnectorView Connector, Guid AccessTokenId, string Token, HttpClient Client);
