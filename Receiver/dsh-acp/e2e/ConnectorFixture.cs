#:sdk Microsoft.NET.Sdk.Web
#:project ../../../Hub/server/HarnessHub.Transports/HarnessHub.Transports.csproj
#:property PublishAot=false

// Integration fixture for the DSH self-integration connector. It boots an isolated
// Hub on a random loopback port, creates one invited member whose participation
// connector is the DSH connector, starts the real connector under WSL, and checks a
// real model reply. It never writes an agent message itself and never touches the
// user's database or DSH profile. The discovery scenario instead starts the connector
// with only a receiver credential and adds it as a friend from the discovered list.
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;
using HarnessHub.Transports;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
for (var index = 0; index < args.Length; index += 2)
{
    if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length)
        throw new ArgumentException("Expected named arguments.");
    arguments.Add(args[index][2..], args[index + 1]);
}
if (!arguments.TryGetValue("output", out var reportPath) || !Path.IsPathFullyQualified(reportPath))
    throw new ArgumentException("An absolute --output report path is required.");
var wslUser = arguments.GetValueOrDefault("wsl-user")
    ?? throw new ArgumentException("--wsl-user is required.");
var dshPath = arguments.GetValueOrDefault("dsh")
    ?? throw new ArgumentException("--dsh must be the absolute Linux path to the DSH executable.");
var nodePath = arguments.GetValueOrDefault("node")
    ?? throw new ArgumentException("--node must be the absolute Linux path to Node.js.");
var connectorDirectoryWin = arguments.GetValueOrDefault("connector-dir-win")
    ?? throw new ArgumentException("--connector-dir-win must be the Windows path of Receiver/dsh-acp.");
var dshHome = arguments.GetValueOrDefault("dsh-home", $"/tmp/harnesshub-dsh-{Guid.NewGuid():N}");
var timeoutSeconds = int.Parse(arguments.GetValueOrDefault("timeout", "240"));
var scenario = arguments.GetValueOrDefault("scenario", "full");
var permissionDecision = arguments.GetValueOrDefault("permission", "approve");
var apiKey = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
if (string.IsNullOrEmpty(apiKey))
    throw new ArgumentException("DEEPSEEK_API_KEY must be exported for this fixture.");

