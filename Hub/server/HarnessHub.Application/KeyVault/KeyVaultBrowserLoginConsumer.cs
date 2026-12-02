using HarnessHub.Application.Services;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Application.KeyVault;

public sealed class KeyVaultBrowserLoginConsumer(BrowserPreviewService browserPreviews) : IKeyVaultConsumer
{
    internal sealed class Step2Context
    {
        public required Guid UsageId { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid BranchId { get; init; }
        public required Guid PreviewId { get; init; }
        public required Guid MembershipId { get; init; }
        public required Guid ConnectorId { get; init; }
        public required Guid TokenId { get; init; }
        public required Guid ReceiverInstanceId { get; init; }
        public required long Generation { get; init; }
        public required string SiteOrigin { get; init; }
        public required Guid ExpectedStreamId { get; init; }
        public required int ExpectedControlRevision { get; init; }
        public required long ExpectedPageGeneration { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public string? ActualOrigin { get; set; }
    }

    private readonly AsyncLocal<Step2Context?> activeContext = new();

    public KeyVaultConsumerDescriptor Descriptor { get; } = new()
    {
        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
        DisplayName = "Browser Use Authorized Login",
        SupportedKinds = [KeyVaultCredentialKinds.UsernamePassword],
        SupportedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
        SupportedCategories = [KeyVaultEntryCategories.WebsiteAccount]
    };

    internal IDisposable BeginStep2Scope(Step2Context context)
    {
        var previous = activeContext.Value;
        activeContext.Value = context;
        return new Scope(activeContext, previous);
    }

    public async Task<KeyVaultConsumerOutcome> ExecuteAsync(
        KeyVaultResolvedSecret secret,
        KeyVaultExecutionContext execution,
        CancellationToken cancellationToken)
    {
        var ctx = activeContext.Value;
        if (ctx is null || ctx.UsageId != execution.UsageId || execution.Purpose != KeyVaultWebsitePurposes.BrowserLogin)
        {
            return new KeyVaultConsumerOutcome
            {
                Succeeded = false,
                OutcomeCode = "browser_login_prepare_required",
                SafeSummary = "Authorized browser login requires an active pre-verified browser preview session."
            };
        }

        var result = await browserPreviews.SubmitBrowserLoginAsync(
            execution.UsageId,
            ctx.ProjectId,
            ctx.BranchId,
            ctx.PreviewId,
            ctx.MembershipId,
            ctx.ConnectorId,
            ctx.TokenId,
            ctx.ReceiverInstanceId,
            ctx.Generation,
            ctx.SiteOrigin,
            ctx.ExpectedStreamId,
            ctx.ExpectedControlRevision,
            ctx.ExpectedPageGeneration,
            secret,
            ctx.ExpiresAt,
            cancellationToken);

        string? normalizedActualOrigin = null;
        if (!string.IsNullOrWhiteSpace(result.ActualOrigin))
        {
            try
            {
                (_, normalizedActualOrigin) = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(result.ActualOrigin, "actual_origin");
            }
            catch
            {
                return new KeyVaultConsumerOutcome
                {
                    Succeeded = false,
                    OutcomeCode = "actual_origin_invalid",
                    SafeSummary = "Receiver reported an invalid login target origin."
                };
            }
        }

        ctx.ActualOrigin = normalizedActualOrigin;
        if (normalizedActualOrigin is not null &&
            !string.Equals(normalizedActualOrigin, ctx.SiteOrigin, StringComparison.Ordinal))
        {
            return new KeyVaultConsumerOutcome
            {
                Succeeded = false,
                OutcomeCode = "actual_origin_mismatch",
                SafeSummary = "Reported login target origin did not match the authorized site origin."
            };
        }

        var succeeded = string.Equals(result.Status, KeyVaultUsageStatuses.Succeeded, StringComparison.Ordinal);
        var sanitizedOutcome = KeyVaultSanitizer.SanitizeNote(result.OutcomeCode, secret);
        if (!succeeded)
        {
            var failCode = string.IsNullOrWhiteSpace(sanitizedOutcome)
                ? "login_failed"
                : (sanitizedOutcome.Length > 64 ? sanitizedOutcome[..64] : sanitizedOutcome);
            return new KeyVaultConsumerOutcome
            {
                Succeeded = false,
                OutcomeCode = failCode,
                SafeSummary = $"Authorized website credential fill did not complete ({failCode})."
            };
        }

        if (normalizedActualOrigin is null)
        {
            return new KeyVaultConsumerOutcome
            {
                Succeeded = false,
                OutcomeCode = "actual_origin_missing",
                SafeSummary = "Authorized website credential fill result omitted the verified target origin."
            };
        }

        var outcomeCode = string.IsNullOrWhiteSpace(sanitizedOutcome)
            ? "filled"
            : (sanitizedOutcome.Length > 64 ? sanitizedOutcome[..64] : sanitizedOutcome);
        return new KeyVaultConsumerOutcome
        {
            Succeeded = true,
            OutcomeCode = outcomeCode,
            SafeSummary = $"Filled authorized website credentials into '{ctx.SiteOrigin}'."
        };
    }

    private sealed class Scope(AsyncLocal<Step2Context?> slot, Step2Context? previous) : IDisposable
    {
        public void Dispose() => slot.Value = previous;
    }
}
