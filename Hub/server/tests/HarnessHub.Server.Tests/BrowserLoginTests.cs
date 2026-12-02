using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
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
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BrowserLoginTests : IAsyncLifetime
{
    private const string PortalOrigin = "https://portal.example.com";
    private const string PortalLoginUrl = "https://portal.example.com/login";
    private const string SyntheticUsername = "synthetic_browser_login_alice";
    private const string SyntheticPassword = "SYNTHETIC_BROWSER_PASS_777_Zebra";
    private const string SyntheticToken = "SYNTHETIC_GENERAL_TOKEN_333_Mango";

    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(), "harnesshub-browser-login-tests", Guid.NewGuid().ToString("N"));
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
    public async Task ConnectorView_receiver_installation_id_and_grant_device_bindings_validation()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: true);
        var dev = world.Developer;
        var primaryInstall = Guid.NewGuid();
        var primaryInstance = Guid.NewGuid();
        await RenewLeaseAsync(dev.Client, primaryInstall, primaryInstance, seq: 1);
        await SyncEndpointProfileAsync(dev.Client, primaryInstall, primaryInstance, "Primary Workstation");

        var paired2 = await CreatePairedDeviceAsync(dev.Agent.AgentId, world.Team.TeamId, "Secondary Laptop");
        var beforeUnpaired = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors.Select(c => c.ConnectorId).ToHashSet();
        _ = (await Admin.IssueReceiverPairingAsync(dev.Agent.AgentId, fixture.Options())).Data;
        var unpairedConnectorId = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors
            .Single(c => c.AgentId == dev.Agent.AgentId && !beforeUnpaired.Contains(c.ConnectorId)).ConnectorId;
        var revPaired = await CreatePairedDeviceAsync(dev.Agent.AgentId, world.Team.TeamId, "Revoked Device");
        await Admin.RevokeConnectorAsync(revPaired.ConnectorId, fixture.Options());
        revPaired.Client.Dispose();

        // 1. Desktop RPC WITH WebsiteAccounts (ffd8e85 level) WITHOUT DeviceBindings header omits receiver_installation_id.
        using (var legacyConnectorsRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetTeamConnectorsAsync),
            [JsonSerializer.SerializeToElement(world.Team.TeamId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            Assert.Equal(HttpStatusCode.OK, legacyConnectorsRes.StatusCode);
            using var doc = JsonDocument.Parse(await legacyConnectorsRes.Content.ReadAsStringAsync());
            var arr = doc.RootElement.GetProperty("connectors").EnumerateArray().ToList();
            Assert.All(arr, item => Assert.False(item.TryGetProperty("receiver_installation_id", out _)));
        }

        // 2. Desktop RPC WITH KeyVaultDeviceBindingsHeader returns exact receiver_installation_id.
        using (var optedConnectorsRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetTeamConnectorsAsync),
            [JsonSerializer.SerializeToElement(world.Team.TeamId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: true))
        {
            Assert.Equal(HttpStatusCode.OK, optedConnectorsRes.StatusCode);
            using var doc = JsonDocument.Parse(await optedConnectorsRes.Content.ReadAsStringAsync());
            var byId = doc.RootElement.GetProperty("connectors").EnumerateArray()
                .ToDictionary(c => c.GetProperty("connector_id").GetGuid());
            Assert.Equal(primaryInstall, byId[dev.Connector.ConnectorId].GetProperty("receiver_installation_id").GetGuid());
            Assert.Equal(paired2.InstallationId, byId[paired2.ConnectorId].GetProperty("receiver_installation_id").GetGuid());
        }

        // 3. Create & approve website_account entry.
        var entry = await CreateApprovedPortalEntryAsync("Portal Account");

        // 4. Reject unpaired, revoked, and foreign-agent connector IDs when saving device-bound grant.
        var unpairedEx = await Assert.ThrowsAsync<BusinessException>(() => Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(dev.Agent.AgentId, [unpairedConnectorId]), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, unpairedEx.Code);

        var revokedEx = await Assert.ThrowsAsync<BusinessException>(() => Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(dev.Agent.AgentId, [revPaired.ConnectorId]), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, revokedEx.Code);

        var foreignEx = await Assert.ThrowsAsync<BusinessException>(() => Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(dev.Agent.AgentId, [world.Reviewer!.Connector.ConnectorId]), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, foreignEx.Code);

        // 5. Save valid deduped device bindings and confirm legacy RPC omits device_bindings while opted RPC returns them.
        var saved = (await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(dev.Agent.AgentId, [dev.Connector.ConnectorId, paired2.ConnectorId, dev.Connector.ConnectorId]),
            fixture.Options())).Data;
        var grant = Assert.Single(saved.Grants);
        Assert.Equal(2, grant.DeviceBindings.Count);
        Assert.Contains(grant.DeviceBindings, d => d.ConnectorId == dev.Connector.ConnectorId && d.InstallationId == primaryInstall && d.DisplayName == "Primary Workstation");
        Assert.Contains(grant.DeviceBindings, d => d.ConnectorId == paired2.ConnectorId && d.InstallationId == paired2.InstallationId && d.DisplayName == "Secondary Laptop");

        using (var legacyEntryRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultEntryAsync),
            [JsonSerializer.SerializeToElement(entry.EntryId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            Assert.Equal(HttpStatusCode.OK, legacyEntryRes.StatusCode);
            using var doc = JsonDocument.Parse(await legacyEntryRes.Content.ReadAsStringAsync());
            var grantJson = Assert.Single(doc.RootElement.GetProperty("grants").EnumerateArray());
            Assert.Equal(PortalOrigin, grantJson.GetProperty("site_origin").GetString());
            Assert.False(grantJson.TryGetProperty("device_bindings", out _));
        }

        using (var optedEntryRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultEntryAsync),
            [JsonSerializer.SerializeToElement(entry.EntryId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: true))
        {
            Assert.Equal(HttpStatusCode.OK, optedEntryRes.StatusCode);
            using var doc = JsonDocument.Parse(await optedEntryRes.Content.ReadAsStringAsync());
            var grantJson = Assert.Single(doc.RootElement.GetProperty("grants").EnumerateArray());
            Assert.Equal(2, grantJson.GetProperty("device_bindings").GetArrayLength());
        }

        paired2.Client.Dispose();
    }

    [Fact]
    public async Task Legacy_grant_without_device_bindings_preserves_general_execution_and_denies_browser_login()
    {
        var kvFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.DecisionSecretKeyFile = Path.Combine(tempRoot, "kv-gen", "decision.key");
                options.KeyVaultSecretKeyFile = Path.Combine(tempRoot, "kv-gen", "vault.key");
                services.AddSingleton<IKeyVaultConsumer>(new DummyGeneralConsumer());
            }
        };
        await kvFixture.InitializeAsync();
        try
        {
            var admin = kvFixture.GetService<IAdminService>();
            var kvService = kvFixture.GetService<KeyVaultService>();
            var accessor = kvFixture.GetService<IPrincipalAccessor>();
            var auth = kvFixture.GetService<IConnectorAuthenticator>();
            var world = await kvFixture.CreateWorldAsync(includeReviewer: false);
            var dev = world.Developer;

            // General token entry without device bindings still executes cleanly.
            var genApproved = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Legacy Token",
                Kind = KeyVaultCredentialKinds.Token,
                Category = KeyVaultEntryCategories.General,
                AllowedPurposes = ["ci_sync"],
                Credentials = new KeyVaultCredentialsDraft
                {
                    Token = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = SyntheticToken }
                }
            }, kvFixture.Options())).Data;
            await admin.SaveKeyVaultGrantAsync(genApproved.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = dev.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = world.Project.ProjectId,
                AllowedPurposes = ["ci_sync"],
                ConsumerKey = "general_dummy"
            }, kvFixture.Options());

            var devPrincipal = await auth.AuthenticateAsync(dev.Token, CancellationToken.None);
            using (accessor.Push(devPrincipal!))
            {
                var ok = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
                {
                    EntryId = genApproved.EntryId,
                    ConsumerKey = "general_dummy",
                    Purpose = "ci_sync",
                    ProjectId = world.Project.ProjectId
                });
                Assert.Equal(KeyVaultUsageStatuses.Succeeded, ok.Status);
            }

            // Website account grant WITHOUT device_bindings fails browser_login with device_not_authorized.
            var setup = await SetupBrowserSessionAsync(kvFixture, world);
            var siteApproved = (await admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
            {
                DisplayName = "Legacy Portal Account",
                AccountLabel = "alice",
                Kind = KeyVaultCredentialKinds.UsernamePassword,
                Category = KeyVaultEntryCategories.WebsiteAccount,
                SiteOrigin = PortalOrigin,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                Credentials = new KeyVaultCredentialsDraft
                {
                    Username = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                    Password = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
                }
            }, kvFixture.Options())).Data;
            await admin.SaveKeyVaultGrantAsync(siteApproved.EntryId, new SaveKeyVaultGrantCommand
            {
                AgentId = dev.Agent.AgentId,
                ScopeKind = KeyVaultScopeKinds.Project,
                ProjectId = world.Project.ProjectId,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                SiteOrigin = PortalOrigin
            }, kvFixture.Options());

            using var ws = await ConnectReceiverWsAsync(kvFixture, setup);
            await SendHelloAsync(ws, setup);
            _ = await ReceiveTextWsAsync(ws); // welcome

            using var resp = await dev.Client.PostAsJsonAsync(
                $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
                new BrowserLoginRequest
                {
                    MembershipId = setup.MembershipId,
                    ReceiverInstanceId = setup.InstanceId,
                    Generation = setup.Generation,
                    BranchId = setup.BranchId,
                    PreviewId = setup.PreviewId,
                    EntryId = siteApproved.EntryId,
                    SiteOrigin = PortalOrigin
                }, HarnessJson.Options);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

            var usages = await admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = siteApproved.EntryId });
            var deniedUsage = Assert.Single(usages.Items);
            Assert.Equal(KeyVaultUsageStatuses.Denied, deniedUsage.Status);
            Assert.Equal("device_not_authorized", deniedUsage.OutcomeCode);
            Assert.Equal(dev.Connector.ConnectorId, deniedUsage.DeviceConnectorId);
            Assert.Equal(setup.InstallationId, deniedUsage.DeviceInstallationId);
            Assert.Equal("Primary Receiver", deniedUsage.DeviceDisplayName);
        }
        finally
        {
            await kvFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Direct_execute_for_receiver_browser_login_without_prepare_is_blocked()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var entry = await CreateApprovedPortalEntryAsync("Direct Exec Check");
        await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]), fixture.Options());

        var kvService = fixture.GetService<KeyVaultService>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        var auth = fixture.GetService<IConnectorAuthenticator>();
        var principal = await auth.AuthenticateAsync(world.Developer.Token, CancellationToken.None);

        using (accessor.Push(principal!))
        {
            var result = await kvService.ExecuteWithCredentialAsync(new KeyVaultConsumeRequest
            {
                EntryId = entry.EntryId,
                ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                Purpose = KeyVaultWebsitePurposes.BrowserLogin,
                ProjectId = world.Project.ProjectId,
                BranchId = setup.BranchId
            });
            Assert.Equal(KeyVaultUsageStatuses.Failed, result.Status);
            Assert.Equal("browser_login_prepare_required", result.OutcomeCode);
        }

        AssertNoSecretLeaked(fixture.Logs.Lines);
    }

    [Fact]
    public async Task Browser_login_two_step_succeeds_updates_last_used_records_device_audit_and_leaks_no_secrets()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var entry = await CreateApprovedPortalEntryAsync("Portal Main Account");
        await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]), fixture.Options());

        using var ws = await ConnectReceiverWsAsync(fixture, setup);
        await SendHelloAsync(ws, setup);
        using var welcome = JsonDocument.Parse(await ReceiveTextWsAsync(ws));
        Assert.Equal("welcome", welcome.RootElement.GetProperty("type").GetString());

        var receiverTask = Task.Run(async () =>
        {
            using var prepDoc = JsonDocument.Parse(await ReceiveTextWsAsync(ws));
            var prepRoot = prepDoc.RootElement;
            Assert.Equal("browser_login_prepare", prepRoot.GetProperty("type").GetString());
            var prepRaw = prepRoot.GetRawText();
            Assert.DoesNotContain(SyntheticUsername, prepRaw, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticPassword, prepRaw, StringComparison.Ordinal);
            var usageId = prepRoot.GetProperty("usage_id").GetGuid();
            var controlRev = prepRoot.GetProperty("control_revision").GetInt32();
            Assert.Equal(PortalOrigin, prepRoot.GetProperty("site_origin").GetString());

            await SendJsonWsAsync(ws, new
            {
                type = "browser_login_prepared",
                usage_id = usageId,
                preview_id = setup.PreviewId,
                ready = true,
                page_generation = 4,
                control_revision = controlRev,
                controller = BrowserPreviewControllers.Agent,
                document_origin = PortalOrigin,
                form_origin = PortalOrigin,
                has_password_field = true,
                has_cross_origin_iframe = false
            });

            using var loginReqDoc = JsonDocument.Parse(await ReceiveTextWsAsync(ws));
            var reqRoot = loginReqDoc.RootElement;
            Assert.Equal("login_request", reqRoot.GetProperty("type").GetString());
            Assert.Equal(usageId, reqRoot.GetProperty("usage_id").GetGuid());
            Assert.Equal(setup.PreviewId, reqRoot.GetProperty("preview_id").GetGuid());
            Assert.Equal(PortalOrigin, reqRoot.GetProperty("site_origin").GetString());
            Assert.Equal(PortalOrigin, reqRoot.GetProperty("document_origin_expected").GetString());
            Assert.Equal(PortalOrigin, reqRoot.GetProperty("form_origin_expected").GetString());
            Assert.Equal(4, reqRoot.GetProperty("page_generation_expected").GetInt64());
            Assert.Equal(controlRev, reqRoot.GetProperty("control_revision_expected").GetInt32());
            Assert.Equal(SyntheticUsername, reqRoot.GetProperty("username").GetString());
            Assert.Equal(SyntheticPassword, reqRoot.GetProperty("secret").GetString());

            await SendJsonWsAsync(ws, new
            {
                type = "login_result",
                usage_id = usageId,
                preview_id = setup.PreviewId,
                status = "succeeded",
                actual_origin = PortalOrigin
            });
        });

        using var httpResp = await world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin,
                NativeSessionRef = "nav-session-77"
            }, HarnessJson.Options);
        await receiverTask;

        var httpBody = await httpResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, httpResp.StatusCode);
        AssertNoSecretLeaked([httpBody]);

        using var httpDoc = JsonDocument.Parse(httpBody);
        var loginResult = httpDoc.RootElement.GetProperty("data").Deserialize<BrowserLoginResult>(HarnessJson.Options)!;
        Assert.Equal(KeyVaultUsageStatuses.Succeeded, loginResult.Status);
        Assert.Equal("filled", loginResult.OutcomeCode);
        Assert.NotNull(loginResult.SafeSummary);
        Assert.Contains("Filled", loginResult.SafeSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("submit", loginResult.SafeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PortalOrigin, loginResult.SiteOrigin);
        Assert.Equal(PortalOrigin, loginResult.ActualOrigin);

        var updatedEntry = await Admin.GetKeyVaultEntryAsync(entry.EntryId);
        Assert.NotNull(updatedEntry.LastUsedAt);

        var usages = await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        var usage = Assert.Single(usages.Items);
        Assert.Equal(loginResult.UsageId, usage.UsageId);
        Assert.Equal(KeyVaultUsageStatuses.Succeeded, usage.Status);
        Assert.Equal("filled", usage.OutcomeCode);
        Assert.Equal(KeyVaultConsumerKeys.ReceiverBrowserLogin, usage.ConsumerKey);
        Assert.Equal("nav-session-77", usage.NativeSessionRef);
        Assert.Equal(world.Developer.Connector.ConnectorId, usage.DeviceConnectorId);
        Assert.Equal(setup.InstallationId, usage.DeviceInstallationId);
        Assert.Equal("Primary Receiver", usage.DeviceDisplayName);

        var logs = await Admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.Contains(logs.Items, a =>
            a.Action == KeyVaultAuditActions.UsageSucceeded &&
            a.UsageId == loginResult.UsageId &&
            a.DeviceConnectorId == world.Developer.Connector.ConnectorId &&
            a.DeviceInstallationId == setup.InstallationId &&
            a.DeviceDisplayName == "Primary Receiver");

        // Verify device fields are returned via desktop RPC with KeyVaultDeviceBindingsHeader and omitted for ffd8e85 (WebsiteAccounts only).
        using (var legacyUsageRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync),
            [JsonSerializer.SerializeToElement(new KeyVaultAuditQuery { EntryId = entry.EntryId }, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await legacyUsageRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, legacyUsageRes.StatusCode);
            using var doc = JsonDocument.Parse(body);
            var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(PortalOrigin, item.GetProperty("site_origin").GetString());
            Assert.False(item.TryGetProperty("device_connector_id", out _));
            Assert.False(item.TryGetProperty("device_installation_id", out _));
            Assert.False(item.TryGetProperty("device_display_name", out _));
        }

        using (var optedUsageRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync),
            [JsonSerializer.SerializeToElement(new KeyVaultAuditQuery { EntryId = entry.EntryId }, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: true))
        {
            var body = await optedUsageRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, optedUsageRes.StatusCode);
            AssertNoSecretLeaked([body]);
            using var doc = JsonDocument.Parse(body);
            var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(world.Developer.Connector.ConnectorId, item.GetProperty("device_connector_id").GetGuid());
            Assert.Equal(setup.InstallationId, item.GetProperty("device_installation_id").GetGuid());
            Assert.Equal("Primary Receiver", item.GetProperty("device_display_name").GetString());
        }

        AssertNoSecretLeaked(fixture.Logs.Lines);
    }

    [Fact]
    public async Task Browser_login_requires_verified_actual_origin_on_succeeded_result()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var entry = await CreateApprovedPortalEntryAsync("Missing ActualOrigin Guard");
        await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]), fixture.Options());

        using var ws = await ConnectReceiverWsAsync(fixture, setup);
        await SendHelloAsync(ws, setup);
        _ = await ReceiveTextWsAsync(ws); // welcome

        var receiverTask = Task.Run(async () =>
        {
            using var prepDoc = JsonDocument.Parse(await ReceiveTextWsAsync(ws));
            var usageId = prepDoc.RootElement.GetProperty("usage_id").GetGuid();
            var controlRev = prepDoc.RootElement.GetProperty("control_revision").GetInt32();
            await SendJsonWsAsync(ws, new
            {
                type = "browser_login_prepared",
                usage_id = usageId,
                preview_id = setup.PreviewId,
                ready = true,
                page_generation = 2,
                control_revision = controlRev,
                controller = BrowserPreviewControllers.Agent,
                document_origin = PortalOrigin,
                form_origin = PortalOrigin,
                has_password_field = true,
                has_cross_origin_iframe = false
            });
            _ = JsonDocument.Parse(await ReceiveTextWsAsync(ws)); // login_request
            await SendJsonWsAsync(ws, new
            {
                type = "login_result",
                usage_id = usageId,
                preview_id = setup.PreviewId,
                status = "succeeded",
                outcome_code = "filled"
                // actual_origin intentionally omitted
            });
        });

        using var resp = await world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options);
        await receiverTask;

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertNoSecretLeaked([body]);
        using var doc = JsonDocument.Parse(body);
        var loginResult = doc.RootElement.GetProperty("data").Deserialize<BrowserLoginResult>(HarnessJson.Options)!;
        Assert.Equal(KeyVaultUsageStatuses.Failed, loginResult.Status);
        Assert.Equal("actual_origin_missing", loginResult.OutcomeCode);
        Assert.Null(loginResult.ActualOrigin);

        var usage = Assert.Single((await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId })).Items);
        Assert.Equal(KeyVaultUsageStatuses.Failed, usage.Status);
        Assert.Equal("actual_origin_missing", usage.OutcomeCode);

        // Step 2 already decrypted and dispatched login_request before rejecting login_result,
        // so non-denied consumption updates last_used_at per Key Vault contract.
        var reloadedEntry = await Admin.GetKeyVaultEntryAsync(entry.EntryId);
        Assert.Equal(usage.StartedAt, reloadedEntry.LastUsedAt);

        var logs = await Admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.Contains(logs.Items, a => a.Action == KeyVaultAuditActions.UsageFailed && a.Status == KeyVaultUsageStatuses.Failed);
        AssertNoSecretLeaked(fixture.Logs.Lines);
    }

    [Fact]
    public async Task Browser_login_security_gates_never_send_login_request_or_decrypt_when_blocked()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var secondary = await CreatePairedDeviceAsync(world.Developer.Agent.AgentId, world.Team.TeamId, "Unbound Second Laptop");
        var entry = await CreateApprovedPortalEntryAsync("Portal Security Gates");
        var saved = (await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]), fixture.Options())).Data;
        var grant = Assert.Single(saved.Grants);

        using var receiverWs = await ConnectReceiverWsAsync(fixture, setup);
        await SendHelloAsync(receiverWs, setup);
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        using var desktopWs = await ConnectDesktopWsAsync(setup);

        // 1. Cross-origin iframe, missing password field, form_origin mismatch, document_origin mismatch -> never sends login_request.
        var badPrepareCases = new (bool CrossIframe, bool HasPwd, string FormOrigin, string DocOrigin, string ExpectedOutcome)[]
        {
            (true,  true,  PortalOrigin,               PortalOrigin,               "cross_origin_iframe"),
            (false, false, PortalOrigin,               PortalOrigin,               "password_field_missing"),
            (false, true,  "https://evil.example.com", PortalOrigin,               "cross_origin_form"),
            (false, true,  PortalOrigin,               "https://evil.example.com", "origin_mismatch")
        };

        foreach (var c in badPrepareCases)
        {
            var responder = Task.Run(async () =>
            {
                using var prep = await ReceiveReceiverCommandAsync(receiverWs, "browser_login_prepare");
                var root = prep.RootElement;
                await SendJsonWsAsync(receiverWs, new
                {
                    type = "browser_login_prepared",
                    usage_id = root.GetProperty("usage_id").GetGuid(),
                    preview_id = setup.PreviewId,
                    ready = true,
                    page_generation = 2,
                    control_revision = root.GetProperty("control_revision").GetInt32(),
                    controller = BrowserPreviewControllers.Agent,
                    document_origin = c.DocOrigin,
                    form_origin = c.FormOrigin,
                    has_password_field = c.HasPwd,
                    has_cross_origin_iframe = c.CrossIframe
                });
            });

            using var resp = await world.Developer.Client.PostAsJsonAsync(
                $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
                new BrowserLoginRequest
                {
                    MembershipId = setup.MembershipId,
                    ReceiverInstanceId = setup.InstanceId,
                    Generation = setup.Generation,
                    BranchId = setup.BranchId,
                    PreviewId = setup.PreviewId,
                    EntryId = entry.EntryId,
                    SiteOrigin = PortalOrigin
                }, HarnessJson.Options);
            await responder;

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var result = doc.RootElement.GetProperty("data").Deserialize<BrowserLoginResult>(HarnessJson.Options)!;
            Assert.Equal(KeyVaultUsageStatuses.Denied, result.Status);
            Assert.Equal(c.ExpectedOutcome, result.OutcomeCode);
            await AssertNoUnexpectedReceiverMessageAsync(receiverWs);
        }

        // 2. Unbound secondary connector invited into another project cannot reuse primary device's grant (device_not_authorized).
        var secondaryProject = (await Admin.CreateProjectAsync(world.Team.TeamId, new CreateProjectCommand
        {
            Name = "Secondary Device Project " + Guid.NewGuid().ToString("N")[..6],
            DefaultBranch = "main",
            MemberAgentIds = []
        }, fixture.Options())).Data;
        var invited2 = (await Admin.InviteProjectMembersAsync(secondaryProject.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = secondary.ConnectorId }] },
            fixture.Options())).Data;
        var member2Id = invited2.Members.Single(m => m.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding2 = (await Admin.RequestReceiverSessionAsync(secondaryProject.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = member2Id }, fixture.Options())).Data;
        await ReportReadyWorkspaceAsync(fixture, secondary.Client, secondaryProject.ProjectId, member2Id,
            secondary.InstallationId, secondary.InstanceId, binding2.Generation, binding2.RequestId, binding2.BranchId!.Value, seq: 2);
        var secondaryPreviewId = await ReportPortalPreviewAsync(
            secondary.Client, secondaryProject.ProjectId, member2Id, secondary.InstanceId, binding2.BranchId!.Value, binding2.Generation, binding2.RequestId);
        using (var wrongDeviceResp = await secondary.Client.PostAsJsonAsync(
            $"/api/v1/projects/{secondaryProject.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = member2Id,
                ReceiverInstanceId = secondary.InstanceId,
                Generation = binding2.Generation,
                BranchId = binding2.BranchId,
                PreviewId = secondaryPreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongDeviceResp.StatusCode);
        }
        var deniedUsages = await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.Contains(deniedUsages.Items, u => u.OutcomeCode == "device_not_authorized" && u.DeviceConnectorId == secondary.ConnectorId);
        await AssertNoUnexpectedReceiverMessageAsync(receiverWs);

        // 3. Active user takeover BETWEEN Step 1 (browser_login_prepare) and Step 2 blocks decryption & login_request.
        var prepStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPrepareReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeoverBetweenStepsTask = Task.Run(async () =>
        {
            using var prep = await ReceiveReceiverCommandAsync(receiverWs, "browser_login_prepare");
            var rev = prep.RootElement.GetProperty("control_revision").GetInt32();
            var uid = prep.RootElement.GetProperty("usage_id").GetGuid();
            prepStarted.SetResult(uid);
            await allowPrepareReply.Task;
            await SendJsonWsAsync(receiverWs, new
            {
                type = "browser_login_prepared",
                usage_id = uid,
                preview_id = setup.PreviewId,
                ready = true,
                page_generation = 5,
                control_revision = rev,
                controller = BrowserPreviewControllers.Agent,
                document_origin = PortalOrigin,
                form_origin = PortalOrigin,
                has_password_field = true,
                has_cross_origin_iframe = false
            });
        });

        var inFlightCall = world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options);

        _ = await prepStarted.Task;
        await SendJsonWsAsync(desktopWs, new { type = "control", action = BrowserPreviewControlActions.Acquire });
        // Drain control_forward sent to receiverWs cleanly and ack user takeover before sending browser_login_prepared.
        using (var ctrlMsg = await ReceiveReceiverCommandAsync(receiverWs, "control"))
        {
            Assert.Equal(BrowserPreviewControllers.User, ctrlMsg.RootElement.GetProperty("controller").GetString());
            await SendJsonWsAsync(receiverWs, new
            {
                type = "control_state",
                controller = BrowserPreviewControllers.User,
                revision = ctrlMsg.RootElement.GetProperty("revision").GetInt32(),
                applied = true
            });
        }
        allowPrepareReply.SetResult(true);
        await takeoverBetweenStepsTask;

        using (var blockedByTakeoverResp = await inFlightCall)
        {
            Assert.Equal(HttpStatusCode.OK, blockedByTakeoverResp.StatusCode);
            using var doc = JsonDocument.Parse(await blockedByTakeoverResp.Content.ReadAsStringAsync());
            var result = doc.RootElement.GetProperty("data").Deserialize<BrowserLoginResult>(HarnessJson.Options)!;
            Assert.Equal(KeyVaultUsageStatuses.Denied, result.Status);
            Assert.Equal("control_takeover_active", result.OutcomeCode);
        }
        await AssertNoUnexpectedReceiverMessageAsync(receiverWs);

        // 4. While user takeover remains active, pre-prepare gate immediately returns 409 Conflict without sending WS prepare.
        using (var preBlockedResp = await world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options))
        {
            Assert.Equal(HttpStatusCode.Conflict, preBlockedResp.StatusCode);
        }
        await AssertNoUnexpectedReceiverMessageAsync(receiverWs);

        // Release control back to agent so Step 1 runs again, then revoke grant between Step 1 and Step 2.
        await SendJsonWsAsync(desktopWs, new { type = "control", action = BrowserPreviewControlActions.Release });
        using (var releaseMsg = await ReceiveReceiverCommandAsync(receiverWs, "control"))
        {
            var relRev = releaseMsg.RootElement.GetProperty("revision").GetInt32();
            await SendJsonWsAsync(receiverWs, new
            {
                type = "control_state",
                controller = BrowserPreviewControllers.Agent,
                revision = relRev,
                applied = true
            });
        }

        var prepStarted2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var revokeBetweenStepsTask = Task.Run(async () =>
        {
            using var prep = await ReceiveReceiverCommandAsync(receiverWs, "browser_login_prepare");
            var rev = prep.RootElement.GetProperty("control_revision").GetInt32();
            var uid = prep.RootElement.GetProperty("usage_id").GetGuid();
            prepStarted2.SetResult(true);
            await allowReply2.Task;
            await SendJsonWsAsync(receiverWs, new
            {
                type = "browser_login_prepared",
                usage_id = uid,
                preview_id = setup.PreviewId,
                ready = true,
                page_generation = 6,
                control_revision = rev,
                controller = BrowserPreviewControllers.Agent,
                document_origin = PortalOrigin,
                form_origin = PortalOrigin,
                has_password_field = true,
                has_cross_origin_iframe = false
            });
        });

        var inFlightRevokeCall = world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options);

        await prepStarted2.Task;
        await Admin.RevokeKeyVaultGrantAsync(entry.EntryId, grant.GrantId,
            new RevokeKeyVaultGrantCommand { ExpectedVersion = grant.Version, Reason = "User cancelled mid-login" },
            fixture.Options());
        allowReply2.SetResult(true);
        await revokeBetweenStepsTask;

        using (var revokedResp = await inFlightRevokeCall)
        {
            Assert.Equal(HttpStatusCode.Forbidden, revokedResp.StatusCode);
        }
        await AssertNoUnexpectedReceiverMessageAsync(receiverWs);

        var finalEntry = await Admin.GetKeyVaultEntryAsync(entry.EntryId);
        Assert.Null(finalEntry.LastUsedAt);
        var usages = await Admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery { EntryId = entry.EntryId });
        Assert.All(usages.Items, u => Assert.Equal(KeyVaultUsageStatuses.Denied, u.Status));
        Assert.Contains(usages.Items, u => u.OutcomeCode == "grant_revoked");
        AssertNoSecretLeaked(fixture.Logs.Lines);

        secondary.Client.Dispose();
    }

    [Fact]
    public async Task Browser_login_rejects_secret_in_native_session_ref()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var entry = await CreateApprovedPortalEntryAsync("Leak Guard Check");
        await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]), fixture.Options());

        using var resp = await world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin,
                NativeSessionRef = $"note-{SyntheticPassword}"
            }, HarnessJson.Options);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        AssertNoSecretLeaked([body]);
        AssertNoSecretLeaked(fixture.Logs.Lines);
    }

    [Fact]
    public async Task Ffd8e85_strict_dtos_deserialize_all_responses_and_editing_grant_preserves_or_explicitly_clears_device_bindings()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var setup = await SetupBrowserSessionAsync(fixture, world);
        var entry = await CreateApprovedPortalEntryAsync("Compat Portal Account");
        var initialSave = (await Admin.SaveKeyVaultGrantAsync(entry.EntryId,
            BuildGrantCommand(world.Developer.Agent.AgentId, [world.Developer.Connector.ConnectorId]),
            fixture.Options())).Data;
        var initialGrant = Assert.Single(initialSave.Grants);

        using var receiverWs = await ConnectReceiverWsAsync(fixture, setup);
        await SendHelloAsync(receiverWs, setup);
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        var receiverTask = Task.Run(async () =>
        {
            using var prep = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
            var uid = prep.RootElement.GetProperty("usage_id").GetGuid();
            var rev = prep.RootElement.GetProperty("control_revision").GetInt32();
            await SendJsonWsAsync(receiverWs, new
            {
                type = "browser_login_prepared",
                usage_id = uid,
                preview_id = setup.PreviewId,
                ready = true,
                page_generation = 2,
                control_revision = rev,
                controller = BrowserPreviewControllers.Agent,
                document_origin = PortalOrigin,
                form_origin = PortalOrigin,
                has_password_field = true,
                has_cross_origin_iframe = false
            });
            using var req = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
            await SendJsonWsAsync(receiverWs, new
            {
                type = "login_result",
                usage_id = uid,
                preview_id = setup.PreviewId,
                status = "succeeded",
                outcome_code = "filled",
                actual_origin = PortalOrigin
            });
        });

        using (var loginResp = await world.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/key-vault/browser-login",
            new BrowserLoginRequest
            {
                MembershipId = setup.MembershipId,
                ReceiverInstanceId = setup.InstanceId,
                Generation = setup.Generation,
                BranchId = setup.BranchId,
                PreviewId = setup.PreviewId,
                EntryId = entry.EntryId,
                SiteOrigin = PortalOrigin
            }, HarnessJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        }
        await receiverTask;

        var ffd8e85Options = BuildFfd8e85StrictOptions();

        // Sanity check: server payloads with KeyVaultDeviceBindingsHeader WOULD throw JsonException under ffd8e85 strict DTOs.
        using (var modernConnRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetTeamConnectorsAsync),
            [JsonSerializer.SerializeToElement(world.Team.TeamId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: true))
        {
            var modernJson = await modernConnRes.Content.ReadAsStringAsync();
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ConnectorsResult>(modernJson, ffd8e85Options));
        }

        // 1. /api/v1/meta and /desktop/v1/connection with WebsiteAccounts=1 (no DeviceBindings header) omit key_vault_device_bindings.
        using (var apiMetaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            apiMetaReq.Headers.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
            apiMetaReq.Headers.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
            using var apiMetaRes = await fixture.Client.SendAsync(apiMetaReq);
            Assert.Equal(HttpStatusCode.OK, apiMetaRes.StatusCode);
            using var doc = JsonDocument.Parse(await apiMetaRes.Content.ReadAsStringAsync());
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.True(entries.GetProperty("key_vault_website_accounts").GetBoolean());
            Assert.False(entries.TryGetProperty("key_vault_device_bindings", out _));
            Assert.NotNull(JsonSerializer.Deserialize<MetaEntriesView>(entries.GetRawText(), ffd8e85Options));
        }

        using (var connReq = new HttpRequestMessage(HttpMethod.Get, DesktopProtocol.Path + "/connection"))
        {
            connReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
            connReq.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            connReq.Headers.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
            connReq.Headers.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
            using var connRes = await fixture.Client.SendAsync(connReq);
            Assert.Equal(HttpStatusCode.OK, connRes.StatusCode);
            using var doc = JsonDocument.Parse(await connRes.Content.ReadAsStringAsync());
            var entries = doc.RootElement.GetProperty("meta").GetProperty("entries");
            Assert.True(entries.GetProperty("key_vault_website_accounts").GetBoolean());
            Assert.False(entries.TryGetProperty("key_vault_device_bindings", out _));
            Assert.NotNull(JsonSerializer.Deserialize<MetaEntriesView>(entries.GetRawText(), ffd8e85Options));
        }

        // 2. All 4 DTO responses with ffd8e85 headers deserialize cleanly under ffd8e85 strict options.
        using (var connRpcRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetTeamConnectorsAsync),
            [JsonSerializer.SerializeToElement(world.Team.TeamId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await connRpcRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, connRpcRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<ConnectorsResult>(body, ffd8e85Options)!;
            Assert.Contains(parsed.Connectors, c => c.ConnectorId == world.Developer.Connector.ConnectorId);
        }

        using (var entryRpcRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultEntryAsync),
            [JsonSerializer.SerializeToElement(entry.EntryId, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await entryRpcRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, entryRpcRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<KeyVaultEntryView>(body, ffd8e85Options)!;
            Assert.Equal(PortalOrigin, Assert.Single(parsed.Grants).SiteOrigin);
        }

        using (var catalogRpcRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultCatalogAsync),
            [],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await catalogRpcRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, catalogRpcRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<KeyVaultCatalogView>(body, ffd8e85Options)!;
            Assert.Contains(parsed.Entries, e => e.EntryId == entry.EntryId);
        }

        using (var usageRpcRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync),
            [JsonSerializer.SerializeToElement(new KeyVaultAuditQuery { EntryId = entry.EntryId }, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await usageRpcRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, usageRpcRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<PageResult<KeyVaultUsageRecordView>>(body, ffd8e85Options)!;
            Assert.Equal(PortalOrigin, Assert.Single(parsed.Items).SiteOrigin);
        }

        using (var auditRpcRes = await CallDesktopAdminAsync(
            nameof(IAdminService.GetKeyVaultAuditLogsAsync),
            [JsonSerializer.SerializeToElement(new KeyVaultAuditQuery { EntryId = entry.EntryId }, HarnessJson.Options)],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await auditRpcRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, auditRpcRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<PageResult<KeyVaultAccessLogView>>(body, ffd8e85Options)!;
            Assert.NotEmpty(parsed.Items);
        }

        // 3. Modern r18 SaveKeyVaultGrantCommand with AllowedReceiverConnectorIds = null omits field cleanly on the wire
        //    so a strict ffd8e85 server can deserialize it without JsonException AND new Hub preserves existing bindings.
        var modernNullDevicesCmd = new SaveKeyVaultGrantCommand
        {
            GrantId = initialGrant.GrantId,
            ExpectedVersion = initialGrant.Version,
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
            SiteOrigin = PortalOrigin,
            AllowedReceiverConnectorIds = null,
            Note = "Updated note with null device list"
        };
        var serializedNullCmd = JsonSerializer.SerializeToElement(modernNullDevicesCmd, HarnessJson.Options);
        Assert.False(serializedNullCmd.TryGetProperty("allowed_receiver_connector_ids", out _));
        var legacyServerParsedCmd = JsonSerializer.Deserialize<SaveKeyVaultGrantCommand>(serializedNullCmd, ffd8e85Options)!;
        Assert.Null(legacyServerParsedCmd.AllowedReceiverConnectorIds);

        using (var legacySaveRes = await CallDesktopAdminAsync(
            nameof(IAdminService.SaveKeyVaultGrantAsync),
            [
                JsonSerializer.SerializeToElement(entry.EntryId, HarnessJson.Options),
                serializedNullCmd,
                JsonSerializer.SerializeToElement(fixture.Options(), HarnessJson.Options)
            ],
            includeWebsiteAccounts: true,
            includeDeviceBindings: false))
        {
            var body = await legacySaveRes.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, legacySaveRes.StatusCode);
            var parsed = JsonSerializer.Deserialize<CommandResult<KeyVaultEntryView>>(body, ffd8e85Options)!;
            Assert.Equal("Updated note with null device list", Assert.Single(parsed.Data.Grants).Note);
        }

        // Modern Desktop inspects updated grant -> edit applied AND device_bindings preserved intact.
        var afterLegacyEdit = await Admin.GetKeyVaultEntryAsync(entry.EntryId);
        var preservedGrant = Assert.Single(afterLegacyEdit.Grants);
        Assert.Equal("Updated note with null device list", preservedGrant.Note);
        var bound = Assert.Single(preservedGrant.DeviceBindings);
        Assert.Equal(world.Developer.Connector.ConnectorId, bound.ConnectorId);
        Assert.Equal(setup.InstallationId, bound.InstallationId);

        // 4. Modern Desktop explicitly submits empty list [] -> serializes "[]" and clears device_bindings.
        var clearCmd = new SaveKeyVaultGrantCommand
        {
            GrantId = preservedGrant.GrantId,
            ExpectedVersion = preservedGrant.Version,
            AgentId = world.Developer.Agent.AgentId,
            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
            SiteOrigin = PortalOrigin,
            AllowedReceiverConnectorIds = [],
            Note = "Cleared explicitly by modern desktop"
        };
        var serializedClearCmd = JsonSerializer.SerializeToElement(clearCmd, HarnessJson.Options);
        Assert.True(serializedClearCmd.TryGetProperty("allowed_receiver_connector_ids", out var clearedArrayProp));
        Assert.Equal(JsonValueKind.Array, clearedArrayProp.ValueKind);
        Assert.Equal(0, clearedArrayProp.GetArrayLength());

        var clearedEntry = (await Admin.SaveKeyVaultGrantAsync(entry.EntryId, clearCmd, fixture.Options())).Data;
        var clearedGrant = Assert.Single(clearedEntry.Grants);
        Assert.Empty(clearedGrant.DeviceBindings);
    }

    private static JsonSerializerOptions BuildFfd8e85StrictOptions()
    {
        var omitted = new Dictionary<Type, string[]>
        {
            [typeof(MetaEntriesView)] = ["key_vault_device_bindings"],
            [typeof(ConnectorView)] = ["receiver_installation_id"],
            [typeof(KeyVaultGrantView)] = ["device_bindings"],
            [typeof(SaveKeyVaultGrantCommand)] = ["allowed_receiver_connector_ids"],
            [typeof(KeyVaultUsageRecordView)] = ["device_connector_id", "device_installation_id", "device_display_name"],
            [typeof(KeyVaultAccessLogView)] = ["device_connector_id", "device_installation_id", "device_display_name"]
        };
        return new JsonSerializerOptions(HarnessJson.Options)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        if (!omitted.TryGetValue(info.Type, out var names)) return;
                        for (var i = info.Properties.Count - 1; i >= 0; i--)
                        {
                            if (names.Contains(info.Properties[i].Name, StringComparer.Ordinal))
                                info.Properties.RemoveAt(i);
                        }
                    }
                }
            }
        };
    }

    private sealed record PairedDevice(Guid ConnectorId, Guid InstallationId, Guid InstanceId, HttpClient Client);

    private sealed record BrowserSetup(
        Guid MembershipId,
        Guid BranchId,
        long Generation,
        Guid? RequestId,
        Guid InstallationId,
        Guid InstanceId,
        Guid PreviewId,
        World World);

    private async Task<PairedDevice> CreatePairedDeviceAsync(Guid agentId, Guid teamId, string displayName)
    {
        var existing = (await Admin.GetTeamConnectorsAsync(teamId)).Connectors.Select(c => c.ConnectorId).ToHashSet();
        var paired = (await Admin.IssueReceiverPairingAsync(agentId, fixture.Options())).Data;
        var connectorId = (await Admin.GetTeamConnectorsAsync(teamId)).Connectors
            .Single(c => c.AgentId == agentId && !existing.Contains(c.ConnectorId)).ConnectorId;
        var client = fixture.CreateClient(paired.Token!);
        var installationId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await RenewLeaseAsync(client, installationId, instanceId, seq: 1);
        await SyncEndpointProfileAsync(client, installationId, instanceId, displayName);
        Assert.Contains((await Admin.GetTeamConnectorsAsync(teamId)).Connectors, c => c.ConnectorId == connectorId && !c.ReceiverPending);
        return new PairedDevice(connectorId, installationId, instanceId, client);
    }

    private async Task RenewLeaseAsync(HttpClient client, Guid installationId, Guid instanceId, long seq)
    {
        using var resp = await fixture.PostCommandRawAsync(
            client,
            Guid.Empty,
            CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = installationId,
                ReceiverInstanceId = instanceId,
                InstanceStartedAt = fixture.Clock.UtcNow,
                Seq = seq,
                TtlSeconds = 90
            }, HarnessJson.Options),
            ReceiverKeys.Renew(instanceId, seq));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async Task SyncEndpointProfileAsync(HttpClient client, Guid installationId, Guid instanceId, string displayName)
    {
        using var resp = await client.PostAsJsonAsync("/api/v1/receiver-endpoint/sync", new ReceiverEndpointSync
        {
            InstallationId = installationId,
            ReceiverInstanceId = instanceId,
            Profile = new ReceiverEndpointProfile
            {
                DisplayName = displayName,
                PathKind = "posix",
                DefaultWorkspace = "/fixture/browser",
                BrowseRoots = ["/fixture/browser"]
            }
        }, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private async Task<BrowserSetup> SetupBrowserSessionAsync(ServerTestFixture targetFixture, World world)
    {
        var admin = targetFixture.GetService<IAdminService>();
        var invited = (await admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, targetFixture.Options())).Data;
        var membershipId = invited.Members.Single(m => m.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding = (await admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = membershipId }, targetFixture.Options())).Data;
        var branchId = binding.BranchId!.Value;
        var installationId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();

        await ReportReadyWorkspaceAsync(targetFixture, world.Developer.Client, world.Project.ProjectId,
            membershipId, installationId, instanceId, binding.Generation, binding.RequestId, branchId, seq: 1);
        await SyncEndpointProfileAsync(world.Developer.Client, installationId, instanceId, "Primary Receiver");

        var previewId = await ReportPortalPreviewAsync(
            world.Developer.Client, world.Project.ProjectId, membershipId, instanceId, branchId, binding.Generation, binding.RequestId);

        return new BrowserSetup(membershipId, branchId, binding.Generation, binding.RequestId,
            installationId, instanceId, previewId, world);
    }

    private static async Task<Guid> ReportPortalPreviewAsync(
        HttpClient client,
        Guid projectId,
        Guid membershipId,
        Guid instanceId,
        Guid branchId,
        long generation,
        Guid? requestId)
    {
        var previewId = Guid.NewGuid();
        using var previewResp = await client.PostAsJsonAsync(
            $"/api/v1/projects/{projectId}/browser-previews/report",
            new BrowserPreviewReport
            {
                PreviewId = previewId,
                MembershipId = membershipId,
                ReceiverInstanceId = instanceId,
                BranchId = branchId,
                Generation = generation,
                WorkspaceRequestId = requestId,
                State = "open",
                Sequence = 1,
                Title = "Portal Sign-In",
                Entry = PortalLoginUrl,
                Action = "open",
                Width = 2,
                Height = 3,
                FrameType = "image/png",
                FrameBase64 = BuildTinyPngBase64()
            }, HarnessJson.Options);
        Assert.True(previewResp.IsSuccessStatusCode, await previewResp.Content.ReadAsStringAsync());
        return previewId;
    }

    private static async Task ReportReadyWorkspaceAsync(
        ServerTestFixture targetFixture,
        HttpClient client,
        Guid projectId,
        Guid membershipId,
        Guid installationId,
        Guid instanceId,
        long generation,
        Guid? requestId,
        Guid branchId,
        long seq)
    {
        var now = targetFixture.Clock.UtcNow;
        var report = new ReceiverReportCommand
        {
            MembershipId = membershipId,
            InstallationId = installationId,
            ReceiverInstanceId = instanceId,
            InstanceStartedAt = now,
            Seq = seq,
            TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "browser-login-rx", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
            },
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ActivitySince = now,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            WaitingInteractionIds = [],
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = generation,
                RequestId = requestId,
                BranchId = branchId,
                State = "ready",
                ActualPath = "/fixture/browser",
                HostName = "fixture-host",
                PathKind = "posix",
                NativeHistory = BranchNativeHistories.New
            }
        };

        using var resp = await targetFixture.PostCommandRawAsync(
            client, projectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options),
            ReceiverKeys.Report(instanceId, seq));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<KeyVaultEntryView> CreateApprovedPortalEntryAsync(string displayName) =>
        (await Admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = displayName,
            AccountLabel = "alice@example.com",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteOrigin = PortalOrigin,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
            Credentials = new KeyVaultCredentialsDraft
            {
                Username = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = SyntheticUsername },
                Password = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = SyntheticPassword }
            }
        }, fixture.Options())).Data;

    private static SaveKeyVaultGrantCommand BuildGrantCommand(Guid agentId, IReadOnlyList<Guid> connectorIds) => new()
    {
        AgentId = agentId,
        ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
        AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
        SiteOrigin = PortalOrigin,
        AllowedReceiverConnectorIds = connectorIds
    };

    private Task<HttpResponseMessage> CallDesktopAdminAsync(
        string methodName,
        JsonElement[] args,
        bool includeWebsiteAccounts = true,
        bool includeDeviceBindings = false)
    {
        var method = typeof(IAdminService).GetMethod(methodName)!;
        var req = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        req.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        req.Headers.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        if (includeWebsiteAccounts)
            req.Headers.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
        if (includeDeviceBindings)
            req.Headers.Add(DesktopProtocol.KeyVaultDeviceBindingsHeader, DesktopProtocol.Version);
        req.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(method),
            Arguments = args
        }, options: HarnessJson.Options);
        return fixture.Client.SendAsync(req);
    }

    private static async Task<WebSocket> ConnectReceiverWsAsync(ServerTestFixture targetFixture, BrowserSetup setup)
    {
        var wsClient = targetFixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {setup.World.Developer.Token}";
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
        };
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost/api/v1/projects/{setup.World.Project.ProjectId}/browser-previews/stream"),
            CancellationToken.None);
    }

    private async Task<WebSocket> ConnectDesktopWsAsync(BrowserSetup setup)
    {
        var wsClient = fixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {ServerTestFixture.DesktopToken}";
            req.Headers[DesktopProtocol.VersionHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
        };
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost/desktop/v1/projects/{setup.World.Project.ProjectId}/branches/{setup.BranchId}/browser-previews/{setup.PreviewId}/stream"),
            CancellationToken.None);
    }

    private static Task SendHelloAsync(WebSocket ws, BrowserSetup setup) => SendJsonWsAsync(ws, new
    {
        type = "hello",
        protocol = 1,
        preview_id = setup.PreviewId,
        membership_id = setup.MembershipId,
        receiver_instance_id = setup.InstanceId,
        generation = setup.Generation,
        workspace_request_id = setup.RequestId,
        branch_id = setup.BranchId,
        last_frame_seq = 0,
        actual = new { fps = 15, width = 1280, height = 720, quality = "auto", encoding = "image/jpeg" },
        capabilities = new[]
        {
            BrowserPreviewStreamProtocol.CapabilityFrameStreamV1,
            BrowserPreviewStreamProtocol.CapabilitySettingsV1,
            BrowserPreviewStreamProtocol.CapabilityControlV1,
            BrowserPreviewStreamProtocol.CapabilityLayoutViewportV1
        },
        max_frame_bytes = BrowserPreviewStreamProtocol.MaxLargePayloadBytes
    });

    private static Task SendJsonWsAsync(WebSocket ws, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, HarnessJson.Options);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<string> ReceiveTextWsAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var res = await ws.ReceiveAsync(buffer, cts.Token);
            if (res.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException($"WebSocket closed unexpectedly: {res.CloseStatus} {res.CloseStatusDescription}");
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task<JsonDocument> ReceiveReceiverCommandAsync(WebSocket ws, string expectedType)
    {
        for (var i = 0; i < 10; i++)
        {
            var doc = JsonDocument.Parse(await ReceiveTextWsAsync(ws));
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is "viewers" or "settings")
            {
                doc.Dispose();
                continue;
            }
            Assert.Equal(expectedType, type);
            return doc;
        }
        throw new TimeoutException($"Did not receive expected receiver command '{expectedType}'.");
    }

    private static async Task AssertNoUnexpectedReceiverMessageAsync(WebSocket ws)
    {
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        try
        {
            while (true)
            {
                var res = await ws.ReceiveAsync(buffer, cts.Token);
                if (res.MessageType == WebSocketMessageType.Text)
                {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, res.Count));
                    var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type is "viewers" or "settings") continue;
                }
                Assert.Fail($"Expected no WebSocket message to receiver, but received {res.MessageType}: {Encoding.UTF8.GetString(buffer, 0, res.Count)}");
            }
        }
        catch (OperationCanceledException)
        {
            // Expected timeout when Hub correctly blocks before emitting login_request or prepare.
        }
    }

    private static void AssertNoSecretLeaked(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            Assert.DoesNotContain(SyntheticUsername, line, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticPassword, line, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticToken, line, StringComparison.Ordinal);
        }
    }

    private static string BuildTinyPngBase64()
    {
        var raw = new byte[(2 * 4 + 1) * 3];
        using var idatPayload = new MemoryStream();
        using (var zlib = new ZLibStream(idatPayload, CompressionLevel.NoCompression, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 3);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idatPayload.ToArray());
        WritePngChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return Convert.ToBase64String(png.ToArray());
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);
        var crcInput = new byte[type.Length + data.Length];
        type.CopyTo(crcInput);
        data.CopyTo(crcInput.AsSpan(type.Length));
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(crcInput));
        stream.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private sealed class DummyGeneralConsumer : IKeyVaultConsumer
    {
        public KeyVaultConsumerDescriptor Descriptor { get; } = new()
        {
            ConsumerKey = "general_dummy",
            DisplayName = "General Dummy Consumer",
            SupportedKinds = [KeyVaultCredentialKinds.Token],
            SupportedPurposes = ["ci_sync"]
        };

        public Task<KeyVaultConsumerOutcome> ExecuteAsync(
            KeyVaultResolvedSecret secret,
            KeyVaultExecutionContext execution,
            CancellationToken cancellationToken) =>
            Task.FromResult(new KeyVaultConsumerOutcome
            {
                Succeeded = true,
                OutcomeCode = "ok",
                SafeSummary = "General token consumed cleanly."
            });
    }
}