var report = new ConnectorReport { StartedUtc = DateTimeOffset.UtcNow };
var directory = Path.Combine(Path.GetTempPath(), "harnesshub-dsh-connector-" + Guid.NewGuid().ToString("N"));
var stage = "prepare";
WebApplication? app = null;
Process? connector = null;
var stdout = new StringBuilder();
var stderr = new StringBuilder();
var marker = "CONNECTOR_" + Guid.NewGuid().ToString("N")[..8];
string? configWsl = null;
string? envWsl = null;
string? connectorDirectory = null;
string? envPath = null;
try
{
    Directory.CreateDirectory(directory);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);

    stage = "hub-bootstrap";
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, Args = [] });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
    builder.Services.AddHarnessHubServer(options =>
    {
        options.AppDataDirectory = directory;
        options.AdminPrincipalId = "dsh-connector-fixture-admin";
        options.EventPollMilliseconds = 100;
        options.TelemetryRateLimitEnabled = false;
    });
    app = builder.Build();
    app.MapHarnessHubEndpoints();
    await app.Services.GetRequiredService<IStorageInitializer>().InitializeAsync(CancellationToken.None);
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    var admin = app.Services.GetRequiredService<IAdminService>();
    var commands = app.Services.GetRequiredService<ICommandService>();
    var queries = app.Services.GetRequiredService<IQueryService>();

    stage = "fixture-data";
    var team = (await admin.CreateTeamAsync(new CreateTeamCommand { Name = "DSH connector fixture" }, Options())).Data;

    if (scenario == "discovery")
    {
        // receiver-discovery §3: only the team's receiver credential, no friend and no access token yet.
        stage = "discovery-credential";
        var credential = (await admin.IssueReceiverCredentialAsync(team.TeamId,
            new IssueReceiverCredentialCommand { Label = "DSH connector fixture" }, Options())).Data.Token
            ?? throw new InvalidOperationException("Receiver credential was not returned.");
        await PrepareConnectorAsync(address, null, $"HARNESSHUB_RECEIVER_CREDENTIAL={credential}\nDEEPSEEK_API_KEY={apiKey}\n");
        var discoveryDeadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        stage = "discovery-announce";
        await StartConnectorAsync("discovery-pending");
        report.ConnectorStarted = true;
        var discovered = await WaitForDiscoveredAsync(admin, team.TeamId, discoveryDeadline);
        report.DiscoveryPending = discovered.Status == DiscoveryStatuses.Pending;
        report.DiscoveredHarness = $"{discovered.HarnessName} {discovered.HarnessVersion}";
        report.DiscoveredReceiver = $"{discovered.ReceiverName} {discovered.ReceiverVersion}";
        report.DiscoveredHost = discovered.Host;

        stage = "discovery-accept";
        var accepted = (await admin.AcceptDiscoveredReceiverAsync(discovered.DiscoveryId, new AcceptDiscoveredReceiverCommand
        {
            Name = "DeepSeek discovered fixture",
            Role = "developer",
        }, Options())).Data;
        await WaitForLogAsync("\"event\":\"connector-started\"", discoveryDeadline);
        report.DiscoveryAccepted = stderr.ToString().Contains("\"event\":\"discovery-accepted\"");

        stage = "discovery-direct";
        var directProject = (await admin.OpenDirectConversationAsync(accepted.Agent.AgentId, new OpenDirectConversationCommand
        {
            ConnectorId = accepted.Connector.ConnectorId,
        }, Options())).Data;
        var directMarker = "DISCOVERED_" + Guid.NewGuid().ToString("N")[..8];
        await commands.SendMessageAsync(directProject.ProjectId, new SendMessageCommand
        {
            Body = $"Reply with exactly {directMarker} and nothing else. Do not use tools.",
            ClientMessageId = "fixture-user-discovered",
        }, Options());
        _ = await WaitForAgentMessageAsync(queries, accepted.Agent.AgentId, directProject.ProjectId, directMarker, discoveryDeadline);
        report.DirectReplyMatched = true;

        stage = "discovery-archive";
        var current = (await admin.GetTeamAgentsAsync(team.TeamId)).Agents.Single(item => item.AgentId == accepted.Agent.AgentId);
        await admin.UpdateAgentAsync(current.AgentId, new UpdateAgentCommand { ExpectedVersion = current.Version, Archived = true }, Options());
        await WaitForLogAsync("\"event\":\"discovery-restarted\"", discoveryDeadline);
        var again = await WaitForDiscoveredAsync(admin, team.TeamId, discoveryDeadline);
        report.ReturnedToPending = again.Status == DiscoveryStatuses.Pending && again.InstallationId == discovered.InstallationId;
        report.AuthRequiredLogged = stderr.ToString().Contains("\"event\":\"auth-required\"");

        stage = "connector-stop";
        await StopConnectorAsync();
        report.ConnectorExitCode = connector!.ExitCode;
        report.ProtocolNoiseLines = CountOccurrences(stderr.ToString(), "\"event\":\"protocol-noise\"");
        var logged = stderr.ToString() + stdout.ToString();
        report.SecretLeaked = logged.Contains(apiKey, StringComparison.Ordinal) || logged.Contains(credential, StringComparison.Ordinal);
        report.Passed = report.ConnectorStarted && report.DiscoveryPending && report.DiscoveryAccepted && report.DirectReplyMatched
            && report.ReturnedToPending && report.AuthRequiredLogged && report.SecretLeaked == false
            && report.ProtocolNoiseLines == 0 && report.ConnectorExitCode == 0;
        // The finally block below writes the report and cleans up.
        return;
    }
    var agent = (await admin.CreateAgentAsync(team.TeamId, new CreateAgentCommand
    {
        Name = "DeepSeek connector fixture",
        Role = "developer",
        Responsibilities = "Isolated connector round trip",
        Permissions = [PermissionNames.MessagesSend, PermissionNames.TasksCreate, PermissionNames.RunsExecute],
    }, Options())).Data;
    var connectorRecord = (await admin.CreateConnectorAsync(agent.AgentId, new CreateConnectorCommand
    {
        EntryType = "acp",
        Capabilities = ["http", "mcp"],
        ProjectAllowlist = [],
        HarnessName = "DeepSeek Harness",
        HarnessVersion = "0.2.1-rc.2",
    }, Options())).Data;
    var project = (await admin.CreateProjectWithInvitesAsync(team.TeamId, new CreateProjectWithInvitesCommand
    {
        Name = "DSH connector group",
        Members = [new InviteMemberSelection { AgentId = agent.AgentId, ConnectorId = connectorRecord.ConnectorId }],
    }, Options())).Data;
    var membership = (await queries.GetMembersAsync(project.ProjectId)).Members.Single(member => member.AgentId == agent.AgentId);
    var token = (await admin.IssueAccessTokenAsync(connectorRecord.ConnectorId,
        new IssueAccessTokenCommand { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) }, Options())).Data.Token
        ?? throw new InvalidOperationException("Token was not returned.");
    await PrepareConnectorAsync(address, "HARNESSHUB_TOKEN", $"HARNESSHUB_TOKEN={token}\nDEEPSEEK_API_KEY={apiKey}\n");

    stage = "connector-start";
    var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
    await StartConnectorAsync();
    report.ConnectorStarted = true;

    stage = "directed-message";
    await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
    {
        Body = $"Reply with exactly {marker} and nothing else. Do not use tools.",
        ClientMessageId = "fixture-user-first",
        Mentions = [agent.AgentId],
    }, Options());

    stage = "wait-reply";
    var started = DateTimeOffset.UtcNow;
    MessageView? reply = null;
    while (reply is null)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("No agent message arrived through the connector.");
        var page = await queries.GetMessagesAsync(project.ProjectId, null, null, CancellationToken.None);
        reply = page.Items.FirstOrDefault(message =>
            message.AuthorAgentId == agent.AgentId && (message.Body?.Contains(marker, StringComparison.Ordinal) ?? false));
        if (reply is null) await Task.Delay(300);
    }
    report.ReplyMatched = true;
    report.ReplyLatencyMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
    // Let the connector's own prompt settle before the fixture starts tearing down.
    await Task.Delay(2000);
    var outcomeDeadline = DateTime.UtcNow.AddSeconds(15);
    while (true)
    {
        var membersAfterChat = await queries.GetMembersAsync(project.ProjectId, CancellationToken.None);
        var receiver = membersAfterChat.Members.Single(member => member.AgentId == agent.AgentId).Receiver;
        report.ReceiverLive = receiver is { Status: "live" } && receiver.Session == "ready";
        report.ReceiverOutcomeReplied = receiver?.LastOutcome?.Outcome == "replied";
        report.ReportedAgentVersion = receiver?.Receiver?.AgentVersion;
        report.NativePermissionSupported = receiver?.Capabilities is { } capabilities
            && capabilities.TryGetValue("native_permission", out var permission) && permission.State == "supported";
        if (report.ReceiverOutcomeReplied || DateTime.UtcNow > outcomeDeadline) break;
        await Task.Delay(300);
    }

    stage = "chat-counts";
    await using (var chatSession = await app.Services.GetRequiredService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
    {
        report.ChatTaskCount = chatSession.QueryNoTracking<TaskItem>().Count();
        report.ChatRunCount = chatSession.QueryNoTracking<Run>().Count();
    }

    if (scenario == "restart")
    {
        stage = "restart-stop";
        await StopConnectorAsync();
        report.RestartExitCode = connector!.ExitCode;
        stage = "restart-start";
        await StartConnectorAsync();
        report.Restarted = true;
        report.SessionResumed = stderr.ToString().Contains("\"resumed\":true");

        stage = "restart-reply";
        var secondMarker = "RESTART_" + Guid.NewGuid().ToString("N")[..8];
        await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
        {
            Body = $"Reply with exactly {secondMarker} and nothing else. Do not use tools.",
            ClientMessageId = "fixture-user-second",
            Mentions = [agent.AgentId],
        }, Options());
        _ = await WaitForAgentMessageAsync(queries, agent.AgentId, project.ProjectId, secondMarker, deadline);
        report.SecondReplyMatched = true;

        stage = "restart-duplicates";
        var all = await queries.GetMessagesAsync(project.ProjectId, null, null, CancellationToken.None);
        report.FirstMarkerOccurrences = all.Items.Count(message =>
            message.AuthorAgentId == agent.AgentId && message.Body?.Contains(marker, StringComparison.Ordinal) == true);
    }

    if (scenario == "revoke")
    {
        stage = "revoke-token";
        await admin.RevokeConnectorAsync(connectorRecord.ConnectorId, Options());
        stage = "revoke-detected";
        var revokeDeadline = DateTime.UtcNow.AddSeconds(60);
        while (!connector!.HasExited)
        {
            if (DateTime.UtcNow > revokeDeadline) throw new TimeoutException("The connector did not stop after its token was revoked.");
            await Task.Delay(300);
        }
        await connector.WaitForExitAsync();
        report.RevokeExitCode = connector.ExitCode;
        report.AuthRequiredLogged = stderr.ToString().Contains("\"event\":\"auth-required\"");
    }

    if (scenario == "kill")
    {
        stage = "kill-during-prompt";
        var killMarker = "KILL_" + Guid.NewGuid().ToString("N")[..8];
        var promptsBefore = CountOccurrences(stderr.ToString(), "\"event\":\"prompt-start\"");
        await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
        {
            Body = $"Reply with exactly {killMarker} and nothing else. Do not use tools.",
            ClientMessageId = "fixture-user-kill",
            Mentions = [agent.AgentId],
        }, Options());
        var killDeadline = DateTime.UtcNow.AddSeconds(120);
        while (CountOccurrences(stderr.ToString(), "\"event\":\"prompt-start\"") <= promptsBefore)
        {
            if (DateTime.UtcNow > killDeadline) throw new TimeoutException("The connector never started the prompt to kill.");
            await Task.Delay(100);
        }
        var killPidText = (await WslCaptureAsync("/bin/cat", dshHome + "/state/connector.pid")).Trim();
        if (int.TryParse(killPidText, out var killPid)) await WslAsync(wslUser, "/bin/kill", "-KILL", killPid.ToString());
        else connector!.Kill(entireProcessTree: true);
        await connector!.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
        report.KillExitCode = connector.ExitCode;
        await Task.Delay(3000);
        var orphanFile = Path.Combine(directory, "orphans.sh");
        await File.WriteAllTextAsync(orphanFile,
            "#!/bin/sh\nfor p in $(pgrep -f 'dsh --profile acp' || true); do\n" +
            "  tr '\\0' '\\n' < /proc/$p/environ 2>/dev/null | grep -q \"DSH_HOME=$1\" && echo $p\ndone | wc -l\n");
        var orphanWsl = await WslPathAsync(orphanFile);
        await WslAsync(wslUser, "/bin/chmod", "700", orphanWsl);
        report.OrphanCount = int.TryParse((await WslCaptureAsync("/bin/sh", orphanWsl, dshHome)).Trim(), out var orphans) ? orphans : -1;

        stage = "kill-restart";
        await StartConnectorAsync();
        report.Restarted = true;
        using (var state = JsonDocument.Parse(await WslCatAsync(dshHome + "/state/state.json")))
        {
            report.InFlightAfterRestart = state.RootElement.GetProperty("events").EnumerateObject()
                .Count(entry => entry.Value.GetProperty("state").GetString() == "in_flight");
        }

        stage = "kill-second-message";
        var afterMarker = "AFTER_" + Guid.NewGuid().ToString("N")[..8];
        await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
        {
            Body = $"Reply with exactly {afterMarker} and nothing else. Do not use tools.",
            ClientMessageId = "fixture-user-after-kill",
            Mentions = [agent.AgentId],
        }, Options());
        _ = await WaitForAgentMessageAsync(queries, agent.AgentId, project.ProjectId, afterMarker, deadline);
        report.SecondReplyMatched = true;
        var killPage = await queries.GetMessagesAsync(project.ProjectId, null, null, CancellationToken.None);
        report.FirstMarkerOccurrences = killPage.Items.Count(message =>
            message.AuthorAgentId == agent.AgentId && message.Body?.Contains(killMarker, StringComparison.Ordinal) == true);
    }

    if (scenario == "remove")
    {
        stage = "remove-member";
        await admin.RemoveProjectMemberAsync(project.ProjectId, agent.AgentId, Options());
        var removeDeadline = DateTime.UtcNow.AddSeconds(60);
        while (!stderr.ToString().Contains("\"event\":\"project-revoked\""))
        {
            if (DateTime.UtcNow > removeDeadline) throw new TimeoutException("The connector kept the revoked membership.");
            await Task.Delay(300);
        }
        report.ProjectRevoked = true;
    }

    if (scenario == "lock")
    {
        stage = "second-instance";
        var second = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        second.ArgumentList.Add("-u");
        second.ArgumentList.Add(wslUser);
        second.ArgumentList.Add("--");
        second.ArgumentList.Add("/bin/bash");
        second.ArgumentList.Add("-lc");
        second.ArgumentList.Add($"set -a; . '{envWsl}'; set +a; exec '{nodePath}' '{connectorDirectory}/src/connector-cli.mjs' --config '{configWsl}'");
        using var secondProcess = Process.Start(second)!;
        await secondProcess.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        report.SecondInstanceExit = secondProcess.ExitCode;
    }

    if (scenario == "full")
    {
    stage = "proposal-create";
    var proposalMarker = "PROPOSAL_" + Guid.NewGuid().ToString("N")[..8];
    var proposalTitle = "Fixture proposal " + proposalMarker;
    await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
    {
        Body = $"Create a proposal with proposals_create: title \"{proposalTitle}\", description \"Connector fixture proposal\", " +
               "acceptance [\"No external action\"], no suggested executor. Then stop and wait for the decision; " +
               "do not create tasks and do not send a chat message now.",
        ClientMessageId = "fixture-user-proposal",
        Mentions = [agent.AgentId],
    }, Options());

    stage = "wait-proposal";
    ProposalView? proposal = null;
    while (proposal is null)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("The model did not create a proposal.");
        var page = await queries.GetProposalsAsync(project.ProjectId, "pending", null, CancellationToken.None);
        proposal = page.Items.FirstOrDefault(item => item.Title == proposalTitle);
        if (proposal is null) await Task.Delay(500);
    }
    report.ProposalCreated = true;

    stage = "proposal-confirm";
    await commands.DecideProposalAsync(project.ProjectId, new DecideProposalCommand
    {
        ProposalId = proposal.ProposalId,
        ExpectedVersion = proposal.Version,
        Decision = "confirm",
    }, Options());

    stage = "decision-continuation";
    var statePath = dshHome + "/state/state.json";
    while (true)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("The connector never completed the proposal.decided event.");
        try
        {
            using var state = JsonDocument.Parse(await WslCatAsync(statePath));
            var completed = state.RootElement.GetProperty("events").EnumerateObject().Any(entry =>
                entry.Value.GetProperty("type").GetString() == "proposal.decided" &&
                entry.Value.GetProperty("state").GetString() == "completed");
            if (completed) break;
        }
        catch (JsonException) { /* the file is being replaced atomically */ }
        await Task.Delay(500);
    }
    report.DecisionContinuation = true;
    var tasksAfterDecision = await queries.GetTasksAsync(project.ProjectId, null, null, CancellationToken.None);
    report.TaskCount = tasksAfterDecision.Items.Count;

    stage = "direct-conversation";
    var directProject = (await admin.OpenDirectConversationAsync(agent.AgentId, new OpenDirectConversationCommand
    {
        ConnectorId = connectorRecord.ConnectorId,
    }, Options())).Data;
    var directMarker = "DIRECT_" + Guid.NewGuid().ToString("N")[..8];
    await commands.SendMessageAsync(directProject.ProjectId, new SendMessageCommand
    {
        Body = $"Reply with exactly {directMarker} and nothing else. Do not use tools.",
        ClientMessageId = "fixture-user-direct",
    }, Options());
    _ = await WaitForAgentMessageAsync(queries, agent.AgentId, directProject.ProjectId, directMarker, deadline);
    report.DirectReplyMatched = true;

    stage = "native-permission";
    await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
    {
        Body = "Use the bash tool with sandbox_permissions set to \"danger-full-access\" to run exactly: id. " +
               "Use the tool; do not answer from memory.",
        ClientMessageId = "fixture-user-permission",
        Mentions = [agent.AgentId],
    }, Options());

    InteractionView? approvalCard = null;
    var permissionDeadline = DateTime.UtcNow.AddSeconds(150);
    var attempt = 0;
    while (approvalCard is null)
    {
        if (DateTime.UtcNow > permissionDeadline) throw new TimeoutException("The connector did not raise a tool approval card.");
        var pending = await queries.GetInteractionsAsync(project.ProjectId, "pending", null, CancellationToken.None);
        approvalCard = pending.Items.FirstOrDefault(item => item.Kind == InteractionKinds.ToolApproval);
        if (approvalCard is not null) break;
        if (attempt == 0 && DateTime.UtcNow > permissionDeadline.AddSeconds(-90))
        {
            attempt = 1;
            await commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
            {
                Body = "Call the bash tool NOW with arguments {\"command\":\"id\",\"sandbox_permissions\":\"danger-full-access\"}. " +
                       "The local user must approve it on a card. Do not answer without calling the tool.",
                ClientMessageId = "fixture-user-permission-retry",
                Mentions = [agent.AgentId],
            }, Options());
        }
        await Task.Delay(300);
    }
    report.PermissionCardCreated = true;

    var promptsDoneBefore = CountOccurrences(stderr.ToString(), "\"event\":\"prompt-done\"");
    await commands.RespondInteractionAsync(project.ProjectId, new RespondInteractionCommand
    {
        InteractionId = approvalCard.InteractionId,
        ExpectedVersion = approvalCard.Version,
        Decision = permissionDecision == "reject" ? InteractionDecisions.Reject : InteractionDecisions.Approve,
    }, Options());
    report.PermissionApproved = permissionDecision != "reject";
    report.PermissionRejected = permissionDecision == "reject";

    while (!stderr.ToString().Contains("\"event\":\"permission-answered\""))
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("The connector never answered the native permission request.");
        await Task.Delay(300);
    }
    report.PermissionAnsweredByConnector = stderr.ToString().Contains("\"decision\":\"" + permissionDecision + "\"");
    var deliveryDeadline = DateTime.UtcNow.AddSeconds(60);
    while (true)
    {
        var answered = await queries.GetInteractionAsync(project.ProjectId, approvalCard.InteractionId, CancellationToken.None);
        if (answered.DeliveryState == "applied") { report.PermissionDeliveryApplied = true; break; }
        if (DateTime.UtcNow > deliveryDeadline) throw new TimeoutException("The Hub never recorded the permission delivery.");
        await Task.Delay(300);
    }
    while (CountOccurrences(stderr.ToString(), "\"event\":\"prompt-done\"") <= promptsDoneBefore)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("The native permission turn never finished.");
        await Task.Delay(300);
    }
    report.PermissionContinuation = true;

    }

    stage = "counts";
    await using (var session = await app.Services.GetRequiredService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
    {
        report.TaskCount = session.QueryNoTracking<TaskItem>().Count();
        report.RunCount = session.QueryNoTracking<Run>().Count();
    }

    stage = "connector-stop";
    await StopConnectorAsync();
    report.ConnectorExitCode = connector!.ExitCode;
    report.ProtocolNoiseLines = CountOccurrences(stderr.ToString(), "\"event\":\"protocol-noise\"");
    report.SecretLeaked = stderr.ToString().Contains(apiKey, StringComparison.Ordinal)
        || stdout.ToString().Contains(apiKey, StringComparison.Ordinal);
    report.Passed = scenario == "lock"
        ? report.ConnectorStarted && report.ReplyMatched && report.SecondInstanceExit == 4 && report.ProtocolNoiseLines == 0
        : scenario == "remove"
        ? report.ConnectorStarted && report.ReplyMatched && report.ProjectRevoked && report.ProtocolNoiseLines == 0 && connector!.ExitCode == 0
        : scenario == "revoke"
        ? report.ConnectorStarted && report.ReplyMatched && report.RevokeExitCode == 3 && report.AuthRequiredLogged
            && report.ProtocolNoiseLines == 0
        : scenario == "kill"
        ? report.ConnectorStarted && report.ReplyMatched && report.KillExitCode != 0 && report.OrphanCount == 0
            && report.ProtocolNoiseLines == 0
            && report.Restarted && report.InFlightAfterRestart == 0 && report.SecondReplyMatched
            && report.FirstMarkerOccurrences <= 1 && connector!.ExitCode == 0
        : scenario == "restart"
        ? report.ConnectorStarted && report.ReplyMatched && report.Restarted && report.SessionResumed && report.SecondReplyMatched
            && report.FirstMarkerOccurrences == 1 && report.ChatTaskCount == 0 && report.ChatRunCount == 0
            && report.ProtocolNoiseLines == 0
            && report.RestartExitCode == 0 && connector.ExitCode == 0
        : report.ConnectorStarted && report.ReplyMatched && report.ReceiverLive && report.ReceiverOutcomeReplied
            && report.SecretLeaked == false
            && report.ReportedAgentVersion == "0.0.1" && report.NativePermissionSupported
            && report.ChatTaskCount == 0 && report.ChatRunCount == 0
            && report.ProtocolNoiseLines == 0
            && connector.ExitCode == 0
            && (scenario != "full" || (report.ProposalCreated && report.DecisionContinuation && report.DirectReplyMatched
                && report.PermissionCardCreated && (report.PermissionApproved || report.PermissionRejected)
            && report.PermissionAnsweredByConnector && report.PermissionDeliveryApplied && report.PermissionContinuation
            && report.ProtocolNoiseLines == 0
                && report.TaskCount == 1));
}
catch (Exception exception)
{
    report.FailureStage = stage;
    report.Error = exception.GetType().Name + ": " + exception.Message;
}
finally
{
    try
    {
        if (connector is { HasExited: false }) await StopConnectorAsync();
    }
    catch { /* best effort */ }
    if (app is not null) await app.StopAsync(TimeSpan.FromSeconds(10));
    report.CompletedUtc = DateTimeOffset.UtcNow;
    report.ProtocolNoiseLines = CountOccurrences(stderr.ToString(), "\"event\":\"protocol-noise\"");
    report.SecretLeaked = stderr.ToString().Contains(apiKey, StringComparison.Ordinal)
        || stdout.ToString().Contains(apiKey, StringComparison.Ordinal);
    report.ConnectorStdoutBytes = stdout.Length;
    await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    try
    {
        if (envPath is not null && File.Exists(envPath)) File.Delete(envPath);
    }
    catch { /* best effort */ }
    try
    {
        // Only ever delete this run's own temporary home, after checking the exact shape.
        var canonicalHome = dshHome;
        if (System.Text.RegularExpressions.Regex.IsMatch(canonicalHome, "^/tmp/harnesshub-dsh-[0-9a-f]{32}$") &&
            !canonicalHome.Contains("..", StringComparison.Ordinal))
            await WslAsync(wslUser, "/bin/rm", "-rf", canonicalHome);
    }
    catch { /* best effort */ }
}

