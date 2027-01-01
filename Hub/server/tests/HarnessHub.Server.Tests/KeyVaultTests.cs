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
        Assert.Contains(catalog.Consumers, c => c.ConsumerKey == KeyVaultConsumerKeys.ReceiverBrowserLogin);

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

        // Only the dedicated username query may return the saved username.
        var serializedView = JsonSerializer.Serialize(upCreated, HarnessJson.Options);
        Assert.DoesNotContain(SyntheticUsername, serializedView, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, serializedView, StringComparison.Ordinal);
        var username = Assert.Single(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.General));
        Assert.Equal(upCreated.EntryId, username.EntryId);
        Assert.Equal(upCreated.SecretVersion, username.SecretVersion);
        Assert.Equal(SyntheticUsername, username.Username);
        Assert.DoesNotContain(SyntheticUsername, username.ToString(), StringComparison.Ordinal);

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var fields = read.QueryNoTracking<KeyVaultSecretField>().Where(f => f.EntryId == upCreated.EntryId).ToList();
            Assert.Equal(2, fields.Count);
            Assert.All(fields, f => Assert.StartsWith("v1.", f.Ciphertext, StringComparison.Ordinal));
            Assert.All(fields, f => Assert.DoesNotContain(SyntheticUsername, f.Ciphertext, StringComparison.Ordinal));
            Assert.All(fields, f => Assert.DoesNotContain(SyntheticPassword, f.Ciphertext, StringComparison.Ordinal));
        }

        // Rotating with a secret pattern in Note is rejected with ValidationError without echoing the secret.
        var rejectedRotate = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.RotateKeyVaultEntryAsync(upCreated.EntryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = upCreated.Version,
            ExpectedSecretVersion = upCreated.SecretVersion,
            Note = "Quarterly rotation Authorization: Bearer SECRET_SHOULD_SCRUB_ABC",
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Keep },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedPassword }
            }
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, rejectedRotate.Code);
        Assert.DoesNotContain("SECRET_SHOULD_SCRUB_ABC", rejectedRotate.Message, StringComparison.OrdinalIgnoreCase);

        // Rotating password while keeping username re-wraps username ciphertext under secret_version=2 cleanly.
        var rotated = (await admin.RotateKeyVaultEntryAsync(upCreated.EntryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = upCreated.Version,
            ExpectedSecretVersion = upCreated.SecretVersion,
            Note = "Quarterly rotation",
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Keep },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedPassword }
            }
        }, fixture.Options())).Data;
        Assert.Equal(2, rotated.SecretVersion);
        Assert.NotNull(rotated.RotatedAt);
        Assert.Equal(username with { SecretVersion = rotated.SecretVersion },
            Assert.Single(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.General)));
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
        Assert.Empty(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.General));

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.Empty(read.QueryNoTracking<KeyVaultSecretField>().Where(f => f.EntryId == upCreated.EntryId).ToList());
        }

        var audit = await admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = upCreated.EntryId });
        Assert.DoesNotContain(SyntheticUsername, JsonSerializer.Serialize(audit, HarnessJson.Options), StringComparison.Ordinal);
        Assert.Contains(audit.Items, a => a.Action == KeyVaultAuditActions.EntryDeleted);
        var rotateAudit = Assert.Single(audit.Items, a => a.Action == KeyVaultAuditActions.EntryRotated);
        Assert.DoesNotContain("SECRET_SHOULD_SCRUB_ABC", rotateAudit.SanitizedNote ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("Quarterly rotation", rotateAudit.SanitizedNote);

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
        Assert.DoesNotContain(SyntheticUsername, JsonSerializer.Serialize(fixture.Diagnostics.Records), StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, JsonSerializer.Serialize(fixture.Diagnostics.Records), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_username_query_only_decrypts_current_usernames_and_skips_unreadable_rows()
    {
        async Task<KeyVaultEntryView> CreateAccountAsync(string name) =>
            (await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = name,
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                AllowedPurposes = ["ci"],
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, fixture.Options())).Data;

        var account = await CreateAccountAsync("Build account");
        var broken = await CreateAccountAsync("Unreadable account");
        var stale = await CreateAccountAsync("Stale account");
        await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "API Key",
            Kind = KeyVaultCredentialKinds.ApiKey,
            AllowedPurposes = ["ci"],
            Credentials = new() { ApiKey = new() { Action = KeyVaultSecretActions.Replace, Value = "synthetic-api-key-123" } }
        }, fixture.Options());

        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var rows = write.Query<KeyVaultSecretField>().Where(f => f.FieldKey == "username").ToDictionary(f => f.EntryId);
            rows[broken.EntryId].UpdateCiphertext(broken.SecretVersion, "v1.invalid", fixture.Clock.UtcNow);
            rows[stale.EntryId].UpdateCiphertext(stale.SecretVersion + 1, "v1.invalid", fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var protector = new UsernameReadTracker(fixture.GetService<IKeyVaultSecretProtector>());
        var vault = ActivatorUtilities.CreateInstance<KeyVaultService>(fixture.App.Services, protector);
        var admin = ActivatorUtilities.CreateInstance<AdminService>(fixture.App.Services, vault);
        var catalog = await admin.GetKeyVaultCatalogAsync();
        Assert.DoesNotContain(SyntheticUsername, JsonSerializer.Serialize(catalog, HarnessJson.Options), StringComparison.Ordinal);
        var invalid = await Assert.ThrowsAsync<BusinessException>(() => admin.GetKeyVaultUsernamesAsync("all"));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        Assert.Empty(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.WebsiteAccount));
        Assert.Empty(protector.Reads);
        var username = Assert.Single(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.General));
        Assert.Equal(account.EntryId, username.EntryId);
        Assert.Equal(SyntheticUsername, username.Username);
        Assert.Equal(2, protector.Reads.Count);
        Assert.Contains((account.EntryId, "username"), protector.Reads);
        Assert.Contains((broken.EntryId, "username"), protector.Reads);
        Assert.Equal(broken.SecretHealth, (await admin.GetKeyVaultEntryAsync(broken.EntryId)).SecretHealth);
    }

    private sealed class UsernameReadTracker(IKeyVaultSecretProtector inner) : IKeyVaultSecretProtector
    {
        public List<(Guid EntryId, string FieldKey)> Reads { get; } = [];

        public string Protect(Guid entryId, int secretVersion, string fieldKey, string plaintext) =>
            throw new InvalidOperationException("A username query must not write credentials.");

        public string Unprotect(Guid entryId, int secretVersion, string fieldKey, string ciphertext)
        {
            Reads.Add((entryId, fieldKey));
            return inner.Unprotect(entryId, secretVersion, fieldKey, ciphertext);
        }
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
        var revList = await GetDataAsync<KeyVaultFriendCatalogView>(revHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}");
        Assert.NotNull(revList);
        Assert.Empty(revList.Entries);
        var revGet = await revHttp.GetAsync($"/api/v1/key-vault/entries/{entry.EntryId}?project_id={world.Project.ProjectId}");
        Assert.Equal(HttpStatusCode.NotFound, revGet.StatusCode);

        // Pending entries bound to an origin project/branch stay hidden outside that session context.
        var devUnscopedList = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, "/api/v1/key-vault/entries");
        Assert.NotNull(devUnscopedList);
        Assert.Empty(devUnscopedList.Entries);
        using (var devUnscopedGet = await devHttp.GetAsync($"/api/v1/key-vault/entries/{entry.EntryId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, devUnscopedGet.StatusCode);
        }

        // Developer can list & inspect own metadata in matching project/branch context (records metadata_read audit, ZERO UsageLogs / active leases).
        var devList = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}");
        Assert.Single(devList!.Entries);
        var devGet = await GetDataAsync<KeyVaultEntryView>(devHttp,
            $"/api/v1/key-vault/entries/{entry.EntryId}?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}");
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

            // Grant note containing secret pattern is rejected cleanly before storage/audit.
            var badGrant = await Assert.ThrowsAsync<BusinessException>(() => admin.SaveKeyVaultGrantAsync(entry.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Branch,
                ProjectId = projectId,
                BranchId = mainBranchId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer",
                Note = "Allowed for CI Authorization: Bearer IGNORE_SECRET_123",
                ExpiresAt = execFixture.Clock.UtcNow.AddHours(1)
            }, execFixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, badGrant.Code);
            Assert.DoesNotContain("IGNORE_SECRET_123", badGrant.Message, StringComparison.OrdinalIgnoreCase);

            // Grant Developer strictly for project + mainBranch + purpose=ci_sync.
            var withGrant = (await admin.SaveKeyVaultGrantAsync(entry.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Branch,
                ProjectId = projectId,
                BranchId = mainBranchId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer",
                Note = "Allowed for CI",
                ExpiresAt = execFixture.Clock.UtcNow.AddHours(1)
            }, execFixture.Options())).Data;
            var grant = Assert.Single(withGrant.Grants);
            Assert.Equal("Allowed for CI", grant.Note);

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

    [Fact]
    public async Task Metadata_reads_enforce_grant_and_origin_project_and_branch_scopes()
    {
        var world = await fixture.CreateWorldAsync();
        var p1 = world.Project.ProjectId;
        var b1 = world.Project.ActiveBranchId!.Value;
        var p1Branches = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(p1);
        var branchesP1 = (await Admin.CreateConversationBranchAsync(p1, new HarnessHub.Contracts.Branches.CreateConversationBranchCommand
        {
            ExpectedBranchRevision = p1Branches.BranchRevision,
            ExpectedActiveBranchId = b1,
            CreateOnly = true,
            Title = "Feature Branch B2"
        }, fixture.Options())).Data;
        var b2 = branchesP1.Branches.Single(b => b.BranchId != b1).BranchId;

        var p2Result = (await Admin.CreateProjectAsync(
            world.Team.TeamId,
            new CreateProjectCommand
            {
                Name = "Secondary Project " + Guid.NewGuid().ToString("N")[..6],
                DefaultBranch = "main",
                MemberAgentIds = [world.Developer.Agent.AgentId]
            },
            fixture.Options())).Data;
        var p2 = p2Result.ProjectId;
        var bP2 = p2Result.ActiveBranchId!.Value;

        // Issue a connector spanning both P1 and P2 for Developer.
        var devMultiConn = (await Admin.CreateConnectorAsync(world.Developer.Agent.AgentId, new CreateConnectorCommand
        {
            EntryType = "http",
            Capabilities = ["http"],
            ProjectAllowlist = [p1, p2],
            HarnessName = "kv-scope-test",
            HarnessVersion = "1.0"
        }, fixture.Options())).Data;
        var devMultiToken = (await Admin.IssueAccessTokenAsync(devMultiConn.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        using var devHttp = fixture.CreateClient(devMultiToken);

        async Task<KeyVaultEntryView> CreateAdminSecret(string name) =>
            (await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = name,
                Kind = KeyVaultCredentialKinds.Token,
                AllowedPurposes = ["ci_sync"],
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken + "-" + name } }
            }, fixture.Options())).Data;

        var eAny = await CreateAdminSecret("E-Any");
        await Admin.SaveKeyVaultGrantAsync(eAny.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());

        var eProj1 = await CreateAdminSecret("E-Proj1");
        await Admin.SaveKeyVaultGrantAsync(eProj1.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Project,
            ProjectId = p1,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());

        var eBranch1 = await CreateAdminSecret("E-Branch1");
        await Admin.SaveKeyVaultGrantAsync(eBranch1.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Branch,
            ProjectId = p1,
            BranchId = b1,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());

        var eMulti = await CreateAdminSecret("E-Multi");
        await Admin.SaveKeyVaultGrantAsync(eMulti.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Branch,
            ProjectId = p1,
            BranchId = b1,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());
        await Admin.SaveKeyVaultGrantAsync(eMulti.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Project,
            ProjectId = p2,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());

        var pendingB1Resp = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries",
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "E-Pending-B1",
                Kind = KeyVaultCredentialKinds.Token,
                AllowedPurposes = ["ci_sync"],
                ProjectId = p1,
                BranchId = b1,
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = "pending-b1-secret" } }
            }, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.OK, pendingB1Resp.Status);
        var ePendingB1 = pendingB1Resp.Result!.Data;

        // 1. Omitting project_id shows only AnyAuthorizedSession (never project, branch, or origin-scoped pending entries).
        var unscoped = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, "/api/v1/key-vault/entries");
        Assert.Equal([eAny.EntryId], unscoped!.Entries.Select(e => e.EntryId).ToArray());
        foreach (var hiddenId in new[] { eProj1.EntryId, eBranch1.EntryId, eMulti.EntryId, ePendingB1.EntryId })
        {
            using var resp = await devHttp.GetAsync($"/api/v1/key-vault/entries/{hiddenId}");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // 2. Session in P2 shows E-Any and E-Multi (ONLY the P2 grant!), hiding P1/B1 entries.
        var listP2 = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, $"/api/v1/key-vault/entries?project_id={p2}&branch_id={bP2}");
        Assert.Equal(new[] { eAny.EntryId, eMulti.EntryId }.OrderBy(x => x), listP2!.Entries.Select(e => e.EntryId).OrderBy(x => x));
        var multiInP2 = await GetDataAsync<KeyVaultEntryView>(devHttp, $"/api/v1/key-vault/entries/{eMulti.EntryId}?project_id={p2}&branch_id={bP2}");
        var p2Grant = Assert.Single(multiInP2!.Grants);
        Assert.Equal(p2, p2Grant.ProjectId);

        // 3. Session in (P1, B2) shows E-Any and E-Proj1, hiding (P1, B1) grants and pending B1 entry.
        var listP1B2 = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, $"/api/v1/key-vault/entries?project_id={p1}&branch_id={b2}");
        Assert.Equal(new[] { eAny.EntryId, eProj1.EntryId }.OrderBy(x => x), listP1B2!.Entries.Select(e => e.EntryId).OrderBy(x => x));
        using (var hiddenBranchResp = await devHttp.GetAsync($"/api/v1/key-vault/entries/{eBranch1.EntryId}?project_id={p1}&branch_id={b2}"))
            Assert.Equal(HttpStatusCode.NotFound, hiddenBranchResp.StatusCode);
        using (var hiddenPendingResp = await devHttp.GetAsync($"/api/v1/key-vault/entries/{ePendingB1.EntryId}?project_id={p1}&branch_id={b2}"))
            Assert.Equal(HttpStatusCode.NotFound, hiddenPendingResp.StatusCode);

        // 4. Session in (P1, B1) sees all 5, and E-Multi exposes ONLY the (P1, B1) grant.
        var listP1B1 = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, $"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}");
        Assert.Equal(5, listP1B1!.Entries.Count);
        var multiInP1B1 = listP1B1.Entries.Single(e => e.EntryId == eMulti.EntryId);
        var b1Grant = Assert.Single(multiInP1B1.Grants);
        Assert.Equal(b1, b1Grant.BranchId);

        // 5. After admin approves E-Pending-B1 and binds an explicit (P1, B1) grant to Developer, B2/unscoped remain blocked.
        var approvedPending = (await Admin.ApproveKeyVaultEntryAsync(ePendingB1.EntryId,
            new ApproveKeyVaultEntryCommand { ExpectedVersion = ePendingB1.Version }, fixture.Options())).Data;
        await Admin.SaveKeyVaultGrantAsync(approvedPending.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Branch,
            ProjectId = p1,
            BranchId = b1,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());
        using var approvedOutsideBranch = await devHttp.GetAsync($"/api/v1/key-vault/entries/{ePendingB1.EntryId}?project_id={p1}&branch_id={b2}");
        Assert.Equal(HttpStatusCode.NotFound, approvedOutsideBranch.StatusCode);
    }

    [Fact]
    public async Task RequireFriendCaller_enforces_selected_connector_open_branch_session_and_active_project_even_when_scope_omitted()
    {
        var world = await fixture.CreateWorldAsync();
        var teamId = world.Team.TeamId;
        var worker = (await Admin.CreateAgentAsync(teamId, new CreateAgentCommand
        {
            Name = "part-worker-" + Guid.NewGuid().ToString("N")[..6],
            Role = "developer",
            Responsibilities = "key vault session boundary tests"
        }, fixture.Options())).Data;

        var c1 = (await Admin.CreateConnectorAsync(worker.AgentId, new CreateConnectorCommand
        {
            EntryType = "http",
            Capabilities = ["http"],
            ProjectAllowlist = Array.Empty<Guid>(),
            HarnessName = "kv-conn-1",
            HarnessVersion = "1.0"
        }, fixture.Options())).Data;
        var c2 = (await Admin.CreateConnectorAsync(worker.AgentId, new CreateConnectorCommand
        {
            EntryType = "http",
            Capabilities = ["http"],
            ProjectAllowlist = Array.Empty<Guid>(),
            HarnessName = "kv-conn-2",
            HarnessVersion = "1.0"
        }, fixture.Options())).Data;
        var c1Token = (await Admin.IssueAccessTokenAsync(c1.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        var c2Token = (await Admin.IssueAccessTokenAsync(c2.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;

        var project = (await Admin.CreateProjectWithInvitesAsync(teamId, new CreateProjectWithInvitesCommand
        {
            Name = "BoundKV-" + Guid.NewGuid().ToString("N")[..6],
            DefaultBranch = "main",
            Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = c1.ConnectorId }]
        }, fixture.Options())).Data;
        var p1 = project.ProjectId;
        var b1 = project.ActiveBranchId!.Value;
        var p1Branches = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(p1);
        var b2 = (await Admin.CreateConversationBranchAsync(p1, new HarnessHub.Contracts.Branches.CreateConversationBranchCommand
        {
            ExpectedBranchRevision = p1Branches.BranchRevision,
            ExpectedActiveBranchId = b1,
            CreateOnly = true,
            Title = "Unopened Branch B2"
        }, fixture.Options())).Data.Branches.Single(b => b.BranchId != b1).BranchId;

        var kvEntry = (await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Bound Token",
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci_sync"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
        }, fixture.Options())).Data;
        await Admin.SaveKeyVaultGrantAsync(kvEntry.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = worker.AgentId,
            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
            AllowedPurposes = ["ci_sync"]
        }, fixture.Options());

        // C2 also gets allowlist access to P1, while member's selected ParticipationConnectorId is C1.
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var c2Row = session.Query<Connector>().Single(c => c.Id == c2.ConnectorId);
            c2Row.AddProject(p1);
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using var c1Http = fixture.CreateClient(c1Token);
        using var c2Http = fixture.CreateClient(c2Token);

        // 1. C1 has the active open session -> works with and without project_id.
        Assert.Single((await GetDataAsync<KeyVaultFriendCatalogView>(c1Http, "/api/v1/key-vault/entries"))!.Entries);
        Assert.Single((await GetDataAsync<KeyVaultFriendCatalogView>(c1Http, $"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))!.Entries);

        // 2. Non-selected connector C2 is rejected (403) BOTH with project_id and without project_id!
        using (var c2ProjResp = await c2Http.GetAsync($"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))
            Assert.Equal(HttpStatusCode.Forbidden, c2ProjResp.StatusCode);
        using (var c2OmittedResp = await c2Http.GetAsync("/api/v1/key-vault/entries"))
            Assert.Equal(HttpStatusCode.Forbidden, c2OmittedResp.StatusCode);

        // 3. Switch member's selected connector from C1 -> C2 and close C2's branch session:
        //    C1 is now rejected even though C1's Connector row is still active! C2 with closed session is also rejected!
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var memberRow = session.Query<ProjectMember>().Single(m => m.ProjectId == p1 && m.AgentId == worker.AgentId);
            memberRow.SelectParticipationConnector(c2.ConnectorId);
            memberRow.CloseSession("pending_reopen_for_c2", fixture.Clock.UtcNow);
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using (var c1AfterSwitchProj = await c1Http.GetAsync($"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))
            Assert.Equal(HttpStatusCode.Forbidden, c1AfterSwitchProj.StatusCode);
        using (var c1AfterSwitchOmitted = await c1Http.GetAsync("/api/v1/key-vault/entries"))
            Assert.Equal(HttpStatusCode.Forbidden, c1AfterSwitchOmitted.StatusCode);
        using (var c2BeforeSessionResp = await c2Http.GetAsync($"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))
            Assert.Equal(HttpStatusCode.Forbidden, c2BeforeSessionResp.StatusCode);
        using (var c2BeforeSessionOmitted = await c2Http.GetAsync("/api/v1/key-vault/entries"))
            Assert.Equal(HttpStatusCode.Forbidden, c2BeforeSessionOmitted.StatusCode);

        // 4. Open C2 branch session on B1 via ReopenConversationBranchSessionsAsync: C2 works on B1 & omitted scope, rejected on unopened B2.
        await Admin.ReopenConversationBranchSessionsAsync(p1, b1, fixture.Options());
        Assert.Single((await GetDataAsync<KeyVaultFriendCatalogView>(c2Http, "/api/v1/key-vault/entries"))!.Entries);
        Assert.Single((await GetDataAsync<KeyVaultFriendCatalogView>(c2Http, $"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))!.Entries);
        using (var c2WrongBranch = await c2Http.GetAsync($"/api/v1/key-vault/entries?project_id={p1}&branch_id={b2}"))
            Assert.Equal(HttpStatusCode.Forbidden, c2WrongBranch.StatusCode);

        // 5. Close C2's branch session: rejected BOTH with project_id and without project_id!
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var memberRow = session.Query<ProjectMember>().Single(m => m.ProjectId == p1 && m.AgentId == worker.AgentId);
            memberRow.CloseSession("closed_for_test", fixture.Clock.UtcNow);
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using (var c2ClosedProj = await c2Http.GetAsync($"/api/v1/key-vault/entries?project_id={p1}&branch_id={b1}"))
            Assert.Equal(HttpStatusCode.Forbidden, c2ClosedProj.StatusCode);
        using (var c2ClosedOmitted = await c2Http.GetAsync("/api/v1/key-vault/entries"))
            Assert.Equal(HttpStatusCode.Forbidden, c2ClosedOmitted.StatusCode);
    }

    [Fact]
    public async Task Metadata_and_notes_reject_submitted_or_stored_secrets_and_patterns_without_echo()
    {
        const string opaqueSecret = "opaque-secret-value-987654";
        const string patternToken = "ghp_ExampleSecretTokenValue9988";

        var beforeLogCount = fixture.Logs.Lines.Count;

        // 1. Admin create rejects secret value in display_name / description / allowed_purposes without echo.
        var badCreate = await Assert.ThrowsAsync<BusinessException>(() => Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = $"Service {opaqueSecret}",
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci_sync"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = opaqueSecret } }
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badCreate.Code);
        Assert.DoesNotContain(opaqueSecret, badCreate.Message, StringComparison.OrdinalIgnoreCase);

        var badPatternDesc = await Assert.ThrowsAsync<BusinessException>(() => Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Clean Name",
            Kind = KeyVaultCredentialKinds.Token,
            Description = $"Pasted token {patternToken}",
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = "another-secret-val" } }
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badPatternDesc.Code);
        Assert.DoesNotContain(patternToken, badPatternDesc.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Create a clean active entry and verify update and revoke reject the stored secret or pattern without writing audit rows.
        var created = (await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Clean Entry " + Guid.NewGuid().ToString("N")[..6],
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci_sync"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = opaqueSecret } }
        }, fixture.Options())).Data;

        var auditBefore = (await Admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = created.EntryId })).Items.Count;

        var badUpdate = await Assert.ThrowsAsync<BusinessException>(() => Admin.UpdateKeyVaultEntryAsync(created.EntryId,
            new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = created.Version,
                DisplayName = created.DisplayName,
                AccountLabel = opaqueSecret,
                AllowedPurposes = ["ci_sync"]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badUpdate.Code);
        Assert.DoesNotContain(opaqueSecret, badUpdate.Message, StringComparison.OrdinalIgnoreCase);

        var badRevoke = await Assert.ThrowsAsync<BusinessException>(() => Admin.RevokeKeyVaultEntryAsync(created.EntryId,
            new RevokeKeyVaultEntryCommand
            {
                ExpectedVersion = created.Version,
                Reason = $"Found leaked {opaqueSecret}"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badRevoke.Code);
        Assert.DoesNotContain(opaqueSecret, badRevoke.Message, StringComparison.OrdinalIgnoreCase);

        var auditAfterAdminRejects = (await Admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = created.EntryId })).Items.Count;
        Assert.Equal(auditBefore, auditAfterAdminRejects);

        // 3. Friend submit, metadata update, and pending withdrawal also reject secret values/patterns without echo.
        var world = await fixture.CreateWorldAsync();
        using var devHttp = fixture.CreateClient(world.Developer.Token);
        var friendBadCreate = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries",
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Friend Key",
                Kind = KeyVaultCredentialKinds.ApiKey,
                AccountLabel = opaqueSecret,
                ProjectId = world.Project.ProjectId,
                Credentials = new() { ApiKey = new() { Action = KeyVaultSecretActions.Replace, Value = opaqueSecret } }
            }, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, friendBadCreate.Status);
        Assert.DoesNotContain(opaqueSecret, friendBadCreate.RawBody, StringComparison.OrdinalIgnoreCase);

        var friendClean = (await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries",
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Friend Clean Key",
                Kind = KeyVaultCredentialKinds.ApiKey,
                ProjectId = world.Project.ProjectId,
                Credentials = new() { ApiKey = new() { Action = KeyVaultSecretActions.Replace, Value = opaqueSecret } }
            }, Guid.NewGuid().ToString("N"))).Result!.Data;

        var friendBadPatch = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Patch, $"/api/v1/key-vault/entries/{friendClean.EntryId}",
            new UpdateKeyVaultEntryMetadataCommand
            {
                ExpectedVersion = friendClean.Version,
                DisplayName = $"Renamed {opaqueSecret}"
            }, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, friendBadPatch.Status);
        Assert.DoesNotContain(opaqueSecret, friendBadPatch.RawBody, StringComparison.OrdinalIgnoreCase);

        var friendBadWithdraw = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, $"/api/v1/key-vault/entries/{friendClean.EntryId}/revoke",
            new RevokeKeyVaultEntryCommand
            {
                ExpectedVersion = friendClean.Version,
                Reason = $"Withdrawing {opaqueSecret}"
            }, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, friendBadWithdraw.Status);
        Assert.DoesNotContain(opaqueSecret, friendBadWithdraw.RawBody, StringComparison.OrdinalIgnoreCase);

        var badApprove = await Assert.ThrowsAsync<BusinessException>(() => Admin.ApproveKeyVaultEntryAsync(friendClean.EntryId,
            new ApproveKeyVaultEntryCommand
            {
                ExpectedVersion = friendClean.Version,
                Note = $"Approved {opaqueSecret}"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badApprove.Code);
        Assert.DoesNotContain(opaqueSecret, badApprove.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Consume boundary rejects stored secret in request.Note before creating any UsageLog/AuditLog, and redacts any buggy consumer SafeSummary.
        var consumer = new TestKeyVaultConsumer();
        await using var execFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.KeyVaultSecretKeyFile = Path.Combine(tempRoot, "meta-guard-keys", "vault.key");
                services.AddSingleton<IKeyVaultConsumer>(consumer);
            }
        };
        await execFixture.InitializeAsync();
        try
        {
            var execWorld = await execFixture.CreateWorldAsync();
            var execAdmin = execFixture.GetService<IAdminService>();
            var kvService = execFixture.GetService<KeyVaultService>();
            var accessor = execFixture.GetService<IPrincipalAccessor>();
            var devPrincipal = await execFixture.GetService<IConnectorAuthenticator>()
                .AuthenticateAsync(execWorld.Developer.Token, CancellationToken.None);

            var execEntry = (await execAdmin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Consume Guard Token",
                Kind = KeyVaultCredentialKinds.Token,
                AllowedPurposes = ["ci_sync"],
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = opaqueSecret } }
            }, execFixture.Options())).Data;
            await execAdmin.SaveKeyVaultGrantAsync(execEntry.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = execWorld.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = execWorld.Project.ProjectId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer"
            }, execFixture.Options());

            using (accessor.Push(devPrincipal))
            {
                var badConsume = await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = execEntry.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = execWorld.Project.ProjectId,
                    Note = $"Using {opaqueSecret}"
                }));
                Assert.Equal(BusinessErrorCodes.ValidationError, badConsume.Code);
                Assert.DoesNotContain(opaqueSecret, badConsume.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Null(consumer.LastCapturedSecret);
            }
            Assert.Empty((await execAdmin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = execEntry.EntryId })).Items);

            consumer.NextOutcome = new KeyVaultConsumerOutcome
            {
                Succeeded = true,
                OutcomeCode = "ok",
                SafeSummary = $"Response ok using {opaqueSecret}"
            };
            using (accessor.Push(devPrincipal))
            {
                var okConsume = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = execEntry.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = execWorld.Project.ProjectId,
                    Note = "Clean note"
                });
                Assert.Contains("[REDACTED]", okConsume.SafeSummary ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain(opaqueSecret, okConsume.SafeSummary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            await execFixture.DisposeAsync();
        }

        // Neither rejected secrets nor test patterns leaked into application logs or diagnostics.
        var recentLogs = fixture.Logs.Lines.Skip(beforeLogCount).ToList();
        Assert.All(recentLogs, line =>
        {
            Assert.DoesNotContain(opaqueSecret, line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(patternToken, line, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Website_accounts_opt_in_header_gates_meta_and_preserves_legacy_wire_compatibility()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);

        using var optedAdminHttp = fixture.App.GetTestClient();
        await using var optedRemote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, optedAdminHttp);
        var admin = optedRemote.Create<IAdminService>();

        var probe = await optedRemote.ProbeAsync();
        Assert.True(probe.Meta.Entries.KeyVault);
        Assert.True(probe.Meta.Entries.KeyVaultUsernames);
        Assert.True(probe.Meta.Entries.KeyVaultWebsiteAccounts);
        Assert.True(probe.Meta.Entries.KeyVaultDeviceBindings);

        var general = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Legacy Token",
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
        }, fixture.Options())).Data;
        var siteEntry = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Example Ops Account",
            AccountLabel = "ops-bot",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://Example.COM/",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        await admin.SaveKeyVaultGrantAsync(siteEntry.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Project,
            ProjectId = world.Project.ProjectId,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin]
        }, fixture.Options());

        var username = Assert.Single(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.WebsiteAccount));
        Assert.Equal(siteEntry.EntryId, username.EntryId);
        Assert.Equal(siteEntry.SecretVersion, username.SecretVersion);
        Assert.Equal(SyntheticUsername, username.Username);
        Assert.Empty(await admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.General));
        var catalog = JsonSerializer.Serialize(await admin.GetKeyVaultCatalogAsync(), HarnessJson.Options);
        Assert.DoesNotContain(SyntheticUsername, catalog, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, catalog, StringComparison.Ordinal);

        // Legacy desktop client without X-HarnessHub-Key-Vault-Website-Accounts must not receive new wire keys.
        using var legacyDesktop = fixture.App.GetTestClient();
        legacyDesktop.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        legacyDesktop.DefaultRequestHeaders.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        legacyDesktop.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);

        var legacyDesktopMetaJson = await legacyDesktop.GetStringAsync(DesktopProtocol.Path + "/connection");
        using (var doc = JsonDocument.Parse(legacyDesktopMetaJson))
        {
            var entries = doc.RootElement.GetProperty("meta").GetProperty("entries");
            Assert.True(entries.GetProperty("key_vault").GetBoolean());
            Assert.False(entries.TryGetProperty("key_vault_usernames", out _));
            Assert.False(entries.TryGetProperty("key_vault_website_accounts", out _));
        }

        var usernameCall = new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.GetKeyVaultUsernamesAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(KeyVaultEntryCategories.WebsiteAccount)]
        };
        using (var missingOptIn = await legacyDesktop.PostAsJsonAsync(DesktopProtocol.Path + "/rpc/admin", usernameCall, HarnessJson.Options))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missingOptIn.StatusCode);
            Assert.Contains(BusinessErrorCodes.UnsupportedCapability, await missingOptIn.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var rpcResp = await legacyDesktop.PostAsJsonAsync(DesktopProtocol.Path + "/rpc/admin",
            new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.GetKeyVaultCatalogAsync))!),
                Arguments = Array.Empty<JsonElement>()
            }, HarnessJson.Options);
        rpcResp.EnsureSuccessStatusCode();
        var legacyCatalogJson = await rpcResp.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(legacyCatalogJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("website_domains", out _));
            foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
            {
                Assert.False(item.TryGetProperty("category", out _));
                Assert.False(item.TryGetProperty("site_domain", out _));
                Assert.False(item.TryGetProperty("site_origin", out _));
                Assert.False(item.TryGetProperty("username_hint", out _));
                Assert.False(item.TryGetProperty("last_used_at", out _));
                foreach (var grant in item.GetProperty("grants").EnumerateArray())
                {
                    Assert.False(grant.TryGetProperty("site_origin", out _));
                    Assert.False(grant.TryGetProperty("device_bindings", out _));
                }
            }
        }

        // Connector endpoints similarly gate new fields and expose zero secret-reading routes.
        using var legacyConnector = fixture.CreateClient(world.Developer.Token);
        legacyConnector.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        using (var metaDoc = JsonDocument.Parse(await legacyConnector.GetStringAsync("/api/v1/meta")))
        {
            var entries = metaDoc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.True(entries.GetProperty("key_vault").GetBoolean());
            Assert.False(entries.TryGetProperty("key_vault_website_accounts", out _));
        }
        using (var listDoc = JsonDocument.Parse(await legacyConnector.GetStringAsync(
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}")))
        {
            var data = listDoc.RootElement.GetProperty("data");
            Assert.False(data.TryGetProperty("website_domains", out _));
            var entryJson = Assert.Single(data.GetProperty("entries").EnumerateArray());
            Assert.False(entryJson.TryGetProperty("category", out _));
            Assert.False(entryJson.TryGetProperty("site_domain", out _));
            Assert.False(entryJson.TryGetProperty("site_origin", out _));
            Assert.False(entryJson.TryGetProperty("username_hint", out _));
            Assert.False(entryJson.TryGetProperty("last_used_at", out _));
            Assert.False(entryJson.GetProperty("grants")[0].TryGetProperty("site_origin", out _));
            Assert.False(entryJson.GetProperty("grants")[0].TryGetProperty("device_bindings", out _));
        }

        using var optedConnector = fixture.CreateClient(world.Developer.Token);
        optedConnector.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        optedConnector.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
        optedConnector.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultUsernamesHeader, DesktopProtocol.Version);
        using (var metaDoc = JsonDocument.Parse(await optedConnector.GetStringAsync("/api/v1/meta")))
        {
            Assert.True(metaDoc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("key_vault_website_accounts").GetBoolean());
            Assert.False(metaDoc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("key_vault_usernames", out _));
        }
        using (var listDoc = JsonDocument.Parse(await optedConnector.GetStringAsync(
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}")))
        {
            var data = listDoc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("website_domains").GetArrayLength());
            Assert.Equal("https://example.com", data.GetProperty("entries")[0].GetProperty("site_origin").GetString());
            // Friend endpoints never expose masked username_hint or raw usernames.
            Assert.True(data.GetProperty("entries")[0].GetProperty("username_hint").ValueKind == JsonValueKind.Null);
            Assert.DoesNotContain(SyntheticUsername, data.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticPassword, data.GetRawText(), StringComparison.Ordinal);
        }
        optedConnector.DefaultRequestHeaders.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        using (var denied = await optedConnector.PostAsJsonAsync(DesktopProtocol.Path + "/rpc/admin", usernameCall, HarnessJson.Options))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var forbidden = await Assert.ThrowsAsync<BusinessException>(() => Admin.GetKeyVaultUsernamesAsync(KeyVaultEntryCategories.WebsiteAccount));
            Assert.Equal(BusinessErrorCodes.Forbidden, forbidden.Code);
        }
        using var secretProbe = await optedConnector.GetAsync($"/api/v1/key-vault/entries/{siteEntry.EntryId}/secret");
        Assert.Equal(HttpStatusCode.NotFound, secretProbe.StatusCode);
        Assert.Equal(KeyVaultEntryCategories.General, general.Category);
        Assert.False(general.Consumable);
        Assert.True(siteEntry.Consumable);
        Assert.Equal(KeyVaultConsumptionStatuses.Supported, siteEntry.ConsumptionStatus);
        Assert.Equal([KeyVaultConsumerKeys.ReceiverBrowserLogin], siteEntry.SupportedConsumers);
    }

    [Fact]
    public async Task Migration_upgrade_from_add_key_vault_preserves_legacy_entries_secrets_grants_and_logs()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();

        var legacyEntryId = Guid.NewGuid();
        var legacyGrantId = Guid.NewGuid();
        var legacyUsageId = Guid.NewGuid();
        var legacyAuditId = Guid.NewGuid();
        var nowText = DateTimeOffset.UtcNow.AddMinutes(-5)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var protector = new KeyVaultSecretProtector(KeyVaultKeyPath);
        var encUser = protector.Protect(legacyEntryId, 1, "username", SyntheticUsername);
        var encPass = protector.Protect(legacyEntryId, 1, "password", SyntheticPassword);

        await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var context = new HarnessHubDbContext(
                new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

            Assert.False(context.Database.HasPendingModelChanges());

            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261129170000_AddKeyVault");

            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO key_vault_entries (
                        id, version, secret_version, display_name, account_label, kind, owner_kind,
                        owner_agent_id, created_by_principal_id, created_by_connector_id,
                        created_in_project_id, created_in_branch_id, description, allowed_purposes_json,
                        status, has_token, has_api_key, has_username, has_password, secret_hint, secret_health,
                        created_at, updated_at, rotated_at, revoked_at, deleted_at
                    ) VALUES (
                        @eid, 1, 1, 'Legacy Portal UP', 'legacy-acct', 'username_password', 'user',
                        NULL, 'desktop-admin', NULL, NULL, NULL, 'Pre-website legacy credential', '["portal"]',
                        'active', 0, 0, 1, 1, '••••••••', 'ok', @ts, @ts, NULL, NULL, NULL
                    );
                    INSERT INTO key_vault_secrets (entry_id, field_key, secret_version, ciphertext, updated_at)
                    VALUES (@eid, 'username', 1, @eu, @ts), (@eid, 'password', 1, @ep, @ts);
                    INSERT INTO key_vault_grants (
                        id, entry_id, version, agent_id, scope_kind, project_id, branch_id,
                        allowed_purposes_json, consumer_key, note, status, expires_at, created_at, updated_at, revoked_at
                    ) VALUES (
                        @gid, @eid, 1, @aid, 'any_authorized_session', NULL, NULL, '["portal"]', NULL, 'Legacy grant', 'active', NULL, @ts, @ts, NULL
                    );
                    INSERT INTO key_vault_usage_logs (
                        id, entry_id, entry_display_name_snapshot, credential_kind_snapshot, grant_id, secret_version,
                        consumer_key, agent_id, agent_display_name_snapshot, membership_id, connector_id,
                        project_id, project_name_snapshot, branch_id, native_session_ref, purpose, sanitized_note,
                        status, outcome_code, started_at, completed_at, expires_at, revoked_at
                    ) VALUES (
                        @uid, @eid, 'Legacy Portal UP', 'username_password', @gid, 1,
                        'legacy_consumer', @aid, 'Developer', NULL, NULL,
                        NULL, NULL, NULL, NULL, 'portal', 'Legacy usage', 'succeeded', 'ok', @ts, @ts, NULL, NULL
                    );
                    INSERT INTO key_vault_audit_logs (
                        id, entry_id, entry_display_name_snapshot, grant_id, usage_id, action, actor_kind,
                        actor_agent_id, actor_display_name_snapshot, target_agent_id, target_display_name_snapshot,
                        project_id, branch_id, purpose_snapshot, fixed_summary, sanitized_note, status, occurred_at
                    ) VALUES (
                        @auid, @eid, 'Legacy Portal UP', @gid, NULL, 'entry_created', 'user',
                        NULL, NULL, @aid, 'Developer', NULL, NULL, 'portal', 'Legacy created', NULL, 'active', @ts
                    );
                    """;
                cmd.Parameters.AddWithValue("@eid", legacyEntryId.ToString("D"));
                cmd.Parameters.AddWithValue("@gid", legacyGrantId.ToString("D"));
                cmd.Parameters.AddWithValue("@uid", legacyUsageId.ToString("D"));
                cmd.Parameters.AddWithValue("@auid", legacyAuditId.ToString("D"));
                cmd.Parameters.AddWithValue("@aid", world.Developer.Agent.AgentId.ToString("D"));
                cmd.Parameters.AddWithValue("@eu", encUser);
                cmd.Parameters.AddWithValue("@ep", encPass);
                cmd.Parameters.AddWithValue("@ts", nowText);
                await cmd.ExecuteNonQueryAsync();
            }

            await migrator.MigrateAsync();
        }

        var catalog = await Admin.GetKeyVaultCatalogAsync();
        Assert.Empty(catalog.WebsiteDomains);
        var legacy = Assert.Single(catalog.Entries, e => e.EntryId == legacyEntryId);
        Assert.Equal(KeyVaultEntryCategories.General, legacy.Category);
        Assert.Null(legacy.SiteDomain);
        Assert.Null(legacy.SiteOrigin);
        Assert.Null(legacy.UsernameHint);
        Assert.NotNull(legacy.LastUsedAt);
        Assert.True(legacy.HasUsername);
        Assert.True(legacy.HasPassword);
        var legacyGrant = Assert.Single(legacy.Grants);
        Assert.Null(legacyGrant.SiteOrigin);

        var usagePage = await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = legacyEntryId });
        var usageItem = Assert.Single(usagePage.Items);
        Assert.Equal(KeyVaultEntryCategories.General, usageItem.Category);
        Assert.Null(usageItem.SiteDomain);

        // Legacy entry refuses website site_origin mutation, yet still allows metadata update, rotation (decrypting old ciphertext), and friend read.
        var badAttach = await Assert.ThrowsAsync<BusinessException>(() => Admin.UpdateKeyVaultEntryAsync(legacy.EntryId,
            new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = legacy.Version,
                DisplayName = legacy.DisplayName,
                SiteOrigin = "https://example.com"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badAttach.Code);

        var rotated = (await Admin.RotateKeyVaultEntryAsync(legacy.EntryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = legacy.Version,
            ExpectedSecretVersion = legacy.SecretVersion,
            Note = "Post-migration rotation",
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Keep },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedPassword }
            }
        }, fixture.Options())).Data;
        Assert.Equal(2, rotated.SecretVersion);

        using var devHttp = fixture.CreateClient(world.Developer.Token);
        devHttp.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        devHttp.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
        var friendCatalog = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp, "/api/v1/key-vault/entries");
        Assert.Contains(friendCatalog!.Entries, e => e.EntryId == legacy.EntryId && e.Category == KeyVaultEntryCategories.General);
    }

    [Fact]
    public async Task Website_accounts_group_by_domain_support_multiple_accounts_and_reject_unsafe_origins()
    {
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var admin = remote.Create<IAdminService>();

        // Storage accepts public and intranet http(s) addresses; only malformed or ambiguous
        // origins stay rejected (scheme, path, query, fragment, userinfo, wildcard, trailing dot).
        var invalidOrigins = new[]
        {
            "",
            "javascript:alert(1)",
            "ftp://example.com",
            "https://*.example.com",
            "https://user:pass@example.com",
            "https://example.com/login",
            "https://example.com?next=dashboard",
            "https://example.com#frag",
            "https://evil.com\\@example.com",
            "https://example.com:80",
            "https://example.com."
        };

        foreach (var badOrigin in invalidOrigins)
        {
            var ex = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
                new CreateKeyVaultEntryCommand
                {
                    DisplayName = "Invalid Origin Test",
                    AccountLabel = "test-acct",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteOrigin = badOrigin,
                    Credentials = new()
                    {
                        Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                        Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                    }
                }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, ex.Code);
        }

        // Reject mismatched site_domain, unsupported kind, site_origin on general, and secret in origin/label.

        await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Spoofed Domain",
                AccountLabel = "test-acct",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteDomain = "github.com",
                SiteOrigin = "https://evil-phish.example",
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, fixture.Options()));

        await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Token Not Password",
                AccountLabel = "test-acct",
                Kind = KeyVaultCredentialKinds.Token,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://example.com",
                Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
            }, fixture.Options()));

        await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "General Cannot Bind Origin",
                AccountLabel = "test-acct",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.General,
                SiteOrigin = "https://example.com",
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, fixture.Options()));

        await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Username Leak In Origin",
                AccountLabel = "test-acct",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = $"https://{SyntheticUsername}.example.com",
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, fixture.Options()));

        // Create multiple dedicated accounts sharing one website domain/origin, plus non-443 port and IDN domain.
        var acct1 = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Example Primary",
            AccountLabel = "primary-ops",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://Example.COM/",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = "alice.bot@example.com" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        var acct2 = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Example QA Readonly",
            AccountLabel = "qa-readonly",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://example.com:443",
            SiteDomain = "EXAMPLE.COM",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = "ops" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticRotatedPassword }
            }
        }, fixture.Options())).Data;
        var acct3 = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Example Alt Port",
            AccountLabel = "admin-8443",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://example.com:8443",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_port" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        var acctIdn = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "IDN Portal",
            AccountLabel = "idn-main",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://例子.测试",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_idn" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;

        // Same-domain duplicate account_label (case-insensitive) must reject on create and update, even across origins on the same domain.
        var dupCreate = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.CreateKeyVaultEntryAsync(
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Duplicate Label On Same Domain",
                AccountLabel = "PRIMARY-OPS",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://example.com:8443",
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_dup" },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, dupCreate.Code);

        var dupUpdate = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.UpdateKeyVaultEntryAsync(
            acct2.EntryId,
            new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = acct2.Version,
                DisplayName = acct2.DisplayName,
                AccountLabel = "Primary-Ops",
                AllowedPurposes = acct2.AllowedPurposes
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, dupUpdate.Code);

        Assert.Equal("example.com", acct1.SiteDomain);
        Assert.Equal("https://example.com", acct1.SiteOrigin);
        Assert.Equal("a••••@••••", acct1.UsernameHint);
        Assert.Null(acct1.LastUsedAt);
        Assert.Equal("example.com", acct2.SiteDomain);
        Assert.Equal("https://example.com", acct2.SiteOrigin);
        Assert.Equal("••••", acct2.UsernameHint);
        Assert.Equal("example.com", acct3.SiteDomain);
        Assert.Equal("https://example.com:8443", acct3.SiteOrigin);
        Assert.Equal("s••••t", acct3.UsernameHint);
        Assert.Equal("xn--fsqu00a.xn--0zwm56d", acctIdn.SiteDomain);
        Assert.Equal("https://xn--fsqu00a.xn--0zwm56d", acctIdn.SiteOrigin);

        var catalog = await admin.GetKeyVaultCatalogAsync();
        Assert.Equal(2, catalog.WebsiteDomains.Count);
        var exampleGroup = Assert.Single(catalog.WebsiteDomains, d => d.SiteDomain == "example.com");
        Assert.Equal(3, exampleGroup.TotalAccounts);
        Assert.Equal(3, exampleGroup.ActiveAccounts);
        Assert.Null(exampleGroup.LatestUsedAt);
        Assert.Equal(["https://example.com", "https://example.com:8443"], exampleGroup.Origins);
        Assert.Contains(acct1.EntryId, exampleGroup.EntryIds);
        Assert.Contains(acct2.EntryId, exampleGroup.EntryIds);
        Assert.Contains(acct3.EntryId, exampleGroup.EntryIds);

        var catalogJson = JsonSerializer.Serialize(catalog, HarnessJson.Options);
        Assert.DoesNotContain("alice.bot@example.com", catalogJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SyntheticUsername, catalogJson, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticPassword, catalogJson, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticRotatedPassword, catalogJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Website_accounts_accept_intranet_http_and_generate_labels_for_compact_editor()
    {
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var admin = remote.Create<IAdminService>();

        CreateKeyVaultEntryCommand Compact(string origin, string displayName) => new()
        {
            DisplayName = displayName,
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = origin,
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        };

        // The compact editor only sends address, name and credentials: same site + same display name
        // still produces two independent accounts with distinct generated labels.
        var first = (await admin.CreateKeyVaultEntryAsync(Compact("https://portal.example.com", "公司后台"), fixture.Options())).Data;
        var second = (await admin.CreateKeyVaultEntryAsync(Compact("https://portal.example.com/", "公司后台"), fixture.Options())).Data;
        Assert.StartsWith("acct-", first.AccountLabel, StringComparison.Ordinal);
        Assert.StartsWith("acct-", second.AccountLabel, StringComparison.Ordinal);
        Assert.NotEqual(first.AccountLabel, second.AccountLabel);
        Assert.Equal("portal.example.com", first.SiteDomain);

        // Intranet HTTP is storable; it is a grouping/display key, not a browsing or autofill grant.
        var intranet = (await admin.CreateKeyVaultEntryAsync(Compact("http://192.168.10.24:8080", "内网运维"), fixture.Options())).Data;
        Assert.Equal("http://192.168.10.24:8080", intranet.SiteOrigin);
        Assert.Equal("192.168.10.24", intranet.SiteDomain);
        var local = (await admin.CreateKeyVaultEntryAsync(Compact("http://localhost:7001", "本地调试"), fixture.Options())).Data;
        Assert.Equal("http://localhost:7001", local.SiteOrigin);

        // Omitting account_label on update keeps the generated value instead of clearing it.
        var updated = (await admin.UpdateKeyVaultEntryAsync(first.EntryId, new UpdateKeyVaultEntryCommand
        {
            ExpectedVersion = first.Version,
            DisplayName = first.DisplayName
        }, fixture.Options())).Data;
        Assert.Equal(first.AccountLabel, updated.AccountLabel);

        // An editor that echoes site_domain without site_origin must still save the intranet account.
        var intranetUpdated = (await admin.UpdateKeyVaultEntryAsync(intranet.EntryId, new UpdateKeyVaultEntryCommand
        {
            ExpectedVersion = intranet.Version,
            DisplayName = "内网运维（已改名）",
            SiteDomain = "192.168.10.24"
        }, fixture.Options())).Data;
        Assert.Equal("http://192.168.10.24:8080", intranetUpdated.SiteOrigin);
        Assert.Equal(intranet.AccountLabel, intranetUpdated.AccountLabel);

        // Storage never becomes an autofill permission: granting an intranet HTTP account is refused.
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var grantErr = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.SaveKeyVaultGrantAsync(
            intranet.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, grantErr.Code);

        var catalog = await admin.GetKeyVaultCatalogAsync();
        var intranetGroup = Assert.Single(catalog.WebsiteDomains, d => d.SiteDomain == "192.168.10.24");
        Assert.Equal(["http://192.168.10.24:8080"], intranetGroup.Origins);
        var exampleGroup = Assert.Single(catalog.WebsiteDomains, d => d.SiteDomain == "portal.example.com");
        Assert.Equal(2, exampleGroup.TotalAccounts);
        Assert.Contains(first.EntryId, exampleGroup.EntryIds);
        Assert.Contains(second.EntryId, exampleGroup.EntryIds);
    }

    [Fact]
    public async Task Website_accounts_enforce_origin_pinned_grants_origin_change_revocation_and_friend_isolation()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: true);
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var admin = remote.Create<IAdminService>();

        var appGranted = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "App Org Granted",
            AccountLabel = "dev-bot",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://app.example.org",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        var appHidden = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "App Org Admin Only",
            AccountLabel = "root-admin",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://app.example.org",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_admin" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        var otherSite = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "Other Site Reviewer",
            AccountLabel = "reviewer-bot",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://other.example.org",
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new()
            {
                Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_rev" },
                Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;
        var generalEntry = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = "General Token",
            Kind = KeyVaultCredentialKinds.Token,
            AllowedPurposes = ["ci"],
            Credentials = new() { Token = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken } }
        }, fixture.Options())).Data;

        // Cross-origin grant or site_origin on general grant rejects cleanly.
        var badOriginGrant = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.SaveKeyVaultGrantAsync(
            appGranted.EntryId,
            new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = world.Project.ProjectId,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                SiteOrigin = "https://other.example.org"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badOriginGrant.Code);

        var badGeneralGrant = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => admin.SaveKeyVaultGrantAsync(
            generalEntry.EntryId,
            new SaveKeyVaultGrantCommand
            {
                AgentId = world.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = world.Project.ProjectId,
                AllowedPurposes = ["ci"],
                SiteOrigin = "https://app.example.org"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badGeneralGrant.Code);

        // Bind Developer to appGranted in Project 1 / ActiveBranchId, and Reviewer to otherSite.
        var grantSaved = (await admin.SaveKeyVaultGrantAsync(appGranted.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Branch,
            ProjectId = world.Project.ProjectId,
            BranchId = world.Project.ActiveBranchId,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            SiteOrigin = "https://APP.EXAMPLE.ORG:443/"
        }, fixture.Options())).Data;
        var devGrant = Assert.Single(grantSaved.Grants);
        Assert.Equal("https://app.example.org", devGrant.SiteOrigin);

        await admin.SaveKeyVaultGrantAsync(otherSite.EntryId, new SaveKeyVaultGrantCommand
        {
            AgentId = world.Reviewer!.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.Project,
            ProjectId = world.Project.ProjectId,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin]
        }, fixture.Options());

        // Developer sees strictly appGranted and its single entry in WebsiteDomains (neither appHidden nor otherSite leaks).
        using var devHttp = fixture.CreateClient(world.Developer.Token);
        devHttp.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        devHttp.DefaultRequestHeaders.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);

        var devCatalog = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}");
        var visible = Assert.Single(devCatalog!.Entries);
        Assert.Equal(appGranted.EntryId, visible.EntryId);
        Assert.Equal("https://app.example.org", visible.SiteOrigin);
        Assert.Null(visible.UsernameHint);
        Assert.Null(visible.LastUsedAt);
        var devGroup = Assert.Single(devCatalog.WebsiteDomains);
        Assert.Equal("app.example.org", devGroup.SiteDomain);
        Assert.Equal(1, devGroup.TotalAccounts);
        Assert.Equal(1, devGroup.GrantedFriendsCount);
        Assert.Null(devGroup.LatestUsedAt);
        Assert.Equal([appGranted.EntryId], devGroup.EntryIds);
        Assert.Equal("s••••e", appGranted.UsernameHint);

        // Metadata read must not advance last_used_at.
        var afterReadEntry = await admin.GetKeyVaultEntryAsync(appGranted.EntryId);
        Assert.Null(afterReadEntry.LastUsedAt);

        var domainFiltered = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}&category=website_account&site_domain=app.example.org");
        Assert.Single(domainFiltered!.Entries);

        var otherDomainFiltered = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}&site_domain=other.example.org");
        Assert.Empty(otherDomainFiltered!.Entries);
        Assert.Empty(otherDomainFiltered.WebsiteDomains);

        using var hiddenResp = await devHttp.GetAsync(
            $"/api/v1/key-vault/entries/{appHidden.EntryId}?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}");
        Assert.Equal(HttpStatusCode.NotFound, hiddenResp.StatusCode);

        // Developer can submit a website_account entry (starts pending_approval) and update its label while origin remains immutable.
        var submitted = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Post, "/api/v1/key-vault/entries",
            new CreateKeyVaultEntryCommand
            {
                DisplayName = "Friend Portal Draft",
                AccountLabel = "contrib-bot",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://contrib.example.org",
                ProjectId = world.Project.ProjectId,
                BranchId = world.Project.ActiveBranchId,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_friend" },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, "kv-web-submit-1");
        Assert.Equal(HttpStatusCode.OK, submitted.Status);
        Assert.Equal(KeyVaultEntryStatuses.PendingApproval, submitted.Result!.Data.Status);
        Assert.Equal("https://contrib.example.org", submitted.Result.Data.SiteOrigin);

        var friendEdited = await PostCommandAsync<KeyVaultEntryView>(devHttp, HttpMethod.Patch,
            $"/api/v1/key-vault/entries/{submitted.Result.Data.EntryId}",
            new UpdateKeyVaultEntryMetadataCommand
            {
                ExpectedVersion = submitted.Result.Data.Version,
                DisplayName = "Friend Portal Draft Renamed",
                AccountLabel = "contrib-bot-v2",
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin]
            }, "kv-web-patch-1");
        Assert.Equal(HttpStatusCode.OK, friendEdited.Status);
        Assert.Equal("https://contrib.example.org", friendEdited.Result!.Data.SiteOrigin);

        var approvedContrib = (await admin.ApproveKeyVaultEntryAsync(submitted.Result.Data.EntryId, new ApproveKeyVaultEntryCommand
        {
            ExpectedVersion = friendEdited.Result.Data.Version
        }, fixture.Options())).Data;
        Assert.Equal(KeyVaultEntryStatuses.Active, approvedContrib.Status);
        Assert.Equal("https://contrib.example.org", approvedContrib.SiteOrigin);

        // Admin changing appGranted's site_origin immediately revokes existing grants bound to the old origin!
        var updatedEntry = (await admin.UpdateKeyVaultEntryAsync(appGranted.EntryId, new UpdateKeyVaultEntryCommand
        {
            ExpectedVersion = grantSaved.Version,
            DisplayName = appGranted.DisplayName,
            AccountLabel = appGranted.AccountLabel,
            SiteOrigin = "https://v2.example.org",
            AllowedPurposes = appGranted.AllowedPurposes
        }, fixture.Options())).Data;
        Assert.Equal("v2.example.org", updatedEntry.SiteDomain);
        Assert.Equal("https://v2.example.org", updatedEntry.SiteOrigin);
        var revokedOldGrant = Assert.Single(updatedEntry.Grants);
        Assert.Equal(KeyVaultGrantStatuses.Revoked, revokedOldGrant.Status);
        Assert.Equal("https://app.example.org", revokedOldGrant.SiteOrigin);

        var afterOriginChange = await GetDataAsync<KeyVaultFriendCatalogView>(devHttp,
            $"/api/v1/key-vault/entries?project_id={world.Project.ProjectId}&branch_id={world.Project.ActiveBranchId}&category=website_account");
        Assert.Single(afterOriginChange!.Entries); // only the developer-created contrib.example.org account remains visible
        Assert.DoesNotContain(afterOriginChange.Entries, e => e.EntryId == appGranted.EntryId);

        // Usage & Audit query filters support category, site_domain, site_origin snapshots.
        var auditForOldOrigin = await admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery
        {
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = "https://app.example.org",
            Action = KeyVaultAuditActions.GrantRevoked
        });
        var revokedAudit = Assert.Single(auditForOldOrigin.Items);
        Assert.Equal("site_origin_changed", revokedAudit.SanitizedNote);
        Assert.Equal("app.example.org", revokedAudit.SiteDomainSnapshot);
        Assert.Equal("https://app.example.org", revokedAudit.SiteOriginSnapshot);

        // Trusted execution records last_used_at / latest_used_at only on non-denied executions.
        var consumer = new TestKeyVaultConsumer();
        var execDir = Path.Combine(tempRoot, "web-exec");
        await using var execFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.DecisionSecretKeyFile = Path.Combine(execDir, "decision.key");
                options.KeyVaultSecretKeyFile = Path.Combine(execDir, "kv.key");
                services.AddSingleton<IKeyVaultConsumer>(consumer);
            }
        };
        await execFixture.InitializeAsync();
        try
        {
            var execWorld = await execFixture.CreateWorldAsync();
            var execAdmin = execFixture.GetService<IAdminService>();
            var kvService = execFixture.GetService<KeyVaultService>();
            var accessor = execFixture.GetService<IPrincipalAccessor>();
            var devPrincipal = await execFixture.GetService<IConnectorAuthenticator>()
                .AuthenticateAsync(execWorld.Developer.Token, CancellationToken.None);

            var execSite = (await execAdmin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Exec Site",
                AccountLabel = "exec-acct",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://exec.example.org",
                AllowedPurposes = ["ci_sync"],
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, execFixture.Options())).Data;
            await execAdmin.SaveKeyVaultGrantAsync(execSite.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = execWorld.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = execWorld.Project.ProjectId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer"
            }, execFixture.Options());

            using (accessor.Push(devPrincipal))
            {
                await Assert.ThrowsAsync<BusinessException>(() => kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = execSite.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "deploy_prod",
                    ProjectId = execWorld.Project.ProjectId
                }));
            }
            Assert.Null((await execAdmin.GetKeyVaultEntryAsync(execSite.EntryId)).LastUsedAt);

            using (accessor.Push(devPrincipal))
            {
                var ok = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = execSite.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = execWorld.Project.ProjectId
                });
                Assert.Equal(KeyVaultUsageStatuses.Succeeded, ok.Status);
            }

            var execCatalog = await execAdmin.GetKeyVaultCatalogAsync();
            var usedEntry = Assert.Single(execCatalog.Entries, e => e.EntryId == execSite.EntryId);
            Assert.NotNull(usedEntry.LastUsedAt);
            var usedDomain = Assert.Single(execCatalog.WebsiteDomains, d => d.SiteDomain == "exec.example.org");
            Assert.Equal(usedEntry.LastUsedAt, usedDomain.LatestUsedAt);

            var execSiteB = (await execAdmin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Exec Site Second Account",
                AccountLabel = "exec-acct-b",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://exec.example.org",
                AllowedPurposes = ["ci_sync"],
                Credentials = new()
                {
                    Username = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername + "_b" },
                    Password = new() { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, execFixture.Options())).Data;
            await execAdmin.SaveKeyVaultGrantAsync(execSiteB.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = execWorld.Developer.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = execWorld.Project.ProjectId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "test_consumer"
            }, execFixture.Options());
            using (accessor.Push(devPrincipal))
            {
                var okB = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = execSiteB.EntryId,
                    ConsumerKey = "test_consumer",
                    Purpose = "ci_sync",
                    ProjectId = execWorld.Project.ProjectId
                });
                Assert.Equal(KeyVaultUsageStatuses.Succeeded, okB.Status);
            }

            var siteUsage = await execAdmin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
            {
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://exec.example.org",
                Status = KeyVaultUsageStatuses.Succeeded
            });
            Assert.Equal(2, siteUsage.Items.Count);
            Assert.Contains(siteUsage.Items, item => item.EntryId == execSite.EntryId);
            Assert.Contains(siteUsage.Items, item => item.EntryId == execSiteB.EntryId);
            Assert.All(siteUsage.Items, item =>
            {
                Assert.Equal("exec.example.org", item.SiteDomain);
                Assert.Equal("https://exec.example.org", item.SiteOrigin);
            });

            var accountUsage = await execAdmin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
            {
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = "https://exec.example.org",
                EntryId = execSite.EntryId,
                Status = KeyVaultUsageStatuses.Succeeded
            });
            var usageRow = Assert.Single(accountUsage.Items);
            Assert.Equal(execSite.EntryId, usageRow.EntryId);
            Assert.Equal("exec.example.org", usageRow.SiteDomain);
            Assert.Equal("https://exec.example.org", usageRow.SiteOrigin);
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
