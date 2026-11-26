using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<CommandResult<IssueAccessTokenResult>> IssueReceiverPairingAsync(Guid agentId, CommandOptions options,
        CancellationToken cancellationToken = default) => executor.ExecuteAdminAsync(
            "admin.receivers.pair", null, options, new { agent_id = agentId }, context =>
            {
                context.RequireAdmin();
                var agent = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == agentId)
                    ?? throw Fail.NotFound("Friend");
                if (agent.Archived) throw Fail.Validation("An archived friend cannot pair a receiver.", "agent_id");

                var connector = Connector.Create(Guid.NewGuid(), agent.Id, "receiver", ["http"], [], null, null);
                var plaintext = tokenGenerator.CreateToken();
                var token = AccessToken.Create(Guid.NewGuid(), connector.Id, tokenHasher.Hash(plaintext), null);
                context.Session.Add(connector);
                context.Session.Add(ReceiverEndpoint.Create(connector.Id));
                context.Session.Add(token);
                return Task.FromResult(new IssueAccessTokenResult { AccessTokenId = token.Id, Token = plaintext });
            }, storageTransform: result => result with { Token = null }, cancellationToken: cancellationToken);

    public Task<ReceiverDirectoryView> BrowseReceiverDirectoriesAsync(Guid connectorId, ReceiverDirectoryQuery query,
        CancellationToken cancellationToken = default) => receiverEndpoints.BrowseAsync(connectorId, query, cancellationToken);

    public Task<ReceiverDirectoryVerifyView> VerifyReceiverDirectoryAsync(Guid connectorId, ReceiverDirectoryVerifyQuery query,
        CancellationToken cancellationToken = default) => receiverEndpoints.VerifyAsync(connectorId, query, cancellationToken);
}