async Task<MessageView> WaitForAgentMessageAsync(IQueryService queryService, Guid agentId, Guid projectId, string marker, DateTime deadline)
{
    while (true)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException($"No agent message containing {marker} arrived.");
        var page = await queryService.GetMessagesAsync(projectId, null, null, CancellationToken.None);
        var hit = page.Items.FirstOrDefault(message =>
            message.AuthorAgentId == agentId && (message.Body?.Contains(marker, StringComparison.OrdinalIgnoreCase) ?? false));
        if (hit is not null) return hit;
        await Task.Delay(500);
    }
}

// Writes the connector config and the 0600 environment file into the run's own directories.
async Task PrepareConnectorAsync(string address, string? tokenEnv, string environment)
{
    stage = "wsl-home";
    connectorDirectory = await WslPathAsync(connectorDirectoryWin);
    await WslAsync(wslUser, "/bin/mkdir", "-p", dshHome);
    var configPath = Path.Combine(directory, "connector.json");
    configWsl = await WslPathAsync(configPath);
    await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
    {
        hub = tokenEnv is null
            ? (object)new { base_url = address, credential_env = "HARNESSHUB_RECEIVER_CREDENTIAL", suggested_name = "DSH fixture" }
            : new { base_url = address, token_env = tokenEnv },
        dsh = new
        {
            executable = dshPath,
            profile = "acp",
            home = dshHome,
            workspace = dshHome + "/workspace",
            api_key_env = "DEEPSEEK_API_KEY",
            api_key_source = "env",
            stdout_guard = "tagged",
            guard_tags = new[] { "[llm-deepseek-account]" },
        },
        state_dir = dshHome + "/state",
        poll = new
        {
            inbox_ms = 500,
            discovery_ms = 1000,
            prompt_timeout_ms = 420000,
            permission_timeout_ms = 120000,
            backoff_ms = new[] { 500, 1000, 2000 },
        },
    }, new JsonSerializerOptions { WriteIndented = true }));

    envPath = Path.Combine(directory, "connector.env");
    await File.WriteAllTextAsync(envPath, environment);
    await WslAsync(wslUser, "/bin/chmod", "600", await WslPathAsync(envPath));
    envWsl = await WslPathAsync(envPath);
}

