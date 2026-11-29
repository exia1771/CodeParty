using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<DecisionProviderCatalogView> GetDecisionProviderCatalogAsync(CancellationToken cancellationToken = default)
        => decisions.GetProviderCatalogAsync(cancellationToken);

    public Task<CommandResult<DecisionProviderCatalogView>> SaveDecisionProviderAsync(SaveDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.SaveProviderAsync(command, options, cancellationToken);

    public Task<CommandResult<DecisionProviderCatalogView>> SetActiveDecisionProviderAsync(SetActiveDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.SetActiveProviderAsync(command, options, cancellationToken);

    public Task<CommandResult<DecisionProviderCatalogView>> DeleteDecisionProviderAsync(DeleteDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.DeleteProviderAsync(command, options, cancellationToken);

    public Task<DecisionProviderTestResult> TestDecisionProviderAsync(TestDecisionProviderRequest request,
        CancellationToken cancellationToken = default)
        => decisions.TestProviderAsync(request, cancellationToken);

    public Task<DecisionPresetCatalogView> GetDecisionPresetsAsync(Guid teamId, CancellationToken cancellationToken = default)
        => decisions.GetPresetsAsync(teamId, cancellationToken);

    public Task<DecisionPresetView> GetDecisionPresetAsync(Guid teamId, Guid presetId, CancellationToken cancellationToken = default)
        => decisions.GetPresetAsync(teamId, presetId, cancellationToken);

    public Task<CommandResult<DecisionPresetView>> SaveDecisionPresetAsync(Guid teamId, SaveDecisionPresetCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.SavePresetAsync(teamId, command, options, cancellationToken);

    public Task<CommandResult<DecisionPresetCatalogView>> DeleteDecisionPresetAsync(Guid teamId, Guid presetId,
        DeleteDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.DeletePresetAsync(teamId, presetId, command, options, cancellationToken);

    public Task<DecisionProjectRulesView> GetDecisionProjectRulesAsync(Guid projectId, Guid branchId,
        CancellationToken cancellationToken = default)
        => decisions.GetProjectRulesAsync(projectId, branchId, cancellationToken);

    public Task<CommandResult<DecisionProjectRulesView>> SaveDecisionProjectRulesAsync(Guid projectId,
        SaveDecisionProjectRulesCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.SaveProjectRulesAsync(projectId, command, options, cancellationToken);

    public Task<CommandResult<DecisionPresetImportResult>> ImportDecisionPresetAsync(Guid projectId,
        ImportDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.ImportPresetAsync(projectId, command, options, cancellationToken);

    public Task<DecisionServerProxyView> GetDecisionServerProxyAsync(CancellationToken cancellationToken = default)
        => decisions.GetServerProxyAsync(cancellationToken);

    public Task<CommandResult<DecisionServerProxyView>> SetDecisionServerProxyAsync(SetDecisionServerProxyCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => decisions.SetServerProxyAsync(command, options, cancellationToken);
}
