using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class KeyVaultChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckCatalogAndEditor(screenshots);
        CheckWebsiteStructure(screenshots);
        CheckWebsiteUsageScopeIsolation();
        CheckConnectionIsolation();
        CheckUsernameLifetime();
        CheckGatewayMapping();
        CheckSettingsIntegration();
        CheckAllSettingsWindow(screenshots);
        CheckDeviceBindingsAndUi(screenshots);
        CheckWebsiteShortcutAndDeviceBindingSummary(screenshots);
        CheckUnavailable();
        Console.WriteLine("PASS: Key Vault settings exposes a persistent submenu for website accounts and other credentials in the real AllSettingsWindow, shows only the selected section without an internal tab or duplicate title, keeps the submenu and a single unavailable hint on capability loss, refreshes on capability changes, clears drafts on section/category switch and close, drops late reads/pages across scope, account, connection and capability changes, and paginates usage without crossing tenants");
    }

    private static void CheckCatalogAndEditor(string? screenshots)
    {
        var source = new FakeSource();
        var friend = new KeyVaultFriendItem(Guid.NewGuid(), "合成好友");
        var entry = Entry("合成 Token", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false);
        entry = entry with
        {
            Grants =
            [
                new KeyVaultGrantItem(Guid.NewGuid(), entry.EntryId, 1, friend.AgentId, friend.DisplayName,
                    KeyVaultGrantScopes.AnyAuthorizedSession, null, null, null, ["chat"], null, "合成说明",
                    "active", null, DateTimeOffset.UtcNow)
            ],
            ActiveLeaseCount = 1
        };
        var pending = Entry("待批准 API", KeyVaultKinds.ApiKey, KeyVaultStatuses.PendingApproval, consumable: false);
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [friend], [entry, pending],
            [new KeyVaultUsageItem(Guid.NewGuid(), entry.EntryId, entry.DisplayName, entry.Kind, "合成好友", null,
                "chat", "in_use", null, true, DateTimeOffset.UtcNow, null)],
            [new KeyVaultUsageItem(Guid.NewGuid(), entry.EntryId, entry.DisplayName, entry.Kind, "合成好友", null,
                "chat", "succeeded", null, false, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-4))],
            [new KeyVaultAuditItem(Guid.NewGuid(), entry.EntryId, entry.DisplayName, "entry_created", "合成好友", null,
                "创建条目", null, "ok", DateTimeOffset.UtcNow)]);
        var model = new KeyVaultViewModel(source);
        Pump(model.OpenAsync());
        Assert(model.IsSupported && model.Entries.Count == 2 && model.SelectedEntry?.EntryId == entry.EntryId,
            "the Key Vault catalog did not load or select its first entry");
        Assert(model.SelectedEntry!.Consumable == false
            && model.SelectedConsumptionText.Contains("没有已注册消费者", StringComparison.Ordinal)
            && model.Grants.Count == 1 && model.HasActiveSessions && model.HasUsage && model.HasAudit,
            "non-consumable state, grants, active sessions, usage or audit were hidden");
        var forbidden = new[] { "Token", "ApiKey", "Password", "SecretValue" };
        Assert(!typeof(KeyVaultEntryItem).GetProperties().Any(info => forbidden.Contains(info.Name, StringComparer.OrdinalIgnoreCase)),
            "the entry projection exposes a secret value property");

        var view = new KeyVaultView { DataContext = model, Width = 584 };
        var window = new Window { Content = new ScrollViewer { Content = view }, Width = 680, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            model.SelectSection(KeyVaultSection.Credentials);
            Drain();
            var list = (ListBox)view.FindName("EntryList");
            Assert(list.Items.Count == 2 && list.IsVisible, "the Key Vault entry list did not render");
            Save(view, screenshots, "key-vault-settings.png");

            model.NewEntryCommand.Execute(null);
            Assert(model.Editor is not null && model.IsEditorOpen, "the new-entry editor did not open");
            Drain();
            Save(view, screenshots, "key-vault-editor.png");
            model.Editor!.DisplayName = "新 Token";
            model.Editor.Kind = KeyVaultKinds.Token;
            model.Editor.PurposesText = "chat, code";
            model.Editor.Token = "synthetic-secret";
            Pump(model.SaveEntryAsync());
            Assert(source.Drafts.Count == 1 && source.Drafts[0].Token == "synthetic-secret"
                && source.Drafts[0].Purposes.SequenceEqual(["chat", "code"]) && model.Editor is null,
                "saving did not pass the write-only secret draft or close the editor");

            source.Snapshot = source.Snapshot with { UsageCursor = "usage-next", AuditCursor = "audit-next" };
            Pump(model.RefreshAsync());
            var usageBefore = model.Usage.Count;
            Pump(model.LoadMoreUsageAsync());
            Assert(source.UsageCursors.SequenceEqual(["usage-next"]) && model.Usage.Count == usageBefore + 1 && !model.HasMoreUsage,
                "loading more usage did not use the cursor or append the page");

            model.SelectedEntry = model.Entries.First(item => item.EntryId == entry.EntryId);
            model.NewGrantCommand.Execute(null);
            Assert(model.IsGrantEditorOpen && model.GrantEditor is { Friends.Count: 1 }, "the grant editor did not open with friends");
            Drain();
            ((FrameworkElement)view.FindName("GrantEditorPanel")).BringIntoView();
            Drain();
            SettingsUsabilityChecks.CheckHint(view, "GrantPurposeHelp", "KeyVault.PurposeLengthHint");
            Drain();
            Save(view, screenshots, "key-vault-grant-editor.png");
            var choices = Descendants<ComboBox>((FrameworkElement)view.FindName("GrantEditorPanel")).ToArray();
            Assert(choices.Length == 2, "grant editor must show friend and scope lists");
            SettingsUsabilityChecks.CheckJoinedPicker(choices[0], screenshots, "grant-friend-drop.png");
            SettingsUsabilityChecks.CheckJoinedPicker(choices[1], screenshots, "grant-scope-drop.png");
            var calendar = Descendants<DatePicker>(view).Single();
            calendar.BringIntoView();
            Drain();
            calendar.IsDropDownOpen = true;
            Drain();
            Assert(calendar.IsDropDownOpen, "grant expiration calendar failed to open");
            ((ScrollViewer)window.Content).ScrollToTop();
            Drain();
            Assert(!calendar.IsDropDownOpen && calendar.SelectedDate is null, "page scroll left a detached calendar or changed the date");
            var grantEditor = model.GrantEditor!;
            grantEditor.Friend = friend;
            grantEditor.ScopeKind = KeyVaultGrantScopes.Project;
            grantEditor.ProjectIdText = Guid.NewGuid().ToString();
            grantEditor.PurposesText = "chat, code";
            grantEditor.ExpiresDate = DateTime.Today.AddDays(7);
            Pump(model.SaveGrantAsync());
            Assert(source.SavedGrants.Count == 1
                && source.SavedGrants[0].ScopeKind == KeyVaultGrantScopes.Project
                && source.SavedGrants[0].Purposes.SequenceEqual(["chat", "code"])
                && source.SavedGrants[0].ExpiresAt is not null,
                "saving a grant did not pass the selected friend/scope/purposes/expiry");

            model.SelectedEntry = model.Entries.First(item => item.EntryId == entry.EntryId);
            model.EditGrantCommand.Execute(entry.Grants[0]);
            Assert(model.GrantEditor is { GrantId: not null }, "editing an existing grant did not open its editor");
            var editGrant = model.GrantEditor!;
            Assert(editGrant.PurposesText == "chat", "editing an existing grant did not load its values");
            editGrant.PurposesText = "chat, review";
            Pump(model.SaveGrantAsync());
            Assert(source.SavedGrants.Count == 2 && source.SavedGrants[1].Purposes.SequenceEqual(["chat", "review"]),
                "updating an existing grant did not reach the source");

            model.SelectedEntry = model.Entries.First(item => item.EntryId == pending.EntryId);
            Pump(model.ApproveAsync());
            Assert(source.Approved.Contains(pending.EntryId), "approving the pending entry did not reach the source");

            model.SelectedEntry = model.Entries.First(item => item.EntryId == entry.EntryId);
            Pump(model.RevokeAsync());
            Assert(source.Revoked.Contains(entry.EntryId), "revoking the active entry did not reach the source");

            Pump(model.RevokeGrantAsync(entry.Grants[0]));
            Assert(source.RevokedGrants.Count == 1, "revoking a grant did not reach the source");
            Pump(model.RevokeLeaseAsync(model.ActiveSessions[0]));
            Assert(source.RevokedLeases.Count == 1, "revoking an active use did not reach the source");

            model.NewEntryCommand.Execute(null);
            model.Editor!.DisplayName = "失败重试";
            model.Editor.Token = "retry-secret";
            source.FailSave = true;
            Pump(model.SaveEntryAsync());
            Assert(model.Editor is not null && model.Editor.Token == "retry-secret" && model.Editor.Error is { Length: > 0 },
                "a failed save discarded the in-progress credential input instead of allowing retry");
            source.FailSave = false;

            model.NewEntryCommand.Execute(null);
            model.Editor!.Token = "synthetic-sensitive-value";
            view.Visibility = Visibility.Collapsed;
            Drain();
            Assert(model.Editor is null,
                "hiding the settings page left an unsaved credential draft");

            view.Visibility = Visibility.Visible;
            model.NewEntryCommand.Execute(null);
            model.Editor!.Token = "unload-secret";
            window.Content = null;
            Drain();
            Assert(model.Editor is null,
                "unloading the settings page left an unsaved credential draft");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckWebsiteStructure(string? screenshots)
    {
        var websiteSource = new FakeWebsiteSource
        {
            Groups =
            [
                new KeyVaultWebsiteGroup("example.com", ["https://example.com"],
                [
                    new KeyVaultWebsiteAccount(Guid.NewGuid(), "工作", "work@example.com", "https://example.com", KeyVaultStatuses.Active, true, 2, DateTimeOffset.UtcNow,
                        Purposes: ["browser_login", "manual"]),
                    new KeyVaultWebsiteAccount(Guid.NewGuid(), "个人", null, "https://example.com", KeyVaultStatuses.Active, true, 0, null)
                ]),
                new KeyVaultWebsiteGroup("example.org", ["https://example.org"], [])
            ]
        };
        var originalGroups = websiteSource.Groups;
        var source = new FakeSource();
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [], [], [], [], []);
        var model = new KeyVaultViewModel(source, new KeyVaultWebsiteViewModel(websiteSource));
        Pump(model.Websites.OpenAsync());
        Assert(KeyVaultWebsiteOrigin.TryNormalize("https://EXAMPLE.com:443", out var normalizedOrigin, out var normalizedDomain)
            && normalizedOrigin == "https://example.com" && normalizedDomain == "example.com"
            && KeyVaultWebsiteOrigin.TryNormalize("http://example.com:80", out var httpOrigin, out _)
            && httpOrigin == "http://example.com"
            && KeyVaultWebsiteOrigin.TryNormalize("http://192.168.1.50:8080/", out var lanOrigin, out var lanDomain)
            && lanOrigin == "http://192.168.1.50:8080" && lanDomain == "192.168.1.50"
            && KeyVaultWebsiteOrigin.TryNormalize("http://localhost:3000", out var localOrigin, out _)
            && localOrigin == "http://localhost:3000"
            && KeyVaultWebsiteOrigin.TryNormalize("http://nas.local/", out var mdnsOrigin, out _)
            && mdnsOrigin == "http://nas.local"
            && KeyVaultWebsiteOrigin.TryNormalizeHttps("https://example.com:443", out _, out _)
            && KeyVaultWebsiteOrigin.TryNormalizeHttps("https://localhost", out var localHttpsOrigin, out _)
            && localHttpsOrigin == "https://localhost"
            && !KeyVaultWebsiteOrigin.TryNormalizeHttps("http://192.168.1.50:8080", out _, out _)
            && KeyVaultWebsiteOrigin.TryNormalizePublicHttps("https://example.com:443", out var publicBrowserOrigin)
            && publicBrowserOrigin == "https://example.com"
            && WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin("https://example.com:443", out _)
            && !KeyVaultWebsiteOrigin.TryNormalizePublicHttps("http://example.com", out _)
            && !KeyVaultWebsiteOrigin.TryNormalizePublicHttps("https://localhost", out _)
            && !KeyVaultWebsiteOrigin.TryNormalizePublicHttps("https://192.168.1.50", out _)
            && !WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin("https://localhost", out _)
            && !WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin("https://nas.local", out _)
            && new KeyVaultWebsiteAccount(Guid.NewGuid(), "本地 HTTPS", null, "https://localhost", KeyVaultStatuses.Active, true, 0, null).IsStoreOnlyOrigin
            && new KeyVaultWebsiteAccount(Guid.NewGuid(), "内网 HTTP", null, "http://192.168.1.50:8080", KeyVaultStatuses.Active, true, 0, null).IsStoreOnlyOrigin
            && !new KeyVaultWebsiteAccount(Guid.NewGuid(), "公网 HTTPS", null, "https://example.com", KeyVaultStatuses.Active, true, 0, null).IsStoreOnlyOrigin
            && !KeyVaultWebsiteOrigin.TryNormalize("https://example.com/path", out _, out _)
            && !KeyVaultWebsiteOrigin.TryNormalize("https://*.example.com", out _, out _)
            && !KeyVaultWebsiteOrigin.TryNormalize("ftp://example.com", out _, out _),
            "website origin normalization failed HTTP/intranet storage, HTTPS scheme, or public browser-authorization distinction");

        var withPort = new KeyVaultWebsiteGroup("example.com", ["https://example.com:8443"],
            [new KeyVaultWebsiteAccount(Guid.NewGuid(), "端口", null, "https://example.com:8443", KeyVaultStatuses.Active, true, 0, null)]);
        Assert(withPort.DisplayOrigin == "https://example.com:8443" && withPort.DisplayOrigin != model.Websites.Groups[0].DisplayOrigin,
            "non-default HTTPS port was not visible in the normalized origin");
        Assert(model.Websites.Groups.Count == 2 && model.Websites.SelectedGroup?.SiteDomain == "example.com"
            && model.Websites.HasAccounts && model.Websites.SelectedAccount?.Label == "工作"
            && model.Websites.SelectedAccount.UsernameHint == "work@example.com",
            "website groups or same-domain account selection did not load");

        model.Websites.SelectedGroup = model.Websites.Groups[1];
        Assert(!model.Websites.HasAccounts && model.Websites.SelectedAccount is null,
            "selecting a domain without accounts kept another domain's account selected");

        model.Websites.SelectedGroup = model.Websites.Groups[0];
        model.Websites.SelectedAccount = model.Websites.SelectedGroup.Accounts[0];
        model.Websites.NewAccountCommand.Execute(null);
        var accountEditor = model.Websites.AccountEditor!;
        accountEditor.SiteOrigin = "http://192.168.1.50:8080/";
        accountEditor.DisplayName = "内网服务";
        accountEditor.CredentialRows[0].Username = "admin@lan";
        accountEditor.CredentialRows[0].Password = "synthetic-password-1";
        accountEditor.AddRow();
        accountEditor.CredentialRows[1].Username = "ops@lan";
        accountEditor.CredentialRows[1].Password = "synthetic-password-2";
        Pump(model.Websites.SaveAccountAsync());
        Assert(websiteSource.SavedAccounts.Count == 2
            && websiteSource.SavedAccounts.All(draft =>
                draft.EntryId is null
                && draft.SiteOrigin == "http://192.168.1.50:8080"
                && draft.AccountLabel is null
                && draft.DisplayName == "内网服务"
                && draft.Description is null
                && draft.ReplaceSecret)
            && websiteSource.SavedAccounts[0].Username == "admin@lan"
            && websiteSource.SavedAccounts[1].Username == "ops@lan"
            && model.Websites.AccountEditor is null,
            "saving multi-row HTTP website account did not omit AccountLabel or submit both credential drafts");

        // Edit matching sibling rows sharing (SiteOrigin, DisplayName), mark one removed, add one new, keep secret on remaining row.
        var existingRow1 = new KeyVaultWebsiteAccount(Guid.NewGuid(), "共用名称", "u1", "https://example.com", KeyVaultStatuses.Active, true, 0, null,
            Version: 2, Description: "保留内部说明", Purposes: ["browser_login", "manual"], InternalAccountLabel: "internal-1");
        var existingRow2 = new KeyVaultWebsiteAccount(Guid.NewGuid(), "共用名称", "u2", "https://example.com", KeyVaultStatuses.Active, true, 0, null,
            Version: 4, Purposes: ["browser_login"], InternalAccountLabel: "internal-2");
        websiteSource.Groups =
        [
            new KeyVaultWebsiteGroup("example.com", ["https://example.com"], [existingRow1, existingRow2, originalGroups[0].Accounts[1]]),
            new KeyVaultWebsiteGroup("192.168.1.50", ["http://192.168.1.50:8080"],
                [new KeyVaultWebsiteAccount(Guid.NewGuid(), "内网服务", "a***", "http://192.168.1.50:8080", KeyVaultStatuses.Active, true, 0, null)])
        ];
        Pump(model.Websites.RefreshAsync());
        model.Websites.SelectedGroup = model.Websites.Groups[0];
        model.Websites.SelectedAccount = existingRow1;
        model.Websites.EditAccountCommand.Execute(null);
        Assert(model.Websites.AccountEditor is { EntryId: not null, CredentialRows.Count: 2 },
            "editing an account must load all sibling credential rows sharing site origin and display name");
        var multiEditor = model.Websites.AccountEditor!;
        multiEditor.DisplayName = "共用名称-改";
        multiEditor.CredentialRows[1].ToggleRemoveCommand.Execute(null);
        multiEditor.AddRow();
        multiEditor.CredentialRows[2].Username = "u3";
        multiEditor.CredentialRows[2].Password = "synthetic-pw-3";
        Pump(model.Websites.SaveAccountAsync());
        Assert(websiteSource.SavedAccounts.Count == 4
            && !websiteSource.SavedAccounts[2].ReplaceSecret
            && websiteSource.SavedAccounts[2].AccountLabel == "internal-1"
            && websiteSource.SavedAccounts[2].DisplayName == "共用名称-改"
            && websiteSource.SavedAccounts[2].Purposes.SequenceEqual(["browser_login", "manual"])
            && websiteSource.SavedAccounts[3].EntryId is null
            && websiteSource.SavedAccounts[3].AccountLabel is null
            && websiteSource.DeletedAccounts.Count == 1
            && websiteSource.DeletedAccounts[0] == (existingRow2.AccountId, 4),
            "multi-row edit did not preserve existing internal label/purposes, create added row, and delete removed row");

        // HTTP group stays store-only: marks IsStoreOnlyOrigin, hides device binding summary.
        model.Websites.SelectedGroup = model.Websites.Groups[1];
        Assert(model.Websites.SelectedGroup.IsHttpOnly
            && model.Websites.SelectedAccount?.IsHttpOnly == true
            && model.Websites.SelectedAccount.IsStoreOnlyOrigin
            && !model.Websites.ShowsDeviceBindingSummary,
            "HTTP website entry must stay store-only and never claim autofill device bindings");

        // Delete action deletes selected entry directly through source.
        Pump(model.Websites.DeleteAccountAsync());
        Assert(websiteSource.DeletedAccounts.Count == 2, "DeleteAccountAsync did not reach source");

        // Partial multi-row save failure: 1st row succeeds (create -> EntryId/Version synced; update -> Version bumped) while 2nd row fails; retry must not duplicate or use stale version.
        var partialCreate1Id = Guid.NewGuid();
        var partialCreate2Id = Guid.NewGuid();
        var failSecondCreate = true;
        var createdEntries = new List<KeyVaultWebsiteAccount>();
        websiteSource.Groups = [];
        websiteSource.SavedAccounts.Clear();
        websiteSource.OnSaveAccount = draft =>
        {
            if (draft.EntryId is null)
            {
                if (draft.Username == "u2" && failSecondCreate)
                    throw new InvalidOperationException("Simulated 2nd-row failure.");
                var id = draft.Username == "u1" ? partialCreate1Id : partialCreate2Id;
                createdEntries.Add(new KeyVaultWebsiteAccount(
                    id,
                    draft.DisplayName,
                    draft.Username + "***",
                    draft.SiteOrigin,
                    KeyVaultStatuses.Active,
                    true,
                    0,
                    null,
                    Version: 1,
                    InternalAccountLabel: $"acct-{id.ToString("N")[..6]}"));
            }
            else
            {
                var idx = createdEntries.FindIndex(item => item.AccountId == draft.EntryId);
                Assert(idx >= 0 && createdEntries[idx].Version == draft.ExpectedVersion,
                    $"retry/update used stale version: expected={createdEntries.ElementAtOrDefault(idx)?.Version}, got={draft.ExpectedVersion}");
                createdEntries[idx] = createdEntries[idx] with
                {
                    Version = createdEntries[idx].Version + 1,
                    Label = draft.DisplayName
                };
            }

            websiteSource.Groups =
            [
                new KeyVaultWebsiteGroup("partial.example.com", ["https://partial.example.com"], createdEntries.ToArray())
            ];
            return Task.CompletedTask;
        };
        Pump(model.Websites.RefreshAsync());
        model.Websites.NewAccountCommand.Execute(null);
        var partialEditor = model.Websites.AccountEditor!;
        partialEditor.SiteOrigin = "https://partial.example.com";
        partialEditor.DisplayName = "双组测试";
        partialEditor.CredentialRows[0].Username = "u1";
        partialEditor.CredentialRows[0].Password = "synthetic-p1";
        partialEditor.AddRow();
        partialEditor.CredentialRows[1].Username = "u2";
        partialEditor.CredentialRows[1].Password = "synthetic-p2";
        Pump(model.Websites.SaveAccountAsync());
        Assert(model.Websites.AccountEditor is { IsSaving: false }
            && !string.IsNullOrWhiteSpace(model.Websites.AccountEditor.Error)
            && createdEntries.Count == 1
            && model.Websites.AccountEditor.CredentialRows.Count == 2
            && model.Websites.AccountEditor.CredentialRows[0].IsExisting
            && model.Websites.AccountEditor.CredentialRows[0].EntryId == partialCreate1Id
            && model.Websites.AccountEditor.CredentialRows[0].ExpectedVersion == 1
            && string.IsNullOrEmpty(model.Websites.AccountEditor.CredentialRows[0].Username)
            && string.IsNullOrEmpty(model.Websites.AccountEditor.CredentialRows[0].Password)
            && model.Websites.AccountEditor.CredentialRows[1].IsNew
            && model.Websites.AccountEditor.CredentialRows[1].Username == "u2"
            && model.Websites.AccountEditor.CredentialRows[1].Password == "synthetic-p2",
            "partial save failure did not convert committed create row or preserve remaining unsaved row");

        failSecondCreate = false;
        model.Websites.AccountEditor!.DisplayName = "双组测试-已重试";
        Pump(model.Websites.SaveAccountAsync());
        Assert(model.Websites.AccountEditor is null
            && createdEntries.Count == 2
            && createdEntries.All(item => item.Label == "双组测试-已重试")
            && websiteSource.SavedAccounts.Count(draft => draft.EntryId is null && draft.Username == "u1") == 1
            && websiteSource.SavedAccounts.Count(draft => draft.EntryId == partialCreate1Id && draft.ExpectedVersion == 1 && !draft.ReplaceSecret) == 1
            && websiteSource.SavedAccounts.Count(draft => draft.EntryId is null && draft.Username == "u2") == 1,
            "retrying after partial failure duplicated the committed row or missed updating it with synced Version");
        websiteSource.OnSaveAccount = null;

        // Restore HTTPS group & verify row-targeted Edit/Revoke/Approve/Delete actions regardless of active selection.
        websiteSource.Groups = originalGroups;
        Pump(model.Websites.RefreshAsync());
        model.Websites.SelectedGroup = model.Websites.Groups[1];
        model.Websites.EditAccountCommand.Execute(originalGroups[0].Accounts[1]);
        Assert(model.Websites.AccountEditor is { EntryId: not null } && model.Websites.AccountEditor.EntryId == originalGroups[0].Accounts[1].AccountId,
            "row-targeted EditAccountCommand did not open editor for the clicked account");
        model.Websites.CancelAccountCommand.Execute(null);
        Assert(model.Websites.AccountEditor is null, "CancelAccountCommand did not close website editor");

        Pump(model.Websites.RevokeAccountAsync(originalGroups[0].Accounts[0]));
        Assert(websiteSource.RevokedAccounts.Count == 1
            && websiteSource.RevokedAccounts[0].EntryId == originalGroups[0].Accounts[0].AccountId,
            "revoking a specific website account row did not reach the source");

        ConfirmRequest? capturedDeleteConfirm = null;
        model.Websites.ConfirmDelete = request =>
        {
            capturedDeleteConfirm = request;
            return Task.FromResult(false);
        };
        Pump(model.Websites.DeleteAccountAsync(originalGroups[0].Accounts[0]));
        Assert(capturedDeleteConfirm is not null
            && capturedDeleteConfirm.Message.Contains("工作", StringComparison.Ordinal)
            && capturedDeleteConfirm.Message.Contains("work@example.com", StringComparison.Ordinal)
            && capturedDeleteConfirm.Message.Contains("https://example.com", StringComparison.Ordinal)
            && websiteSource.DeletedAccounts.Count == 2,
            "delete confirmation did not explicitly identify label, masked username, and site origin");
        model.Websites.ConfirmDelete = null;

        model.Websites.SelectedAccount = model.Websites.SelectedGroup.Accounts[1];
        Pump(model.Websites.RefreshAsync());
        Assert(model.Websites.SelectedAccount?.AccountId == originalGroups[0].Accounts[1].AccountId,
            "refreshing website accounts lost the selected account");

        var oldWebsiteGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        websiteSource.GetGate = oldWebsiteGate;
        var staleWebsite = model.Websites.RefreshAsync();
        websiteSource.Generation = 7;
        websiteSource.ScopeIdentity = new object();
        websiteSource.Groups = [new KeyVaultWebsiteGroup("new.example", ["https://new.example"], [])];
        websiteSource.GetGate = null;
        model.Websites.OnConnectionChanged();
        WaitFor(() => model.Websites.Groups.Count == 1 && model.Websites.Groups[0].DisplayOrigin == "https://new.example", "new website catalog");
        oldWebsiteGate.SetResult(true);
        Pump(staleWebsite);
        Assert(model.Websites.Groups.Count == 1 && model.Websites.Groups[0].DisplayOrigin == "https://new.example",
            "a late website directory response overwrote the new connection");

        websiteSource.Groups = originalGroups;
        websiteSource.Generation = 8;
        websiteSource.ScopeIdentity = new object();
        Pump(model.Websites.RefreshAsync());
        model.Websites.SelectedGroup = model.Websites.Groups[0];
        var view = new KeyVaultView { DataContext = model, Width = 584 };
        var window = new Window { Content = view, Width = 680, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            Assert(model.ShowWebsiteSection && !model.ShowCredentialsSection,
                "the Key Vault page did not default to the website-account section");
            Save(view, screenshots, "key-vault-website-accounts.png");
            WithPalette("Dark", () =>
            {
                Drain();
                Save(view, screenshots, "key-vault-website-accounts-dark.png");
            });
        }
        finally
        {
            window.Close();
        }

        var emptyWebsite = new KeyVaultWebsiteViewModel(new FakeWebsiteSource());
        Pump(emptyWebsite.OpenAsync());
        Assert(emptyWebsite.StatusText.Length == 0 && emptyWebsite.ShowsEmptyState && !emptyWebsite.HasStatusText,
            "an empty website list still showed a zero-count status instead of only the empty state");

        var unavailable = new KeyVaultWebsiteViewModel();
        Assert(unavailable.IsUnavailable && unavailable.Groups.Count == 0,
            "website accounts were presented as available without a contract source");
    }

    private static void CheckWebsiteUsageScopeIsolation()
    {
        var accountA = new KeyVaultWebsiteAccount(Guid.NewGuid(), "工作", "work@example.com", "https://example.com",
            KeyVaultStatuses.Active, true, 2, DateTimeOffset.UtcNow);
        var accountB = new KeyVaultWebsiteAccount(Guid.NewGuid(), "个人", "me@example.com", "https://example.com",
            KeyVaultStatuses.Revoked, true, 0, null);
        var pending = accountA with { AccountId = Guid.NewGuid(), Status = KeyVaultStatuses.PendingApproval, Version = 5 };
        var source = new FakeWebsiteSource
        {
            Groups = [new KeyVaultWebsiteGroup("example.com", ["https://example.com"], [accountA, accountB, pending])]
        };
        var model = new KeyVaultWebsiteViewModel(source);
        Pump(model.OpenAsync());
        Assert(!model.ApproveAccountCommand.CanExecute(accountA)
            && model.RevokeAccountCommand.CanExecute(accountA)
            && !model.RevokeAccountCommand.CanExecute(accountB)
            && model.ApproveAccountCommand.CanExecute(pending),
            "row-level Approve/Revoke CanExecute gates did not reflect account statuses");

        model.ApproveAccountCommand.Execute(pending);
        WaitFor(() => source.ApprovedAccounts.Count == 1, "website approval did not reach the source");
        Assert(source.ApprovedAccounts[0] == pending.AccountId,
            "website approval did not target the clicked pending account");

        var capabilitySource = new FakeWebsiteSource
        {
            Groups = [new KeyVaultWebsiteGroup("example.com", ["https://example.com"], [accountA])]
        };
        var capabilityModel = new KeyVaultWebsiteViewModel(capabilitySource);
        Pump(capabilityModel.OpenAsync());
        WaitFor(() => capabilityModel.Groups.Count == 1, "website capability fixture");
        capabilitySource.Groups = [new KeyVaultWebsiteGroup("late.example", ["https://late.example"], [])];
        capabilitySource.GetGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleCatalog = capabilityModel.RefreshAsync();
        capabilitySource.Supported = false;
        capabilityModel.OnConnectionChanged();
        capabilitySource.GetGate.SetResult(true);
        Pump(staleCatalog);
        Assert(capabilityModel.Groups.Count == 0 && capabilityModel.IsUnavailable,
            "a late website catalog refilled the view after Key Vault website capability was lost");
    }

    private static void CheckUsernameLifetime()
    {
        var entry = Entry("合成账号", KeyVaultKinds.UsernamePassword, KeyVaultStatuses.Active, false)
            with { Username = "old@example.org", UsernameHint = "o•••" };
        var source = new FakeSource { Snapshot = new KeyVaultSnapshot(true, null, [], [], [entry], [], [], []) };
        var site = new KeyVaultWebsiteAccount(Guid.NewGuid(), "合成网站", "s•••", "https://example.org",
            KeyVaultStatuses.Active, true, 0, null) { Username = "site@example.org" };
        var websites = new FakeWebsiteSource { Groups = [new("example.org", [site.SiteOrigin], [site])] };
        var model = new KeyVaultViewModel(source, new KeyVaultWebsiteViewModel(websites));
        Pump(model.OpenAsync());
        Pump(model.Websites.OpenAsync());
        var first = new TaskCompletionSource<KeyVaultSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.GetOverride = _ => first.Task;
        var late = model.RefreshAsync();
        source.GetOverride = null;
        var original = source.Snapshot;
        source.Snapshot = original with { Entries = [entry with { Username = "new@example.org", SecretVersion = 2 }] };
        Pump(model.RefreshAsync());
        first.SetResult(original);
        Pump(late);
        Assert(model.SelectedEntry?.Username == "new@example.org", "a late read restored a username before rotation");

        var pending = new TaskCompletionSource<KeyVaultSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.GetOverride = _ => pending.Task;
        websites.GetGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = Task.WhenAll(model.RefreshAsync(), model.Websites.RefreshAsync());
        model.MarkClosed();
        pending.SetResult(original);
        websites.GetGate.SetResult(true);
        Pump(closing);
        Assert(model.Entries.Single().Username is null && model.SelectedEntry?.DisplayUsername == entry.UsernameHint
            && model.Websites.Groups.Single().Accounts.Single().Username is null
            && model.Websites.SelectedAccount?.DisplayUsername == site.UsernameHint && !model.IsBusy && !model.Websites.IsBusy,
            "closing settings must discard full names and reject late catalog reads");
        var count = source.GetCalls;
        source.Generation++;
        websites.Generation++;
        model.OnConnectionChanged();
        Drain();
        Assert(source.GetCalls == count && !model.HasEntries && !model.Websites.HasGroups,
            "hidden categories must not query the new connection");
    }

    private static void CheckConnectionIsolation()
    {
        var source = new FakeSource();
        var first = Entry("租户 A", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false);
        var second = Entry("租户 B", KeyVaultKinds.ApiKey, KeyVaultStatuses.Active, consumable: false);
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [], [first], [], [], []);
        var model = new KeyVaultViewModel(source);
        Pump(model.OpenAsync());
        model.NewEntryCommand.Execute(null);
        model.Editor!.DisplayName = "A 草稿";
        model.Editor.Token = "tenant-a-secret";

        var oldGate = new TaskCompletionSource<KeyVaultSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.GetOverride = _ => oldGate.Task;
        var staleRefresh = model.RefreshAsync();

        source.Generation = 4;
        source.ScopeIdentity = new object();
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [], [second], [], [], []);
        source.GetOverride = null;
        model.OnConnectionChanged();
        WaitFor(() => model.Entries.Count == 1 && model.Entries[0].EntryId == second.EntryId, "new tenant catalog");
        Assert(model.Editor is null && model.SelectedEntry?.EntryId == second.EntryId && !model.HasMoreUsage && !model.HasMoreAudit,
            "connection change did not clear the old editor, catalog cursors or selection");

        oldGate.SetResult(new KeyVaultSnapshot(true, null, [], [], [first], [], [], [], "stale-usage", "stale-audit"));
        Pump(staleRefresh);
        Assert(model.Entries.Count == 1 && model.Entries[0].EntryId == second.EntryId
            && model.Usage.Count == 0 && !model.HasMoreUsage,
            "a late catalog response overwrote the new tenant view");

        source.UsageGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Snapshot = source.Snapshot with { UsageCursor = "stale-usage" };
        Pump(model.RefreshAsync());
        var stalePage = model.LoadMoreUsageAsync();
        source.Generation = 5;
        source.ScopeIdentity = new object();
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [], [Entry("租户 C", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false)], [], [], []);
        model.OnConnectionChanged();
        WaitFor(() => model.Entries.Count == 1 && model.Entries[0].DisplayName == "租户 C", "third tenant catalog");
        source.UsageGate.SetResult(true);
        Pump(stalePage);
        Assert(model.Usage.Count == 0 && !model.HasMoreUsage,
            "a late page from the old tenant was appended to the new view");

        model.NewEntryCommand.Execute(null);
        model.Editor!.DisplayName = "A 保存";
        model.Editor.Token = "old-secret";
        source.SaveGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldSave = model.SaveEntryAsync();
        source.Generation = 6;
        source.ScopeIdentity = new object();
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [], [Entry("租户 C", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false)], [], [], []);
        model.OnConnectionChanged();
        WaitFor(() => model.Entries.Count == 1 && model.Entries[0].DisplayName == "租户 C", "third tenant catalog");
        source.SaveGate.SetResult(true);
        Pump(oldSave);
        Assert(model.Editor is null && model.Entries.Count == 1 && model.Entries[0].DisplayName == "租户 C",
            "an old editor save receipt closed or overwrote the new tenant view");
    }

    private static void CheckGatewayMapping()
    {
        var grant = new KeyVaultGrantView
        {
            GrantId = Guid.NewGuid(),
            EntryId = Guid.NewGuid(),
            Version = 4,
            AgentId = Guid.NewGuid(),
            AgentDisplayName = "合成好友",
            ScopeKind = KeyVaultScopeKinds.Project,
            ProjectId = Guid.NewGuid(),
            ProjectName = "合成项目",
            AllowedPurposes = ["chat"],
            Status = KeyVaultGrantStatuses.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var entry = new KeyVaultEntryView
        {
            EntryId = grant.EntryId,
            Version = 3,
            SecretVersion = 2,
            DisplayName = "合成 Token",
            Kind = KeyVaultCredentialKinds.Token,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteDomain = "example.com",
            SiteOrigin = "https://example.com",
            AccountLabel = "工作",
            UsernameHint = "w•••@example.com",
            LastUsedAt = DateTimeOffset.UtcNow,
            OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = ["chat"],
            Status = KeyVaultEntryStatuses.Active,
            SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true,
            HasUsername = false,
            HasPassword = false,
            SecretHint = "••••",
            Consumable = false,
            ConsumptionStatus = KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = [],
            ActiveLeaseCount = 0,
            Grants = [grant],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var generalEntry = new KeyVaultEntryView
        {
            EntryId = Guid.NewGuid(),
            Version = 1,
            SecretVersion = 1,
            DisplayName = "旧版用户名密码",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.General,
            OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = ["chat"],
            Status = KeyVaultEntryStatuses.Active,
            SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true,
            HasUsername = true,
            HasPassword = true,
            SecretHint = "••••",
            Consumable = false,
            ConsumptionStatus = KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = [],
            ActiveLeaseCount = 0,
            Grants = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var catalog = new KeyVaultCatalogView
        {
            Consumers = [],
            Entries = [entry, generalEntry],
            ActiveSessions = [],
            WebsiteDomains =
            [
                new KeyVaultWebsiteDomainGroupView
                {
                    SiteDomain = "example.com",
                    Origins = ["https://example.com"],
                    TotalAccounts = 1,
                    ActiveAccounts = 1,
                    PendingApprovalAccounts = 0,
                    RevokedAccounts = 0,
                    GrantedFriendsCount = 1,
                    ActiveLeaseCount = 0,
                    EntryIds = [entry.EntryId],
                    LatestUpdatedAt = DateTimeOffset.UtcNow,
                    LatestUsedAt = DateTimeOffset.UtcNow
                }
            ]
        };
        var usage = new PageResult<KeyVaultUsageRecordView> { Items = [], NextCursor = "usage-next" };
        var audit = new PageResult<KeyVaultAccessLogView> { Items = [], NextCursor = "audit-next" };
        CreateKeyVaultEntryCommand? created = null;
        UpdateKeyVaultEntryCommand? updated = null;
        SaveKeyVaultGrantCommand? savedGrant = null;
        RevokeKeyVaultGrantCommand? revokedGrant = null;
        RevokeKeyVaultEntryCommand? revokedEntry = null;
        DeleteKeyVaultEntryCommand? deletedEntry = null;
        var usernameCalls = 0;
        var nameVersion = generalEntry.SecretVersion;
        Task<IReadOnlyList<KeyVaultUsernameView>> Names(string category)
        {
            usernameCalls++;
            Assert(category == KeyVaultEntryCategories.General, "unexpected username category");
            return Task.FromResult<IReadOnlyList<KeyVaultUsernameView>>(
                [new() { EntryId = generalEntry.EntryId, SecretVersion = nameVersion, Username = "work@example.org" }]);
        }
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetKeyVaultUsernamesAsync) => Names((string)args![0]!),
            nameof(IAdminService.GetKeyVaultCatalogAsync) => Task.FromResult(catalog),
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync) => Task.FromResult(usage),
            nameof(IAdminService.GetKeyVaultAuditLogsAsync) => Task.FromResult(audit),
            nameof(IAdminService.CreateKeyVaultEntryAsync) => Task.FromResult(Captured<CreateKeyVaultEntryCommand, KeyVaultEntryView>(args, 0, value => created = value, entry)),
            nameof(IAdminService.UpdateKeyVaultEntryAsync) => Task.FromResult(Captured<UpdateKeyVaultEntryCommand, KeyVaultEntryView>(args, 1, value => updated = value, entry)),
            nameof(IAdminService.DeleteKeyVaultEntryAsync) => Task.FromResult(Captured<DeleteKeyVaultEntryCommand, OkResult>(args, 1, value => deletedEntry = value, new OkResult { Ok = true })),
            nameof(IAdminService.SaveKeyVaultGrantAsync) => Task.FromResult(Captured<SaveKeyVaultGrantCommand, KeyVaultEntryView>(args, 1, value => savedGrant = value, entry)),
            nameof(IAdminService.RevokeKeyVaultGrantAsync) => Task.FromResult(Captured<RevokeKeyVaultGrantCommand, KeyVaultEntryView>(args, 2, value => revokedGrant = value, entry)),
            nameof(IAdminService.RevokeKeyVaultEntryAsync) => Task.FromResult(Captured<RevokeKeyVaultEntryCommand, KeyVaultEntryView>(args, 1, value => revokedEntry = value, entry)),
            _ => throw new NotSupportedException(method.Name)
        });
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, KeyVault = true, KeyVaultWebsiteAccounts = true });
        var source = new GatewayKeyVaultSource(gateway, () => Task.FromResult<Guid?>(null));
        Assert(source.IsSupported, "Key Vault capability was not read from Hub meta");
        var snapshot = PumpResult(source.GetAsync(CancellationToken.None));
        Assert(snapshot.Entries.Count == 1 && snapshot.Entries[0].EntryId == generalEntry.EntryId
            && snapshot.Entries.All(item => item.EntryId != entry.EntryId),
            "the credential catalog did not exclude the website account or kept the legacy general entry");
        Assert(snapshot.Entries[0].Kind == KeyVaultKinds.UsernamePassword && snapshot.Entries[0].AccountLabel is null,
            "a legacy general credential was altered while excluding website accounts");

        Pump(source.SaveEntryAsync(new KeyVaultEntryDraft(
            "新 Token", null, KeyVaultCredentialKinds.Token, null, ["chat"], "secret", null, null, null, true),
            null, 0, CancellationToken.None));
        Assert(created?.Credentials.Token is { Action: KeyVaultSecretActions.Replace, Value: "secret" },
            "create did not map the write-only token draft");

        Pump(source.SaveEntryAsync(new KeyVaultEntryDraft(
            "改 Token", null, KeyVaultCredentialKinds.Token, null, ["chat"], null, null, null, null, false),
            entry.EntryId, 3, CancellationToken.None));
        Assert(updated?.ExpectedVersion == 3 && updated.Credentials is null,
            "metadata update did not keep the existing secret");

        Pump(source.SaveGrantAsync(entry.EntryId, grant.GrantId, grant.Version, new KeyVaultGrantDraft(
            grant.AgentId, KeyVaultScopeKinds.Project, grant.ProjectId, null, ["chat"], null, null, null),
            CancellationToken.None));
        Assert(savedGrant?.GrantId == grant.GrantId && savedGrant.ExpectedVersion == grant.Version,
            "grant update did not map its identity/version");

        Pump(source.RevokeGrantAsync(entry.EntryId, grant.GrantId, grant.Version, CancellationToken.None));
        Assert(revokedGrant?.ExpectedVersion == grant.Version, "grant revoke did not carry the expected version");

        var uncapable = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true });
        Assert(!new GatewayKeyVaultSource(uncapable, () => Task.FromResult<Guid?>(null)).IsSupported,
            "Key Vault was enabled without the Hub meta capability");

        var website = new GatewayKeyVaultWebsiteSource(gateway, () => Task.FromResult<Guid?>(null));
        Assert(website.IsSupported, "website account capability was not read from Hub meta");
        var groups = PumpResult(website.GetAsync(CancellationToken.None));
        Assert(groups.Count == 1 && groups[0].SiteDomain == "example.com"
            && groups[0].Accounts.Count == 1
            && groups[0].Accounts[0].Label == "合成 Token"
            && groups[0].Accounts[0].InternalAccountLabel == "工作"
            && groups[0].Accounts[0].UsernameHint == "w•••@example.com"
            && groups[0].Accounts[0].GrantCount == 1,
            "website catalog groups must group by origin, display DisplayName instead of AccountLabel, and retain masked metadata");

        Assert(usernameCalls == 0 && groups[0].Accounts[0].DisplayUsername == "w•••@example.com",
            "the old gateway must keep masked hints without any username request");
        SetKeyVaultCapability(gateway, keyVault: true, website: true, usernames: true);
        var named = PumpResult(source.GetAsync(CancellationToken.None)).Entries.Single();
        Assert(named.DisplayUsername == "work@example.org" && usernameCalls == 1, "missing negotiated username");
        nameVersion++;
        Assert(PumpResult(source.GetAsync(CancellationToken.None)).Entries.Single().Username is null,
            "a username from a different secret version was attached to an older catalog");
        SetKeyVaultCapability(gateway, keyVault: true, website: true);

        Pump(website.SaveAccountAsync(new KeyVaultWebsiteAccountDraft(
            null, 0, "http://192.168.1.25:8080", null, "内网管理", null, ["browser_login"], "user", "password", true),
            CancellationToken.None));
        Assert(created is { Category: KeyVaultEntryCategories.WebsiteAccount, SiteOrigin: "http://192.168.1.25:8080", SiteDomain: "192.168.1.25", AccountLabel: null }
            && created.Credentials.Username is { Action: KeyVaultSecretActions.Replace, Value: "user" },
            "website account create did not allow intranet HTTP origin or omit AccountLabel");

        Pump(website.DeleteAccountAsync(entry.EntryId, entry.Version, CancellationToken.None));
        Assert(deletedEntry?.ExpectedVersion == entry.Version,
            "website account delete did not carry expected version");

        Pump(website.SaveGrantAsync(entry.EntryId, null, 0, new KeyVaultGrantDraft(
            grant.AgentId, KeyVaultScopeKinds.AnyAuthorizedSession, null, null, ["browser_login"], null, null, null, "https://example.com", [Guid.NewGuid()]),
            CancellationToken.None));
        Assert(savedGrant?.SiteOrigin == "https://example.com" && savedGrant.AllowedReceiverConnectorIds is null,
            "legacy Hub without KeyVaultDeviceBindings did not keep AllowedReceiverConnectorIds omitted (null)");
        Assert(!website.SupportsDeviceBindings && PumpResult(website.GetDevicesAsync(CancellationToken.None)).Count == 0,
            "website source exposed device bindings when KeyVaultDeviceBindings was disabled");

        Pump(website.RevokeAccountAsync(entry.EntryId, entry.Version, CancellationToken.None));
        Assert(revokedEntry?.ExpectedVersion == entry.Version,
            "website account revoke did not carry the expected version");

        // Enable Phase 2 KeyVaultDeviceBindings and verify connector discovery, device bindings, usage/audit projection, and empty clearing.
        var pairedConnectorId = Guid.NewGuid();
        var pairedInstallationId = Guid.NewGuid();
        var unpairedConnectorId = Guid.NewGuid();
        var revokedConnectorId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var connectorCalls = 0;
        var v2Grant = grant with
        {
            DeviceBindings =
            [
                new KeyVaultGrantDeviceView
                {
                    ConnectorId = pairedConnectorId,
                    InstallationId = pairedInstallationId,
                    DisplayName = "主工作台"
                }
            ]
        };
        var v2Entry = entry with { Grants = [v2Grant] };
        var v2Catalog = catalog with { Entries = [v2Entry, generalEntry] };
        var v2Usage = new PageResult<KeyVaultUsageRecordView>
        {
            Items =
            [
                new KeyVaultUsageRecordView
                {
                    UsageId = Guid.NewGuid(),
                    EntryId = v2Entry.EntryId,
                    EntryDisplayName = "工作",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SecretVersion = 1,
                    SiteDomain = "example.com",
                    SiteOrigin = "https://example.com",
                    AgentDisplayName = "合成好友",
                    ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                    Purpose = "browser_login",
                    Status = KeyVaultUsageStatuses.Succeeded,
                    IsActiveSession = false,
                    StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    DeviceConnectorId = pairedConnectorId,
                    DeviceInstallationId = pairedInstallationId,
                    DeviceDisplayName = "主工作台"
                }
            ]
        };
        var v2Audit = new PageResult<KeyVaultAccessLogView>
        {
            Items =
            [
                new KeyVaultAccessLogView
                {
                    AuditId = Guid.NewGuid(),
                    EntryId = v2Entry.EntryId,
                    EntryDisplayNameSnapshot = "工作",
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomainSnapshot = "example.com",
                    SiteOriginSnapshot = "https://example.com",
                    Action = KeyVaultAuditActions.GrantSaved,
                    ActorKind = "user",
                    FixedSummary = "更新设备绑定",
                    Status = "succeeded",
                    OccurredAt = DateTimeOffset.UtcNow,
                    DeviceConnectorId = pairedConnectorId,
                    DeviceInstallationId = pairedInstallationId,
                    DeviceDisplayName = "主工作台"
                }
            ]
        };
        var v2Admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetKeyVaultCatalogAsync) => Task.FromResult(v2Catalog),
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync) => Task.FromResult(v2Usage),
            nameof(IAdminService.GetKeyVaultAuditLogsAsync) => Task.FromResult(v2Audit),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(TeamAgentsForTest((Guid)args![0]!)),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(CountedConnectors()),
            nameof(IAdminService.SaveKeyVaultGrantAsync) => Task.FromResult(Captured<SaveKeyVaultGrantCommand, KeyVaultEntryView>(args, 1, value => savedGrant = value, v2Entry)),
            _ => throw new NotSupportedException(method.Name)
        });
        AgentsResult TeamAgentsForTest(Guid requestedTeamId)
        {
            Assert(requestedTeamId == teamId, "LoadFriendsAsync did not pass teamId to GetTeamAgentsAsync");
            return new AgentsResult
            {
                Agents =
                [
                    new AgentAdminView
                    {
                        AgentId = grant.AgentId,
                        TeamId = teamId,
                        Name = "合成好友",
                        Role = "friend",
                        Responsibilities = "合成职责",
                        Permissions = [],
                        Archived = false,
                        Version = 1
                    },
                    new AgentAdminView
                    {
                        AgentId = Guid.NewGuid(),
                        TeamId = teamId,
                        Name = "已归档好友",
                        Role = "friend",
                        Responsibilities = "已归档",
                        Permissions = [],
                        Archived = true,
                        Version = 1
                    }
                ]
            };
        }
        ConnectorsResult CountedConnectors()
        {
            connectorCalls++;
            return new ConnectorsResult
            {
                Connectors =
                [
                    new ConnectorView
                    {
                        ConnectorId = pairedConnectorId,
                        AgentId = grant.AgentId,
                        EntryType = "receiver",
                        DisplayName = "主工作台",
                        ReceiverPathKind = "windows",
                        IsReceiverOnline = true,
                        ReceiverInstallationId = pairedInstallationId,
                        ProjectAllowlist = [],
                        Capabilities = []
                    },
                    new ConnectorView
                    {
                        ConnectorId = unpairedConnectorId,
                        AgentId = grant.AgentId,
                        EntryType = "receiver",
                        DisplayName = "未配对设备",
                        ReceiverInstallationId = null,
                        ProjectAllowlist = [],
                        Capabilities = []
                    },
                    new ConnectorView
                    {
                        ConnectorId = revokedConnectorId,
                        AgentId = grant.AgentId,
                        EntryType = "receiver",
                        DisplayName = "已吊销设备",
                        ReceiverInstallationId = Guid.NewGuid(),
                        RevokedAt = DateTimeOffset.UtcNow,
                        ProjectAllowlist = [],
                        Capabilities = []
                    },
                    new ConnectorView
                    {
                        ConnectorId = Guid.NewGuid(),
                        AgentId = grant.AgentId,
                        EntryType = "mcp",
                        DisplayName = "非 Receiver 连接器",
                        ProjectAllowlist = [],
                        Capabilities = []
                    }
                ]
            };
        }

        var v2Gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            v2Admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, KeyVault = true, KeyVaultWebsiteAccounts = true, KeyVaultDeviceBindings = true });
        var v2Source = new GatewayKeyVaultSource(v2Gateway, () => Task.FromResult<Guid?>(teamId));
        var v2Website = new GatewayKeyVaultWebsiteSource(v2Gateway, () => Task.FromResult<Guid?>(teamId));
        Assert(v2Website.SupportsDeviceBindings, "website source did not enable device bindings from Hub meta");
        var v2Groups = PumpResult(v2Website.GetAsync(CancellationToken.None));
        Assert(v2Groups[0].Accounts[0].Grants is [{ HasDeviceBindings: true }]
            && v2Groups[0].Accounts[0].Grants![0].DeviceBindings![0].ConnectorId == pairedConnectorId
            && v2Groups[0].Accounts[0].Grants![0].DeviceBindingsText.Contains("主工作台", StringComparison.Ordinal),
            "grant device bindings were not mapped on website account grants");
        var v2Devices = PumpResult(v2Website.GetDevicesAsync(CancellationToken.None));
        Assert(connectorCalls == 1 && v2Devices.Count == 3
            && v2Devices.Single(item => item.ConnectorId == pairedConnectorId).CanBind
            && !v2Devices.Single(item => item.ConnectorId == unpairedConnectorId).CanBind
            && !v2Devices.Single(item => item.ConnectorId == revokedConnectorId).CanBind,
            "team receiver connectors were not filtered or paired/revoked status mapped correctly");
        var v2Friends = PumpResult(v2Website.GetFriendsAsync(CancellationToken.None));
        Assert(v2Friends.Count == 1 && v2Friends[0].AgentId == grant.AgentId && v2Friends[0].DisplayName == "合成好友",
            "website source did not load active team agents via GetTeamAgentsAsync");
        var v2WebsiteUsage = PumpResult(v2Website.GetUsageAsync("https://example.com", null, null, CancellationToken.None));
        Assert(v2WebsiteUsage.Items.Count == 1 && v2WebsiteUsage.Items[0].HasDevice
            && v2WebsiteUsage.Items[0].DeviceConnectorId == pairedConnectorId
            && v2WebsiteUsage.Items[0].DeviceLabel.Contains("主工作台", StringComparison.Ordinal),
            "website usage record did not map device metadata");
        var v2Snapshot = PumpResult(v2Source.GetAsync(CancellationToken.None));
        Assert(v2Snapshot.Friends.Count == 1 && v2Snapshot.Friends[0].AgentId == grant.AgentId,
            "general Key Vault source did not load active team agents via GetTeamAgentsAsync");
        Assert(v2Snapshot.Audit.Count == 1
            && v2Snapshot.Audit[0].SiteLabel == "https://example.com"
            && v2Snapshot.Audit[0].DeviceLabel.Contains("主工作台", StringComparison.Ordinal),
            "audit log did not map site snapshot and device metadata");

        savedGrant = null;
        Pump(v2Website.SaveGrantAsync(v2Entry.EntryId, v2Grant.GrantId, v2Grant.Version, new KeyVaultGrantDraft(
            grant.AgentId, KeyVaultScopeKinds.AnyAuthorizedSession, null, null, ["browser_login"], null, null, null, "https://example.com", [pairedConnectorId]),
            CancellationToken.None));
        Assert(savedGrant?.AllowedReceiverConnectorIds is { Count: 1 } && savedGrant.AllowedReceiverConnectorIds[0] == pairedConnectorId,
            "website grant save did not pass selected receiver connector IDs when KeyVaultDeviceBindings was enabled");

        savedGrant = null;
        Pump(v2Website.SaveGrantAsync(v2Entry.EntryId, v2Grant.GrantId, v2Grant.Version, new KeyVaultGrantDraft(
            grant.AgentId, KeyVaultScopeKinds.AnyAuthorizedSession, null, null, ["browser_login"], null, null, null, "https://example.com", []),
            CancellationToken.None));
        Assert(savedGrant?.AllowedReceiverConnectorIds is { Count: 0 },
            "website grant save did not pass explicit empty array when clearing device bindings");

        savedGrant = null;
        Pump(v2Source.SaveGrantAsync(generalEntry.EntryId, null, 0, new KeyVaultGrantDraft(
            grant.AgentId, KeyVaultScopeKinds.Project, grant.ProjectId, null, ["chat"], null, null, null),
            CancellationToken.None));
        Assert(savedGrant?.AllowedReceiverConnectorIds is null,
            "general credential grant save unexpectedly sent receiver device bindings");
    }

    private static CommandResult<TResult> Captured<TCommand, TResult>(object?[]? args, int index, Action<TCommand> capture, TResult result)
    {
        capture((TCommand)args![index]!);
        return Result(result);
    }

    private static CommandResult<T> Result<T>(T data) => new()
    {
        RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = data
    };

    private static void CheckSettingsIntegration()
    {
        var source = new FakeSource();
        var vm = new AllSettingsViewModel(
            new SettingsViewModel(),
            new ArchivedConversationsViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new RoleManagementViewModel(Gateway(), () => Task.FromResult<Guid?>(null), new TeamRoleCatalog(Gateway(), () => Task.FromResult<Guid?>(null))),
            new ExtensionCatalogViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new UserProfileViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            keyVault: new KeyVaultViewModel(source));
        Assert(vm.HasKeyVault && vm.SupportsKeyVault && vm.Nav["KeyVaultWebsite"] && vm.Nav["KeyVaultCredentials"]
            && vm.IsAvailable(SettingsCategory.KeyVaultWebsite) && vm.IsAvailable(SettingsCategory.KeyVaultCredentials),
            "a capable Hub did not expose the Key Vault navigation page");
        vm.Category = SettingsCategory.KeyVaultWebsite;
        Assert(vm.IsKeyVaultCategory, "selecting Key Vault did not open its settings page");

        var unsupportedSource = new FakeSource { Supported = false };
        var unsupported = new AllSettingsViewModel(
            new SettingsViewModel(),
            new ArchivedConversationsViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new RoleManagementViewModel(Gateway(), () => Task.FromResult<Guid?>(null), new TeamRoleCatalog(Gateway(), () => Task.FromResult<Guid?>(null))),
            new ExtensionCatalogViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new UserProfileViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            keyVault: new KeyVaultViewModel(unsupportedSource));
        Assert(unsupported.HasKeyVault && !unsupported.SupportsKeyVault && unsupported.Nav["KeyVaultWebsite"]
            && unsupported.Nav["KeyVaultCredentials"]
            && unsupported.IsAvailable(SettingsCategory.KeyVaultWebsite),
            "the Key Vault navigation entry disappeared without server capability");
        unsupported.Category = SettingsCategory.KeyVaultWebsite;
        Assert(unsupported.IsKeyVaultCategory && unsupported.KeyVault!.IsUnavailable && unsupportedSource.GetCalls == 0,
            "an unsupported Key Vault page did not stay visible with an unavailable state or sent a request");

        unsupportedSource.Supported = true;
        unsupported.OnConnectionChanged();
        WaitFor(() => unsupported.SupportsKeyVault && !unsupported.KeyVault!.IsUnavailable,
            "Key Vault capability restore");
        unsupportedSource.Supported = false;
        unsupported.OnConnectionChanged();
        Assert(!unsupported.SupportsKeyVault && unsupported.IsKeyVaultCategory && unsupported.KeyVault!.IsUnavailable
            && unsupported.KeyVault.Entries.Count == 0,
            "losing Key Vault capability did not return to the unavailable state");

        var staleSource = new FakeSource();
        var staleModel = new KeyVaultViewModel(staleSource);
        var staleGate = new TaskCompletionSource<KeyVaultSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        staleSource.GetOverride = _ => staleGate.Task;
        var staleRead = staleModel.RefreshAsync();
        staleSource.Supported = false;
        staleModel.OnConnectionChanged();
        staleGate.SetResult(new KeyVaultSnapshot(true, null, [], [],
            [Entry("迟到的租户条目", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false)], [], [], []));
        Pump(staleRead);
        Assert(staleModel.Entries.Count == 0 && staleModel.IsUnavailable,
            "a late credential catalog reply refilled the view after Key Vault capability was lost");

        var websiteSource = new FakeWebsiteSource
        {
            Groups = [new KeyVaultWebsiteGroup("example.com", ["https://example.com"], [])]
        };
        var combined = new KeyVaultViewModel(new FakeSource(), new KeyVaultWebsiteViewModel(websiteSource));
        Pump(combined.OpenAsync());
        Pump(combined.Websites.OpenAsync());
        Assert(combined.Websites.Groups.Count == 1, "website capability fixture did not load");
        websiteSource.Supported = false;
        combined.OnConnectionChanged();
        Assert(combined.Websites.IsUnavailable && combined.Websites.Groups.Count == 0,
            "a website capability change was not propagated when the credential capability stayed unchanged");
    }

    private static void CheckAllSettingsWindow(string? screenshots)
    {
        var calls = 0;
        var entry = new KeyVaultEntryView
        {
            EntryId = Guid.NewGuid(),
            Version = 1,
            SecretVersion = 1,
            DisplayName = "合成网站账号",
            AccountLabel = "work",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteDomain = "example.com",
            SiteOrigin = "https://example.com",
            OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = ["browser_login"],
            Status = KeyVaultEntryStatuses.Active,
            SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true,
            HasUsername = true,
            HasPassword = true,
            SecretHint = "••••",
            Consumable = false,
            ConsumptionStatus = KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = [],
            ActiveLeaseCount = 0,
            Grants = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var tokenEntry = new KeyVaultEntryView
        {
            EntryId = Guid.NewGuid(),
            Version = 1,
            SecretVersion = 1,
            DisplayName = "合成其他凭据",
            Kind = KeyVaultCredentialKinds.Token,
            OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = ["chat"],
            Status = KeyVaultEntryStatuses.Active,
            SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true,
            HasUsername = false,
            HasPassword = false,
            SecretHint = "••••",
            Consumable = false,
            ConsumptionStatus = KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = [],
            ActiveLeaseCount = 0,
            Grants = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var catalog = new KeyVaultCatalogView
        {
            Consumers = [],
            Entries = [entry, tokenEntry],
            ActiveSessions = [],
            WebsiteDomains =
            [
                new KeyVaultWebsiteDomainGroupView
                {
                    SiteDomain = "example.com",
                    Origins = ["https://example.com"],
                    TotalAccounts = 1,
                    ActiveAccounts = 1,
                    PendingApprovalAccounts = 0,
                    RevokedAccounts = 0,
                    GrantedFriendsCount = 0,
                    ActiveLeaseCount = 0,
                    EntryIds = [entry.EntryId],
                    LatestUpdatedAt = DateTimeOffset.UtcNow,
                    LatestUsedAt = null
                }
            ]
        };
        Task<KeyVaultCatalogView> Catalog()
        {
            calls++;
            return Task.FromResult(catalog);
        }

        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult { Agents = [] }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            nameof(IAdminService.GetKeyVaultCatalogAsync) => Catalog(),
            nameof(IAdminService.GetKeyVaultUsernamesAsync) when (string)args![0]! == KeyVaultEntryCategories.WebsiteAccount =>
                Task.FromResult<IReadOnlyList<KeyVaultUsernameView>>(
                    [new() { EntryId = entry.EntryId, SecretVersion = entry.SecretVersion, Username = "alex@example.com" }]),
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync) => Task.FromResult(new PageResult<KeyVaultUsageRecordView> { Items = [], NextCursor = null }),
            nameof(IAdminService.GetKeyVaultAuditLogsAsync) => Task.FromResult(new PageResult<KeyVaultAccessLogView> { Items = [], NextCursor = null }),
            _ => throw new NotSupportedException(method.Name)
        });
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var clientDir = Path.Combine(Path.GetTempPath(), "HarnessHub-kv-settings-" + Guid.NewGuid().ToString("N"));
        var shell = new MainWindowViewModel(
            new KeyVaultSettingsInfo(),
            queries,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(clientDir),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true });
        shell.Settings.IsReducedMotion = true;
        var settings = shell.AllSettings;
        var keyVault = settings.KeyVault!;
        Assert(settings.HasKeyVault && !settings.SupportsKeyVault && !keyVault.IsSupported,
            "the settings shell did not start with the unsupported Key Vault state");
        settings.Category = SettingsCategory.Profile;
        var window = new AllSettingsWindow(shell, _ => { }) { Width = 920, Height = 660, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var panel = (KeyVaultView)window.FindName("KeyVaultPanel");
            var navKeyVaultWebsite = (RadioButton)window.FindName("KeyVaultWebsiteCategory");
            var navKeyVaultCredentials = (RadioButton)window.FindName("KeyVaultCredentialsCategory");
            var navKeyVaultGroup = (FrameworkElement)window.FindName("KeyVaultSubItems");
            var navProfile = (RadioButton)window.FindName("ProfileCategory");
            var navAppearance = (RadioButton)window.FindName("FirstCategory");
            Assert(panel.Visibility == Visibility.Collapsed && !panel.IsVisible && navProfile.IsChecked == true,
                "the Key Vault panel overlapped the default Profile category or the profile item was not selected");
            Assert(navKeyVaultWebsite.Visibility == Visibility.Visible && navKeyVaultCredentials.Visibility == Visibility.Visible,
                "the Key Vault navigation items were hidden before the Hub capability was probed");
            Save(window, screenshots, "key-vault-settings-profile.png");

            navKeyVaultWebsite.IsChecked = true;
            Drain();
            Assert(settings.IsKeyVaultCategory && panel.Visibility == Visibility.Visible && panel.IsVisible,
                "selecting the Key Vault settings item did not show its panel");
            WaitFor(() => keyVault.IsUnavailable && keyVault.Websites.IsUnavailable, "unsupported Key Vault status");
            WaitStable(panel);
            var unavailableText = keyVault.UnavailableText;
            var warningCount = Descendants<TextBlock>(panel).Count(block => block.IsVisible && block.Text == unavailableText);
            Assert(calls == 0 && warningCount == 1
                && !Descendants<WebsiteAccountsView>(panel).Any(view => view.IsVisible),
                "the unsupported Key Vault page sent a request, duplicated its hint, or left management content visible");
            Save(window, screenshots, "key-vault-settings-unsupported.png");

            settings.SearchText = "vault";
            Drain();
            Assert(navKeyVaultGroup.Visibility == Visibility.Visible
                && navKeyVaultWebsite.Visibility == Visibility.Visible && navKeyVaultCredentials.Visibility == Visibility.Visible
                && settings.Nav["KeyVaultWebsite"] && settings.Nav["KeyVaultCredentials"],
                "searching did not keep the Key Vault submenu when unsupported");
            settings.SearchText = "网站";
            Drain();
            Assert(navKeyVaultGroup.Visibility == Visibility.Visible
                && navKeyVaultWebsite.Visibility == Visibility.Visible && navKeyVaultCredentials.Visibility == Visibility.Collapsed,
                "searching the website submenu title did not filter the Key Vault group");
            settings.SearchText = "凭据";
            Drain();
            Assert(navKeyVaultGroup.Visibility == Visibility.Visible
                && navKeyVaultWebsite.Visibility == Visibility.Collapsed && navKeyVaultCredentials.Visibility == Visibility.Visible,
                "searching the credential submenu title did not filter the Key Vault group");
            settings.SearchText = "no-such-settings";
            Drain();
            Assert(navKeyVaultWebsite.Visibility == Visibility.Collapsed && navKeyVaultCredentials.Visibility == Visibility.Collapsed,
                "search results did not hide the Key Vault submenu");
            settings.SearchText = string.Empty;
            Drain();

            navAppearance.IsChecked = true;
            Drain();
            Assert(panel.Visibility == Visibility.Collapsed && settings.IsAppearance,
                "switching to another category left the Key Vault panel visible");

            navKeyVaultWebsite.IsChecked = true;
            Drain();
            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: true, deviceBindings: true, usernames: true);
            settings.OnConnectionChanged();
            WaitFor(() => settings.SupportsKeyVault && keyVault.IsSupported && !keyVault.IsUnavailable
                && keyVault.Websites.Groups.Count == 1 && calls > 0,
                "Key Vault capability restore in the settings window");
            WaitStable(panel);
            var websiteView = Descendants<WebsiteAccountsView>(panel).First(view => view.IsVisible);
            Assert(panel.Visibility == Visibility.Visible && keyVault.ShowWebsiteSection
                && !HasVisibleText(panel, unavailableText),
                "the supported Key Vault kept the unavailable panel or lost its section");
            Assert(Descendants<TextBlock>(websiteView).Count(tb => tb.IsVisible && tb.Text == "https://example.com") == 1
                && Descendants<Expander>(websiteView).Count() == 0
                && Descendants<ListBox>(websiteView).Count() == 0
                && !HasVisibleText(websiteView, Loc.T("KeyVault.Website.Usage")),
                "WebsiteAccountsView kept duplicate site panels, detail cards, usage list, or inline grant sections");
            var rowEditButton = Descendants<Button>(websiteView).First(b =>
                b.IsVisible && b.IsEnabled && ReferenceEquals(b.Command, keyVault.Websites.EditAccountCommand));
            var rowRevokeButton = Descendants<Button>(websiteView).First(b =>
                b.IsVisible && b.IsEnabled && ReferenceEquals(b.Command, keyVault.Websites.RevokeAccountCommand));
            var rowDeleteButton = Descendants<Button>(websiteView).First(b =>
                b.IsVisible && b.IsEnabled && ReferenceEquals(b.Command, keyVault.Websites.DeleteAccountCommand));
            Assert(!Descendants<Button>(websiteView).Any(b => b.IsVisible && ReferenceEquals(b.Command, keyVault.Websites.ApproveAccountCommand))
                && rowEditButton.ToolTip is string editTip && editTip.Contains("合成网站账号", StringComparison.Ordinal)
                && System.Windows.Automation.AutomationProperties.GetName(rowEditButton).Contains("合成网站账号", StringComparison.Ordinal)
                && rowRevokeButton.ToolTip is string revokeTip && revokeTip.Contains("合成网站账号", StringComparison.Ordinal)
                && rowDeleteButton.ToolTip is string deleteTip && deleteTip.Contains("合成网站账号", StringComparison.Ordinal),
                "WebsiteAccountsView row icon buttons lacked accessible tooltips or names");

            ScrollSettingsToTop(window);
            Save(window, screenshots, "key-vault-website-list.png");
            WithPalette("Dark", () =>
            {
                WaitStable(panel);
                Save(window, screenshots, "key-vault-website-list-dark.png");
            });

            ((IInvokeProvider)new ButtonAutomationPeer(rowEditButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => keyVault.Websites.IsAccountEditorOpen && keyVault.Websites.AccountEditor?.DisplayName == "合成网站账号",
                "clicking row edit icon button opened WebsiteAccountEditorWindow");
            var rowEditDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            WaitStable(rowEditDialog);
            var stored = keyVault.Websites.AccountEditor!.CredentialRows.Single();
            Assert(HasVisibleText(websiteView, "alex@example.com") && HasVisibleText(rowEditDialog, "alex@example.com")
                && stored.DisplayUsername == "alex@example.com" && stored.Username.Length == 0 && !stored.HasPasswordDraft
                && !keyVault.Websites.Groups.Single().Accounts.Single().ToString().Contains("alex@example.com", StringComparison.Ordinal),
                "the username must be visible for comparison without entering the draft or logs");
            Save(window, screenshots, "key-vault-website-saved.png");
            SettingsHeaderChecks.Invoke(rowEditDialog.AddCredentialButton);
            WaitFor(() => Descendants<PasswordBox>(rowEditDialog).Count() == 2, "added comparison row");
            var replacement = Descendants<PasswordBox>(rowEditDialog).First();
            replacement.Password = "temporary-replacement";
            var remove = Descendants<Button>(rowEditDialog).Single(b => ReferenceEquals(b.Command, stored.ToggleRemoveCommand));
            SettingsHeaderChecks.Invoke(remove);
            WaitFor(() => stored.MarkedForDelete && !stored.HasPasswordDraft && replacement.Password.Length == 0, "remove clears password");
            SettingsHeaderChecks.Invoke(remove);
            WaitFor(() => !stored.MarkedForDelete && !stored.HasPasswordDraft && replacement.Password.Length == 0, "undo keeps the cleared draft empty");
            Assert(HasVisibleText(rowEditDialog, "alex@example.com"), "undo lost the saved username");
            SettingsHeaderChecks.Invoke(SettingsEditorChecks.ActionButton(rowEditDialog, "CloseButton"));
            WaitFor(() => !keyVault.Websites.IsAccountEditorOpen, "closed row edit dialog");

            var addButton = (Button)websiteView.FindName("AddWebsiteAccountButton");
            WaitFor(() => addButton.IsEnabled && !keyVault.Websites.IsBusy, "website add button enabled");
            var addPeer = new ButtonAutomationPeer(addButton);
            ((IInvokeProvider)addPeer.GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(() => keyVault.Websites.IsAccountEditorOpen, "website account editor");
            var websiteDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            WaitStable(websiteDialog);
            Save(window, screenshots, "key-vault-website-create.png");
            var websiteEditor = keyVault.Websites.AccountEditor!;
            websiteEditor.Password = "retained-website-secret";
            keyVault.Websites.NewAccountCommand.Execute(null);
            Drain();
            Assert(ReferenceEquals(websiteEditor, keyVault.Websites.AccountEditor)
                && websiteEditor.Password == "retained-website-secret"
                && ReferenceEquals(PopupSurface.Find<WebsiteAccountEditorWindow>(window), websiteDialog),
                "a repeated website create replaced the open editor or lost its sensitive draft");

            SettingsUsabilityChecks.CheckHint(websiteDialog, "OriginHelp", "KeyVault.Website.Editor.OriginHelp");
            var siteOriginBox = (TextBox)websiteDialog.FindName("SiteOriginBox");
            var displayNameBox = (TextBox)websiteDialog.FindName("DisplayNameBox");
            var addCredentialButton = (Button)websiteDialog.FindName("AddCredentialButton");
            siteOriginBox.Text = "https://portal.example.com";
            displayNameBox.Text = "合成工作门户";
            var addCredentialPeer = new ButtonAutomationPeer(addCredentialButton);
            ((IInvokeProvider)addCredentialPeer.GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => websiteEditor.CredentialRows.Count == 2 && Descendants<PasswordBox>(websiteDialog).Count() == 2,
                "website multi-credential rows ready");
            websiteEditor.CredentialRows[0].Username = "alice@example.com";
            websiteEditor.CredentialRows[1].Username = "bob@example.com";
            var passwordBoxes = Descendants<PasswordBox>(websiteDialog).ToList();
            passwordBoxes[0].Password = "synthetic-password-01";
            passwordBoxes[1].Password = "synthetic-password-02";
            WaitStable(websiteDialog);
            Assert(websiteEditor.SiteOrigin == "https://portal.example.com"
                && websiteEditor.DisplayName == "合成工作门户"
                && websiteEditor.CredentialRows[0].Password == "synthetic-password-01"
                && websiteEditor.CredentialRows[1].Password == "synthetic-password-02",
                "website multi-credential editor controls did not sync back to view-model");
            var avatars = Descendants<Image>(websiteDialog).Where(image => image.Name == "Avatar").ToArray();
            Assert(avatars.Length == 2 && avatars[0].Source != avatars[1].Source, "website rows must have distinct visual markers");
            Save(window, screenshots, "key-vault-website-editor-multi.png");
            var protocol = websiteDialog.ProtocolPicker;
            SettingsUsabilityChecks.CheckJoinedPicker(protocol, screenshots, "key-vault-protocol-drop.png");
            var before = addCredentialButton.TranslatePoint(new Point(), window);
            protocol.SelectedItem = "http://";
            WaitStable(websiteDialog);
            Assert(websiteEditor.SiteOrigin == "http://portal.example.com" && siteOriginBox.Text == "portal.example.com"
                && websiteDialog.HttpNote.IsVisible && websiteDialog.HttpNote.TranslatePoint(new Point(), siteOriginBox).Y < 0
                && (addCredentialButton.TranslatePoint(new Point(), window) - before).Length < 1,
                "the HTTP hint must fit beside the address label without moving the form");
            Save(window, screenshots, "key-vault-website-http.png");
            window.Width = 560;
            WaitStable(websiteDialog);
            SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            Save(window, screenshots, "key-vault-website-http-560.png");
            window.Width = 920;
            siteOriginBox.Text = "https://portal.example.com";
            WaitStable(websiteDialog);
            Assert(!websiteDialog.HttpNote.IsVisible && websiteEditor.SiteProtocol == "https://" && siteOriginBox.Text == "portal.example.com",
                "pasting a full HTTPS origin should split its scheme and dismiss the HTTP hint");
            WithPalette("Dark", () =>
            {
                WaitStable(websiteDialog);
                Assert(siteOriginBox.Template?.FindName("Frame", siteOriginBox) is Border siteFrame
                    && siteFrame.Background is SolidColorBrush siteBrush
                    && Luminance(siteBrush) < 0.25
                    && passwordBoxes[0].Template?.FindName("Frame", passwordBoxes[0]) is Border pwdFrame
                    && pwdFrame.Background is SolidColorBrush pwdBrush
                    && Luminance(pwdBrush) < 0.25,
                    "WebsiteAccountEditorWindow inputs did not adapt to Dark theme surface");
                Save(window, screenshots, "key-vault-website-editor-multi-dark.png");
            });

            var clearPassword = Descendants<Button>(websiteDialog).Single(b => ReferenceEquals(b.Tag, passwordBoxes[0]));
            SettingsHeaderChecks.Invoke(clearPassword);
            WaitFor(() => passwordBoxes[0].Password.Length == 0 && !websiteEditor.CredentialRows[0].HasPasswordDraft,
                "clear password resets the draft");
            Assert(passwordBoxes[1].Password.Length > 0 && websiteEditor.CredentialRows[1].HasPasswordDraft,
                "clearing one password must not affect another");
            navKeyVaultCredentials.IsChecked = true;
            Drain();
            WaitFor(() => keyVault.ShowCredentialsSection && keyVault.Entries.Count == 1,
                "other credentials section");
            Assert(keyVault.Websites.AccountEditor is null && !websiteDialog.IsOpen && passwordBoxes.All(box => box.Password.Length == 0),
                "switching to other credentials did not clear the website account draft or close its dialog");
            WaitStable(panel);
            Assert(!Descendants<WebsiteAccountsView>(panel).Any(view => view.IsVisible)
                && Descendants<ListBox>(panel).Any(list => list.IsVisible),
                "the other credentials section did not replace the website account page");
            Assert(keyVault.Entries.Count == 1 && keyVault.Entries[0].EntryId == tokenEntry.EntryId
                && keyVault.Entries.All(item => item.EntryId != entry.EntryId)
                && keyVault.Websites.Groups.SelectMany(group => group.Accounts).Any(account => account.AccountId == entry.EntryId),
                "the website account appeared in both sections or the general credential was hidden");
            ScrollSettingsToTop(window);
            Assert(keyVault.Websites.Groups.SelectMany(g => g.Accounts).All(a => a.Username is null)
                && keyVault.Websites.SelectedAccount?.Username is null, "a hidden category retained full usernames");
            Save(window, screenshots, "key-vault-other-credentials.png");

            keyVault.NewEntryCommand.Execute(null);
            Assert(keyVault.Editor is not null, "the other credentials editor did not open");
            var credentialDialog = SettingsEditorChecks.Require<KeyVaultEntryEditorWindow>(window);
            WaitStable(credentialDialog);
            SettingsUsabilityChecks.CheckHint(credentialDialog, "PurposeHelp", "KeyVault.Editor.PurposeHint");
            Save(window, screenshots, "key-vault-token-create.png");
            CredentialFormChecks.Check(window, credentialDialog, keyVault, screenshots);
            var credentialEditor = keyVault.Editor!;
            var tokenBox = (PasswordBox)credentialDialog.FindName("TokenBox");
            tokenBox.Password = "retained-token-secret";
            keyVault.NewEntryCommand.Execute(null);
            Drain();
            Assert(ReferenceEquals(credentialEditor, keyVault.Editor)
                && credentialEditor.Token == "retained-token-secret"
                && ReferenceEquals(PopupSurface.Find<KeyVaultEntryEditorWindow>(window), credentialDialog),
                "a repeated credential create replaced the open editor or lost its sensitive draft");
            navKeyVaultWebsite.IsChecked = true;
            Drain();
            Assert(keyVault.Editor is null && !credentialDialog.IsOpen && tokenBox.Password.Length == 0,
                "switching back to website accounts did not clear the credential draft or close its dialog");

            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: false);
            settings.OnConnectionChanged();
            WaitFor(() => settings.SupportsKeyVault && !keyVault.IsUnavailable && keyVault.Websites.IsUnavailable,
                "website-only capability loss");
            WaitStable(panel);
            Assert(keyVault.ShowWebsiteSection && !HasVisibleText(panel, unavailableText)
                && HasVisibleText(panel, keyVault.Websites.UnavailableText)
                && Descendants<WebsiteAccountsView>(panel).Any(view => view.IsVisible)
                && !keyVault.Websites.ShowsEmptyState,
                "website-only capability loss did not show exactly one website hint and keep the website page");
            Save(window, screenshots, "key-vault-settings-website-unsupported.png");
            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: true);
            settings.OnConnectionChanged();
            WaitFor(() => !keyVault.Websites.IsUnavailable && keyVault.Websites.Groups.Count == 1,
                "website capability restore");

            keyVault.Websites.NewAccountCommand.Execute(null);
            var capabilityDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            keyVault.Websites.AccountEditor!.Password = "capability-close-secret";
            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: false);
            settings.OnConnectionChanged();
            WaitFor(() => keyVault.Websites.AccountEditor is null && !capabilityDialog.IsVisible,
                "capability change dialog close");
            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: true);
            settings.OnConnectionChanged();
            WaitFor(() => !keyVault.Websites.IsUnavailable, "website capability restore after dialog close");

            keyVault.Websites.NewAccountCommand.Execute(null);
            var closingWebsiteEditor = keyVault.Websites.AccountEditor!;
            closingWebsiteEditor.Password = "synthetic-settings-secret-2";
            var closingWebsiteDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            closingWebsiteEditor.IsSaving = true;
            closingWebsiteDialog.Close();
            Drain();
            Assert(closingWebsiteDialog.IsVisible && ReferenceEquals(keyVault.Websites.AccountEditor, closingWebsiteEditor),
                "closing WebsiteAccountEditorWindow must be blocked while IsSaving == true");
            closingWebsiteEditor.IsSaving = false;
            window.Close();
            Drain();
            Assert(keyVault.Websites.AccountEditor is null && !closingWebsiteDialog.IsVisible,
                "closing the settings window did not clear the website account draft");

            window = new AllSettingsWindow(shell, _ => { }) { Height = 620, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            window.Width = 560;
            Drain();
            Assert(keyVault.Websites.Groups.Count == 1, "reopening AllSettingsWindow onto KeyVaultWebsite kept website accounts populated");
            var narrowPanel = (KeyVaultView)window.FindName("KeyVaultPanel");
            var layoutRoot = (Grid)window.FindName("LayoutRoot");
            var contentScroll = (ScrollViewer)window.FindName("ContentScroll");
            WaitFor(() => Math.Abs(window.ActualWidth - 560) < 1 && layoutRoot.ColumnDefinitions[0].ActualWidth < 170
                && Math.Abs(contentScroll.Padding.Left - 18) < 0.5, "responsive narrow settings layout");
            WaitStable(narrowPanel);
            Assert(narrowPanel.Visibility == Visibility.Visible && narrowPanel.ActualWidth > 0
                && Descendants<WebsiteAccountsView>(narrowPanel).Any(view => view.IsVisible)
                && narrowPanel.TranslatePoint(new Point(narrowPanel.ActualWidth, 0), window).X <= window.ActualWidth + 0.5,
                "the Key Vault panel did not remain inside the 560px window with its website section");
            ScrollSettingsToTop(window);
            Save(window, screenshots, "key-vault-settings-light-560.png");
            WithPalette("Dark", () =>
            {
                WaitStable(narrowPanel);
                Assert(Descendants<WebsiteAccountsView>(narrowPanel).Any(view => view.IsVisible),
                    "the Key Vault website section disappeared in the dark theme");
                Save(window, screenshots, "key-vault-settings-dark-560.png");
            });
            var narrowWebsites = Descendants<WebsiteAccountsView>(narrowPanel).Single(view => view.IsVisible);
            SettingsHeaderChecks.Check(window, narrowWebsites, screenshots, "websites", "WebsiteCard", "WebsiteHeader",
                "WebsiteGroupsList", ["RefreshWebsitesButton", "AddWebsiteAccountButton"], () =>
                {
                    SettingsHeaderChecks.Invoke((Button)narrowWebsites.FindName("RefreshWebsitesButton"));
                    WaitFor(() => !keyVault.Websites.IsBusy && keyVault.Websites.HasGroups, "website refresh");
                });
            ((RadioButton)window.FindName("KeyVaultCredentialsCategory")).IsChecked = true;
            WaitFor(() => keyVault.ShowCredentialsSection && !keyVault.IsBusy && keyVault.HasEntries, "credential list");
            WaitStable(narrowPanel);
            SettingsHeaderChecks.Check(window, narrowPanel, screenshots, "credentials", "CredentialsCard",
                "CredentialsHeader", "EntryList", ["RefreshCredentialsButton", "NewEntryButton"], () =>
                {
                    SettingsHeaderChecks.Invoke((Button)narrowPanel.FindName("RefreshCredentialsButton"));
                    WaitFor(() => !keyVault.IsBusy && keyVault.HasEntries, "credential refresh");
                });
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckDeviceBindingsAndUi(string? screenshots)
    {
        var friendA = new KeyVaultFriendItem(Guid.NewGuid(), "合成好友 A");
        var friendB = new KeyVaultFriendItem(Guid.NewGuid(), "合成好友 B");
        var pairedOnline = Guid.NewGuid();
        var pairedOffline = Guid.NewGuid();
        var unpairedId = Guid.NewGuid();
        var revokedId = Guid.NewGuid();
        var friendBDevice = Guid.NewGuid();
        var missingBoundId = Guid.NewGuid();
        var entryId = Guid.NewGuid();

        IReadOnlyList<KeyVaultDeviceChoiceItem> allChoices =
        [
            new(pairedOnline, friendA.AgentId, "工作台-在线 · a1b2c3d4", Guid.NewGuid(), "Windows", IsOnline: true),
            new(pairedOffline, friendA.AgentId, "笔记本-离线 · b2c3d4e5", Guid.NewGuid(), "Linux / WSL", IsOnline: false),
            new(unpairedId, friendA.AgentId, "未配对设备 · c3d4e5f6", InstallationId: null, "Windows", IsOnline: true),
            new(revokedId, friendA.AgentId, "已吊销设备 · d4e5f607", Guid.NewGuid(), "Windows", IsOnline: false, IsRevoked: true),
            new(friendBDevice, friendB.AgentId, "乙端工作台 · e5f60718", Guid.NewGuid(), "Windows", IsOnline: true)
        ];

        var editor = new KeyVaultGrantEditor();
        editor.Reset(entryId, 1, grant: null, [friendA, friendB], "https://example.com", supportsDeviceBindings: false, allChoices);
        Assert(!editor.ShowDeviceBindings && editor.DeviceRows.Count == 0,
            "grant editor exposed device rows without device binding capability");
        editor.Friend = friendA;
        editor.PurposesText = "browser_login";
        Assert(editor.TryBuildDraft(out var legacyDraft) && legacyDraft.AllowedReceiverConnectorIds is null,
            "legacy grant draft did not keep AllowedReceiverConnectorIds null");

        editor.Reset(entryId, 1, grant: null, [friendA, friendB], "https://example.com", supportsDeviceBindings: true, allChoices);
        Assert(editor.ShowDeviceBindings && editor.ShowsSelectFriendForDevices && editor.DeviceRows.Count == 0,
            "grant editor did not prompt selecting a friend before showing receiver devices");
        editor.Friend = friendA;
        Assert(!editor.ShowsSelectFriendForDevices && editor.DeviceRows.Count == 4
            && editor.DeviceRows.All(row => row.ConnectorId != friendBDevice),
            "selecting friend A did not scope device rows strictly to friend A");
        var unpairedRow = editor.DeviceRows.Single(row => row.ConnectorId == unpairedId);
        var revokedRow = editor.DeviceRows.Single(row => row.ConnectorId == revokedId);
        Assert(!unpairedRow.IsSelectable && !revokedRow.IsSelectable,
            "unpaired or revoked receiver remained selectable");
        unpairedRow.IsSelected = true;
        revokedRow.IsSelected = true;
        Assert(!unpairedRow.IsSelected && !revokedRow.IsSelected,
            "disabled receiver accepted selection");

        var offlineRow = editor.DeviceRows.Single(row => row.ConnectorId == pairedOffline);
        offlineRow.IsSelected = true;
        Assert(editor.SelectedDevicesCount == 1 && !editor.ShowsUnselectedDeviceHint,
            "paired offline receiver could not be selected");

        editor.Friend = friendB;
        Assert(editor.DeviceRows.Count == 1 && editor.DeviceRows[0].ConnectorId == friendBDevice,
            "switching friend did not swap receiver device choices");
        editor.Friend = friendA;
        Assert(editor.DeviceRows.Single(row => row.ConnectorId == pairedOffline).IsSelected,
            "switching back did not restore friend A device selection");

        editor.PurposesText = "browser_login";
        Assert(editor.TryBuildDraft(out var singleDeviceDraft)
            && singleDeviceDraft.AllowedReceiverConnectorIds is { Count: 1 }
            && singleDeviceDraft.AllowedReceiverConnectorIds[0] == pairedOffline,
            "website grant draft did not capture the checked receiver connector ID");

        editor.DeviceRows.Single(row => row.ConnectorId == pairedOffline).IsSelected = false;
        Assert(editor.SelectedDevicesCount == 0 && editor.ShowsUnselectedDeviceHint
            && editor.TryBuildDraft(out var clearedDraft)
            && clearedDraft.AllowedReceiverConnectorIds is { Count: 0 },
            "clearing all receivers did not warn and emit explicit empty list");

        var existingGrant = new KeyVaultGrantItem(
            Guid.NewGuid(), entryId, 3, friendA.AgentId, friendA.DisplayName,
            KeyVaultGrantScopes.AnyAuthorizedSession, null, null, null, ["browser_login"], null, null,
            KeyVaultStatuses.Active, null, DateTimeOffset.UtcNow, "https://example.com",
            [
                new KeyVaultGrantDeviceItem(pairedOnline, allChoices[0].InstallationId!.Value, "工作台-在线"),
                new KeyVaultGrantDeviceItem(missingBoundId, Guid.NewGuid(), "失效历史设备")
            ]);
        editor.Reset(entryId, 2, existingGrant, [friendA, friendB], "https://example.com", supportsDeviceBindings: true, allChoices);
        var missingRow = editor.DeviceRows.Single(row => row.ConnectorId == missingBoundId);
        Assert(editor.DeviceRows.Single(row => row.ConnectorId == pairedOnline).IsSelected
            && !missingRow.IsSelectable && !missingRow.IsSelected
            && editor.TryBuildDraft(out var editDraft)
            && editDraft.AllowedReceiverConnectorIds!.SequenceEqual([pairedOnline]),
            "editing an existing grant kept a missing bound connector or dropped active bindings");

        var manyChoices = Enumerable.Range(0, KeyVaultContract.MaxDevicesPerGrant + 1)
            .Select(index => new KeyVaultDeviceChoiceItem(Guid.NewGuid(), friendA.AgentId, $"设备 {index}", Guid.NewGuid(), "Windows", IsOnline: true))
            .ToArray();
        editor.Reset(entryId, 2, grant: null, [friendA], "https://example.com", supportsDeviceBindings: true, manyChoices);
        editor.Friend = friendA;
        editor.PurposesText = "browser_login";
        foreach (var row in editor.DeviceRows) row.IsSelected = true;
        Assert(!editor.TryBuildDraft(out _) && !string.IsNullOrEmpty(editor.Error),
            "exceeding MaxDevicesPerGrant was not rejected");

        // Verify real WPF UI rendering, SelectedGroup.SiteDomain fix, capability gating, usage/audit device metadata, and narrow Light/Dark themes.
        var teamId = Guid.NewGuid();
        var grantId = Guid.NewGuid();
        var connId = pairedOnline;
        var connInstId = allChoices[0].InstallationId!.Value;
        var websiteEntry = new KeyVaultEntryView
        {
            EntryId = entryId,
            Version = 2,
            SecretVersion = 1,
            DisplayName = "公司门户",
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteDomain = "example.com",
            SiteOrigin = "https://example.com",
            AccountLabel = "工作账号",
            UsernameHint = "w•••@example.com",
            LastUsedAt = DateTimeOffset.UtcNow,
            OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = ["browser_login"],
            Status = KeyVaultEntryStatuses.Active,
            SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true,
            HasUsername = true,
            HasPassword = true,
            SecretHint = "••••",
            Consumable = true,
            ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
            SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
            ActiveLeaseCount = 0,
            Grants =
            [
                new KeyVaultGrantView
                {
                    GrantId = grantId,
                    EntryId = entryId,
                    Version = 3,
                    AgentId = friendA.AgentId,
                    AgentDisplayName = friendA.DisplayName,
                    ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
                    AllowedPurposes = ["browser_login"],
                    ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                    SiteOrigin = "https://example.com",
                    Status = KeyVaultGrantStatuses.Active,
                    DeviceBindings =
                    [
                        new KeyVaultGrantDeviceView
                        {
                            ConnectorId = connId,
                            InstallationId = connInstId,
                            DisplayName = "工作台-在线"
                        }
                    ],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            ],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var catalog = new KeyVaultCatalogView
        {
            Consumers = [],
            Entries = [websiteEntry],
            ActiveSessions = [],
            WebsiteDomains =
            [
                new KeyVaultWebsiteDomainGroupView
                {
                    SiteDomain = "example.com",
                    Origins = ["https://example.com"],
                    TotalAccounts = 1,
                    ActiveAccounts = 1,
                    PendingApprovalAccounts = 0,
                    RevokedAccounts = 0,
                    GrantedFriendsCount = 1,
                    ActiveLeaseCount = 0,
                    EntryIds = [entryId],
                    LatestUpdatedAt = DateTimeOffset.UtcNow,
                    LatestUsedAt = DateTimeOffset.UtcNow
                }
            ]
        };
        var usagePage = new PageResult<KeyVaultUsageRecordView>
        {
            Items =
            [
                new KeyVaultUsageRecordView
                {
                    UsageId = Guid.NewGuid(),
                    EntryId = entryId,
                    EntryDisplayName = "工作账号",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SecretVersion = 1,
                    SiteDomain = "example.com",
                    SiteOrigin = "https://example.com",
                    AgentDisplayName = friendA.DisplayName,
                    ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                    Purpose = "browser_login",
                    Status = KeyVaultUsageStatuses.Succeeded,
                    IsActiveSession = false,
                    StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    DeviceConnectorId = connId,
                    DeviceInstallationId = connInstId,
                    DeviceDisplayName = "工作台-在线"
                }
            ]
        };
        var auditPage = new PageResult<KeyVaultAccessLogView>
        {
            Items =
            [
                new KeyVaultAccessLogView
                {
                    AuditId = Guid.NewGuid(),
                    EntryId = entryId,
                    EntryDisplayNameSnapshot = "工作账号",
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomainSnapshot = "example.com",
                    SiteOriginSnapshot = "https://example.com",
                    Action = KeyVaultAuditActions.GrantSaved,
                    ActorKind = "user",
                    FixedSummary = "已授权指定设备自动登录",
                    Status = "succeeded",
                    OccurredAt = DateTimeOffset.UtcNow,
                    DeviceConnectorId = connId,
                    DeviceInstallationId = connInstId,
                    DeviceDisplayName = "工作台-在线"
                }
            ]
        };
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(
                (Guid)args![0]! == teamId
                    ? new AgentsResult
                    {
                        Agents =
                        [
                            new AgentAdminView
                            {
                                AgentId = friendA.AgentId,
                                TeamId = teamId,
                                Name = friendA.DisplayName,
                                Role = "friend",
                                Responsibilities = "合成职责",
                                Permissions = [],
                                Archived = false,
                                Version = 1
                            },
                            new AgentAdminView
                            {
                                AgentId = Guid.NewGuid(),
                                TeamId = teamId,
                                Name = "已归档成员",
                                Role = "friend",
                                Responsibilities = "已归档",
                                Permissions = [],
                                Archived = true,
                                Version = 1
                            }
                        ]
                    }
                    : throw new InvalidOperationException("Unexpected team_id in GetTeamAgentsAsync")),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
            {
                Connectors =
                [
                    new ConnectorView
                    {
                        ConnectorId = connId,
                        AgentId = friendA.AgentId,
                        EntryType = "receiver",
                        DisplayName = "工作台-在线",
                        ReceiverPathKind = "windows",
                        IsReceiverOnline = true,
                        ReceiverInstallationId = connInstId,
                        ProjectAllowlist = [],
                        Capabilities = []
                    },
                    new ConnectorView
                    {
                        ConnectorId = unpairedId,
                        AgentId = friendA.AgentId,
                        EntryType = "receiver",
                        DisplayName = "未配对设备",
                        ReceiverInstallationId = null,
                        ProjectAllowlist = [],
                        Capabilities = []
                    }
                ]
            }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }]
            }),
            nameof(IAdminService.GetKeyVaultCatalogAsync) => Task.FromResult(catalog),
            nameof(IAdminService.GetKeyVaultUsageHistoryAsync) => Task.FromResult(usagePage),
            nameof(IAdminService.GetKeyVaultAuditLogsAsync) => Task.FromResult(auditPage),
            _ => throw new NotSupportedException(method.Name)
        });
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var clientDir = Path.Combine(Path.GetTempPath(), "HarnessHub-kv-devices-" + Guid.NewGuid().ToString("N"));
        var shell = new MainWindowViewModel(
            new KeyVaultSettingsInfo(),
            queries,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(clientDir),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, KeyVault = true, KeyVaultWebsiteAccounts = true, KeyVaultDeviceBindings = true });
        shell.Settings.IsReducedMotion = true;
        var settings = shell.AllSettings;
        var keyVault = settings.KeyVault!;
        settings.Category = SettingsCategory.KeyVaultWebsite;

        var window = new AllSettingsWindow(shell, _ => { }) { Width = 860, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            WaitFor(() => keyVault.Websites.Groups.Count == 1 && keyVault.Websites.SelectedAccount is { Grants.Count: 1 },
                "website account load");
            var panel = (KeyVaultView)window.FindName("KeyVaultPanel");
            WaitStable(panel);
            var websiteView = Descendants<WebsiteAccountsView>(panel).First(view => view.IsVisible);
            Assert(Descendants<TextBlock>(websiteView).Any(tb => tb.IsVisible && tb.Text == "https://example.com")
                && HasVisibleText(websiteView, "公司门户")
                && Descendants<Expander>(websiteView).Count() == 0
                && !HasVisibleText(websiteView, keyVault.Websites.Groups[0].Accounts[0].Grants![0].AgentId.ToString())
                && !HasVisibleText(websiteView, "网页登录尚未接通；当前仅管理账号、授权与使用记录，不执行自动登录。"),
                "consolidated WebsiteAccountsView leaked AgentId, retained Expander, or omitted website entry");

            // Open WebsiteAccountEditorWindow while KeyVaultDeviceBindings=true and confirm obsolete LoginNotConnected caption stays hidden.
            keyVault.Websites.NewAccountCommand.Execute(null);
            WaitFor(() => keyVault.Websites.IsAccountEditorOpen, "website account editor open");
            var editorDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            WaitStable(editorDialog);
            Assert(!HasVisibleText(editorDialog, "网页登录尚未接通；当前仅管理账号、授权与使用记录，不执行自动登录。"),
                "WebsiteAccountEditorWindow kept obsolete LoginNotConnected note when KeyVaultDeviceBindings was enabled");
            editorDialog.Close();
            Drain();

            // Flip KeyVaultDeviceBindings off on the same connection and confirm compatibility fallback restores LoginNotConnected in editor.
            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: true, deviceBindings: false);
            settings.OnConnectionChanged();
            WaitFor(() => !keyVault.Websites.SupportsDeviceBindings
                && keyVault.Websites.ShowsLoginNotConnected
                && keyVault.Websites.Groups.Count == 1,
                "KeyVaultDeviceBindings downgrade refresh");
            keyVault.Websites.NewAccountCommand.Execute(null);
            WaitFor(() => keyVault.Websites.IsAccountEditorOpen, "website account editor reopened after downgrade");
            var downgradedDialog = SettingsEditorChecks.Require<WebsiteAccountEditorWindow>(window);
            WaitStable(downgradedDialog);
            Assert(HasVisibleText(downgradedDialog, "网页登录尚未接通；当前仅管理账号、授权与使用记录，不执行自动登录。"),
                "LoginNotConnected caption did not return inside WebsiteAccountEditorWindow when KeyVaultDeviceBindings became unsupported");
            downgradedDialog.Close();
            Drain();

            // Check general credentials view UsageHistory/AuditLog expanders render SiteDeviceSummary without binding errors.
            settings.Category = SettingsCategory.KeyVaultCredentials;
            WaitFor(() => keyVault.ShowCredentialsSection && keyVault.Usage.Count == 1 && keyVault.Audit.Count == 1,
                "KeyVault credentials history load");
            foreach (var expander in Descendants<Expander>(panel)) expander.IsExpanded = true;
            WaitStable(panel);
            Assert(Descendants<TextBlock>(panel).Any(tb => tb.IsVisible && tb.Text.Contains("https://example.com", StringComparison.Ordinal) && tb.Text.Contains("工作台-在线", StringComparison.Ordinal)),
                "KeyVaultView Usage/Audit did not show site origin and device summary");
        }
        finally
        {
            window.Close();
        }
    }

    private static void ScrollSettingsToTop(Window window)
    {
        if (window.FindName("ContentScroll") is ScrollViewer scroll) scroll.ScrollToTop();
        Drain();
    }

    private static void SetKeyVaultCapability(ServiceGateway gateway, bool keyVault, bool website, bool deviceBindings = false, bool usernames = false)
    {
        var field = typeof(ServiceGateway).GetField("fixedEntries", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ServiceGateway.fixedEntries was not found");
        field.SetValue(gateway, new MetaEntriesView
        {
            Http = true,
            Mcp = true,
            A2a = false,
            EventStream = true,
            KeyVault = keyVault,
            KeyVaultWebsiteAccounts = website,
            KeyVaultDeviceBindings = deviceBindings,
            KeyVaultUsernames = usernames
        });
    }

    private static void WaitStable(FrameworkElement element)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var stable = 0;
        var width = -1d;
        var height = -1d;
        while (DateTime.UtcNow < deadline)
        {
            Drain();
            var settled = element.IsVisible && element.Opacity >= 0.999 && element.ActualWidth > 0
                && Math.Abs(element.ActualWidth - width) < 0.5 && Math.Abs(element.ActualHeight - height) < 0.5;
            stable = settled ? stable + 1 : 0;
            if (stable >= 3)
            {
                element.UpdateLayout();
                return;
            }

            width = element.ActualWidth;
            height = element.ActualHeight;
            Thread.Sleep(30);
        }

        Assert(element.IsVisible && element.Opacity >= 0.999, "the settings panel did not finish its reveal animation");
    }

    private static double Luminance(Brush brush) => brush is SolidColorBrush solid
        ? (0.2126 * solid.Color.R + 0.7152 * solid.Color.G + 0.0722 * solid.Color.B) / 255
        : 1;

    private static bool HasVisibleText(DependencyObject root, string text) =>
        Descendants<TextBlock>(root).Any(block => block.IsVisible && block.Text == text);

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void WithPalette(string name, Action action)
    {
        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(dictionary);
        try
        {
            action();
        }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            Drain();
        }
    }

    private sealed class KeyVaultSettingsInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private static ServiceGateway Gateway() => new(
        SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
        SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
        SearchChecksProxy.Make<IAdminService>((method, _) => throw new NotSupportedException(method.Name)),
        SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

    private static void CheckUnavailable()
    {
        var model = new KeyVaultViewModel();
        Pump(model.OpenAsync());
        Assert(model.IsUnavailable && model.StatusText.Length > 0 && model.Entries.Count == 0,
            "an unavailable Key Vault still presented entries or no status");
    }

    private static KeyVaultEntryItem Entry(string name, string kind, string status, bool consumable) => new(
        Guid.NewGuid(), 1, 1, name, null, kind, status, "user", "Exia", "合成说明", ["chat"],
        HasSecret: kind != KeyVaultKinds.UsernamePassword,
        HasUsername: kind == KeyVaultKinds.UsernamePassword,
        HasPassword: kind == KeyVaultKinds.UsernamePassword,
        SecretHint: "••••••••", Consumable: consumable,
        ConsumptionStatus: consumable ? "supported" : "no_registered_consumer", ActiveLeaseCount: 0,
        Grants: [], UpdatedAt: DateTimeOffset.UtcNow, RotatedAt: null, RevokedAt: null);

    private sealed class FakeWebsiteSource : IKeyVaultWebsiteSource
    {
        public bool IsSupported => Supported;
        public bool Supported { get; set; } = true;
        public bool SupportsDeviceBindings { get; set; } = true;
        public long Generation { get; set; } = 1;
        public object ScopeIdentity { get; set; } = new();
        public TaskCompletionSource<bool>? GetGate { get; set; }
        public bool GateUsage { get; set; }
        public string? UsageNextCursor { get; set; }
        public List<UsageCall> UsageCalls { get; } = [];
        public IReadOnlyList<KeyVaultWebsiteGroup> Groups { get; set; } = [];
        public Func<KeyVaultWebsiteAccountDraft, Task>? OnSaveAccount { get; set; }
        public List<KeyVaultWebsiteAccountDraft> SavedAccounts { get; } = [];
        public List<(Guid EntryId, int Version)> DeletedAccounts { get; } = [];
        public List<(Guid EntryId, int Version)> RevokedAccounts { get; } = [];
        public List<Guid> ApprovedAccounts { get; } = [];
        public List<KeyVaultGrantDraft> SavedGrants { get; } = [];
        public List<KeyVaultGrantItem> RevokedGrants { get; } = [];
        public IReadOnlyList<KeyVaultFriendItem> Friends { get; set; } = [new(Guid.NewGuid(), "合成好友")];
        public IReadOnlyList<KeyVaultDeviceChoiceItem> Devices { get; set; } = [];
        public async Task<IReadOnlyList<KeyVaultWebsiteGroup>> GetAsync(CancellationToken cancellationToken)
        {
            var gate = GetGate;
            if (gate is not null) await gate.Task;
            return Groups;
        }

        public async Task SaveAccountAsync(KeyVaultWebsiteAccountDraft draft, CancellationToken cancellationToken)
        {
            if (OnSaveAccount is not null) await OnSaveAccount(draft);
            SavedAccounts.Add(draft);
        }

        public Task DeleteAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            DeletedAccounts.Add((entryId, expectedVersion));
            return Task.CompletedTask;
        }

        public Task RevokeAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            RevokedAccounts.Add((entryId, expectedVersion));
            return Task.CompletedTask;
        }

        public Task ApproveAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            ApprovedAccounts.Add(entryId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<KeyVaultFriendItem>> GetFriendsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Friends);

        public Task<IReadOnlyList<KeyVaultDeviceChoiceItem>> GetDevicesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Devices);

        public Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken)
        {
            SavedGrants.Add(draft);
            return Task.CompletedTask;
        }

        public Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken)
        {
            RevokedGrants.Add(new KeyVaultGrantItem(grantId, entryId, expectedVersion, Guid.Empty, null,
                KeyVaultGrantScopes.AnyAuthorizedSession, null, null, null, [], null, null, KeyVaultStatuses.Active, null, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }

        public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string siteOrigin, Guid? entryId, string? cursor, CancellationToken cancellationToken)
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var label = $"{(entryId is null ? "site" : "account")}:{cursor ?? "first"}";
            UsageCalls.Add(new UsageCall(siteOrigin, entryId, cursor, label, gate));
            if (GateUsage) await gate.Task;
            return new KeyVaultHistoryPage<KeyVaultUsageItem>(
                [new KeyVaultUsageItem(Guid.NewGuid(), entryId ?? Guid.NewGuid(), label, "username_password", "合成好友", null, "browser_login", "succeeded", null, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)],
                cursor is null ? UsageNextCursor : null);
        }
    }

    private sealed record UsageCall(string SiteOrigin, Guid? EntryId, string? Cursor, string Label, TaskCompletionSource<bool> Gate);

    private sealed class FakeSource : IKeyVaultSource
    {
        public object ScopeIdentity { get; set; } = new();
        public long Generation { get; set; } = 3;
        public Func<CancellationToken, Task<KeyVaultSnapshot>>? GetOverride { get; set; }
        public TaskCompletionSource<bool>? SaveGate { get; set; }
        public TaskCompletionSource<bool>? UsageGate { get; set; }
        public bool IsSupported => Supported;
        public bool Supported { get; set; } = true;
        public int GetCalls { get; private set; }
        public KeyVaultSnapshot Snapshot { get; set; } = new(true, null, [], [], [], [], [], []);
        public List<KeyVaultEntryDraft> Drafts { get; } = [];
        public List<Guid> Approved { get; } = [];
        public List<Guid> Revoked { get; } = [];
        public List<Guid> RevokedGrants { get; } = [];
        public List<Guid> RevokedLeases { get; } = [];
        public List<KeyVaultGrantDraft> SavedGrants { get; } = [];
        public List<string?> UsageCursors { get; } = [];
        public List<string?> AuditCursors { get; } = [];
        public bool FailSave { get; set; }

        public Task<KeyVaultSnapshot> GetAsync(CancellationToken cancellationToken)
        {
            GetCalls++;
            return GetOverride?.Invoke(cancellationToken) ?? Task.FromResult(Snapshot);
        }

        public async Task SaveEntryAsync(KeyVaultEntryDraft draft, Guid? entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            if (SaveGate is { } gate) await gate.Task;
            if (FailSave) throw new InvalidOperationException("synthetic save failure");
            Drafts.Add(draft);
        }

        public Task ApproveEntryAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            Approved.Add(entryId);
            return Task.CompletedTask;
        }

        public Task RevokeEntryAsync(Guid entryId, int expectedVersion, string? reason, CancellationToken cancellationToken)
        {
            Revoked.Add(entryId);
            return Task.CompletedTask;
        }

        public Task RotateEntryAsync(Guid entryId, int expectedVersion, int expectedSecretVersion, KeyVaultEntryDraft draft, CancellationToken cancellationToken)
        {
            Drafts.Add(draft);
            return Task.CompletedTask;
        }

        public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string? cursor, CancellationToken cancellationToken)
        {
            UsageCursors.Add(cursor);
            if (UsageGate is { } gate) await gate.Task;
            return new KeyVaultHistoryPage<KeyVaultUsageItem>(
                [new KeyVaultUsageItem(Guid.NewGuid(), Guid.NewGuid(), "下一页", "token", null, null, "chat", "succeeded", null, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)],
                null);
        }

        public Task<KeyVaultHistoryPage<KeyVaultAuditItem>> GetAuditAsync(string? cursor, CancellationToken cancellationToken)
        {
            AuditCursors.Add(cursor);
            return Task.FromResult(new KeyVaultHistoryPage<KeyVaultAuditItem>([], null));
        }

        public Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken)
        {
            SavedGrants.Add(draft);
            return Task.CompletedTask;
        }

        public Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken)
        {
            RevokedGrants.Add(grantId);
            return Task.CompletedTask;
        }

        public Task RevokeLeaseAsync(Guid usageId, CancellationToken cancellationToken)
        {
            RevokedLeases.Add(usageId);
            return Task.CompletedTask;
        }
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(5);
        }
        Assert(condition(), "timed out waiting for " + description);
    }

    private static void CheckWebsiteShortcutAndDeviceBindingSummary(string? screenshots)
    {
        var originalLanguage = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            // 1) Redacted device-binding summary across single/multi/dedup/unbound/no-grant/expired/legacy states + localization updates.
            var connA = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff01");
            var connB = Guid.Parse("22334455-6677-8899-aabb-ccddeeff0202");
            var connC = Guid.Parse("33445566-7788-99aa-bbcc-ddeeff030303");
            var connExpired = Guid.Parse("44556677-8899-aabb-ccdd-eeff04040404");
            var connRevoked = Guid.Parse("55667788-99aa-bbcc-ddee-ff0505050505");
            var friendId = Guid.NewGuid();
            var entrySingleId = Guid.NewGuid();
            var entryMultiId = Guid.NewGuid();
            var entryUnboundId = Guid.NewGuid();
            var entryNoGrantId = Guid.NewGuid();

            var websiteSource = new FakeWebsiteSource
            {
                Groups =
                [
                    new KeyVaultWebsiteGroup("example.com", ["https://example.com"],
                    [
                        new KeyVaultWebsiteAccount(
                            entrySingleId,
                            "单设备",
                            "u•••@example.com",
                            "https://example.com",
                            KeyVaultStatuses.Active,
                            true,
                            3,
                            DateTimeOffset.UtcNow,
                            Grants:
                            [
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entrySingleId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Active,
                                    null,
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings: [new KeyVaultGrantDeviceItem(connA, Guid.NewGuid(), "办公本")]),
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entrySingleId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    "expired",
                                    null,
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings: [new KeyVaultGrantDeviceItem(connExpired, Guid.NewGuid(), "过期机")]),
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entrySingleId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Revoked,
                                    null,
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings: [new KeyVaultGrantDeviceItem(connRevoked, Guid.NewGuid(), "撤销机")])
                            ]),
                        new KeyVaultWebsiteAccount(
                            entryMultiId,
                            "多设备",
                            null,
                            "https://example.com",
                            KeyVaultStatuses.Active,
                            true,
                            2,
                            null,
                            Grants:
                            [
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entryMultiId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Active,
                                    null,
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings:
                                    [
                                        new KeyVaultGrantDeviceItem(connA, Guid.NewGuid(), "工作台A"),
                                        new KeyVaultGrantDeviceItem(connB, Guid.NewGuid(), "工作台B")
                                    ]),
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entryMultiId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Active,
                                    null,
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings:
                                    [
                                        new KeyVaultGrantDeviceItem(connA, Guid.NewGuid(), "工作台A"),
                                        new KeyVaultGrantDeviceItem(connC, Guid.NewGuid(), "工作台C")
                                    ])
                            ]),
                        new KeyVaultWebsiteAccount(
                            entryUnboundId,
                            "未选设备",
                            null,
                            "https://example.com",
                            KeyVaultStatuses.Active,
                            true,
                            1,
                            null,
                            Grants:
                            [
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entryUnboundId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Active,
                                    null,
                                    DateTimeOffset.UtcNow),
                                new KeyVaultGrantItem(
                                    Guid.NewGuid(),
                                    entryUnboundId,
                                    1,
                                    friendId,
                                    "合成好友",
                                    KeyVaultGrantScopes.AnyAuthorizedSession,
                                    null,
                                    null,
                                    null,
                                    ["browser_login"],
                                    "https://example.com",
                                    null,
                                    KeyVaultStatuses.Active,
                                    DateTimeOffset.UtcNow.AddMinutes(-5),
                                    DateTimeOffset.UtcNow,
                                    DeviceBindings: [new KeyVaultGrantDeviceItem(connExpired, Guid.NewGuid(), "超时授权设备")])
                            ]),
                        new KeyVaultWebsiteAccount(
                            entryNoGrantId,
                            "无授权",
                            null,
                            "https://example.com",
                            KeyVaultStatuses.Active,
                            true,
                            0,
                            null)
                    ])
                ]
            };

            var websiteVm = new KeyVaultWebsiteViewModel(websiteSource);
            Pump(websiteVm.OpenAsync());

            Assert(websiteVm.ShowsDeviceBindingSummary
                && websiteVm.SelectedDeviceBindingsSummary == "已绑定 1 台设备"
                && !websiteVm.SelectedDeviceBindingsSummary.Contains("办公本", StringComparison.Ordinal)
                && !websiteVm.SelectedDeviceBindingsSummary.Contains(connA.ToString("N")[..8], StringComparison.OrdinalIgnoreCase)
                && !websiteVm.SelectedDeviceBindingsSummary.Contains("过期机", StringComparison.Ordinal)
                && !websiteVm.SelectedDeviceBindingsSummary.Contains("撤销机", StringComparison.Ordinal)
                && !websiteVm.SelectedDeviceBindingsSummary.Contains("u•••@example.com", StringComparison.Ordinal),
                $"unexpected single-device aggregate summary: '{websiteVm.SelectedDeviceBindingsSummary}'");

            websiteVm.SelectedAccount = websiteVm.SelectedGroup!.Accounts[1];
            Assert(websiteVm.SelectedDeviceBindingsSummary == "已绑定 3 台设备",
                $"unexpected deduplicated multi-device aggregate summary: '{websiteVm.SelectedDeviceBindingsSummary}'");

            websiteVm.SelectedAccount = websiteVm.SelectedGroup.Accounts[2];
            Assert(websiteVm.SelectedDeviceBindingsSummary == "未绑设备（1 条有效授权）",
                $"unexpected unbound summary: '{websiteVm.SelectedDeviceBindingsSummary}'");

            websiteVm.SelectedAccount = websiteVm.SelectedGroup.Accounts[3];
            Assert(websiteVm.SelectedDeviceBindingsSummary == "无有效授权",
                $"unexpected no-grants summary: '{websiteVm.SelectedDeviceBindingsSummary}'");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Assert(websiteVm.SelectedDeviceBindingsSummary == "No active grants",
                $"expected English device summary after language change, got '{websiteVm.SelectedDeviceBindingsSummary}'");
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            websiteSource.SupportsDeviceBindings = false;
            websiteVm.OnConnectionChanged();
            Assert(!websiteVm.ShowsDeviceBindingSummary && websiteVm.ShowsLoginNotConnected,
                "legacy Hub capability downgrade must hide device-binding summary");

            // Cold-open FocusAccountLabel through RefreshAsync (unique, missing).
            websiteSource.SupportsDeviceBindings = true;
            var coldLabelVm = new KeyVaultWebsiteViewModel(websiteSource);
            coldLabelVm.FocusAccountLabel("多设备");
            Pump(coldLabelVm.OpenAsync());
            Assert(coldLabelVm.SelectedAccount?.AccountId == entryMultiId
                && !coldLabelVm.StatusText.Contains("未找到", StringComparison.Ordinal),
                $"cold-open FocusAccountLabel did not select 多设备; selected={coldLabelVm.SelectedAccount?.Label}");

            var coldMissingVm = new KeyVaultWebsiteViewModel(websiteSource);
            coldMissingVm.FocusAccountLabel("MissingCold");
            Pump(coldMissingVm.OpenAsync());
            Assert(coldMissingVm.SelectedAccount?.AccountId == entrySingleId
                && coldMissingVm.StatusText.Contains("MissingCold", StringComparison.Ordinal)
                && coldMissingVm.StatusText.Contains("未找到", StringComparison.Ordinal),
                $"cold-open missing FocusAccountLabel did not preserve default and report notice; status='{coldMissingVm.StatusText}'");

            // 2) Real MainWindowViewModel + ChatWindowViewModel + AllSettingsWindow + WebsiteAccountsView + GatewayBrowserPreviewSource end-to-end flow.
            var teamId = Guid.NewGuid();
            var friendAgentId = Guid.NewGuid();
            var connOnlineId = connA;
            var connOnlineInst = Guid.NewGuid();
            var workEntryId = Guid.NewGuid();
            var dupExampleEntryId = Guid.NewGuid();
            var portEntryId = Guid.NewGuid();
            var rootEntryId = Guid.NewGuid();
            var dupPortalEntryId = Guid.NewGuid();

            var catalogEntries = new List<KeyVaultEntryView>
            {
                new()
                {
                    EntryId = workEntryId,
                    Version = 1,
                    SecretVersion = 1,
                    DisplayName = "主站账号",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomain = "example.com",
                    SiteOrigin = "https://example.com",
                    AccountLabel = "默认站点",
                    UsernameHint = "secret-user-1@example.com",
                    OwnerKind = KeyVaultOwnerKinds.User,
                    AllowedPurposes = ["browser_login"],
                    Status = KeyVaultEntryStatuses.Active,
                    SecretHealth = KeyVaultSecretHealthStates.Ok,
                    HasSecret = true,
                    HasUsername = true,
                    HasPassword = true,
                    SecretHint = "••••",
                    Consumable = true,
                    ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
                    SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
                    ActiveLeaseCount = 0,
                    Grants = [],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    EntryId = dupExampleEntryId,
                    Version = 1,
                    SecretVersion = 1,
                    DisplayName = "共享重名账号",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomain = "example.com",
                    SiteOrigin = "https://example.com",
                    AccountLabel = "SharedLabel",
                    UsernameHint = "dup1@example.com",
                    OwnerKind = KeyVaultOwnerKinds.User,
                    AllowedPurposes = ["browser_login"],
                    Status = KeyVaultEntryStatuses.Active,
                    SecretHealth = KeyVaultSecretHealthStates.Ok,
                    HasSecret = true,
                    HasUsername = true,
                    HasPassword = true,
                    SecretHint = "••••",
                    Consumable = true,
                    ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
                    SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
                    ActiveLeaseCount = 0,
                    Grants = [],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    EntryId = portEntryId,
                    Version = 1,
                    SecretVersion = 1,
                    DisplayName = "实验端口账号",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomain = "portal.example.org",
                    SiteOrigin = "https://portal.example.org:8443",
                    AccountLabel = "Portal-Port",
                    UsernameHint = "portal-secret@example.org",
                    OwnerKind = KeyVaultOwnerKinds.User,
                    AllowedPurposes = ["browser_login"],
                    Status = KeyVaultEntryStatuses.Active,
                    SecretHealth = KeyVaultSecretHealthStates.Ok,
                    HasSecret = true,
                    HasUsername = true,
                    HasPassword = true,
                    SecretHint = "••••",
                    Consumable = true,
                    ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
                    SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
                    ActiveLeaseCount = 0,
                    Grants =
                    [
                        new KeyVaultGrantView
                        {
                            GrantId = Guid.NewGuid(),
                            EntryId = portEntryId,
                            Version = 1,
                            AgentId = friendAgentId,
                            AgentDisplayName = "合成好友",
                            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
                            AllowedPurposes = ["browser_login"],
                            ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                            SiteOrigin = "https://portal.example.org:8443",
                            Status = KeyVaultGrantStatuses.Active,
                            DeviceBindings =
                            [
                                new KeyVaultGrantDeviceView
                                {
                                    ConnectorId = connOnlineId,
                                    InstallationId = connOnlineInst,
                                    DisplayName = "实验室主机"
                                }
                            ],
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow
                        }
                    ],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    EntryId = rootEntryId,
                    Version = 1,
                    SecretVersion = 1,
                    DisplayName = "门户主站",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomain = "portal.example.org",
                    SiteOrigin = "https://portal.example.org",
                    AccountLabel = "Portal-Root",
                    UsernameHint = "root-secret@example.org",
                    OwnerKind = KeyVaultOwnerKinds.User,
                    AllowedPurposes = ["browser_login"],
                    Status = KeyVaultEntryStatuses.Active,
                    SecretHealth = KeyVaultSecretHealthStates.Ok,
                    HasSecret = true,
                    HasUsername = true,
                    HasPassword = true,
                    SecretHint = "••••",
                    Consumable = true,
                    ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
                    SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
                    ActiveLeaseCount = 0,
                    Grants =
                    [
                        new KeyVaultGrantView
                        {
                            GrantId = Guid.NewGuid(),
                            EntryId = rootEntryId,
                            Version = 1,
                            AgentId = friendAgentId,
                            AgentDisplayName = "合成好友",
                            ScopeKind = KeyVaultScopeKinds.AnyAuthorizedSession,
                            AllowedPurposes = ["browser_login"],
                            ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                            SiteOrigin = "https://portal.example.org",
                            Status = KeyVaultGrantStatuses.Active,
                            DeviceBindings = [],
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow
                        }
                    ],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    EntryId = dupPortalEntryId,
                    Version = 1,
                    SecretVersion = 1,
                    DisplayName = "门户重名账号",
                    Kind = KeyVaultCredentialKinds.UsernamePassword,
                    Category = KeyVaultEntryCategories.WebsiteAccount,
                    SiteDomain = "portal.example.org",
                    SiteOrigin = "https://portal.example.org",
                    AccountLabel = "SharedLabel",
                    UsernameHint = "dup2@portal.example.org",
                    OwnerKind = KeyVaultOwnerKinds.User,
                    AllowedPurposes = ["browser_login"],
                    Status = KeyVaultEntryStatuses.Active,
                    SecretHealth = KeyVaultSecretHealthStates.Ok,
                    HasSecret = true,
                    HasUsername = true,
                    HasPassword = true,
                    SecretHint = "••••",
                    Consumable = true,
                    ConsumptionStatus = KeyVaultConsumptionStatuses.Supported,
                    SupportedConsumers = [KeyVaultConsumerKeys.ReceiverBrowserLogin],
                    ActiveLeaseCount = 0,
                    Grants = [],
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            };

            var domainGroups = new List<KeyVaultWebsiteDomainGroupView>
            {
                new()
                {
                    SiteDomain = "example.com",
                    Origins = ["https://example.com"],
                    TotalAccounts = 2,
                    ActiveAccounts = 2,
                    PendingApprovalAccounts = 0,
                    RevokedAccounts = 0,
                    GrantedFriendsCount = 0,
                    ActiveLeaseCount = 0,
                    EntryIds = [workEntryId, dupExampleEntryId],
                    LatestUpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    SiteDomain = "portal.example.org",
                    Origins = ["https://portal.example.org:8443", "https://portal.example.org"],
                    TotalAccounts = 3,
                    ActiveAccounts = 3,
                    PendingApprovalAccounts = 0,
                    RevokedAccounts = 0,
                    GrantedFriendsCount = 1,
                    ActiveLeaseCount = 0,
                    EntryIds = [portEntryId, rootEntryId, dupPortalEntryId],
                    LatestUpdatedAt = DateTimeOffset.UtcNow
                }
            };

            var returnEmptyCatalog = false;
            var projectId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var previewRow = new BrowserPreviewView
            {
                PreviewId = Guid.NewGuid(),
                BranchId = branchId,
                MembershipId = Guid.NewGuid(),
                AgentId = friendAgentId,
                AgentName = "合成好友",
                Sequence = 1,
                Width = 1280,
                Height = 720,
                Action = "open",
                Title = "Example Site",
                Entry = "https://example.com/login",
                SiteOrigin = "https://example.com",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            var pngBitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 32, 128, 224, 255 }, 4);
            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(pngBitmap));
            using var pngStream = new MemoryStream();
            pngEncoder.Save(pngStream);
            var previewFrame = new BrowserPreviewFrameView(previewRow, "image/png", Convert.ToBase64String(pngStream.ToArray()));
            var admin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
                {
                    Agents = [new AgentAdminView { AgentId = friendAgentId, TeamId = teamId, Name = "合成好友", Role = "friend", Responsibilities = "合成职责", Archived = false, Permissions = [], Version = 1 }]
                }),
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
                {
                    Connectors =
                    [
                        new ConnectorView
                        {
                            ConnectorId = connOnlineId,
                            AgentId = friendAgentId,
                            EntryType = "receiver",
                            DisplayName = "实验室主机",
                            ReceiverInstallationId = connOnlineInst,
                            IsReceiverOnline = true,
                            ProjectAllowlist = [],
                            Capabilities = []
                        }
                    ]
                }),
                nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
                nameof(IAdminService.GetKeyVaultCatalogAsync) => Task.FromResult(new KeyVaultCatalogView
                {
                    Consumers = [],
                    Entries = returnEmptyCatalog ? [] : catalogEntries,
                    ActiveSessions = [],
                    WebsiteDomains = returnEmptyCatalog ? [] : domainGroups
                }),
                nameof(IAdminService.GetKeyVaultUsageHistoryAsync) => Task.FromResult(new PageResult<KeyVaultUsageRecordView> { Items = [] }),
                nameof(IAdminService.GetKeyVaultAuditLogsAsync) => Task.FromResult(new PageResult<KeyVaultAccessLogView> { Items = [] }),
                nameof(IAdminService.ListBrowserPreviewsAsync) => Task.FromResult<IReadOnlyList<BrowserPreviewView>>([previewRow]),
                nameof(IAdminService.ReadBrowserPreviewAsync) => Task.FromResult<BrowserPreviewFrameView?>(previewFrame),
                _ => throw new NotSupportedException(method.Name)
            });
            var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            });

            var clientDir = Path.Combine(Path.GetTempPath(), "HarnessHub-kv-shortcut-" + Guid.NewGuid().ToString("N"));
            var shell = new MainWindowViewModel(
                new KeyVaultSettingsInfo(),
                queries,
                SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                admin,
                SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
                new AvatarStore(clientDir),
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, KeyVault = true, KeyVaultWebsiteAccounts = false, KeyVaultDeviceBindings = false });
            shell.Settings.IsReducedMotion = true;

            IChatHost mainHost = shell;
            var popOutGroup = new GroupViewModel("独立会话KeyVault", "PopOut", [Colors.SteelBlue], [], new KeyVaultShortcutTestChannel());
            IChatHost popOutHost = new ChatWindowViewModel(shell, popOutGroup);

            Assert(!mainHost.CanOpenWebsiteSettings && !popOutHost.CanOpenWebsiteSettings,
                "CanOpenWebsiteSettings must be false when KeyVaultWebsiteAccounts capability is absent");

            var previewSource = new GatewayBrowserPreviewSource(
                shell.GatewayForTest,
                canOpenWebsiteSettings: () => mainHost.CanOpenWebsiteSettings,
                openWebsiteSettings: origin => mainHost.OpenWebsiteSettings(origin));
            Assert(!previewSource.SupportsWebsiteSettings,
                "GatewayBrowserPreviewSource.SupportsWebsiteSettings must stay false when capability is absent");

            SetKeyVaultCapability(shell.GatewayForTest, keyVault: true, website: true, deviceBindings: true);
            shell.AllSettings.OnConnectionChanged();
            Assert(mainHost.CanOpenWebsiteSettings && popOutHost.CanOpenWebsiteSettings && previewSource.SupportsWebsiteSettings,
                "CanOpenWebsiteSettings and GatewayBrowserPreviewSource must enable when KeyVaultWebsiteAccounts becomes supported");

            popOutHost.OpenWebsiteSettings("https://portal.example.org:8443/dashboard");
            Assert(shell.AllSettings.Category == SettingsCategory.KeyVaultWebsite && shell.IsAllSettingsOpen,
                "pop-out IChatHost.OpenWebsiteSettings must target SettingsCategory.KeyVaultWebsite and request AllSettings open");

            var settingsWindow = new AllSettingsWindow(shell, _ => { }) { Width = 860, Height = 680, ShowActivated = false, ShowInTaskbar = false };
            BrowserPreviewWindow? previewWindow = null;
            settingsWindow.Show();
            try
            {
                var websites = shell.AllSettings.KeyVault!.Websites;
                WaitFor(() => websites.Groups.Count == 3 && websites.SelectedAccount?.AccountId == portEntryId,
                    "AllSettingsWindow focused matching origin account 'https://portal.example.org:8443' across origin-grouped sites");

                var panel = (KeyVaultView)settingsWindow.FindName("KeyVaultPanel");
                WaitStable(panel);
                var websiteView = Descendants<WebsiteAccountsView>(panel).First(view => view.IsVisible);
                Assert(Descendants<Expander>(websiteView).Count() == 0
                    && Descendants<TextBlock>(websiteView).Count(tb => tb.IsVisible && tb.Text == "https://portal.example.org:8443") == 1
                    && !HasVisibleText(websiteView, "实验室主机")
                    && !Descendants<TextBlock>(websiteView).Any(tb => tb.IsVisible && tb.Text.Contains(connOnlineId.ToString("N")[..8], StringComparison.OrdinalIgnoreCase)),
                    "consolidated WebsiteAccountsView kept Expander, duplicated site headers, or leaked device IDs/names");

                settingsWindow.Width = 560;
                WaitStable(panel);
                Assert(Descendants<TextBlock>(websiteView).Where(tb => tb.IsVisible).All(tb => tb.TranslatePoint(new Point(tb.ActualWidth, 0), settingsWindow).X <= settingsWindow.ActualWidth + 0.5)
                    && Descendants<Button>(websiteView).Where(b => b.IsVisible).All(b => b.TranslatePoint(new Point(b.ActualWidth, 0), settingsWindow).X <= settingsWindow.ActualWidth + 0.5),
                    "WebsiteAccountsView overflowed narrow 560px settings window");
                Save(settingsWindow, screenshots, "key-vault-website-summary-narrow-light.png");
                WithPalette("Dark", () =>
                {
                    WaitStable(panel);
                    Assert(websiteView.IsVisible && Descendants<Button>(websiteView).Any(b => b.IsVisible && ReferenceEquals(b.Command, websites.EditAccountCommand)),
                        "WebsiteAccountsView action icons lost visibility in Dark theme");
                    Save(settingsWindow, screenshots, "key-vault-website-summary-narrow-dark.png");
                });

                // Click WebsiteAccountsButton inside real BrowserPreviewWindow backed by GatewayBrowserPreviewSource -> switches open AllSettingsWindow focus!
                previewWindow = BrowserPreviewWindow.OpenWithSource(
                    previewSource,
                    projectId,
                    branchId,
                    "Gateway Shortcut Preview",
                    owner: null,
                    autoPoll: false);
                previewWindow.Left = -16000;
                previewWindow.Top = -16000;
                var previewRefreshButton = (Button)previewWindow.FindName("RefreshButton")!;
                ((IInvokeProvider)new ButtonAutomationPeer(previewRefreshButton).GetPattern(PatternInterface.Invoke)!).Invoke();
                WaitFor(() => previewWindow.CurrentPreviewIdForTest is not null
                    && previewWindow.IsWebsiteAccountsButtonVisibleForTest
                    && previewWindow.IsWebsiteAccountsButtonEnabledForTest,
                    "Gateway BrowserPreviewWindow ready with WebsiteAccountsButton");

                previewWindow.OpenWebsiteAccountsForTest();
                Drain();
                Assert(websites.SelectedGroup?.SiteDomain == "example.com"
                    && websites.SelectedAccount?.AccountId == workEntryId
                    && websites.SelectedDeviceBindingsSummary == "无有效授权",
                    $"clicking preview WebsiteAccountsButton did not refocus example.com; domain={websites.SelectedGroup?.SiteDomain}, summary='{websites.SelectedDeviceBindingsSummary}'");

                mainHost.OpenWebsiteSettings("https://portal.example.org");
                Drain();
                Assert(websites.SelectedGroup?.SiteDomain == "portal.example.org"
                    && websites.SelectedAccount?.AccountId == rootEntryId
                    && websites.SelectedDeviceBindingsSummary == "未绑设备（1 条有效授权）",
                    $"OpenWebsiteSettings for portal root did not switch exact origin/unbound summary; origin={websites.SelectedAccount?.SiteOrigin}, summary='{websites.SelectedDeviceBindingsSummary}'");

                // Account-label focusing from @key_vault.<label>: unique match, duplicate fallback, and missing fallback.
                popOutHost.OpenWebsiteSettings(accountLabel: "默认站点");
                Drain();
                Assert(websites.SelectedGroup?.SiteDomain == "example.com"
                    && websites.SelectedAccount?.AccountId == workEntryId
                    && !websites.StatusText.Contains("未找到", StringComparison.Ordinal)
                    && !websites.StatusText.Contains("同名", StringComparison.Ordinal),
                    $"OpenWebsiteSettings(accountLabel: 默认站点) did not focus unique account; account={websites.SelectedAccount?.Label}, status='{websites.StatusText}'");

                popOutHost.OpenWebsiteSettings(accountLabel: "Portal-Port");
                Drain();
                Assert(websites.SelectedGroup?.SiteDomain == "portal.example.org"
                    && websites.SelectedAccount?.AccountId == portEntryId,
                    $"OpenWebsiteSettings(accountLabel: Portal-Port) did not switch to matching account");

                mainHost.OpenWebsiteSettings(accountLabel: "SharedLabel");
                Drain();
                Assert(websites.SelectedGroup?.SiteDomain == "portal.example.org"
                    && websites.SelectedAccount?.AccountId == portEntryId
                    && websites.StatusText.Contains("SharedLabel", StringComparison.Ordinal)
                    && websites.StatusText.Contains("手动选择", StringComparison.Ordinal),
                    $"duplicate label must leave selection to user and show ambiguity status; selected={websites.SelectedAccount?.AccountId}, status='{websites.StatusText}'");

                mainHost.OpenWebsiteSettings(accountLabel: "NoSuchAccount");
                Drain();
                Assert(websites.SelectedAccount?.AccountId == portEntryId
                    && websites.StatusText.Contains("NoSuchAccount", StringComparison.Ordinal)
                    && websites.StatusText.Contains("未找到", StringComparison.Ordinal),
                    $"missing label must leave selection to user and show not-found status; status='{websites.StatusText}'");

                // Empty catalog safety when preview invokes OpenWebsiteSettings(null).
                returnEmptyCatalog = true;
                Pump(websites.RefreshAsync());
                mainHost.OpenWebsiteSettings(null);
                Drain();
                Assert(websites.ShowsEmptyState && !websites.HasSelection && !websites.ShowsDeviceBindingSummary,
                    "OpenWebsiteSettings(null) in empty catalog must cleanly show empty state without device summary");
            }
            finally
            {
                previewWindow?.Close();
                settingsWindow.Close();
                Drain();
            }
        }
        finally
        {
            AppLocalization.Current.Apply(originalLanguage);
        }
    }

    private sealed class KeyVaultShortcutTestChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(HarnessHub.Client.ViewModels.Chat.MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(HarnessHub.Client.ViewModels.Chat.SendState.Received));
    }

    private static T PumpResult<T>(Task<T> task)
    {
        Pump(task);
        return task.GetAwaiter().GetResult();
    }

    private static void Pump(Task task)
    {
        while (!task.IsCompleted)
        {
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
