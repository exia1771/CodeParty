using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.KeyVault;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Decisions;
using HarnessHub.Infrastructure.KeyVault;
using HarnessHub.Infrastructure.Storage;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class KeyVaultTests : IAsyncLifetime
{
    private const string SyntheticToken = "SYNTHETIC_KV_TOKEN_SECRET_001_ABCDEF";
    private const string SyntheticRotatedToken = "SYNTHETIC_KV_TOKEN_SECRET_002_ZYXWVU";
    private const string SyntheticUsername = "synthetic_kv_user_alice";
    private const string SyntheticPassword = "SYNTHETIC_KV_PASSWORD_999_XYZ";
    private const string SyntheticRotatedPassword = "SYNTHETIC_KV_PASSWORD_888_QRS";

    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(), "harnesshub-key-vault-tests", Guid.NewGuid().ToString("N"));
    private string DecisionKeyPath => Path.Combine(tempRoot, "decision-keys", "test.key");
    private string KeyVaultKeyPath => Path.Combine(tempRoot, "key-vault-keys", "test.key");

    private ServerTestFixture fixture = null!;
    private IAdminService Admin => fixture.GetService<IAdminService>();

    public Task InitializeAsync()
    {
        fixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.DecisionSecretKeyFile = DecisionKeyPath;
                options.KeyVaultSecretKeyFile = KeyVaultKeyPath;
            }
        };
        return fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await fixture.DisposeAsync();
        if (Directory.Exists(tempRoot))
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Protector_isolates_key_vault_from_decision_keys_and_binds_aad_to_version_and_field()
    {
        var dataDir = Path.Combine(tempRoot, "tenant-a");
        var options = new HarnessHubServerOptions { AppDataDirectory = dataDir };
        var decisionPath = options.ResolveDecisionSecretKeyPath();
        var vaultPath = options.ResolveKeyVaultSecretKeyPath();
        Assert.NotEqual(decisionPath, vaultPath);
        Assert.Contains("harnesshub-decision-keys", decisionPath, StringComparison.Ordinal);
        Assert.Contains("harnesshub-key-vault-keys", vaultPath, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            new HarnessHubServerOptions
            {
                AppDataDirectory = dataDir,
                KeyVaultSecretKeyFile = Path.Combine(dataDir, "inside.key")
            }.ResolveKeyVaultSecretKeyPath());
        Assert.Throws<InvalidOperationException>(() =>
            new HarnessHubServerOptions
            {
                AppDataDirectory = dataDir,
                KeyVaultSecretKeyFile = decisionPath
            }.ResolveKeyVaultSecretKeyPath());
        Assert.Throws<InvalidOperationException>(() =>
            new HarnessHubServerOptions
            {
                AppDataDirectory = dataDir,
                DecisionSecretKeyFile = Path.Combine(tempRoot, "shared.key"),
                KeyVaultSecretKeyFile = Path.Combine(tempRoot, "shared.key")
            }.ResolveKeyVaultSecretKeyPath());

        var entryId = Guid.NewGuid();
        var decisionProtector = new DecisionSecretProtector(DecisionKeyPath);
        var vaultProtector = new KeyVaultSecretProtector(KeyVaultKeyPath);

        _ = decisionProtector.Protect(entryId, "token", SyntheticToken);
        var ciphertext = vaultProtector.Protect(entryId, secretVersion: 1, "token", SyntheticToken);

        Assert.StartsWith("v1.", ciphertext, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticToken, ciphertext, StringComparison.Ordinal);
        Assert.Equal(SyntheticToken, vaultProtector.Unprotect(entryId, 1, "token", ciphertext));

        // Wrong entry, wrong secret_version (anti-rollback), wrong field, and Decision key must all reject.
        Assert.Throws<KeyVaultSecretException>(() => vaultProtector.Unprotect(Guid.NewGuid(), 1, "token", ciphertext));
        Assert.Throws<KeyVaultSecretException>(() => vaultProtector.Unprotect(entryId, 2, "token", ciphertext));
        Assert.Throws<KeyVaultSecretException>(() => vaultProtector.Unprotect(entryId, 1, "api_key", ciphertext));
        Assert.Throws<DecisionProviderException>(() => decisionProtector.Unprotect(entryId, "token", ciphertext));
        Assert.Throws<KeyVaultSecretException>(() => new KeyVaultSecretProtector(DecisionKeyPath).Unprotect(entryId, 1, "token", ciphertext));
    }

    [Fact]
    public async Task Migration_upgrade_from_unified_extensions_has_no_pending_model_changes_and_preserves_data()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        Assert.False(context.Database.HasPendingModelChanges());

        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128070000_AddUnifiedExtensions");
        await migrator.MigrateAsync();

        var queries = fixture.GetService<IQueryService>();
        var branches = await queries.GetConversationBranchesAsync(world.Project.ProjectId);
        Assert.Equal(world.Project.ActiveBranchId, branches.ActiveBranchId);
        Assert.Empty((await Admin.GetKeyVaultCatalogAsync()).Entries);
    }

    [Fact]
    public async Task Opt_in_header_gates_meta_entries_and_no_fake_consumers_exist_by_default()
    {
        using var legacyDesktop = fixture.App.GetTestClient();
        legacyDesktop.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        legacyDesktop.DefaultRequestHeaders.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);

        var legacyDesktopMetaJson = await legacyDesktop.GetStringAsync(DesktopProtocol.Path + "/connection");
        using (var doc = JsonDocument.Parse(legacyDesktopMetaJson))
        {
            Assert.False(doc.RootElement.GetProperty("meta").GetProperty("entries").TryGetProperty("key_vault", out _));
        }

        using var optedDesktop = fixture.App.GetTestClient();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, optedDesktop);
        var probe = await remote.ProbeAsync();
        Assert.True(probe.Meta.Entries.KeyVault);

        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var legacyConnector = fixture.CreateClient(world.Developer.Token);
        var legacyConnectorJson = await legacyConnector.GetStringAsync("/api/v1/meta");
        using (var doc = JsonDocument.Parse(legacyConnectorJson))
        {
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("key_vault", out _));
        }

        using var optedConnector = fixture.CreateClient(world.Developer.Token);
        optedConnector.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        var optedConnectorJson = await optedConnector.GetStringAsync("/api/v1/meta");
        using (var doc = JsonDocument.Parse(optedConnectorJson))
        {
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("key_vault").GetBoolean());
        }

        var admin = remote.Create<IAdminService>();
        var catalog = await admin.GetKeyVaultCatalogAsync();
        Assert.Empty(catalog.Consumers);

        var created = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "No consumer token",
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
        }, fixture.Options())).Data;
        Assert.False(created.Consumable);
        Assert.Equal(KeyVaultConsumptionStatuses.NoRegisteredConsumer, created.ConsumptionStatus);
        Assert.Empty(created.SupportedConsumers);
    }

    [Fact]
    public async Task Admin_lifecycle_protects_all_three_types_rotates_recovers_unreadable_and_wipes_deleted_ciphertexts()
    {
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var admin = remote.Create<IAdminService>();

        var upCreated = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Build Service Account",
            AccountLabel = "alice-bot-display",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Description = "Synthetic account for service login",
            AllowedPurposes = ["Portal_Login"],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;

        Assert.Equal(KeyVaultEntryStatuses.Active, upCreated.Status);
        Assert.True(upCreated.HasSecret);
        Assert.True(upCreated.HasUsername);
        Assert.True(upCreated.HasPassword);
        Assert.Equal("••••••••", upCreated.SecretHint);
        Assert.Equal(["portal_login"], upCreated.AllowedPurposes);

        // Neither serialized RPC DTOs nor DB metadata tables nor logs/diagnostics contain real username or password!
        var serializedView = JsonSerializer.Serialize(upCreated, HarnessJson.Options);
        Assert.DoesNotContain(SyntheticUsername, serializedView, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, serializedView, StringComparison.Ordinal);

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var fields = read.QueryNoTracking<KeyVaultSecretField>().Where(f => f.EntryId == upCreated.EntryId).ToList();
            Assert.Equal(2, fields.Count);
            Assert.All(fields, f => Assert.StartsWith("v1.", f.Ciphertext, StringComparison.Ordinal));
            Assert.All(fields, f => Assert.DoesNotContain(SyntheticUsername, f.Ciphertext, StringComparison.Ordinal));
            Assert.All(fields, f => Assert.DoesNotContain(SyntheticPassword, f.Ciphertext, StringComparison.Ordinal));
        }

        // Rotating password while keeping username re-wraps username ciphertext under secret_version=2 cleanly.
        var rotated = (await admin.RotateKeyVaultEntryAsync(upCreated.EntryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = upCreated.Version,
            ExpectedSecretVersion = upCreated.SecretVersion,
            Note = "Quarterly rotation Authorization: Bearer SECRET_SHOULD_SCRUB_ABC",
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Keep },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedPassword }
            }
        }, fixture.Options())).Data;
        Assert.Equal(2, rotated.SecretVersion);
        Assert.NotNull(rotated.RotatedAt);
        var protector = new KeyVaultSecretProtector(KeyVaultKeyPath);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var fields = read.QueryNoTracking<KeyVaultSecretField>().Where(f => f.EntryId == upCreated.EntryId)
                .ToDictionary(f => f.FieldKey, StringComparer.Ordinal);
            Assert.Equal(2, fields["username"].SecretVersion);
            Assert.Equal(2, fields["password"].SecretVersion);
            Assert.Equal(SyntheticUsername, protector.Unprotect(upCreated.EntryId, 2, "username", fields["username"].Ciphertext));
            Assert.Equal(SyntheticRotatedPassword, protector.Unprotect(upCreated.EntryId, 2, "password", fields["password"].Ciphertext));
        }

        // Delete entry -> wipes KeyVaultSecretField rows while keeping immutable audit log snapshots.
        var deleted = (await admin.DeleteKeyVaultEntryAsync(upCreated.EntryId, new DeleteKeyVaultEntryCommand
        {
            ExpectedVersion = rotated.Version
        }, fixture.Options())).Data;
        Assert.True(deleted.Ok);
        Assert.Empty((await admin.GetKeyVaultCatalogAsync()).Entries);

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.Empty(read.QueryNoTracking<KeyVaultSecretField>().Where(f => f.EntryId == upCreated.EntryId).ToList());
        }

        var audit = await admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = upCreated.EntryId });
        Assert.Contains(audit.Items, a => a.Action == KeyVaultAuditActions.EntryDeleted);
        var rotateAudit = Assert.Single(audit.Items, a => a.Action == KeyVaultAuditActions.EntryRotated);
        Assert.DoesNotContain("SECRET_SHOULD_SCRUB_ABC", rotateAudit.SanitizedNote ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", rotateAudit.SanitizedNote ?? string.Empty, StringComparison.Ordinal);

        // Corrupt key file scenario: catalog listing still succeeds without decrypting, while consumption fails with Unreadable and rotation recovers.
        var consumer = new TestKeyVaultConsumer();
        var corruptFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.KeyVaultSecretKeyFile = Path.Combine(tempRoot, "corrupt-keys", "vault.key");
                services.AddSingleton<IKeyVaultConsumer>(consumer);
            }
        };
        await corruptFixture.InitializeAsync();
        try
        {
            var cAdmin = corruptFixture.GetService<IAdminService>();
            var cKv = corruptFixture.GetService<KeyVaultService>();
            var cWorld = await corruptFixture.CreateWorldAsync(includeReviewer: false);
            var cEntry = (await cAdmin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Recoverable Token",
                Kind = KeyVaultCredentialKinds.Token,
                AllowedPurposes = ["ci_sync"],
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
            }, corruptFixture.Options())).Data;
            await cAdmin.SaveKeyVaultGrantAsync(cEntry.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = cWorld.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = cWorld.Project.ProjectId,
                AllowedPurposes = ["ci_sync"]
            }, corruptFixture.Options());

            // Corrupt DB ciphertext directly to simulate mismatched/unreadable key material.
            await using (var dbWrite = await corruptFixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
            {
                var row = dbWrite.Query<KeyVaultSecretField>().Single(f => f.EntryId == cEntry.EntryId);
                row.UpdateCiphertext(cEntry.SecretVersion, "v1.corruptedpayload", corruptFixture.Clock.UtcNow);
                await dbWrite.SaveChangesAsync(CancellationToken.None);
                await dbWrite.CommitAsync(CancellationToken.None);
            }

            // Listing metadata still succeeds without throwing.
            Assert.Single((await cAdmin.GetKeyVaultCatalogAsync()).Entries);

            var devPrincipal = await corruptFixture.GetService<IConnectorAuthenticator>()
                .AuthenticateAsync(cWorld.Developer.Token, CancellationToken.None);
            using (corruptFixture.GetService<IPrincipalAccessor>().Push(devPrincipal))
            {
                var ex = await Assert.ThrowsAsync<BusinessException>(() => cKv.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = cEntry.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = cWorld.Project.ProjectId
                }));
                Assert.Equal(BusinessErrorCodes.KeyVaultSecretUnreadable, ex.Code);
            }

            var markedUnreadable = await cAdmin.GetKeyVaultEntryAsync(cEntry.EntryId);
            Assert.Equal(KeyVaultSecretHealthStates.Unreadable, markedUnreadable.SecretHealth);

            var recovered = (await cAdmin.RotateKeyVaultEntryAsync(cEntry.EntryId, new RotateKeyVaultEntryCommand
            {
                ExpectedVersion = markedUnreadable.Version,
                ExpectedSecretVersion = markedUnreadable.SecretVersion,
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedToken } }
            }, corruptFixture.Options())).Data;
            Assert.Equal(KeyVaultSecretHealthStates.Ok, recovered.SecretHealth);
        }
        finally
        {
            await corruptFixture.DisposeAsync();
        }

        Assert.DoesNotContain(SyntheticPassword, string.Join("\n", fixture.Logs.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticRotatedPassword, string.Join("\n", fixture.Logs.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticUsername, string.Join("\n", fixture.Logs.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, JsonSerializer.Serialize(fixture.Diagnostics.Records), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Friend_can_create_and_maintain_own_metadata_without_auto_grant_or_plaintext_or_cross_friend_leak()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: true);
        using var devHttp = fixture.CreateClient(world.Developer.Token);
        using var revHttp = fixture.CreateClient(world.Reviewer!.Token);

        var createCmd = new CreateKeyVaultEntryCommand
        {
            DisplayName = "Dev API Token",
            AccountLabel = "dev-bot",
            Kind = KeyVaultCredentialKinds.ApiKey,
            Description = "Submitted by developer for CI",
            AllowedPurposes = ["ci_status"],
            ProjectId = world.Project.ProjectId,
            BranchId = world.Project.ActiveBranchId,
            Credentials = new() { ApiKey = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
        };

        var idem = Guid.NewGuid().ToString("N");
        var created = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries", createCmd, idem);
        Assert.Equal(HttpStatusCode.OK, created.Status);
        var entry = created.Result!.Data;
        Assert.Equal(KeyVaultEntryStatuses.PendingApproval, entry.Status);
        Assert.Equal(KeyVaultOwnerKinds.Agent, entry.OwnerKind);
        Assert.Equal(world.Developer.Agent.AgentId, entry.OwnerAgentId);
        Assert.Empty(entry.Grants);
        Assert.True(entry.HasSecret);
        Assert.DoesNotContain(SyntheticToken, created.RawBody, StringComparison.Ordinal);

        // Idempotent replay with identical key returns same command_id.
        var replayed = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries", createCmd, idem);
        Assert.Equal(HttpStatusCode.OK, replayed.Status);
        Assert.Equal(created.Result.CommandId, replayed.Result!.CommandId);

        // Another friend cannot list or inspect ungranted entries created by Developer.
        var revList = await GetDataAsync<KeyVaultFriendCatalogView>(revHttp, "/api/v1/key-vault/entries");
        Assert.NotNull(revList);
        Assert.Empty(revList.Entries);
        var revGet = await revHttp.GetAsync($"/api/v1/key-vault/entries/{entry.EntryId}");
        Assert.Equal(HttpStatusCode.NotFound, revGet.StatusCode);

        // Developer can list & inspect own metadata (records metadata_read audit, ZERO UsageLogs / active leases).
        var devList = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, "/api/v1/key-vault/entries");
        Assert.Single(devList!.Entries);
        var devGet = await GetDataAsync<KeyVaultEntryView>(devHttp, $"/api/v1/key-vault/entries/{entry.EntryId}");
        Assert.Equal(entry.EntryId, devGet!.EntryId);

        var usageAfterRead = await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.Empty(usageAfterRead.Items);
        var auditAfterRead = await Admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.Equal(2, auditAfterRead.Items.Count(a => a.Action == KeyVaultAuditActions.MetadataRead));

        // Developer updates own metadata (display_name / description) without touching secrets or self-granting.
        var patchCmd = new UpdateKeyVaultEntryMetadataCommand
        {
            ExpectedVersion = devGet.Version,
            DisplayName = "Dev API Token v2",
            AccountLabel = "dev-bot-renamed",
            Description = "Updated description",
            AllowedPurposes = ["ci_status", "build_log"]
        };
        var patched = await PostCommandAsync<KeyVaultEntryView>(
            devHttp, HttpMethod.Patch, $"/api/v1/key-vault/entries/{entry.EntryId}", patchCmd, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.OK, patched.Status);
        Assert.Equal("Dev API Token v2", patched.Result!.Data.DisplayName);
        Assert.Equal(KeyVaultEntryStatuses.PendingApproval, patched.Result.Data.Status);

        // Developer can withdraw while pending, or Admin approves first and then blocks friend revoke.
        var approved = (await Admin.ApproveKeyVaultEntryAsync(entry.EntryId, new ApproveKeyVaultEntryCommand
        {
            ExpectedVersion = patched.Result.Data.Version
        }, fixture.Options())).Data;
        Assert.Equal(KeyVaultEntryStatuses.Active, approved.Status);

        var friendRevokeAfterApprove = await PostCommandAsync<KeyVaultEntryView>(
            devHttp,
            HttpMethod.Post,
            $"/api/v1/key-vault/entries/{entry.EntryId}/revoke",
            new RevokeKeyVaultEntryCommand { ExpectedVersion = approved.Version },
            Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Forbidden, friendRevokeAfterApprove.Status);

        // Pending withdrawal succeeds when created and still pending.
        var pendingEntry = (await PostCommandAsync<KeyVaultEntryView>(
            devHttp, HttpMethod.Post, "/api/v1/key-vault/entries",
            createCmd with { DisplayName = "Withdrawable pending" }, Guid.NewGuid().ToString("N"))).Result!.Data;
        var withdrawn = await PostCommandAsync<KeyVaultEntryView>(
            devHttp, HttpMethod.Post, $"/api/v1/key-vault/entries/{pendingEntry.EntryId}/revoke",
            new RevokeKeyVaultEntryCommand { ExpectedVersion = pendingEntry.Version, Reason = "No longer needed" },
            Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.OK, withdrawn.Status);
        Assert.Equal(KeyVaultEntryStatuses.Revoked, withdrawn.Result!.Data.Status);
    }

    [Fact]
    public async Task Execution_grants_failures_completion_midflight_revoke_expiry_and_immutable_audit_behave_honestly()
    {
        var consumer = new TestKeyVaultConsumer();
        var execFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.KeyVaultSecretKeyFile = Path.Combine(tempRoot, "exec-keys", "vault.key");
                services.AddSingleton<IKeyVaultConsumer>(consumer);
            }
        };
        await execFixture.InitializeAsync();
        try
        {
            var admin = execFixture.GetService<IAdminService>();
            var kvService = execFixture.GetService<KeyVaultService>();
            var authenticator = execFixture.GetService<IConnectorAuthenticator>();
            var accessor = execFixture.GetService<IPrincipalAccessor>();

            var world = await execFixture.CreateWorldAsync(includeReviewer: true);
            var projectId = world.Project.ProjectId;
            var mainBranchId = world.Project.ActiveBranchId!.Value;
            var branchState = await execFixture.GetService<IQueryService>().GetConversationBranchesAsync(projectId);
            var otherBranch = (await admin.CreateConversationBranchAsync(projectId,
                new CreateConversationBranchCommand
                {
                    ExpectedBranchRevision = branchState.BranchRevision,
                    ExpectedActiveBranchId = mainBranchId,
                    CreateOnly = true,
                    Title = "feature-x"
                }, execFixture.Options())).Data.Branches
                .Single(b => b.BranchId != mainBranchId);

            var entry = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Original CI Token",
                Kind = KeyVaultCredentialKinds.Token,
                Description = "Initial note",
                AllowedPurposes = ["ci_sync"],
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
            }, execFixture.Options())).Data;
            Assert.True(entry.Consumable);
            Assert.Equal(["test_consumer"], entry.SupportedConsumers);

            var devPrincipal = await authenticator.AuthenticateAsync(world.Developer.Token, CancellationToken.None);
            var revPrincipal = await authenticator.AuthenticateAsync(world.Reviewer!.Token, CancellationToken.None);

            // 1. Denied without grant.
            using (accessor.Push(devPrincipal))
            {
                var err = await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = projectId,
                    BranchId = mainBranchId
                }));
                Assert.Equal(BusinessErrorCodes.KeyVaultGrantRequired, err.Code);
            }

            // Grant Developer strictly for project + mainBranch + purpose=ci_sync.
            var withGrant = (await admin.SaveKeyVaultGrantAsync(entry.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Branch,
                ProjectId = projectId,
                BranchId = mainBranchId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer",
                Note = "Allowed for CI Authorization: Bearer IGNORE_SECRET_123",
                ExpiresAt = execFixture.Clock.UtcNow.AddHours(1)
            }, execFixture.Options())).Data;
            var grant = Assert.Single(withGrant.Grants);
            Assert.Contains("[REDACTED]", grant.Note ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("IGNORE_SECRET_123", grant.Note ?? string.Empty, StringComparison.Ordinal);

            // 2. Denied for wrong branch, wrong purpose, and ungranted Reviewer.
            using (accessor.Push(devPrincipal))
            {
                var wrongBranch = await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                    ProjectId = projectId, BranchId = otherBranch.BranchId
                }));
                Assert.Equal(BusinessErrorCodes.KeyVaultGrantRequired, wrongBranch.Code);

                var wrongPurpose = await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "deploy_prod",
                    ProjectId = projectId, BranchId = mainBranchId
                }));
                Assert.Equal(BusinessErrorCodes.KeyVaultGrantRequired, wrongPurpose.Code);
            }
            using (accessor.Push(revPrincipal))
            {
                var ungranted = await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                    ProjectId = projectId, BranchId = mainBranchId
                }));
                Assert.Equal(BusinessErrorCodes.KeyVaultGrantRequired, ungranted.Code);
            }

            // 3. Real failure records status=failed.
            consumer.NextOutcome = new KeyVaultConsumerOutcome { Succeeded = false, OutcomeCode = "upstream_403" };
            using (accessor.Push(devPrincipal))
            {
                var failResult = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                    ProjectId = projectId, BranchId = mainBranchId, Note = "Trigger CI check"
                });
                Assert.Equal(KeyVaultUsageStatuses.Failed, failResult.Status);
                Assert.Equal("upstream_403", failResult.OutcomeCode);
                Assert.Equal(SyntheticToken, consumer.LastObservedToken);
            }

            // 4. Real completion records status=succeeded and zeroes plaintext memory after completion.
            consumer.NextOutcome = new KeyVaultConsumerOutcome { Succeeded = true, OutcomeCode = "ok" };
            KeyVaultConsumeResult? okResult;
            using (accessor.Push(devPrincipal))
            {
                okResult = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                    ProjectId = projectId, BranchId = mainBranchId, Note = "Completed CI check"
                });
            }
            Assert.Equal(KeyVaultUsageStatuses.Succeeded, okResult.Status);
            Assert.Throws<ObjectDisposedException>(() => _ = consumer.LastCapturedSecret!.Token.ToString());
            Assert.Empty((await admin.GetKeyVaultCatalogAsync()).ActiveSessions);

            // 5. Mid-flight active lease visible in ActiveSessions -> RevokeLeaseAsync terminates it, concurrent completion cannot mark succeeded!
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.PauseGate = gate;
            consumer.OnStarted = started;

            var inflightTask = Task.Run(async () =>
            {
                using (accessor.Push(devPrincipal))
                {
                    return await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                    {
                        EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                        ProjectId = projectId, BranchId = mainBranchId, Note = "Long running lease"
                    });
                }
            });
            await started.Task;

            var activeCatalog = await admin.GetKeyVaultCatalogAsync();
            var activeSession = Assert.Single(activeCatalog.ActiveSessions);
            Assert.Equal(KeyVaultUsageStatuses.InUse, activeSession.Status);
            Assert.True(activeSession.IsActiveSession);
            Assert.Equal(1, Assert.Single(activeCatalog.Entries).ActiveLeaseCount);

            var revokedLease = (await admin.RevokeKeyVaultLeaseAsync(activeSession.UsageId,
                new RevokeKeyVaultLeaseCommand { Reason = "User aborted active run" }, execFixture.Options())).Data;
            Assert.Equal(KeyVaultUsageStatuses.Revoked, revokedLease.Status);
            Assert.False(revokedLease.IsActiveSession);

            gate.SetResult();
            var finalAfterRevoke = await inflightTask;
            Assert.Equal(KeyVaultUsageStatuses.Revoked, finalAfterRevoke.Status);

            // 6. Lease timeout (TestClock advances past expires_at) -> projects expired immediately and Sweep persists expired.
            consumer.PauseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.OnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var expiringTask = Task.Run(async () =>
            {
                using (accessor.Push(devPrincipal))
                {
                    return await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                    {
                        EntryId = entry.EntryId, ConsumerKey = "test_consumer", Purpose = "ci_sync",
                        ProjectId = projectId, BranchId = mainBranchId, LeaseSeconds = 10
                    });
                }
            });
            await consumer.OnStarted.Task;

            execFixture.Clock.Offset += TimeSpan.FromSeconds(15);
            var activeAfterTimeout = await admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { ActiveOnly = true });
            Assert.Empty(activeAfterTimeout.Items);
            var expiredPage = await admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { Status = KeyVaultUsageStatuses.Expired });
            Assert.Single(expiredPage.Items);

            consumer.PauseGate.SetResult();
            var finishedLate = await expiringTask;
            Assert.Equal(KeyVaultUsageStatuses.Expired, finishedLate.Status);
            consumer.PauseGate = null;
            consumer.OnStarted = null;

            // 7. Immutable fixed audit preservation after editing entry metadata.
            await admin.UpdateKeyVaultEntryAsync(entry.EntryId, new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = Assert.Single((await admin.GetKeyVaultCatalogAsync()).Entries).Version,
                DisplayName = "Renamed Entry Later",
                AccountLabel = "renamed-label",
                Description = "Edited description must not rewrite historical summaries",
                AllowedPurposes = ["ci_sync"]
            }, execFixture.Options());

            var auditLogs = (await admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId })).Items;
            Assert.All(auditLogs.Where(a => a.Action != KeyVaultAuditActions.EntryUpdated),
                a => Assert.Equal("Original CI Token", a.EntryDisplayNameSnapshot));
            Assert.Contains(auditLogs, a => a.Action == KeyVaultAuditActions.UsageDenied);
            Assert.Contains(auditLogs, a => a.Action == KeyVaultAuditActions.UsageFailed);
            Assert.Contains(auditLogs, a => a.Action == KeyVaultAuditActions.UsageSucceeded);
            Assert.Contains(auditLogs, a => a.Action == KeyVaultAuditActions.UsageRevoked);
            Assert.Contains(auditLogs, a => a.Action == KeyVaultAuditActions.UsageExpired);

            // 8. Archiving friend immediately revokes their active grant and blocks further calls.
            var devAgent = (await admin.GetTeamAgentsAsync(world.Team.TeamId)).Agents.Single(a => a.AgentId == world.Developer.Agent.AgentId);
            await admin.UpdateAgentAsync(devAgent.AgentId, new UpdateAgentCommand
            {
                ExpectedVersion = devAgent.Version,
                Archived = true
            }, execFixture.Options());
            var postArchiveEntry = await admin.GetKeyVaultEntryAsync(entry.EntryId);
            Assert.All(postArchiveEntry.Grants, g => Assert.Equal(KeyVaultGrantStatuses.Revoked, g.Status));
        }
        finally
        {
            await execFixture.DisposeAsync();
        }
    }

    private async Task<T?> GetDataAsync<T>(HttpClient client, string path)
    {
        var raw = await client.GetStringAsync(path);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("data").Deserialize<T>(HarnessJson.Options);
    }

    private async Task<(HttpStatusCode Status, CommandResult<T>? Result, string RawBody)> PostCommandAsync<T>(
        HttpClient client,
        HttpMethod method,
        string path,
        object payload,
        string idempotencyKey)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(payload, options: HarnessJson.Options)
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return (response.StatusCode, null, raw);
        }
        var parsed = JsonSerializer.Deserialize<CommandResult<T>>(raw, HarnessJson.Options);
        return (response.StatusCode, parsed, raw);
    }

    private sealed class TestKeyVaultConsumer : IKeyVaultConsumer
    {
        public KeyVaultConsumerDescriptor Descriptor { get; } = new()
        {
            ConsumerKey = "test_consumer",
            DisplayName = "Test Trusted Consumer",
            SupportedKinds = [KeyVaultCredentialKinds.Token, KeyVaultCredentialKinds.UsernamePassword],
            SupportedPurposes = ["ci_sync", "deploy_prod"]
        };

        public KeyVaultConsumerOutcome NextOutcome { get; set; } = new() { Succeeded = true, OutcomeCode = "ok" };
        public string? LastObservedToken { get; private set; }
        public KeyVaultResolvedSecret? LastCapturedSecret { get; private set; }
        public TaskCompletionSource? PauseGate { get; set; }
        public TaskCompletionSource? OnStarted { get; set; }

        public async Task<KeyVaultConsumerOutcome> ExecuteAsync(
            KeyVaultResolvedSecret secret,
            KeyVaultExecutionContext execution,
            CancellationToken cancellationToken)
        {
            LastCapturedSecret = secret;
            if (secret.Kind == KeyVaultCredentialKinds.Token)
            {
                LastObservedToken = secret.Token.ToString();
            }
            OnStarted?.TrySetResult();
            if (PauseGate is not null)
            {
                await PauseGate.Task.WaitAsync(cancellationToken);
            }
            return NextOutcome;
        }
    }
}