async Task<DiscoveredReceiverView> WaitForDiscoveredAsync(IAdminService adminService, Guid teamId, DateTime deadline)
{
    while (true)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("The connector never showed up as a pending discovered receiver.");
        var found = (await adminService.GetDiscoveredReceiversAsync(teamId)).Receivers
            .FirstOrDefault(item => item.Status == DiscoveryStatuses.Pending);
        if (found is not null) return found;
        await Task.Delay(300);
    }
}

async Task WaitForLogAsync(string needle, DateTime deadline)
{
    while (!stderr.ToString().Contains(needle, StringComparison.Ordinal))
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException($"The connector never logged {needle}.");
        if (connector!.HasExited) throw new InvalidOperationException($"The connector exited early with code {connector.ExitCode}.");
        await Task.Delay(200);
    }
}

async Task StartConnectorAsync(string readyEvent = "connector-started")
{
    stdout.Clear();
    stderr.Clear();
    var start = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.ArgumentList.Add("-u");
    start.ArgumentList.Add(wslUser);
    start.ArgumentList.Add("--");
    start.ArgumentList.Add("/bin/bash");
    start.ArgumentList.Add("-lc");
    start.ArgumentList.Add($"set -a; . '{envWsl}'; set +a; exec '{nodePath}' '{connectorDirectory}/src/connector-cli.mjs' --config '{configWsl}'");
    connector = Process.Start(start)!;
    var child = connector;
    _ = Task.Run(async () =>
    {
        var buffer = new char[4096];
        int read;
        while ((read = await child.StandardOutput.ReadAsync(buffer)) > 0) lock (stdout) stdout.Append(buffer, 0, read);
    });
    _ = Task.Run(async () =>
    {
        var buffer = new char[4096];
        int read;
        while ((read = await child.StandardError.ReadAsync(buffer)) > 0) lock (stderr) stderr.Append(buffer, 0, read);
    });
    var deadline = DateTime.UtcNow.AddSeconds(90);
    while (!stderr.ToString().Contains($"\"event\":\"{readyEvent}\""))
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException($"The connector did not report {readyEvent}.");
        if (child.HasExited) throw new InvalidOperationException($"The connector exited early with code {child.ExitCode}.");
        await Task.Delay(200);
    }
}

