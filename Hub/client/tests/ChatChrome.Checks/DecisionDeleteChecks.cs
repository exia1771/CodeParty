using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;

internal static class DecisionDeleteChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckProviderDeleteFlow(screenshots);
        CheckProviderDeleteGenerationGuard();
        CheckLegacyHubProviderDeleteDegradation();
        CheckPresetDeleteFlow(screenshots);
        CheckPresetExpandedTableLayout(screenshots);
        Console.WriteLine("PASS: Decision Provider & Preset list delete buttons, popup confirmation, failure feedback, single-active delete, open-editor deleted-ID guard, connection-generation guard, legacy Hub degradation & compact aligned Preset rules table");
    }

    private static void CheckProviderDeleteFlow(string? screenshots)
    {
        using var f = new Fixture(supportsProviderDelete: true);
        f.Main.AllSettings.IsDecisionApiEnabled = true;
        f.Main.AllSettings.Category = SettingsCategory.DecisionProviders;

        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var providers = f.Main.AllSettings.DecisionProviders!;
            WaitUntil(() => providers.Items.Count == 2);
            Drain();

            var list = (ItemsControl)window.FindName("DecisionProviderList");
            var deleteButtons = FindVisualChildren<Button>(list)
                .Where(b => Equals(b.Content, "\uE74D") && b.IsVisible)
                .ToArray();
            Assert(deleteButtons.Length == 2, $"expected 2 visible Provider delete icon buttons, found {deleteButtons.Length}");
            foreach (var button in deleteButtons)
            {
                Assert(button.ActualWidth <= 34, $"Provider delete icon button should stay compact (<= 34px), got {button.ActualWidth:F1}");
            }
            if (screenshots is not null) Capture(window, Path.Combine(screenshots, "decision-provider-delete-list.png"));

            var itemA = providers.Items.Single(item => item.ProviderId == f.ProviderA);
            var itemB = providers.Items.Single(item => item.ProviderId == f.ProviderB);
            Assert(itemA.IsActive && !itemB.IsActive, "Provider A starts active, Provider B inactive");

            // Exercise the actual delete button, then verify the two-step row commands separately.
            SettingsHeaderChecks.Invoke(deleteButtons.Single(b => b.DataContext == itemA));
            var confirm = PopupSurface.Find<BranchForm>(window)!;
            Assert(confirm is { IsVisible: true } && ((TextBlock)confirm.FindName("Description")).Text == itemA.DeleteConfirmationText,
                "active provider warning must appear in the settings popup");
            WaitUntil(() => confirm.Opacity == 1 && !confirm.HasAnimatedProperties);
            Assert(itemA.IsConfirmingDelete && !itemA.ShowsDeleteButton, "Provider A enters confirmation and hides trash icon");
            Assert(itemA.DeleteConfirmationText.Contains(itemA.Name, StringComparison.Ordinal), "Provider A confirmation names Provider A");
            Assert(f.ProviderDeletes == 0, "first click must not delete Provider A immediately");
            if (screenshots is not null) Capture(window, Path.Combine(screenshots, "decision-provider-delete-confirm.png"));

            SettingsHeaderChecks.Invoke((Button)confirm.FindName("CancelButton"));
            WaitUntil(() => !confirm.IsOpen && !itemA.IsConfirmingDelete);
            itemA.DeleteCommand.Execute(null);

            // 2. Clicking delete on Provider B cancels Provider A's confirmation (exclusive confirmation).
            itemB.DeleteCommand.Execute(null);
            Drain();
            Assert(!itemA.IsConfirmingDelete && itemA.ShowsDeleteButton, "Provider A confirmation is cleared when Provider B begins confirming");
            Assert(itemB.IsConfirmingDelete && !itemB.ShowsDeleteButton, "Provider B enters confirmation");
            Assert(itemB.DeleteConfirmationText.Contains(itemB.Name, StringComparison.Ordinal), "Provider B confirmation names Provider B");

            // Cancel confirmation leaves both intact.
            itemB.CancelDeleteCommand.Execute(null);
            Drain();
            Assert(!itemB.IsConfirmingDelete && itemB.ShowsDeleteButton && f.ProviderDeletes == 0, "cancel closes confirmation without RPC");

            // 3. Failure feedback: delete fails on server -> error shown, Provider B NOT removed, Provider A untouched.
            var storageBusy = new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "模拟存储忙，删除失败");
            f.NextProviderDeleteFailure = storageBusy;
            itemB.DeleteCommand.Execute(null);
            Drain();
            var retryKey = itemB.DeleteKey;
            itemB.DeleteCommand.Execute(null);
            WaitUntil(() => !providers.IsBusy && itemB.Error is not null);
            Assert(f.ProviderDeletes == 1, "delete RPC was attempted once");
            Assert(providers.Items.Count == 2 && providers.Items.Any(i => i.ProviderId == f.ProviderB), "failed delete must not remove Provider B");
            Assert(itemA.IsActive, "failed delete of B must not disturb active Provider A");
            var expectedBusyMessage = UiError.From(storageBusy).Message;
            Assert(!string.IsNullOrWhiteSpace(itemB.Error) && itemB.Error == expectedBusyMessage,
                $"item Error should show localized failure message, got '{itemB.Error}'");
            Assert(FindVisualChildren<TextBlock>(list).Any(tb => tb.IsVisible && tb.Text == expectedBusyMessage),
                "Provider error TextBlock is visible in visual tree");
            Assert(itemB.IsConfirmingDelete && itemB.DeleteKey == retryKey, "failed delete keeps confirmation & idempotency key for retry");

            // 4. Version conflict: refreshes catalog, cancels stale confirmation, shows conflict feedback.
            f.NextProviderDeleteFailure = new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict");
            itemB.DeleteCommand.Execute(null);
            WaitUntil(() => !providers.IsBusy && !itemB.IsConfirmingDelete && itemB.Error == Loc.T("Decision.0184"));
            Assert(providers.Items.Count == 2, "version conflict must not remove any provider");

            // 5. Defense-in-depth UnsupportedCapability error: keeps item, cancels confirmation, shows upgrade message.
            f.NextProviderDeleteFailure = new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "unsupported");
            itemB.DeleteCommand.Execute(null);
            Drain();
            itemB.DeleteCommand.Execute(null);
            WaitUntil(() => !providers.IsBusy && !itemB.IsConfirmingDelete && itemB.Error == Loc.T("Decision.0185"));
            Assert(providers.Items.Count == 2, "unsupported capability must not remove provider");

            // 6. Open editor for Provider B, then delete Provider B -> open editor saving later gets NOT_FOUND and never recreates Provider B.
            DecisionProviderEditorViewModel? openedEditor = null;
            providers.EditorRequested += editor => openedEditor = editor;
            itemB.EditCommand.Execute(null);
            Drain();
            Assert(openedEditor is not null && openedEditor.ProviderId == f.ProviderB, "editor opened for Provider B");

            itemB.DeleteCommand.Execute(null);
            Drain();
            Assert(itemB.IsConfirmingDelete, "Provider B re-enters confirmation");
            itemB.DeleteCommand.Execute(null);
            WaitUntil(() => !providers.IsBusy && providers.Items.Count == 1);
            Assert(f.LastDeletedProviderId == f.ProviderB, "only Provider B was sent to DeleteDecisionProviderAsync");
            Assert(providers.Items.Single().ProviderId == f.ProviderA && providers.HasActive && itemA.IsActive, "Provider A stays active after deleting inactive Provider B");

            openedEditor!.Name = "试图保存已删 Provider";
            openedEditor.SaveCommand.Execute(null);
            WaitUntil(() => !openedEditor.IsBusy && openedEditor.Error is not null);
            Assert(providers.Items.Count == 1 && providers.Items.Single().ProviderId == f.ProviderA,
                "saving an open editor for a deleted ProviderId must fail without recreating it");

            // 7. Confirm deleting active Provider A succeeds -> clears active state, list becomes empty.
            itemA.DeleteCommand.Execute(null);
            Drain();
            itemA.DeleteCommand.Execute(null);
            WaitUntil(() => !providers.IsBusy && providers.Items.Count == 0);
            Assert(f.LastDeletedProviderId == f.ProviderA, "Provider A was deleted");
            Assert(!providers.HasActive && providers.IsEmpty, "deleting active Provider A disables Decision API and shows empty state");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckProviderDeleteGenerationGuard()
    {
        var oldProviderId = Guid.NewGuid();
        var newProviderId = Guid.NewGuid();
        var type = new DecisionProviderTypeView
        {
            TypeKey = "google_decisions", DisplayName = "Google Decisions", Experimental = true,
            Capabilities = new DecisionProviderCapabilities { QuestionKinds = ["binary", "choice", "score"] },
            Fields = [new DecisionProviderField { Key = "api_key", Label = "API Key", Kind = "secret", Required = true }]
        };
        var oldCatalog = new DecisionProviderCatalogView
        {
            Version = 5,
            ActiveProviderId = oldProviderId,
            Types = [type],
            Providers =
            [
                new DecisionProviderView
                {
                    ProviderId = oldProviderId, Name = "旧连接 Provider", TypeKey = "google_decisions", Enabled = true,
                    HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = true },
                    ProxyMode = "inherit", TimeoutMs = DecisionContract.DefaultTimeoutMs
                }
            ]
        };
        var oldDeletedCatalog = oldCatalog with { Version = 6, ActiveProviderId = null, Providers = [] };
        var newCatalog = new DecisionProviderCatalogView
        {
            Version = 1,
            ActiveProviderId = newProviderId,
            Types = [type],
            Providers =
            [
                new DecisionProviderView
                {
                    ProviderId = newProviderId, Name = "新连接 Provider", TypeKey = "google_decisions", Enabled = true,
                    HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = true },
                    ProxyMode = "direct", TimeoutMs = DecisionContract.DefaultTimeoutMs
                }
            ]
        };
        var newDeletedCatalog = newCatalog with { Version = 2, ActiveProviderId = null, Providers = [] };

        var oldDeleteCalls = 0;
        var newDeleteCalls = 0;
        TaskCompletionSource<CommandResult<DecisionProviderCatalogView>>? pendingOldSuccess = null;
        TaskCompletionSource<CommandResult<DecisionProviderCatalogView>>? pendingOldFailure = null;
        TaskCompletionSource<CommandResult<DecisionProviderCatalogView>>? pendingNewDelete = null;

        IAdminService MakeAdmin(bool isOld) => SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name == nameof(IAdminService.GetDecisionProviderCatalogAsync))
                return Task.FromResult(isOld ? oldCatalog : newCatalog);
            if (method.Name == nameof(IAdminService.DeleteDecisionProviderAsync))
            {
                if (isOld)
                {
                    oldDeleteCalls++;
                    return oldDeleteCalls == 1
                        ? (pendingOldSuccess ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                        : (pendingOldFailure ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                newDeleteCalls++;
                return (pendingNewDelete ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            throw new NotSupportedException(method.Name);
        });

        var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());

        var currentSet = new ServiceSet(1, null, null, queries, commands, MakeAdmin(isOld: true), events, null);
        var gateway = new ServiceGateway(() => currentSet, null, [DecisionContract.Capability, DecisionContract.ProviderDeleteCapability]);
        var vm = new DecisionProvidersViewModel(gateway);

        // 1. Open on generation 1 and confirm delete (stays in-flight on pendingOldSuccess).
        WaitTask(vm.OpenAsync());
        var oldItem = AssertSingle(vm.Items, "generation 1 should load old provider");
        Assert(oldItem.ProviderId == oldProviderId && vm.CatalogVersion == 5, "generation 1 catalog loaded");

        WaitTask(vm.DeleteAsync(oldItem));
        Assert(oldItem.IsConfirmingDelete && oldDeleteCalls == 0, "first click only confirms");
        var inFlightOldSuccess = vm.DeleteAsync(oldItem);
        WaitUntil(() => oldDeleteCalls == 1 && vm.IsBusy);

        // 2. Switch connection to generation 2 while generation 1 delete is still in-flight.
        currentSet = new ServiceSet(2, null, null, queries, commands, MakeAdmin(isOld: false), events, null);
        vm.Reset();
        vm.OnConnectionChanged();
        WaitUntil(() => vm.Items.Count == 1 && vm.Items[0].ProviderId == newProviderId && !vm.IsBusy);
        Assert(vm.CatalogVersion == 1 && vm.HasActive && vm.Error is null, "generation 2 catalog loaded cleanly");

        // 3. Stale detached item from generation 1 must be ignored by DeleteAsync (!Items.Contains(item)).
        WaitTask(vm.DeleteAsync(oldItem));
        Assert(newDeleteCalls == 0 && vm.Items.Single().ProviderId == newProviderId, "detached item must not trigger confirm or RPC");

        // 4. Start a delete on generation 2 (pauses on pendingNewDelete), THEN complete old generation 1 delete with higher version (6).
        //    Old completion must NOT overwrite generation 2 catalog/version, must NOT clear generation 2 IsBusy, and must NOT set Error.
        var newItem = vm.Items.Single();
        WaitTask(vm.DeleteAsync(newItem));
        var inFlightNew = vm.DeleteAsync(newItem);
        WaitUntil(() => newDeleteCalls == 1 && vm.IsBusy && newItem.IsBusy);

        pendingOldSuccess!.SetResult(new CommandResult<DecisionProviderCatalogView>
        {
            RequestId = "req-old-ok", CommandId = Guid.NewGuid(), Data = oldDeletedCatalog
        });
        WaitTask(inFlightOldSuccess);
        Assert(vm.IsBusy && newItem.IsBusy, "old generation completion must not clear new generation Busy");
        Assert(vm.CatalogVersion == 1 && vm.Items.Count == 1 && vm.Items[0].ProviderId == newProviderId,
            "old generation completion (version 6) must not overwrite new generation catalog (version 1)");
        Assert(vm.Error is null && newItem.Error is null, "old generation completion must not pollute Error");

        // Complete generation 2 delete cleanly.
        pendingNewDelete!.SetResult(new CommandResult<DecisionProviderCatalogView>
        {
            RequestId = "req-new-ok", CommandId = Guid.NewGuid(), Data = newDeletedCatalog
        });
        WaitTask(inFlightNew);
        Assert(!vm.IsBusy && vm.Items.Count == 0 && vm.CatalogVersion == 2 && !vm.HasActive && vm.Error is null,
            "new generation delete applies cleanly after old generation is ignored");

        // 5. Late failure from an older generation must not pollute Error/Busy on a newer generation.
        currentSet = new ServiceSet(3, null, null, queries, commands, MakeAdmin(isOld: true), events, null);
        vm.Reset();
        vm.OnConnectionChanged();
        WaitUntil(() => vm.Items.Count == 1 && vm.Items[0].ProviderId == oldProviderId);
        var gen3Item = vm.Items.Single();
        WaitTask(vm.DeleteAsync(gen3Item));
        var inFlightOldFail = vm.DeleteAsync(gen3Item);
        WaitUntil(() => oldDeleteCalls == 2 && vm.IsBusy);

        currentSet = new ServiceSet(4, null, null, queries, commands, MakeAdmin(isOld: false), events, null);
        vm.Reset();
        vm.OnConnectionChanged();
        WaitUntil(() => vm.Items.Count == 1 && vm.Items[0].ProviderId == newProviderId && !vm.IsBusy);

        pendingOldFailure!.SetException(new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "stale gen3 error"));
        WaitTask(inFlightOldFail);
        Assert(!vm.IsBusy && vm.Error is null && vm.Items.Single().Error is null && vm.Items.Single().ProviderId == newProviderId,
            "old generation failure must not pollute new generation Error/Busy/Items");
    }

    private static void WaitTask(Task task)
    {
        WaitUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static T AssertSingle<T>(IEnumerable<T> source, string message)
    {
        var list = source.ToList();
        Assert(list.Count == 1, $"{message} (count={list.Count})");
        return list[0];
    }

    private static void CheckLegacyHubProviderDeleteDegradation()
    {
        using var f = new Fixture(supportsProviderDelete: false);
        f.Main.AllSettings.IsDecisionApiEnabled = true;
        f.Main.AllSettings.Category = SettingsCategory.DecisionProviders;

        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var providers = f.Main.AllSettings.DecisionProviders!;
            WaitUntil(() => providers.Items.Count == 2);
            Drain();

            Assert(!providers.SupportsProviderDelete, "legacy Hub without decision-provider-delete/1 reports SupportsProviderDelete=false");
            var list = (ItemsControl)window.FindName("DecisionProviderList");
            var visibleDeleteButtons = FindVisualChildren<Button>(list)
                .Where(b => Equals(b.Content, "\uE74D") && b.IsVisible)
                .ToArray();
            Assert(visibleDeleteButtons.Length == 0, $"legacy Hub must hide Provider delete buttons, found {visibleDeleteButtons.Length}");

            var itemA = providers.Items[0];
            Assert(!itemA.ShowsDeleteButton && !itemA.DeleteCommand.CanExecute(null), "legacy Hub disables Provider DeleteCommand");

            // Direct programmatic call still refuses to hit server and gives localized upgrade hint.
            providers.DeleteAsync(itemA).GetAwaiter().GetResult();
            Assert(f.ProviderDeletes == 0, "legacy Hub must never receive DeleteDecisionProviderAsync");
            Assert(providers.Items.Count == 2 && itemA.Error == Loc.T("Decision.0185"), "legacy Hub keeps items intact and shows upgrade message");

            // Preset delete remains available on legacy decision-api/1 Hub.
            f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
            var presets = f.Main.AllSettings.DecisionPresets!;
            WaitUntil(() => presets.Items.Count == 2);
            Drain();
            var presetList = (ItemsControl)window.FindName("DecisionPresetList");
            var presetDeleteButtons = FindVisualChildren<Button>(presetList)
                .Where(b => Equals(b.Content, "\uE74D") && b.IsVisible)
                .ToArray();
            Assert(presetDeleteButtons.Length == 2, $"legacy decision-api/1 Hub still shows 2 Preset delete buttons, found {presetDeleteButtons.Length}");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckPresetDeleteFlow(string? screenshots)
    {
        using var f = new Fixture(supportsProviderDelete: true);
        f.Main.AllSettings.IsDecisionApiEnabled = true;
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;

        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var presets = f.Main.AllSettings.DecisionPresets!;
            WaitUntil(() => presets.Items.Count == 2);
            Drain();

            var list = (ItemsControl)window.FindName("DecisionPresetList");
            var deleteButtons = FindVisualChildren<Button>(list)
                .Where(b => Equals(b.Content, "\uE74D") && b.IsVisible)
                .ToArray();
            Assert(deleteButtons.Length == 2, $"expected 2 visible Preset delete icon buttons, found {deleteButtons.Length}");
            foreach (var button in deleteButtons)
            {
                Assert(button.ActualWidth <= 34, $"Preset delete icon button should stay compact (<= 34px), got {button.ActualWidth:F1}");
            }

            var presetX = presets.Items.Single(item => item.PresetId == f.PresetX);
            var presetY = presets.Items.Single(item => item.PresetId == f.PresetY);

            // 1. Exclusive confirmation + target name displayed.
            presetX.DeleteCommand.Execute(null);
            Drain();
            Assert(presetX.IsConfirmingDelete && presetX.DeleteConfirmationText.Contains(presetX.Name, StringComparison.Ordinal),
                "Preset X confirmation names Preset X");
            Assert(f.PresetDeletes == 0, "first click must not delete Preset X");

            presetY.DeleteCommand.Execute(null);
            Drain();
            Assert(!presetX.IsConfirmingDelete && presetY.IsConfirmingDelete, "clicking delete on Preset Y clears Preset X confirmation");
            Assert(presetY.DeleteConfirmationText.Contains(presetY.Name, StringComparison.Ordinal), "Preset Y confirmation names Preset Y");

            // 2. Test retry and success through the popup rather than submitting the command directly.
            presetY.CancelDeleteCommand.Execute(null);
            var presetBusy = new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "模拟预设删除失败");
            f.NextPresetDeleteFailure = presetBusy;
            SettingsHeaderChecks.Invoke(deleteButtons.Single(b => b.DataContext == presetY));
            var popup = PopupSurface.Find<BranchForm>(window)!;
            var submit = (Button)popup.FindName("SubmitButton");
            var retryKey = presetY.DeleteKey;
            SettingsHeaderChecks.Invoke(submit);
            WaitUntil(() => !presetY.IsBusy && presetY.Error is not null && submit.IsEnabled);
            Assert(popup.IsOpen && ((TextBlock)popup.FindName("Validation")).Text == presetY.Error
                && presetY.DeleteKey == retryKey, "failure must remain visible in the popup and preserve the request key");
            Assert(f.PresetDeletes == 1, "preset delete RPC attempted once");
            var expectedPresetBusy = UiError.From(presetBusy).Message;
            Assert(presets.Items.Count == 2 && !string.IsNullOrWhiteSpace(presetY.Error) && presetY.Error == expectedPresetBusy,
                $"failed preset delete must keep both presets and show localized error, got '{presetY.Error}'");
            Assert(FindVisualChildren<TextBlock>(list).Any(tb => tb.IsVisible && tb.Text == expectedPresetBusy),
                "Preset error TextBlock is visible in visual tree");

            // 3. Successful deletion removes only Preset Y, keeping Preset X untouched.
            SettingsHeaderChecks.Invoke(submit);
            WaitUntil(() => !popup.IsOpen && !presetY.IsBusy && presets.Items.Count == 1);
            Assert(f.LastDeletedPresetId == f.PresetY, "only Preset Y was deleted");
            Assert(presets.Items.Single().PresetId == f.PresetX, "Preset X remains untouched");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckPresetExpandedTableLayout(string? screenshots)
    {
        var unbrokenLongTask = string.Concat(Enumerable.Repeat("ttasd", 85));
        var multilineLongTask = "负责完整端到端后端架构设计、SQLite 迁移、契约演进\n兼顾并发安全与幂等重放\n需要核对旧版桌面端兼容与错误映射\n第四行超长补充说明内容\n第五行不应在默认展开预览中无限拉高卡片";
        var shortTask = "前端样式与深浅主题对齐";

        using var f = new Fixture(supportsProviderDelete: true);
        f.Presets.Clear();
        var presetId = Guid.NewGuid();
        f.Presets.Add(new DecisionPresetView
        {
            TeamId = f.Team,
            PresetId = presetId,
            Name = "多规则与超长文本测试预设",
            Version = 1,
            Rules =
            [
                new DecisionRuleView { Id = Guid.NewGuid(), TaskText = unbrokenLongTask, AgentId = f.AgentA, AgentDisplayName = "Codex", AgentState = "available" },
                new DecisionRuleView { Id = Guid.NewGuid(), TaskText = multilineLongTask, AgentId = Guid.Empty, AgentDisplayName = "超长名称协作好友AlphaBeta", TargetText = "超长名称协作好友AlphaBeta", AgentState = "unbound" },
                new DecisionRuleView { Id = Guid.NewGuid(), TaskText = shortTask, AgentId = Guid.NewGuid(), AgentDisplayName = "好友乙", AgentState = "archived" }
            ],
            Candidates = [new DecisionAgentOption(f.AgentA, "Codex")]
        });

        f.Main.AllSettings.IsDecisionApiEnabled = true;
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;

        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var presets = f.Main.AllSettings.DecisionPresets!;
            WaitUntil(() => presets.Items.Count == 1);
            var preset = presets.Items[0];
            preset.IsExpanded = true;
            WaitUntil(() => preset.Rules.Count == 3 && !preset.IsLoadingDetail);
            Drain();

            void VerifyLayout(string label)
            {
                window.UpdateLayout();
                Drain();
                var list = (ItemsControl)window.FindName("DecisionPresetList");
                var tableBorder = FindVisualChildren<Border>(list).FirstOrDefault(b => b.Name == "PresetRulesTable" && b.IsVisible);
                Assert(tableBorder is not null, $"{label}: PresetRulesTable must be visible when preset is expanded");
                var headerGrid = FindVisualChildren<Grid>(tableBorder!).FirstOrDefault(g => g.Name == "PresetRulesTableHeader");
                Assert(headerGrid is not null, $"{label}: PresetRulesTableHeader must exist");

                var headerTexts = headerGrid!.Children.OfType<TextBlock>().ToArray();
                Assert(headerTexts.Length == 3, $"{label}: expected 3 table header columns");
                Assert(headerTexts[0].Text == Loc.T("Decision.0187")
                    && headerTexts[1].Text == Loc.T("Decision.0163")
                    && headerTexts[2].Text == Loc.T("Member.0064"),
                    $"{label}: unexpected table header labels '{headerTexts[0].Text}' / '{headerTexts[1].Text}' / '{headerTexts[2].Text}'");

                var tableRight = tableBorder!.TranslatePoint(new Point(tableBorder.ActualWidth, 0), window).X;
                var col0X = headerTexts[0].TranslatePoint(new Point(0, 0), window).X;
                var col1X = headerTexts[1].TranslatePoint(new Point(0, 0), window).X;
                var col2X = headerTexts[2].TranslatePoint(new Point(0, 0), window).X;
                Assert(col0X < col1X && col1X < col2X, $"{label}: table header columns must be strictly left-to-right");

                var rowItems = FindVisualChildren<ItemsControl>(tableBorder).Single();
                Assert(rowItems.Items.Count == 3, $"{label}: expected 3 rule rows");
                var taskCells = new List<TextBlock>();
                for (var idx = 0; idx < 3; idx++)
                {
                    var container = (FrameworkElement)rowItems.ItemContainerGenerator.ContainerFromIndex(idx);
                    var rowGrid = FindVisualChildren<Grid>(container).First(g => g.ColumnDefinitions.Count == 3);
                    var taskCell = (TextBlock)rowGrid.Children[0];
                    var friendCell = (TextBlock)rowGrid.Children[1];
                    var stateCell = (FrameworkElement)rowGrid.Children[2];
                    taskCells.Add(taskCell);

                    var r0X = taskCell.TranslatePoint(new Point(0, 0), window).X;
                    var r1X = friendCell.TranslatePoint(new Point(0, 0), window).X;
                    var r2X = stateCell.TranslatePoint(new Point(0, 0), window).X;
                    Assert(Math.Abs(r0X - col0X) <= 1.5, $"{label} row {idx}: task column X mismatch ({r0X:F1} vs {col0X:F1})");
                    Assert(Math.Abs(r1X - col1X) <= 1.5, $"{label} row {idx}: friend column X mismatch ({r1X:F1} vs {col1X:F1})");
                    Assert(Math.Abs(r2X - col2X) <= 1.5, $"{label} row {idx}: state column X mismatch ({r2X:F1} vs {col2X:F1})");

                    Assert(taskCell.ActualHeight <= 40.5, $"{label} row {idx}: long task preview must stay <= ~2 lines (40.5px), got {taskCell.ActualHeight:F1}");
                    Assert(Equals(taskCell.ToolTip, preset.Rules[idx].TaskText),
                        $"{label} row {idx}: hover ToolTip must expose full TaskText");

                    var stateRight = stateCell.TranslatePoint(new Point(stateCell.ActualWidth, 0), window).X;
                    Assert(stateRight <= tableRight + 1.5, $"{label} row {idx}: state cell overflows table right edge ({stateRight:F1} > {tableRight:F1})");
                }
                Assert(taskCells[0].ActualHeight > 22 && taskCells[1].ActualHeight > 22,
                    $"{label}: long tasks should wrap to 2 lines before ellipsis");
            }

            var appearance = new AppearanceManager(window);
            appearance.Apply(ThemeChoice.Light, false);
            window.Width = 920;
            window.Height = 660;
            VerifyLayout("Light-920");
            if (screenshots is not null) Capture(window, Path.Combine(screenshots, "decision-preset-table-light-920.png"));

            window.Width = 560;
            window.Height = 620;
            VerifyLayout("Light-560-Narrow");
            if (screenshots is not null) Capture(window, Path.Combine(screenshots, "decision-preset-table-light-560.png"));

            appearance.Apply(ThemeChoice.Dark, false);
            window.Width = 920;
            window.Height = 660;
            VerifyLayout("Dark-920");
            if (screenshots is not null) Capture(window, Path.Combine(screenshots, "decision-preset-table-dark-920.png"));

            appearance.Apply(ThemeChoice.Light, false);
        }
        finally
        {
            new AppearanceManager(window).Apply(ThemeChoice.Light, false);
            window.Close();
        }
    }

    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        Drain();
        var root = (FrameworkElement)window.Content;
        var width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new InvalidOperationException("Timed out waiting for UI condition.");
            Drain();
            Thread.Sleep(15);
        }
        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DecisionDeleteChecks failed: " + message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string tempDir;
        public readonly Guid Team = Guid.NewGuid();
        public readonly Guid AgentA = Guid.NewGuid();
        public readonly Guid ProviderA = Guid.NewGuid();
        public readonly Guid ProviderB = Guid.NewGuid();
        public readonly Guid PresetX = Guid.NewGuid();
        public readonly Guid PresetY = Guid.NewGuid();
        public readonly List<DecisionProviderView> Providers = [];
        public readonly List<DecisionPresetView> Presets = [];
        public Guid? ActiveProviderId;
        public int CatalogVersion = 2;
        public int ProviderDeletes;
        public int PresetDeletes;
        public Guid? LastDeletedProviderId;
        public Guid? LastDeletedPresetId;
        public Exception? NextProviderDeleteFailure;
        public Exception? NextPresetDeleteFailure;
        public MainWindowViewModel Main { get; }

        public Fixture(bool supportsProviderDelete)
        {
            tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-decision-del-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            ActiveProviderId = ProviderA;
            Providers.Add(new DecisionProviderView
            {
                ProviderId = ProviderA, Name = "主判定 Provider", TypeKey = "google_decisions", Enabled = true,
                HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = true },
                ProxyMode = "inherit", TimeoutMs = DecisionContract.DefaultTimeoutMs
            });
            Providers.Add(new DecisionProviderView
            {
                ProviderId = ProviderB, Name = "备用 Provider", TypeKey = "google_decisions", Enabled = false,
                HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = true },
                ProxyMode = "direct", TimeoutMs = DecisionContract.DefaultTimeoutMs
            });

            Presets.Add(new DecisionPresetView
            {
                TeamId = Team, PresetId = PresetX, Name = "研发分工预设", Version = 1,
                Rules = [new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "后端接口", AgentId = AgentA, AgentDisplayName = "好友甲", AgentState = "available" }],
                Candidates = [new DecisionAgentOption(AgentA, "好友甲")]
            });
            Presets.Add(new DecisionPresetView
            {
                TeamId = Team, PresetId = PresetY, Name = "临时审查预设", Version = 1,
                Rules = [new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "文档核对", AgentId = AgentA, AgentDisplayName = "好友甲", AgentState = "available" }],
                Candidates = [new DecisionAgentOption(AgentA, "好友甲")]
            });

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync))
                    return Task.FromResult(new TeamsResult { Teams = [new() { TeamId = Team, Name = "合成删除验证团队", CreatedAt = DateTimeOffset.UtcNow }] });

                if (method.Name == nameof(IAdminService.GetDecisionProviderCatalogAsync))
                    return Task.FromResult(Catalog());

                if (method.Name == nameof(IAdminService.SaveDecisionProviderAsync))
                {
                    var cmd = (SaveDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    if (cmd.ProviderId is { } existingId && Providers.All(p => p.ProviderId != existingId))
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "Decision provider not found."));
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.DeleteDecisionProviderAsync))
                {
                    ProviderDeletes++;
                    if (NextProviderDeleteFailure is { } failure)
                    {
                        NextProviderDeleteFailure = null;
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(failure);
                    }
                    var cmd = (DeleteDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    var target = Providers.SingleOrDefault(p => p.ProviderId == cmd.ProviderId);
                    if (target is null)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "not found"));
                    LastDeletedProviderId = target.ProviderId;
                    if (ActiveProviderId == target.ProviderId) ActiveProviderId = null;
                    Providers.Remove(target);
                    CatalogVersion++;
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionPresetsAsync))
                    return Task.FromResult(PresetCatalog());

                if (method.Name == nameof(IAdminService.GetDecisionPresetAsync))
                {
                    var id = (Guid)args![1]!;
                    return Task.FromResult(Presets.Single(p => p.PresetId == id));
                }

                if (method.Name == nameof(IAdminService.DeleteDecisionPresetAsync))
                {
                    PresetDeletes++;
                    if (NextPresetDeleteFailure is { } failure)
                    {
                        NextPresetDeleteFailure = null;
                        return Task.FromException<CommandResult<DecisionPresetCatalogView>>(failure);
                    }
                    var id = (Guid)args![1]!;
                    var target = Presets.Single(p => p.PresetId == id);
                    LastDeletedPresetId = id;
                    Presets.Remove(target);
                    return Task.FromResult(CmdResult(PresetCatalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionServerProxyAsync))
                    return Task.FromResult(new DecisionServerProxyView { Version = 0, Mode = "direct" });

                throw new NotSupportedException(method.Name);
            });

            var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
            var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
            var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
            IReadOnlyList<string> caps = supportsProviderDelete
                ? [DecisionContract.Capability, DecisionContract.RuleTargetsCapability, DecisionContract.ProviderDeleteCapability]
                : [DecisionContract.Capability, DecisionContract.RuleTargetsCapability];
            var entries = new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true };

            Main = new MainWindowViewModel(
                new Info(),
                queries,
                commands,
                admin,
                events,
                new AvatarStore(tempDir),
                uiCapabilities: caps,
                entries: entries);
        }

        private DecisionProviderCatalogView Catalog() => new()
        {
            Version = CatalogVersion,
            ActiveProviderId = ActiveProviderId,
            Types =
            [
                new DecisionProviderTypeView
                {
                    TypeKey = "google_decisions", DisplayName = "Google Decisions", Experimental = true,
                    Capabilities = new DecisionProviderCapabilities { QuestionKinds = ["binary", "choice", "score"] },
                    Fields = [new DecisionProviderField { Key = "api_key", Label = "API Key", Kind = "secret", Required = true }]
                }
            ],
            Providers = Providers.Select(p => p with { Enabled = p.ProviderId == ActiveProviderId }).ToArray()
        };

        private DecisionPresetCatalogView PresetCatalog() => new()
        {
            TeamId = Team,
            Presets = Presets.Select(p => new DecisionPresetSummary
            {
                PresetId = p.PresetId, Name = p.Name, Version = p.Version,
                RuleCount = p.Rules.Count, InvalidRuleCount = 0
            }).ToArray(),
            Candidates = [new DecisionAgentOption(AgentA, "好友甲")]
        };

        private static CommandResult<T> CmdResult<T>(T data) => new()
        {
            RequestId = "req-" + Guid.NewGuid().ToString("N"),
            CommandId = Guid.NewGuid(),
            Data = data
        };

        public void Dispose()
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }

        private sealed class Info : IApplicationInfoQuery
        {
            public ApplicationInfo GetApplicationInfo() => new("Code Party", ContractInfo.Version);
        }
    }
}
