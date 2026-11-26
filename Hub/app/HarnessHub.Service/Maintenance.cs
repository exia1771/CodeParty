using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Transports;
using Microsoft.Data.Sqlite;

namespace HarnessHub.Service;

internal static class Maintenance
{
    public static int Backup(string[] args, ServerSettings settings)
    {
        var exitCode = 0;
        try
        {
            var options = new HarnessHubServerOptions { AppDataDirectory = settings.DataDirectory };
            var sourcePath = options.ResolveDatabasePath();
            if (!File.Exists(sourcePath))
            {
                exitCode = 2;
                return exitCode;
            }

            var outputPath = GetArgument(args, "--backup-database")
                ?? Path.Combine(
                    options.ResolveDataDirectory(),
                    $"harnesshub-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = outputPath + ".tmp";
            using (var source = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly;Pooling=False"))
            using (var destination = new SqliteConnection($"Data Source={temporary};Pooling=False"))
            {
                source.Open();
                destination.Open();
                source.BackupDatabase(destination);
            }

            File.Move(temporary, outputPath, overwrite: true);
        }
        catch
        {
            exitCode = 1;
        }

        return exitCode;
    }

    public static async Task<int> BootstrapAsync(string[] args, ServerSettings settings)
    {
        var outputPath = GetArgument(args, "--credentials-out")
            ?? Path.Combine(Path.GetTempPath(), "harnesshub-dev-credentials.json");

        WebApplication? bootstrapHost = null;
        var exitCode = 0;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = AppContext.BaseDirectory
            });

            builder.Services.AddHarnessHubServer(options => options.AppDataDirectory = settings.DataDirectory);
            bootstrapHost = builder.Build();
            await bootstrapHost.Services.InitializeHarnessHubStorageAsync();

            var admin = bootstrapHost.Services.GetRequiredService<IAdminService>();
            var commands = bootstrapHost.Services.GetRequiredService<ICommandService>();
            var queries = bootstrapHost.Services.GetRequiredService<IQueryService>();
            var options = bootstrapHost.Services.GetRequiredService<HarnessHubServerOptions>();
            // v1 keys keep the existing demo team/friends stable across upgrades; the v2
            // group keys avoid an idempotency conflict after member selection was added.
            const string identityPrefix = "dev-bootstrap-v1";
            const string groupPrefix = "dev-bootstrap-v2";

            var team = await admin.CreateTeamAsync(
                new CreateTeamCommand { Name = "Quick Start Team" },
                Options(identityPrefix + "-team"));

            var lead = await admin.CreateAgentAsync(
                team.Data.TeamId,
                new CreateAgentCommand
                {
                    Name = "Quick Start Lead",
                    Role = null,
                    Permissions = PermissionNames.All.OrderBy(item => item, StringComparer.Ordinal).ToArray(),
                    Responsibilities = "Coordinate the quick-start project."
                },
                Options(identityPrefix + "-lead"));

            var reviewer = await admin.CreateAgentAsync(
                team.Data.TeamId,
                new CreateAgentCommand
                {
                    Name = "Quick Start Reviewer",
                    Role = null,
                    Responsibilities = "Review quick-start artifacts."
                },
                Options(identityPrefix + "-reviewer"));

            // Reuse an existing demo group so upgrading an old local database does not create
            // a duplicate "Quick Start Project". A user-only/legacy group is completed with the
            // two demo friends before connectors are issued.
            var existingProject = (await queries.GetProjectsAsync())
                .Projects
                .LastOrDefault(project =>
                    project.TeamId == team.Data.TeamId &&
                    string.Equals(project.Name, "Quick Start Project", StringComparison.Ordinal));
            ProjectView project;
            if (existingProject is null)
            {
                project = (await admin.CreateProjectAsync(
                    team.Data.TeamId,
                    new CreateProjectCommand
                    {
                        Name = "Quick Start Project",
                        DefaultBranch = "main",
                        MemberAgentIds = new[] { lead.Data.AgentId, reviewer.Data.AgentId }
                    },
                    Options(groupPrefix + "-project"))).Data;
            }
            else
            {
                project = existingProject;
                await admin.AddProjectMembersAsync(
                    project.ProjectId,
                    new AddProjectMembersCommand
                    {
                        AgentIds = new[] { lead.Data.AgentId, reviewer.Data.AgentId }
                    },
                    Options(groupPrefix + "-members-" + project.ProjectId));
            }

            var leadConnector = await admin.CreateConnectorAsync(
                lead.Data.AgentId,
                new CreateConnectorCommand
                {
                    EntryType = "quickstart",
                    Capabilities = new[] { "http", "mcp" },
                    ProjectAllowlist = new[] { project.ProjectId }
                },
                Options(groupPrefix + "-lead-connector-" + project.ProjectId));

            var reviewerConnector = await admin.CreateConnectorAsync(
                reviewer.Data.AgentId,
                new CreateConnectorCommand
                {
                    EntryType = "quickstart",
                    Capabilities = new[] { "http", "mcp" },
                    ProjectAllowlist = new[] { project.ProjectId }
                },
                Options(groupPrefix + "-reviewer-connector-" + project.ProjectId));

            var leadToken = await admin.IssueAccessTokenAsync(
                leadConnector.Data.ConnectorId,
                new IssueAccessTokenCommand(),
                Options("dev-token-lead-" + Guid.NewGuid().ToString("N")));

            var reviewerToken = await admin.IssueAccessTokenAsync(
                reviewerConnector.Data.ConnectorId,
                new IssueAccessTokenCommand(),
                Options("dev-token-reviewer-" + Guid.NewGuid().ToString("N")));

            // Demo data takes the production path: the lead Harness proposes, the local user
            // confirms. A root tasks.create by the desktop is refused now.
            var leadTokenValue = RequireToken(leadToken.Data.Token);
            var taskId = await CreateBootstrapTaskViaProposalAsync(
                bootstrapHost.Services,
                commands,
                project.ProjectId,
                lead.Data.AgentId,
                leadTokenValue,
                groupPrefix + "-task-" + project.ProjectId);

            var result = new
            {
                team_id = team.Data.TeamId,
                project_id = project.ProjectId,
                project_name = project.Name,
                task_id = taskId,
                database_path = options.ResolveDatabasePath(),
                members = new[]
                {
                    new
                    {
                        name = lead.Data.Name,
                        role = lead.Data.Role,
                        agent_id = lead.Data.AgentId,
                        connector_id = leadConnector.Data.ConnectorId,
                        token = RequireToken(leadToken.Data.Token)
                    },
                    new
                    {
                        name = reviewer.Data.Name,
                        role = reviewer.Data.Role,
                        agent_id = reviewer.Data.AgentId,
                        connector_id = reviewerConnector.Data.ConnectorId,
                        token = RequireToken(reviewerToken.Data.Token)
                    }
                }
            };

            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await DesktopTokenFile.WriteProtectedAsync(
                outputPath,
                JsonSerializer.Serialize(result, HarnessJson.Options));
        }
        catch (Exception exception)
        {
            exitCode = 1;
            try
            {
                await DesktopTokenFile.WriteProtectedAsync(
                    outputPath,
                    JsonSerializer.Serialize(new { error = exception.GetType().Name }, HarnessJson.Options));
            }
            catch
            {
                // The caller sees the non-zero exit code even if the diagnostic file fails.
            }
        }
        finally
        {
            if (bootstrapHost is not null)
            {
                await bootstrapHost.DisposeAsync();
            }
        }

