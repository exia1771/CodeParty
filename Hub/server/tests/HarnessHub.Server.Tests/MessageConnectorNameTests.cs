using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class MessageConnectorNameTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Authenticated_connector_name_is_snapshotted_across_profile_rename_replay_and_revoke()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var admin = fixture.GetService<IAdminService>();
        var queries = fixture.GetService<IQueryService>();
        var projectId = world.Project.ProjectId;
        var alternate = (await admin.CreateConnectorAsync(world.Developer.Agent.AgentId, new CreateConnectorCommand
        {
            EntryType = "http",
            ProjectAllowlist = [projectId],
            HarnessName = "alternate harness"
        }, fixture.Options())).Data;
        var installationId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await RenameAsync(alternate.ConnectorId, installationId, instanceId, "Office receiver");
        var credential = await admin.IssueAccessTokenAsync(alternate.ConnectorId, new IssueAccessTokenCommand(), fixture.Options());
        using var client = fixture.CreateClient(credential.Data.Token!);

        var original = new SendMessageCommand { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "Synthetic original" };
        var first = await fixture.SendCommandAsync<SendMessageResult>(client, projectId, CommandOperations.MessagesSend, original);
        Assert.Equal("Office receiver", (await queries.GetMessageAsync(projectId, first.Data.MessageId)).AuthorConnectorName);

        await RenameAsync(alternate.ConnectorId, installationId, instanceId, "Office renamed");
        var replay = await fixture.SendCommandAsync<SendMessageResult>(client, projectId, CommandOperations.MessagesSend, original);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        var reply = await fixture.SendCommandAsync<SendMessageResult>(client, projectId, CommandOperations.MessagesSend, original with
        {
            Body = "Synthetic reply",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ParentMessageId = first.Data.MessageId
        });
        var other = await fixture.SendCommandAsync<SendMessageResult>(world.Developer.Client, projectId, CommandOperations.MessagesSend,
            original with { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "Synthetic other connector" });

        await admin.RevokeConnectorAsync(alternate.ConnectorId, fixture.Options());
        Assert.Equal("Office receiver", (await queries.GetMessageAsync(projectId, first.Data.MessageId)).AuthorConnectorName);
        Assert.Equal("Office renamed", (await queries.GetMessageAsync(projectId, reply.Data.MessageId)).AuthorConnectorName);
        Assert.Equal(world.Developer.Connector.HarnessName, (await queries.GetMessageAsync(projectId, other.Data.MessageId)).AuthorConnectorName);
    }

    private async Task RenameAsync(Guid connectorId, Guid installationId, Guid instanceId, string name)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var endpoint = session.Query<ReceiverEndpoint>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (endpoint is null)
        {
            endpoint = ReceiverEndpoint.Create(connectorId);
            session.Add(endpoint);
        }
        endpoint.Register(installationId, instanceId, name, "/synthetic/workspace", "posix", null, []);
        await session.SaveChangesAsync(CancellationToken.None);
        await session.CommitAsync(CancellationToken.None);
    }
}
