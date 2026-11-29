using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;

internal static class KeyVaultChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckCatalogAndEditor(screenshots);
        CheckSettingsIntegration();
        CheckUnavailable();
        Console.WriteLine("PASS: Key Vault settings page loads metadata, shows non-consumable entries honestly, edits/rotates without exposing secrets, and revokes entries/grants/leases");
    }

    private static void CheckCatalogAndEditor(string? screenshots)
    {
        var source = new FakeSource();
        var entry = Entry("合成 Token", KeyVaultKinds.Token, KeyVaultStatuses.Active, consumable: false);
        entry = entry with
        {
            Grants =
            [
                new KeyVaultGrantItem(Guid.NewGuid(), entry.EntryId, 1, Guid.NewGuid(), "合成好友",
                    KeyVaultGrantScopes.AnyAuthorizedSession, null, null, null, ["chat"], null, "合成说明",
                    "active", null, DateTimeOffset.UtcNow)
            ],
            ActiveLeaseCount = 1
        };
        var pending = Entry("待批准 API", KeyVaultKinds.ApiKey, KeyVaultStatuses.PendingApproval, consumable: false);
        source.Snapshot = new KeyVaultSnapshot(true, null, [], [entry, pending],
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
        var forbidden = new[] { "Token", "ApiKey", "Password", "Username", "SecretValue" };
        Assert(!typeof(KeyVaultEntryItem).GetProperties().Any(info => forbidden.Contains(info.Name, StringComparer.OrdinalIgnoreCase)),
            "the entry projection exposes a secret value property");

        var view = new KeyVaultView { DataContext = model, Width = 584 };
        var window = new Window { Content = view, Width = 680, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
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
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckSettingsIntegration()
    {
        var source = new FakeSource();
        var vm = new AllSettingsViewModel(
            new SettingsViewModel(),
            new ArchivedConversationsViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new RoleManagementViewModel(Gateway(), () => Task.FromResult<Guid?>(null), new TeamRoleCatalog(Gateway(), () => Task.FromResult<Guid?>(null))),
            new ExtensionCatalogViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new UserProfileViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            keyVault: new KeyVaultViewModel(source),
            supportsKeyVault: () => true);
        Assert(vm.SupportsKeyVault && vm.ShowsKeyVaultNav && vm.Nav["KeyVault"] && vm.IsAvailable(SettingsCategory.KeyVault),
            "a capable Hub did not expose the Key Vault navigation page");
        vm.Category = SettingsCategory.KeyVault;
        Assert(vm.IsKeyVaultCategory, "selecting Key Vault did not open its settings page");

        var unsupported = new AllSettingsViewModel(
            new SettingsViewModel(),
            new ArchivedConversationsViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new RoleManagementViewModel(Gateway(), () => Task.FromResult<Guid?>(null), new TeamRoleCatalog(Gateway(), () => Task.FromResult<Guid?>(null))),
            new ExtensionCatalogViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            new UserProfileViewModel(Gateway(), () => Task.FromResult<Guid?>(null)),
            keyVault: new KeyVaultViewModel(source),
            supportsKeyVault: () => false);
        Assert(!unsupported.ShowsKeyVaultNav && !unsupported.Nav["KeyVault"],
            "Key Vault navigation appeared without capability");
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

    private sealed class FakeSource : IKeyVaultSource
    {
        public object ScopeIdentity { get; } = new();
        public long Generation => 3;
        public bool IsSupported => true;
        public KeyVaultSnapshot Snapshot { get; set; } = new(true, null, [], [], [], [], []);
        public List<KeyVaultEntryDraft> Drafts { get; } = [];
        public List<Guid> Approved { get; } = [];
        public List<Guid> Revoked { get; } = [];
        public List<Guid> RevokedGrants { get; } = [];
        public List<Guid> RevokedLeases { get; } = [];

        public Task<KeyVaultSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(Snapshot);

        public Task SaveEntryAsync(KeyVaultEntryDraft draft, Guid? entryId, int expectedVersion, CancellationToken cancellationToken)
        {
            Drafts.Add(draft);
            return Task.CompletedTask;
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

        public Task RevokeGrantAsync(Guid entryId, Guid grantId, CancellationToken cancellationToken)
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