        return exitCode;
    }

    private static string RequireToken(string? token) =>
        token ?? throw new InvalidOperationException("The bootstrap token was not returned.");

    /// <summary>
    /// Creates the demo task the way a real Harness does: the lead submits a proposal under its
    /// own connector principal, then the local user confirms it. The credentials' task_id comes
    /// from the confirmed proposal, and repeating --bootstrap-demo reuses that task.
    /// </summary>
    private static async Task<Guid> CreateBootstrapTaskViaProposalAsync(
        IServiceProvider services,
        ICommandService commands,
        Guid projectId,
        Guid executorAgentId,
        string leadToken,
        string idempotencyPrefix)
    {
        var accessor = services.GetRequiredService<IPrincipalAccessor>();
        var principal = await services.GetRequiredService<IConnectorAuthenticator>()
            .AuthenticateAsync(leadToken, CancellationToken.None);

        async Task<CommandResult<ProposalView>> ProposeAsync(string key)
        {
            using (accessor.Push(principal))
            {
                return await commands.CreateProposalAsync(
                    projectId,
                    new CreateProposalCommand
                    {
                        Title = "Quick Start Task",
                        Description = "Created by scripts/Start-Dev.ps1 for local exploration.",
                        Acceptance = new[] { "Backend is reachable" },
                        SuggestedExecutorAgentId = executorAgentId
                    },
                    Options(key));
            }
        }

        var proposal = await ProposeAsync(idempotencyPrefix + "-proposal");
        // A command replay returns its original pending response. Read the current proposal
        // before deciding again, so repeat/upgrade bootstrap reuses the existing task and
        // respects a later user revision, decline or withdrawal.
        proposal = proposal with
        {
            Data = await services.GetRequiredService<IQueryService>()
                .GetProposalAsync(projectId, proposal.Data.ProposalId)
        };
        if (proposal.Data.TaskId is { } existingTaskId)
        {
            return existingTaskId;
        }

        if (proposal.Data.State != ProposalStates.Pending)
        {
            // The user declined or withdrew the previous demo proposal; start a fresh one.
            proposal = await ProposeAsync(
                idempotencyPrefix + "-proposal-" + Guid.NewGuid().ToString("N"));
        }

        var confirmed = await commands.DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.Data.ProposalId,
                ExpectedVersion = proposal.Data.Version,
                Decision = ProposalDecisions.Confirm
            },
            Options(idempotencyPrefix + "-proposal-decide-" + proposal.Data.ProposalId.ToString("N")));

        return confirmed.Data.TaskId
            ?? throw new InvalidOperationException("The demo proposal did not create a task.");
    }

    private static CommandOptions Options(string idempotencyKey) => new() { IdempotencyKey = idempotencyKey };

    private static string? GetArgument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

}
