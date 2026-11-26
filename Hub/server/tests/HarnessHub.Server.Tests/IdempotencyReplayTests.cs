using System.Text.Json.Nodes;
using HarnessHub.Application;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class IdempotencyReplayTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public IdempotencyReplayTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Replay_accepts_a_stored_result_written_before_a_required_field_existed()
    {
        var admin = fixture.GetService<IAdminService>();
        var options = fixture.GetService<HarnessHubServerOptions>();
        var team = await admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Replay Team " + Guid.NewGuid().ToString("N")[..6] },
            fixture.Options());
        var command = new CreateAgentCommand
        {
            Name = "Replay Agent",
            Role = "lead",
            Responsibilities = "initial"
        };
        var key = Guid.NewGuid().ToString("N");
        await fixture.EnsureRoleAsync(team.Data.TeamId, "lead");

        var first = await admin.CreateAgentAsync(
            team.Data.TeamId,
            command,
            new CommandOptions { IdempotencyKey = key });

        // A row written before AgentAdminView gained its now-required "responsibilities" member
        // must still replay: the database outlives the result records that produced it.
        RewriteStoredResult(
            options.ResolveDatabasePath(),
            key,
            data =>
            {
                data.Remove("responsibilities");
                data["field_from_a_newer_build"] = true;
            });

        var replay = await admin.CreateAgentAsync(
            team.Data.TeamId,
            command,
            new CommandOptions { IdempotencyKey = key });

        Assert.Equal(first.Data.AgentId, replay.Data.AgentId);
        var agents = await admin.GetTeamAgentsAsync(team.Data.TeamId);
        Assert.Single(agents.Agents);
    }

    private static void RewriteStoredResult(string databasePath, string key, Action<JsonObject> mutate)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();

        using var read = connection.CreateCommand();
        read.CommandText = "select response_json from commands where idempotency_key = $key";
        read.Parameters.AddWithValue("$key", key);
        var json = (string?)read.ExecuteScalar()
            ?? throw new InvalidOperationException("The command row was not stored.");

        var result = JsonNode.Parse(json)!.AsObject();
        mutate(result["data"]!.AsObject());

        using var write = connection.CreateCommand();
        write.CommandText = "update commands set response_json = $json where idempotency_key = $key";
        write.Parameters.AddWithValue("$json", result.ToJsonString());
        write.Parameters.AddWithValue("$key", key);
        Assert.Equal(1, write.ExecuteNonQuery());
    }
}