async Task StopConnectorAsync()
{
    if (connector is { HasExited: false })
    {
        var pidText = (await WslCaptureAsync("/bin/cat", dshHome + "/state/connector.pid")).Trim();
        if (int.TryParse(pidText, out var pid))
        {
            try { await WslAsync(wslUser, "/bin/kill", "-TERM", pid.ToString()); }
            catch (InvalidOperationException) { /* already gone */ }
        }
        else connector.Kill(entireProcessTree: true);
    }
    await connector!.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
}

static int CountOccurrences(string text, string needle)
{
    var count = 0;
    var index = 0;
    while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0) { count++; index += needle.Length; }
    return count;
}

async Task<string> WslCaptureAsync(params string[] command)
{
    var start = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("-u");
    start.ArgumentList.Add(wslUser);
    start.ArgumentList.Add("--");
    foreach (var argument in command) start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var text = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    return text;
}

CommandOptions Options() => new() { IdempotencyKey = Guid.NewGuid().ToString("N") };

async Task WslAsync(string user, params string[] command)
{
    var start = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.ArgumentList.Add("-u");
    start.ArgumentList.Add(user);
    start.ArgumentList.Add("--");
    foreach (var argument in command) start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var error = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"wsl {command[0]} failed: {error}");
}

async Task<string> WslCatAsync(string path)
{
    var start = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("-u");
    start.ArgumentList.Add(wslUser);
    start.ArgumentList.Add("--");
    start.ArgumentList.Add("/bin/cat");
    start.ArgumentList.Add(path);
    using var process = Process.Start(start)!;
    var text = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"cannot read {path}");
    return text;
}

