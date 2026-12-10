using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Events;
using HarnessHub.Application.KeyVault;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Application.Telemetry;
using HarnessHub.Application.Updates;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using HarnessHub.Infrastructure.Decisions;
using HarnessHub.Infrastructure.KeyVault;
using HarnessHub.Transports.Diagnostics;
using HarnessHub.Transports.Http;
using HarnessHub.Transports.Mcp;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace HarnessHub.Transports;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHarnessHubServer(
        this IServiceCollection services,
        Action<HarnessHubServerOptions>? configure = null)
    {
        var options = new HarnessHubServerOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<RequestDiagnostics>();
        services.AddSingleton<IRequestDiagnosticSink, WorkerConsoleDiagnosticSink>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ITokenHasher, Sha256TokenHasher>();
        services.AddSingleton<IAccessTokenGenerator, AccessTokenGenerator>();
        services.AddSingleton<IStorageInitializer, StorageInitializer>();
        services.AddSingleton<IDataSessionFactory, SqliteDataSessionFactory>();
        services.AddSingleton<IAttachmentStore, FileAttachmentStore>();
        services.AddSingleton<IAttachmentUploadStore, FileAttachmentUploadStore>();
        services.AddSingleton<IApplicationInfoQuery, ApplicationInfoQuery>();
        services.AddSingleton<UpdateCatalog>();
        services.AddSingleton<IPrincipalAccessor>(_ => new PrincipalAccessor(CreateAdministrator(options)));
        services.AddSingleton<HarnessHub.Application.Localization.IRequestLanguageAccessor, HarnessHub.Application.Localization.RequestLanguageAccessor>();
        services.AddSingleton<IConnectorAuthenticator, ConnectorAuthenticator>();
        services.AddSingleton<IReceiverDiscoveryService, ReceiverDiscoveryService>();
        services.AddSingleton<IReceiverModelSettingsService, ReceiverModelSettingsService>();
        services.AddSingleton<ReceiverModelCatalogRefresh>();
        services.AddSingleton<IReceiverExtensionsService, ReceiverExtensionsService>();
        services.AddSingleton<IReceiverSkillRequestService, ReceiverSkillRequestService>();
        services.AddSingleton<IReceiverTurnControlService, ReceiverTurnControlService>();
        services.AddSingleton<IReceiverEventFailureService, ReceiverEventFailureService>();
        services.AddSingleton<IReceiverWorkService, ReceiverWorkService>();
        services.AddSingleton<IReceiverResourceService, ReceiverResourceService>();
        services.AddSingleton<IReceiverMemoryService, ReceiverMemoryService>();
        services.AddSingleton<BrowserPreviewService>();
        services.AddSingleton<IBrowserPreviewService>(provider => provider.GetRequiredService<BrowserPreviewService>());
        services.AddSingleton<IReceiverEndpointService, ReceiverEndpointService>();
        services.AddSingleton<IReceiverWorkspaceService, ReceiverWorkspaceService>();
        services.AddSingleton<IReceiverCostService, ReceiverCostService>();
        services.AddSingleton<IReceiverUsageService, ReceiverUsageService>();
        services.AddSingleton<IReceiverLaunchService, ReceiverLaunchService>();
        services.AddSingleton<IReceiverQuotaService, ReceiverQuotaService>();
        services.AddSingleton<CommandExecutor>();
        services.AddSingleton<IDecisionHttpTransport, DecisionHttpTransport>();
        services.AddSingleton<IDecisionProvider, GoogleDecisionsProvider>();
        services.AddSingleton<IDecisionSecretProtector>(_ => new DeferredDecisionSecretProtector(
            () => new DecisionSecretProtector(options.ResolveDecisionSecretKeyPath())));
        services.AddSingleton<DecisionService>();
        services.AddSingleton<IKeyVaultSecretProtector>(_ => new DeferredKeyVaultSecretProtector(
            () => new KeyVaultSecretProtector(options.ResolveKeyVaultSecretKeyPath())));
        services.AddSingleton<KeyVaultBrowserLoginConsumer>();
        services.AddSingleton<IKeyVaultConsumer>(provider => provider.GetRequiredService<KeyVaultBrowserLoginConsumer>());
        services.AddSingleton<KeyVaultService>();
        services.AddSingleton<IKeyVaultService>(provider => provider.GetRequiredService<KeyVaultService>());
        services.AddSingleton<IEventNotifier, EventNotifier>();
        services.AddSingleton<ReceiverInboxNotifier>();
        services.AddSingleton<IEventStreamService, ProjectEventStreamService>();
        services.AddSingleton<TelemetryRateLimiter>();
        services.AddSingleton<CommandService>();
        services.AddSingleton<ICommandService>(provider => provider.GetRequiredService<CommandService>());
        services.AddSingleton<AttachmentUploadService>();
        services.AddHostedService<AttachmentUploadSweep>();
        services.AddSingleton<IAdminService, AdminService>();
        services.AddSingleton<IQueryService, QueryService>();
        services.AddSingleton<IMetaQuery, MetaQuery>();
        services.AddSingleton<IRuntimeReportValidator, RuntimeReportValidator>();
        // branch-sessions.md §6: restart close, background card expiry and idle close.
        services.AddHostedService<BranchSessionSweepService>();

        services.Configure<KestrelServerOptions>(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = BusinessLimits.CommandBodyBytes;
        });

        if (options.McpEnabled)
        {
            options.McpProtocolVersions = McpProtocolSupport.Versions;

            var surfaceCatalog = new HarnessHubMcpSurfaceCatalog();
            services.AddSingleton(surfaceCatalog);
            services.AddTransient<IStartupFilter, McpAuthenticationStartupFilter>();
            services.AddMcpServer()
                .WithHttpTransport(transport =>
                {
                    transport.SessionMode = HttpServerSessionMode.Stateless;
                    transport.ConfigureSessionOptions = surfaceCatalog.ConfigureSessionOptionsAsync;
                })
                .WithTools<HarnessHubMcpTools>();

            // Runs after the SDK assembles the tool collection: publish the typed questions schema
            // once per host without touching the shared collection at request time.
            services.PostConfigure<McpServerOptions>(HarnessHubMcpTools.EnsureTypedDecisionQuestionsSchema);
            services.PostConfigure<McpServerOptions>(HarnessHubMcpTools.EnsureObjectParameterSchemas);
        }

        return services;
    }

    private static ExecutionPrincipal CreateAdministrator(HarnessHubServerOptions options)
    {
        return new ExecutionPrincipal(
            options.AdminPrincipalId,
            PrincipalKind.UserAdmin,
            TeamId: null,
            AgentId: null,
            ConnectorId: null,
            TokenId: null,
            new HashSet<Guid>(),
            new HashSet<string>(PermissionNames.All, StringComparer.Ordinal));
    }

    // Do not resolve or read a deployment secret path while constructing ordinary admin services.
    // An invalid/missing key location is a Decision configuration failure, not Hub startup failure.
    private sealed class DeferredDecisionSecretProtector(Func<IDecisionSecretProtector> factory) : IDecisionSecretProtector
    {
        private readonly Lazy<IDecisionSecretProtector> implementation = new(factory);

        private IDecisionSecretProtector Resolve()
        {
            try { return implementation.Value; }
            catch (Exception)
            {
                throw new DecisionProviderException(BusinessErrorCodes.DecisionProviderConfigError,
                    "The Decision credential protection configuration is unavailable.");
            }
        }

        public string Protect(Guid providerId, string fieldKey, string plaintext) =>
            Resolve().Protect(providerId, fieldKey, plaintext);

        public string Unprotect(Guid providerId, string fieldKey, string ciphertext) =>
            Resolve().Unprotect(providerId, fieldKey, ciphertext);
    }

    private sealed class DeferredKeyVaultSecretProtector(Func<IKeyVaultSecretProtector> factory) : IKeyVaultSecretProtector
    {
        private readonly Lazy<IKeyVaultSecretProtector> implementation = new(factory);

        private IKeyVaultSecretProtector Resolve()
        {
            try { return implementation.Value; }
            catch (Exception)
            {
                throw new KeyVaultSecretException(BusinessErrorCodes.KeyVaultSecretUnreadable,
                    "The Key Vault protection configuration is unavailable.");
            }
        }

        public string Protect(Guid entryId, int secretVersion, string fieldKey, string plaintext) =>
            Resolve().Protect(entryId, secretVersion, fieldKey, plaintext);

        public string Unprotect(Guid entryId, int secretVersion, string fieldKey, string ciphertext) =>
            Resolve().Unprotect(entryId, secretVersion, fieldKey, ciphertext);
    }
}
