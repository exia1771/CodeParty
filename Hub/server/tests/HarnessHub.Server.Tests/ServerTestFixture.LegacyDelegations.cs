using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Server.Tests;

public sealed partial class ServerTestFixture
{
    public static bool IsLegacyDelegationOperation(string operation) =>
        operation is not CommandOperations.ProposalsDecide and not CommandOperations.ExecutionsDecide and not "tasks.finalize" &&
        new[] { "tasks.", "proposals.", "executions.", "handoffs.", "artifacts.", "reviews." }
            .Any(prefix => operation.StartsWith(prefix, StringComparison.Ordinal));

    // Explicit legacy-service entry points for historical data tests. HTTP helpers remain HTTP;
    // these calls are deliberately named differently so they cannot masquerade as transport coverage.
    public async Task<CommandResult<T>> InvokeLegacyCommandAsync<T>(HttpClient identity, Guid projectId,
        string operation, object payload, string? idempotencyKey = null)
    {
        var result = await InvokeLegacyAsync(identity, projectId, operation,
            JsonSerializer.SerializeToElement(payload, HarnessJson.Options), idempotencyKey);
        return JsonSerializer.Deserialize<CommandResult<T>>(JsonSerializer.Serialize(result, HarnessJson.Options), HarnessJson.Options)!;
    }

    public async Task<HttpResponseMessage> InvokeLegacyRawAsync(HttpClient identity, Guid projectId,
        string operation, JsonElement payload, string? idempotencyKey = null)
    {
        try
        {
            var result = await InvokeLegacyAsync(identity, projectId, operation, payload, idempotencyKey);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(result, HarnessJson.Options)) };
        }
        catch (HarnessHubBusinessException error)
        {
            return new HttpResponseMessage((HttpStatusCode)BusinessErrorStatus.GetHttpStatus(error.Code))
            { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code = error.Code, message = error.Message, details = error.Details } }, HarnessJson.Options)) };
        }
    }

    private async Task<object> InvokeLegacyAsync(HttpClient identity, Guid projectId, string operation,
        JsonElement payload, string? idempotencyKey)
    {
        var commandType = operation switch
        {
            CommandOperations.ProposalsCreate => typeof(CreateProposalCommand),
            CommandOperations.ProposalsRevise => typeof(ReviseProposalCommand),
            CommandOperations.ProposalsWithdraw => typeof(WithdrawProposalCommand),
            CommandOperations.ExecutionsRequest => typeof(RequestExecutionCommand),
            CommandOperations.ExecutionsWithdraw => typeof(WithdrawExecutionRequestCommand),
            CommandOperations.TasksCreate => typeof(CreateTaskCommand),
            CommandOperations.TasksClaim => typeof(ClaimTaskCommand),
            CommandOperations.TasksDelegate => typeof(DelegateTaskCommand),
            CommandOperations.TasksWait => typeof(WaitTaskCommand),
            CommandOperations.TasksAnswer => typeof(AnswerTaskCommand),
            CommandOperations.TasksAdoptResult => typeof(AdoptResultCommand),
            CommandOperations.TasksComplete => typeof(CompleteTaskCommand),
            CommandOperations.TasksCancel => typeof(CancelTaskCommand),
            CommandOperations.TasksRetry => typeof(RetryTaskCommand),
            CommandOperations.HandoffsPropose => typeof(ProposeHandoffCommand),
            CommandOperations.HandoffsResolve => typeof(ResolveHandoffCommand),
            CommandOperations.ArtifactsSubmit => typeof(SubmitArtifactCommand),
            CommandOperations.ReviewsRequest => typeof(RequestReviewCommand),
            CommandOperations.ReviewsSubmit => typeof(SubmitReviewCommand),
            CommandOperations.InteractionsCreate => typeof(CreateInteractionCommand),
            _ => throw new InvalidOperationException($"{operation} is not a legacy delegation fixture operation.")
        };
        var token = identity.DefaultRequestHeaders.Authorization?.Parameter
            ?? throw new InvalidOperationException("A connector identity is required for legacy test setup.");
        var principal = await GetService<IConnectorAuthenticator>().AuthenticateAsync(token, CancellationToken.None);
        using var scope = GetService<IPrincipalAccessor>().Push(principal);
        var command = payload.Deserialize(commandType, HarnessJson.Options)!;
        var method = typeof(ICommandService).GetMethods().Single(candidate =>
            candidate.GetParameters() is var parameters && parameters.Length == 4 && parameters[1].ParameterType == commandType);
        Task task;
        try
        {
            task = (Task)method.Invoke(GetService<ICommandService>(),
                [projectId, command, new CommandOptions { IdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString("N") }, CancellationToken.None])!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
}