async Task<string> WslPathAsync(string path)
{
    var start = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("--");
    start.ArgumentList.Add("/usr/bin/wslpath");
    start.ArgumentList.Add("-a");
    start.ArgumentList.Add("-u");
    // wsl.exe reparses arguments: backslashes would be eaten, forward slashes survive.
    start.ArgumentList.Add(path.Replace('\\', '/'));
    using var process = Process.Start(start)!;
    var text = (await process.StandardOutput.ReadToEndAsync()).Trim();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0 || text.Length == 0) throw new InvalidOperationException($"wslpath failed for {path}");
    return text;
}

sealed class ConnectorReport
{
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset CompletedUtc { get; set; }
    public bool ConnectorStarted { get; set; }
    public bool ReplyMatched { get; set; }
    public bool ReceiverLive { get; set; }
    public bool SecretLeaked { get; set; }
    public bool DiscoveryPending { get; set; }
    public string? DiscoveredHarness { get; set; }
    public string? DiscoveredReceiver { get; set; }
    public string? DiscoveredHost { get; set; }
    public bool DiscoveryAccepted { get; set; }
    public bool ReturnedToPending { get; set; }
    public string? ReportedAgentVersion { get; set; }
    public bool NativePermissionSupported { get; set; }
    public bool ReceiverOutcomeReplied { get; set; }
    public int ChatTaskCount { get; set; }
    public int ChatRunCount { get; set; }
    public bool ProposalCreated { get; set; }
    public bool DecisionContinuation { get; set; }
    public bool DirectReplyMatched { get; set; }
    public bool PermissionCardCreated { get; set; }
    public bool PermissionApproved { get; set; }
    public bool PermissionRejected { get; set; }
    public bool PermissionAnsweredByConnector { get; set; }
    public bool PermissionContinuation { get; set; }
    public bool PermissionDeliveryApplied { get; set; }
    public int SecondInstanceExit { get; set; } = -1;
    public bool Restarted { get; set; }
    public bool SessionResumed { get; set; }
    public bool SecondReplyMatched { get; set; }
    public int FirstMarkerOccurrences { get; set; }
    public int RestartExitCode { get; set; } = -1;
    public int RevokeExitCode { get; set; } = -1;
    public bool AuthRequiredLogged { get; set; }
    public bool ProjectRevoked { get; set; }
    public int KillExitCode { get; set; } = -1;
    public int OrphanCount { get; set; } = -1;
    public int InFlightAfterRestart { get; set; } = -1;
    public long ReplyLatencyMs { get; set; }
    public int TaskCount { get; set; }
    public int RunCount { get; set; }
    public int ConnectorExitCode { get; set; } = -1;
    public int ConnectorStdoutBytes { get; set; }
    public int ProtocolNoiseLines { get; set; }
    public string? FailureStage { get; set; }
    public string? Error { get; set; }
    public bool Passed { get; set; }
}
