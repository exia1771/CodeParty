using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class FriendReceiversChecks
{
    public static void Run(string? screenshots)
    {
        CheckEmptyWorkspaceFailureRefresh();
        CheckListAndReceiverProfileMetadata();
        CheckPairingWindowIssueCopyAndRefresh();
        CheckCredentialScopeAcrossGeneration();
        CheckCreateGroupWorkflowAndRemoteDirectoryPicker();
        CheckCreateGroupThemeAndInlineBrowseIcons(screenshots);
        CheckRemoteDirectoryPickerAddressBarThemesAndAbsoluteMode(screenshots);
        CheckOutsideBrowseRootVerificationAndOneTimeConfirmation();
        CheckLockedReceiverReadOnlyWindow();
        CheckFriendConversationReceiver();
        CheckConversationReceiverWorkspacesAndFailureRecovery();
        CheckResizableWindowsAndRailPreservation();
        CheckDialogHostModelessAndCloseReentrancy();
        CheckMessageWorkspaceSelectionRecovery();
        CheckWorkspaceFailureRecoveryScopeGuards();
        CheckUnifiedWorkspaceRecoveryPillMemberListAndFallback();
        CheckEditFriendDialogIntegration(screenshots);
        CheckDefaultReceiverAndDeleteReceiver();
        Console.WriteLine("PASS: pairing token window, receiver profiles, resizable dialogs, rail preservation, create-group per-row directories, remote directory picker and locked receiver read-only view");
    }

    private static void CheckEmptyWorkspaceFailureRefresh()
    {
        var membership = Guid.NewGuid();
        var member = new MemberViewModel("Synthetic", "dev", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", [])
            { AgentId = Guid.NewGuid(), MembershipId = membership };
        var group = new GroupViewModel("Synthetic", "", [Colors.Teal, Colors.SteelBlue], [member], new StubChannel())
            { ProjectId = Guid.NewGuid() };
        var publications = 0;
        var statusChanges = 0;
        group.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(GroupViewModel.HasWorkspaceFailures)) statusChanges++;
        };
        var collectionChanges = 0;
        group.WorkspaceFailuresChanged += () => publications++;
        group.WorkspaceFailures.CollectionChanged += (_, _) => collectionChanges++;

        for (var i = 0; i < 24; i++) group.RefreshWorkspaceFailures();
        Assert(publications == 0 && statusChanges == 0 && collectionChanges == 0,
            $"empty workspace refresh published {publications} times with {collectionChanges} collection changes");

        group.RecordPreflightWorkspaceSelection(membership, null, "Synthetic failure");
        Assert(publications == 1 && statusChanges == 1 && group.WorkspaceFailures.Single().MembershipId == membership,
            "workspace failure did not appear");
        group.ClearPreflightWorkspaceFailure(membership, null);
        Assert(publications == 2 && statusChanges == 2 && !group.HasWorkspaceFailures, "workspace recovery did not clear the failure");
        var recovered = collectionChanges;
        group.RefreshWorkspaceFailures();
        Assert(publications == 2 && statusChanges == 2 && collectionChanges == recovered, "empty refresh repeated the recovery");
        Console.WriteLine("PASS: empty workspace refresh, failure and recovery notifications");
    }

    private static void CheckListAndReceiverProfileMetadata()
    {
        using var f = new Fixture();
        var onlineId = f.AddExisting(f.Agent, "公司工作机", @"D:\Work\Repo", isOnline: true, harnessName: "Codex",
            activeTokens: 2, lastSeen: DateTimeOffset.Now.AddSeconds(-20), pathKind: "windows", browseRoots: [@"D:\Work"]);
        var offlineId = f.AddExisting(f.Agent, "家里 WSL", "/home/dev/repo", isOnline: false, harnessName: "DSH",
            activeTokens: 1, lastSeen: DateTimeOffset.Now.AddMinutes(-12), pathKind: "posix", browseRoots: ["/home/dev"]);
        var pendingId = f.AddExisting(f.Agent, displayName: null, workspaceRoot: null, isOnline: false, harnessName: null,
            activeTokens: 1, lastSeen: null, receiverPending: true, canInvite: false);
        f.AddExisting(f.Agent, "已撤销旧端", @"D:\Old", isOnline: false, revokedAt: DateTimeOffset.Now.AddHours(-1));
        f.AddExisting(f.OtherAgent, "其他好友的端", @"D:\Other", isOnline: true);

        Wait(f.Model.OpenAsync(f.Agent, f.Team, "合成好友"));
        Assert(f.Model.Receivers.Count == 3 && f.Model.HasReceivers, "expected 3 non-revoked receivers for the edited friend");
        Assert(f.Model.Receivers[0].ConnectorId == onlineId && f.Model.Receivers[0].IsOnline && f.Model.Receivers[0].OnlineStatusText == "在线",
            "online receiver should be ordered first");
        var online = f.Model.Receivers[0];
        Assert(online.WorkspaceLine == @"D:\Work\Repo" && online.WorkspaceToolTip.Contains(@"可浏览根目录：D:\Work", StringComparison.Ordinal)
            && online.MetaLine == "Codex · Windows · 刚刚连过" && f.Model.Status.Length == 0,
            "receiver should expose a single directory, root details, platform and last connection without a count summary");

        var offline = f.Model.Receivers.Single(item => item.ConnectorId == offlineId);
        Assert(offline.IsOffline && offline.OnlineStatusText == "离线" && offline.MetaLine.Contains("Linux / WSL", StringComparison.Ordinal)
            && offline.WorkspaceToolTip.Contains("/home/dev", StringComparison.Ordinal),
            "offline POSIX receiver metadata was not projected");

        var pending = f.Model.Receivers.Single(item => item.ConnectorId == pendingId);
        Assert(pending.IsPending && !pending.IsOnline && pending.OnlineStatusText == "等待配对"
            && pending.MetaLine.Length == 0 && pending.WorkspaceLine is null,
            "pending pairing connector did not show pending status");

        var panel = new FriendReceiversPanel { DataContext = f.Model };
        var window = new Window
        {
            Content = panel,
            Width = 480,
            Height = 600,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "HarnessHub synthetic friend receivers list check"
        };
        window.Show();
        try
        {
            Drain();
            var pairingButton = (Button)panel.FindName("OpenPairingButton");
            var refreshButton = (Button)panel.FindName("RefreshReceiversButton");
            Assert(new ButtonAutomationPeer(pairingButton).GetName() == "生成配对 Token", "pairing button lost accessible name");
            Assert(new ButtonAutomationPeer(refreshButton).GetName() == "刷新接收端列表", "refresh button lost accessible name");
            Assert(panel.FindName("AddReceiverCard") is null, "inline add receiver form should be replaced by standalone pairing window");

            pairingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            var pairingWindow = window.OwnedWindows.OfType<ReceiverPairingWindow>().Single();
            Assert(pairingWindow.IsVisible && pairingWindow.ShowInTaskbar && !ComponentDispatcher.IsThreadModal,
                "pairing should be an independently usable window");
            pairingWindow.WindowState = WindowState.Minimized;
            pairingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(window.OwnedWindows.OfType<ReceiverPairingWindow>().Single() == pairingWindow
                && pairingWindow.WindowState == WindowState.Normal, "opening pairing again duplicated it or did not restore it");
            var lateReceiver = f.AddExisting(f.Agent, "关闭时新连接", @"D:\Work", isOnline: true);
            pairingWindow.Close();
            Until(() => f.Model.Receivers.Any(item => item.ConnectorId == lateReceiver));
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckPairingWindowIssueCopyAndRefresh()
    {
        using var f = new Fixture();
        Wait(f.Model.OpenAsync(f.Agent, f.Team, "测试好友"));

        var pairing = f.Model.CreatePairingViewModel()
            ?? throw new InvalidOperationException("CreatePairingViewModel returned null for an opened friend.");
        var window = new ReceiverPairingWindow(null, pairing) { ShowActivated = false };
        window.Show();
        try
        {
            Drain();
            Assert(window.ResizeMode == ResizeMode.CanResize && window.SizeToContent == SizeToContent.Manual,
                "ReceiverPairingWindow must support free bidirectional resizing");

            // Transient failure reuses the same idempotency key on retry.
            f.FailNextPairing = true;
            Wait(pairing.IssueAsync());
            Assert(f.PairingCalls.Count == 1 && !pairing.HasIssuedToken && pairing.Error is { Length: > 0 },
                "failed pairing did not surface error");
            var firstKey = f.PairingCalls[0].Key;

            // Replay redaction (Token == null) rotates key and recovers plaintext token.
            f.ReturnNullTokenOnce = true;
            Wait(pairing.IssueAsync());
            Assert(f.PairingCalls.Count == 3 && f.PairingCalls[1].Key == firstKey && f.PairingCalls[2].Key != firstKey,
                "pairing retry or replay-redaction recovery did not manage idempotency keys properly");
            Assert(pairing.HasIssuedToken && pairing.IssuedToken == "SYNTHETIC_PAIRING_TOKEN_1",
                "pairing window did not surface the issued token");

            var tokenBox = window.PairingCard.IssuedTokenBox;
            Assert(tokenBox.IsReadOnly && tokenBox.Text == "SYNTHETIC_PAIRING_TOKEN_1", "token box did not display read-only token");
            Assert(window.PairingCard.CopyTokenButton.IsVisible && window.PairingCard.RegenerateButton.IsVisible
                && !window.PairingCard.IssueTokenButton.IsVisible, "issued token actions are incorrect");
            ((IInvokeProvider)new ButtonAutomationPeer(window.PairingCard.CopyTokenButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(f.LastCopiedText == "SYNTHETIC_PAIRING_TOKEN_1" && pairing.CopyStatus == "Token 已复制",
                "copy token command did not copy pairing token");

            // Generating a new token still refreshes the friend's receiver list automatically.
            var newConn = f.AddExisting(f.Agent, "新连上的办公机", @"C:\Projects", isOnline: true, pathKind: "windows", browseRoots: [@"C:\Projects"]);
            ((IInvokeProvider)new ButtonAutomationPeer(window.PairingCard.RegenerateButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            Until(() => f.PairingCalls.Count == 4 && !pairing.IsBusy);
            Assert(f.PairingCalls[3].Key != f.PairingCalls[2].Key, "regeneration should request a fresh token");
            Assert(f.Model.Receivers.Any(item => item.ConnectorId == newConn && item.IsOnline),
                "refreshing from pairing window did not update the friend's receiver list");
            Assert(f.ConnectorsChangedCount >= 1, "refreshing receivers did not notify downstream model settings");
        }
        finally
        {
            window.Close();
        }

        Assert(!pairing.HasIssuedToken && pairing.IssuedToken is null, "closing ReceiverPairingWindow did not wipe plaintext token");
    }

    private static void CheckCredentialScopeAcrossGeneration()
    {
        using var f = new Fixture();
        ServiceSet? current = null;
        var replacementCalls = 0;
        var replacement = ModelSettingsServiceProxy.Make<IAdminService>((method, _) =>
        {
            replacementCalls++;
            throw new InvalidOperationException("stale credential operation reached another generation");
        });
        // The old server's replay response would normally trigger another issue call for a fresh token.
        var oldAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            var result = method.Invoke(f.Admin, args);
            current = current! with { Generation = 2, Admin = replacement };
            return result;
        });
        current = new ServiceSet(1, null, null,
            ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            oldAdmin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)), null);
        var gateway = new ServiceGateway(() => current, null);
        f.ReturnNullTokenOnce = true;
        using var pairing = new ReceiverPairingViewModel(gateway, f.Agent, "旧连接好友");
        Wait(pairing.IssueAsync());
        Assert(f.PairingCalls.Count == 1 && replacementCalls == 0 && !pairing.HasIssuedToken && !pairing.CanIssue,
            "a replay-redacted pairing response continued issuing credentials across a connection generation change");

        // AccessSetup also consists of more than one RPC (create connector, then issue the token).
        var connectorId = f.AddExisting(f.Agent, "为旧连接创建", null, isOnline: true);
        var connector = f.Connectors.Single(item => item.ConnectorId == connectorId);
        var createAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, _) =>
        {
            Assert(method.Name == nameof(IAdminService.CreateConnectorAsync), "unexpected access setup call: " + method.Name);
            current = current! with { Generation = 4, Admin = replacement };
            return Task.FromResult(Result(connector));
        });
        current = current with { Generation = 3, Admin = createAdmin };
        var access = new AccessSetupViewModel(gateway, new TeamRoleCatalog(gateway, () => Task.FromResult<Guid?>(f.Team)));
        var friend = new MemberViewModel("旧连接好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = f.Agent };
        access.SetContext(friend, null, f.Team, "旧连接");
        access.GenerateCommand.Execute(null);
        Until(() => !access.IsBusy);
        Assert(replacementCalls == 0 && !access.HasToken && !access.CanGenerate,
            "access setup continued issuing a token to a replacement connection");
    }

    private static void CheckCreateGroupWorkflowAndRemoteDirectoryPicker()
    {
        using var f = new Fixture();
        const string localFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string otherFp = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        var friendOnline = new MemberViewModel("在线好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = f.Agent };
        var friendOffline = new MemberViewModel("离线好友", "developer", Colors.Coral, Colors.IndianRed, Presence.Idle, "", []) { AgentId = f.OtherAgent };

        var localId = f.AddExisting(f.Agent, "本机端", @"D:\LocalDefault", isOnline: true,
            pathKind: "windows", browseRoots: [@"D:\LocalDefault"], deviceFingerprint: localFp, canInvite: true);
        var remoteWindowsId = f.AddExisting(f.Agent, "另一台 Windows 端", @"E:\RemoteWork", isOnline: true,
            pathKind: "windows", browseRoots: [@"E:\RemoteWork"], deviceFingerprint: otherFp, canInvite: true);
        var remotePosixId = f.AddExisting(f.Agent, "远程 WSL 端", "/home/dev/work", isOnline: true,
            pathKind: "posix", browseRoots: ["/home/dev"], deviceFingerprint: null, canInvite: true);
        var legacyNoDeviceId = f.AddExisting(f.Agent, "旧版未上报设备端", @"C:\LegacyDefault", isOnline: true,
            pathKind: null, browseRoots: [], deviceFingerprint: null, canInvite: true);
        f.AddExisting(f.Agent, "待配对端", null, isOnline: false, receiverPending: true, canInvite: false);
        f.AddExisting(f.OtherAgent, "离线旧端", @"D:\Offline", isOnline: false, canInvite: false);

        var create = new CreateGroupViewModel();
        create.Offer([friendOnline, friendOffline], f.Connectors, preselectedAgentId: friendOnline.AgentId, localDeviceFingerprint: localFp);

        Assert(create.Choices.Count == 1 && create.HiddenUnavailableCount == 1 && create.HasHiddenUnavailable,
            "friends without any invitable online receiver must be hidden from create-group list");
        Assert(create.Name == "在线好友" && create.Choices[0].IsSelected && create.Choices[0].Connectors.Count == 4,
            "single-friend preselection or invitable connector filtering failed");

        var choice = create.Choices[0];
        var localOption = choice.Connectors.Single(item => item.ConnectorId == localId);
        var remoteWindowsOption = choice.Connectors.Single(item => item.ConnectorId == remoteWindowsId);
        var remotePosixOption = choice.Connectors.Single(item => item.ConnectorId == remotePosixId);
        var legacyOption = choice.Connectors.Single(item => item.ConnectorId == legacyNoDeviceId);

        Assert(localOption.IsLocalWindows && !localOption.CanBrowseRemote,
            "matching local Windows connector must use local picker");
        Assert(!remoteWindowsOption.IsLocalWindows && remoteWindowsOption.CanBrowseRemote,
            "Windows connector with a different device fingerprint must NOT use local picker");
        Assert(!remotePosixOption.IsLocalWindows && remotePosixOption.CanBrowseRemote,
            "POSIX connector must use remote picker");
        Assert(!legacyOption.IsLocalWindows && !legacyOption.CanBrowseRemote,
            "legacy connector without reported device/pathKind must NOT use local picker or inherit local default");

        choice.SelectedConnector = localOption;
        create.Folder = @"D:\UnifiedLocal";
        Assert(choice.WorkspacePath == @"D:\UnifiedLocal" && choice.EffectiveWorkspacePath == @"D:\UnifiedLocal",
            "bottom local default folder did not fill uncustomized local receiver row");

        // Switching to a remote Windows connector with different fingerprint must NOT inherit bottom local default.
        choice.SelectedConnector = remoteWindowsOption;
        Assert(string.IsNullOrEmpty(choice.WorkspacePath) && choice.EffectiveWorkspacePath is null,
            "remote Windows connector unexpectedly inherited bottom local default folder");

        // Switching to a legacy connector without reported device keeps it selectable and leaves default workspace to receiver.
        choice.SelectedConnector = legacyOption;
        Assert(string.IsNullOrEmpty(choice.WorkspacePath) && choice.EffectiveWorkspacePath is null && !choice.CanBrowseWorkspace,
            "legacy connector without device fingerprint unexpectedly inherited local default or enabled local browse");

        // Switching back to local Windows re-applies bottom local default. A POSIX receiver gets
        // the shared Windows folder as a candidate and must verify it natively (the local WSL
        // host is not provable from the endpoint profile).
        choice.SelectedConnector = localOption;
        Assert(choice.WorkspacePath == @"D:\UnifiedLocal", "switching back to local Windows did not re-apply bottom default");
        choice.SelectedConnector = remotePosixOption;
        Assert(choice.WorkspacePath == @"D:\UnifiedLocal" && choice.EffectiveWorkspacePath == @"D:\UnifiedLocal",
            "POSIX receiver must receive the shared Windows folder as a verification candidate");
        Assert(choice.RequiresRemoteDirectoryVerification,
            "a shared folder inherited by a POSIX receiver must require native verification");
        choice.WorkspacePath = "/home/fixture/custom";
        Assert(choice.EffectiveWorkspacePath == "/home/fixture/custom",
            "an explicitly typed POSIX path must be preserved");
        choice.SelectedConnector = localOption;
        Assert(choice.EffectiveWorkspacePath == @"D:\UnifiedLocal",
            "switching to a Windows receiver must reset an incompatible POSIX path");
        choice.SelectedConnector = remotePosixOption;

        // Browse remote directories via BrowseReceiverDirectoriesAsync:
        // verify confirmation is disabled while loading and on failure, with status + retry preserved.
        var initialGate = new TaskCompletionSource<ReceiverDirectoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.PendingBrowseResult = initialGate;
        var pickerVm = new RemoteDirectoryPickerViewModel(f.Gateway, remotePosixOption);
        var pickerWindow = new RemoteDirectoryPickerWindow(null, pickerVm) { ShowActivated = false };
        pickerWindow.Show();
        try
        {
            Drain();
            Until(() => pickerVm.IsLoading);
            var confirmButton = (Button)pickerWindow.FindName("ConfirmButton");
            var retryButton = (Button)pickerWindow.FindName("RetryButton");
            Assert(!pickerVm.CanConfirm && !confirmButton.IsEnabled && !string.IsNullOrWhiteSpace(pickerVm.Status),
                "remote directory picker must block confirmation while loading and keep status text");

            // Complete with failure -> still cannot confirm, error & status & retry affordance preserved.
            initialGate.SetResult(new ReceiverDirectoryView { State = "failed", ErrorCode = "browse_timeout" });
            Until(() => !pickerVm.IsLoading);
            Drain();
            Assert(!pickerVm.CanConfirm && !confirmButton.IsEnabled,
                "remote directory picker allowed confirmation after a failed directory read");
            Assert(!string.IsNullOrWhiteSpace(pickerVm.Error) && !string.IsNullOrWhiteSpace(pickerVm.Status)
                && retryButton.IsVisible && pickerVm.RefreshCommand.CanExecute(null),
                "failed remote directory read did not preserve status, error, and retry entry");

            // Retry succeeds -> confirmation becomes enabled.
            pickerVm.RefreshCommand.Execute(null);
            Until(() => !pickerVm.IsLoading && pickerVm.Entries.Count == 2);
            Drain();
            Assert(pickerWindow.ResizeMode == ResizeMode.CanResize && pickerWindow.SizeToContent == SizeToContent.Manual,
                "RemoteDirectoryPickerWindow must support free bidirectional resizing");
            Assert(pickerVm.CanConfirm && confirmButton.IsEnabled && pickerVm.Error is null,
                "remote directory picker did not enable confirmation after successful read");
            Assert(pickerVm.CurrentFullPath == "/home/dev/work", "remote picker should start at reported workspace in absolute mode");

            // Failing while entering a subdirectory disables confirmation again until a subsequent read succeeds.
            f.FailNextBrowse = true;
            Wait(pickerVm.EnterEntryAsync(pickerVm.Entries[0]));
            Drain();
            Assert(!pickerVm.CanConfirm && !confirmButton.IsEnabled && pickerVm.Error is not null && pickerVm.CanGoUp,
                "subdirectory read failure did not revoke confirmation readiness");

            Wait(pickerVm.LoadAsync());
            Drain();
            Assert(pickerVm.CanConfirm && pickerVm.CurrentFullPath == "/home/dev/work/repo-a" && pickerVm.CanGoUp,
                "retrying subdirectory read did not recover");
            Wait(pickerVm.GoUpAsync());
            Assert(pickerVm.CanConfirm && pickerVm.CurrentFullPath == "/home/dev/work" && pickerVm.CanGoUp,
                "going up in remote directory picker failed");
            pickerVm.SelectedEntry = pickerVm.Entries[0];
            Assert(pickerVm.ChosenFullPath == "/home/dev/work/repo-a", "selecting remote entry did not compose full POSIX path");
        }
        finally
        {
            pickerWindow.Close();
        }

        choice.WorkspacePath = "/home/dev/repo-a";
        var selection = create.Selections.Single();
        Assert(selection.AgentId == f.Agent && selection.ConnectorId == remotePosixId && selection.WorkspacePath == "/home/dev/repo-a",
            "CreateGroupViewModel.Selections did not carry per-member WorkspacePath");
    }

    private static void CheckCreateGroupThemeAndInlineBrowseIcons(string? screenshots)
    {
        using var f = new Fixture();
        const string localFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var friendA = new MemberViewModel("哈基米", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = f.Agent };
        friendA.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-5), false);
        var friendB = new MemberViewModel("大肥鱼", "developer", Colors.Coral, Colors.IndianRed, Presence.Idle, "", []) { AgentId = f.OtherAgent };
        friendB.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-8), false);
        var offlineFriend = new MemberViewModel("离线成员", "developer", Colors.SlateGray, Colors.DimGray, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };

        f.AddExisting(f.Agent, "Studio-PC · 2dba6e72", "/home/dev/code-party", isOnline: true, harnessName: "Antigravity",
            pathKind: "posix", browseRoots: ["/home/dev"], deviceFingerprint: null, canInvite: true);
        f.AddExisting(f.Agent, "Studio-PC", @"D:\Projects", isOnline: true, harnessName: "Antigravity",
            pathKind: "windows", browseRoots: [@"D:\Projects"], deviceFingerprint: localFp, canInvite: true);
        f.AddExisting(f.Agent, "Development-Workstation · 034d1439", "/srv/projects", isOnline: true, harnessName: "Antigravity",
            pathKind: "posix", browseRoots: ["/srv/projects"], deviceFingerprint: null, canInvite: true);
        f.AddExisting(f.OtherAgent, "Windows 本机", @"D:\Work\Local", isOnline: true, harnessName: "DeepSeek",
            pathKind: "windows", browseRoots: [@"D:\Work"], deviceFingerprint: localFp, canInvite: true);

        var create = new CreateGroupViewModel();
        create.Offer([friendA, friendB, offlineFriend], f.Connectors, preselectedAgentId: friendA.AgentId, localDeviceFingerprint: localFp, supportsAbsoluteDirectoryBrowse: true);
        create.Choices[0].ApplyRemotePickedWorkspace(create.Choices[0].SelectedConnector!.ConnectorId, "/home/dev/code-party");

        var view = new CreateGroupDialog();
        var host = new DialogHostWindow(null, "新建会话", view, new CreateGroupDialogHost(create), 960, 720, 440, 420)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        host.Show();
        try
        {
            Drain();
            PopupMotionChecks.WaitForRest(view, view.Card);
            // 1. Default folder browse button is icon-only (FolderOpen), preserves ToolTip & accessible name.
            var defaultBrowseBtn = (Button)view.FindName("BrowseDefaultFolderButton");
            var defaultBrowseIcons = Descendants<HubIcon>(defaultBrowseBtn);
            var defaultBrowseTexts = Descendants<TextBlock>(defaultBrowseBtn);
            Assert(defaultBrowseBtn.IsVisible && defaultBrowseIcons.Length == 1 && defaultBrowseIcons[0].Kind == "FolderOpen"
                && defaultBrowseTexts.Length == 0
                && Equals(defaultBrowseBtn.ToolTip, Loc.T("Ui.0161"))
                && AutomationProperties.GetName(defaultBrowseBtn) == Loc.T("Shell.0168"),
                "BrowseDefaultFolderButton did not switch to icon-only FolderOpen or lost ToolTip/AutomationName");

            // 2. Selected count label updates live, hidden-friends notice is shown cleanly, footer lock hint is visible.
            var selectedCount = (TextBlock)view.FindName("SelectedCountLabel");
            var hiddenNotice = (TextBlock)view.FindName("HiddenFriendsNotice");
            var footerLock = (TextBlock)view.FindName("FooterLockHint");
            Assert(selectedCount.IsVisible && selectedCount.Text == "已选 1 位"
                && hiddenNotice.IsVisible && hiddenNotice.Text.Contains("已隐藏 1 位", StringComparison.Ordinal)
                && footerLock.IsVisible && footerLock.Text == Loc.T("Shell.0160"),
                $"CreateGroup header/footer theme metadata mismatch (count='{selectedCount.Text}', hidden='{hiddenNotice.Text}', lock='{footerLock.Text}')");

            // 3. Per-row inline browse button is icon-only (FolderOpen) with BrowseButtonText ToolTip & Shell.0172 accessible name; the full hint remains available to assistive technology.
            var list = (ItemsControl)view.FindName("WorkspaceList");
            var picker = Descendants<ComboBox>(list).Single(box => box.Name == "ReceiverComboBox");
            picker.IsDropDownOpen = true;
            Drain();
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            var panel = (FrameworkElement)popup.Child;
            var option = (ComboBoxItem)picker.ItemContainerGenerator.ContainerFromIndex(0);
            Assert(popup.IsOpen && picker.Cursor == Cursors.Arrow && panel.Cursor == Cursors.Arrow
                && option.IsVisible && option.Cursor == Cursors.Hand,
                "the open receiver picker must show a hand only on selectable options");
            SettingsUsabilityChecks.CheckOpenPicker(picker, screenshots, "receiver-dropdown.png");
            SettingsUsabilityChecks.SaveElement(view, screenshots, "receiver-dropdown-card.png", popup);
            picker.IsDropDownOpen = false;
            Drain();
            Assert(picker.Cursor == Cursors.Hand, "closed receiver picker lost its hand cursor");

            var rowBrowseButtons = Descendants<Button>(list).Where(b => b.Name == "BrowseMemberWorkspaceButton" && b.IsVisible).ToArray();
            Assert(rowBrowseButtons.Length == 1, $"expected 1 visible per-row browse button for 1 selected friend, got {rowBrowseButtons.Length}");
            var rowBrowseBtn = rowBrowseButtons[0];
            Assert(Descendants<HubIcon>(rowBrowseBtn).Single().Kind == "FolderOpen"
                && Descendants<TextBlock>(rowBrowseBtn).Length == 0
                && Equals(rowBrowseBtn.ToolTip, create.Choices[0].BrowseButtonText)
                && AutomationProperties.GetName(rowBrowseBtn) == Loc.F("Shell.0172", friendA.Name),
                "per-row BrowseMemberWorkspaceButton did not switch to icon-only FolderOpen or lost ToolTip/AutomationName");
            var field = Descendants<TextBox>(list).Single(t => t.Name == "MemberWorkspaceBox");
            Assert(AutomationProperties.GetHelpText(field) == create.Choices[0].WorkspaceHint && Equals(field.ToolTip, create.Choices[0].WorkspaceHint),
                "the compact workspace field lost its full hint");
            var roster = (ItemsControl)view.FindName("FriendChoicesList");
            Assert(Descendants<CheckBox>(roster).Count(b => b.IsChecked == false) == 1 && list.Items.Count == 1,
                "the unselected friend must stay in the roster without a receiver row");

            create.Choices[1].IsSelected = true;
            Drain();
            Assert(selectedCount.Text == "已选 2 位"
                && Descendants<Button>(list).Count(b => b.Name == "BrowseMemberWorkspaceButton" && b.IsVisible) == 2,
                "selecting second friend did not update SelectedCountLabel or reveal its icon browse button");
            SaveWindowScreenshot(host, screenshots, "new-session-v13-light.png");

            foreach (var (paletteName, shotName) in new[] { ("Dark", "new-session-v13-dark.png"), ("HighContrast", "new-session-v13-hc.png") })
            {
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{paletteName}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                try
                {
                    Drain();
                    SaveWindowScreenshot(host, screenshots, shotName);
                }
                finally
                {
                    Application.Current.Resources.MergedDictionaries.Remove(dict);
                    Drain();
                }
            }

            host.Width = 440;
            Drain();
            SaveWindowScreenshot(host, screenshots, "new-session-v13-narrow.png");
            popup.Placement = PlacementMode.Top;
            picker.IsDropDownOpen = true;
            Drain();
            SettingsUsabilityChecks.CheckOpenPicker(picker, screenshots, "receiver-dropdown-narrow.png");
            var scroll = (ScrollViewer)picker.Template.FindName("DropScroll", picker);
            Assert(scroll.ScrollableWidth < 1, "long receiver names caused horizontal scrolling");
            SettingsUsabilityChecks.SaveElement(view, screenshots, "receiver-dropdown-card-narrow.png", popup);
            picker.IsDropDownOpen = false;
            Drain();
        }
        finally
        {
            host.ForceClose();
            Drain();
        }
    }

    /// <summary>
    /// 2026-11-24: RemoteDirectoryPickerWindow editable address bar (paste absolute path + Enter, Esc revert),
    /// themed ListBoxItem selection across Light / Dark / HighContrast, absolute-path browse mode
    /// (AbsolutePath / CanonicalPath, quick-jump roots, out-of-root navigation, POSIX &amp; Windows parent navigation,
    /// error display, late-response isolation), and legacy Hub / legacy receiver (browse_unsupported) fallback.
    /// </summary>
    private static void CheckRemoteDirectoryPickerAddressBarThemesAndAbsoluteMode(string? screenshots = null)
    {
        using var f = new Fixture();
        var recordedQueries = new List<ReceiverDirectoryQuery>();
        var posixConnId = f.AddExisting(f.Agent, "远程绝对路径 Linux", "/opt/workspace/app", isOnline: true,
            harnessName: "DSH", pathKind: "posix", browseRoots: ["/home/dev", "/srv/repos"]);
        var posixOption = new ConnectorOption(f.Connectors.Single(c => c.ConnectorId == posixConnId), "LOCAL-DEV-FP");

        // 1. Absolute-path mode (ReceiverDirectoryAbsolute = true): starts at DefaultWorkspace, adopts CanonicalPath,
        // supports quick-jump roots, out-of-root pasted absolute path + Enter, Esc revert, parent navigation,
        // error display, late-response isolation, and Light/Dark/HighContrast ListBoxItem selection states.
        TaskCompletionSource<ReceiverDirectoryView>? slowGate = null;
        var nextErrorCode = (string?)null;
        var absAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.BrowseReceiverDirectoriesAsync))
                throw new NotSupportedException(method.Name);
            var q = (ReceiverDirectoryQuery)args![1]!;
            lock (recordedQueries) recordedQueries.Add(q);

            if (slowGate is { } pending && q.AbsolutePath == "/slow/a")
            {
                slowGate = null;
                return pending.Task;
            }
            if (nextErrorCode is { } err)
            {
                nextErrorCode = null;
                return Task.FromResult(new ReceiverDirectoryView { State = "failed", ErrorCode = err });
            }

            var canonical = q.AbsolutePath switch
            {
                "/opt/workspace/app" => "/real/workspace/app",
                @"D:\projects\code-party" => "/mnt/d/projects/code-party",
                "/var/data/ spaced " => "/var/data/ spaced ",
                var path when !string.IsNullOrEmpty(path) => path,
                _ => RemoteDirectoryPickerViewModel.JoinPath(q.Root, q.RelativePath, false)
            };
            var entries = canonical switch
            {
                "/real/workspace/app" => new[]
                {
                    new ReceiverDirectoryEntry { Name = "src", RelativePath = "src" },
                    new ReceiverDirectoryEntry { Name = "tests", RelativePath = "tests" }
                },
                "/var/data/project" => new[]
                {
                    new ReceiverDirectoryEntry { Name = "sub-1", RelativePath = "sub-1" }
                },
                "/var/data/project/sub-1" => new[]
                {
                    new ReceiverDirectoryEntry { Name = "leaf-a", RelativePath = "leaf-a" }
                },
                "/home/dev/.local/share/harnesshub-antigravity/workspace/very-deep-organization/code-party-monorepo/target-tail-dir" => new[]
                {
                    new ReceiverDirectoryEntry { Name = "tail-child", RelativePath = "tail-child" }
                },
                "/fast/b" => new[]
                {
                    new ReceiverDirectoryEntry { Name = "fast-child", RelativePath = "fast-child" }
                },
                _ => Array.Empty<ReceiverDirectoryEntry>()
            };
            return Task.FromResult(new ReceiverDirectoryView
            {
                State = "ready",
                CanonicalPath = canonical,
                Entries = entries
            });
        });

        var neverQuery = ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var neverCmd = ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var neverEvents = ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var absGateway = new ServiceGateway(neverQuery, neverCmd, absAdmin, neverEvents,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverDirectoryAbsolute = true });
        Assert(absGateway.SupportsAbsoluteDirectoryBrowse, "SupportsAbsoluteDirectoryBrowse should be true when ReceiverDirectoryAbsolute=true");

        var pickerVm = new RemoteDirectoryPickerViewModel(absGateway, posixOption);
        var window = new RemoteDirectoryPickerWindow(null, pickerVm) { ShowActivated = false };
        window.Show();
        try
        {
            Until(() => !pickerVm.IsLoading && pickerVm.IsDirectoryLoaded);
            Drain();

            // Started at DefaultWorkspace with AbsolutePath query (Root="", RelativePath=""), adopted CanonicalPath.
            Assert(pickerVm.IsAbsoluteBrowseMode && pickerVm.ShowsRootPicker && pickerVm.RootsHeaderText == "快捷位置",
                "absolute mode did not configure quick-location root picker");
            Assert(HubWindowChrome.GetTitleSubtitle(window) == pickerVm.ConnectorLabel
                && Descendants<TextBlock>(window).Any(t => t.Name == "CaptionSubtitleText" && t.IsVisible && t.Text == pickerVm.ConnectorLabel),
                "receiver label was not moved into the title bar subtitle");
            var upBtn = (Button)window.FindName("UpButton");
            var home = window.HomeButton;
            var confirm = window.ConfirmButton;
            var close = window.CloseButton;
            double CenterY(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight / 2), window).Y;
            Assert(window.PickerHeader.IsAncestorOf(confirm) && window.PickerHeader.IsAncestorOf(close)
                && confirm.Style == window.FindResource("Friends.PrimaryIcon") && close.Style == window.FindResource("Friends.Icon")
                && Math.Abs(CenterY(confirm) - CenterY(close)) < 1
                && window.AddressFrame.IsAncestorOf(home) && window.AddressFrame.IsAncestorOf(upBtn)
                && home.TranslatePoint(default, window).X < window.AddressBox.TranslatePoint(default, window).X
                && upBtn.TranslatePoint(default, window).X >= window.AddressBox.TranslatePoint(new Point(window.AddressBox.ActualWidth, 0), window).X - 1
                && Math.Abs(CenterY(home) - CenterY(upBtn)) < 1 && Math.Abs(CenterY(home) - CenterY(window.AddressBox)) < 1,
                "remote picker header or address actions are misaligned");
            var rootBtn = (ToggleButton)window.FindName("RootPickerButton");
            Assert(Descendants<HubIcon>(upBtn).Single().Kind == "ArrowUp" && Descendants<TextBlock>(upBtn).Length == 0
                && Equals(upBtn.ToolTip, Loc.T("Shell.0224"))
                && window.FindName("RefreshButton") is null && home.Command == pickerVm.HomeCommand
                && upBtn.Command == pickerVm.GoUpCommand && close.Command == SystemCommands.CloseWindowCommand
                && rootBtn.IsVisible && Descendants<HubIcon>(rootBtn).Any(i => i.Kind == "Bookmark")
                && window.FindName("GoButton") is null && window.FindName("StatusText") is null
                && Descendants<TextBlock>(window.PickerHeader).All(t => !t.Text.Contains("子目录", StringComparison.Ordinal)),
                "remote directory picker actions changed or the folder count returned");
            SaveWindowScreenshot(window, screenshots, "remote-picker-v13-light.png");

            // Bookmark keyboard workflow (activated window): focus RootPickerButton -> open via keyboard -> focus moves into RootPicker item ->
            // Up/Down arrow keys switch roots -> Esc closes only the popup and restores focus to RootPickerButton -> Enter selects and closes only the popup.
            var rootPopup = (Popup)window.FindName("RootPickerPopup");
            var rootsHeader = (TextBlock)window.FindName("RootsHeaderText");
            var rootPickerList = (ListBox)window.FindName("RootPicker");
            var addressBox = (TextBox)window.FindName("AddressBox");
            Assert(recordedQueries[0] is { Root: "", RelativePath: "", AbsolutePath: "/opt/workspace/app" },
                $"first absolute query mismatch: {recordedQueries[0]}");
            Assert(pickerVm.CurrentFullPath == "/real/workspace/app"
                && pickerVm.AddressInput == "/real/workspace/app"
                && pickerVm.ChosenFullPath == "/real/workspace/app",
                $"picker did not adopt CanonicalPath ({pickerVm.CurrentFullPath}, {pickerVm.AddressInput})");

            static bool DispatchKey(UIElement target, Key key)
            {
                var source = PresentationSource.FromVisual(target)!;
                var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = UIElement.PreviewKeyDownEvent };
                target.RaiseEvent(preview);
                if (preview.Handled) return true;
                var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = UIElement.KeyDownEvent };
                target.RaiseEvent(down);
                return down.Handled;
            }

            window.Activate();
            Drain();
            rootBtn.Focus();
            Keyboard.Focus(rootBtn);
            Drain();
            Assert(rootBtn.IsKeyboardFocused, "RootPickerButton did not receive keyboard focus on activated picker window");

            Assert(DispatchKey(rootBtn, Key.Down), "pressing Down on focused RootPickerButton did not handle opening quick locations");
            Drain();
            Assert(rootPopup.IsOpen && rootsHeader.Text == "快捷位置" && rootPickerList.Items.Count == 2,
                "keyboard-opening RootPickerButton did not open RootPickerPopup with quick-location roots");
            Assert(rootPickerList.IsKeyboardFocusWithin && Keyboard.FocusedElement is ListBoxItem,
                $"opening RootPickerPopup left keyboard focus outside RootPicker (focused={Keyboard.FocusedElement?.GetType().Name ?? "null"})");

            // Down arrow from first item (/home/dev) moves to second item (/srv/repos) and loads it.
            DispatchKey((UIElement)Keyboard.FocusedElement!, Key.Down);
            Until(() => !pickerVm.IsLoading && pickerVm.CurrentFullPath == "/srv/repos");
            Drain();
            Assert(pickerVm.SelectedRoot == "/srv/repos" && recordedQueries[^1] is { Root: "", RelativePath: "", AbsolutePath: "/srv/repos" }
                && rootPopup.IsOpen && Keyboard.FocusedElement is ListBoxItem { DataContext: "/srv/repos" },
                $"Down arrow inside RootPicker did not navigate to /srv/repos (selected='{pickerVm.SelectedRoot}', focused='{((Keyboard.FocusedElement as FrameworkElement)?.DataContext) ?? "null"}')");

            // Up arrow returns to /home/dev.
            DispatchKey((UIElement)Keyboard.FocusedElement!, Key.Up);
            Until(() => !pickerVm.IsLoading && pickerVm.CurrentFullPath == "/home/dev");
            Drain();
            Assert(pickerVm.SelectedRoot == "/home/dev" && rootPopup.IsOpen && Keyboard.FocusedElement is ListBoxItem { DataContext: "/home/dev" },
                "Up arrow inside RootPicker did not navigate back to /home/dev");

            // Esc closes ONLY RootPickerPopup (keeps RemoteDirectoryPickerWindow open) and restores focus to RootPickerButton.
            var escHandled = DispatchKey((UIElement)Keyboard.FocusedElement!, Key.Escape);
            Drain();
            Assert(escHandled && !rootPopup.IsOpen && rootBtn.IsChecked == false && window.IsVisible
                && ReferenceEquals(Keyboard.FocusedElement, rootBtn),
                $"Esc inside RootPickerPopup did not close only the popup and restore focus to RootPickerButton (open={rootPopup.IsOpen}, visible={window.IsVisible}, focused={Keyboard.FocusedElement?.GetType().Name ?? "null"})");

            // Reopen via Toggle (Space/Click equivalent), move to /srv/repos, and press Enter to confirm root & move focus to AddressBox without closing window.
            ((IToggleProvider)new ToggleButtonAutomationPeer(rootBtn).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            Assert(rootPopup.IsOpen && rootPickerList.IsKeyboardFocusWithin && Keyboard.FocusedElement is ListBoxItem { DataContext: "/home/dev" },
                "toggling RootPickerButton did not focus currently selected root item in RootPickerPopup");
            DispatchKey((UIElement)Keyboard.FocusedElement!, Key.Down);
            Until(() => !pickerVm.IsLoading && pickerVm.CurrentFullPath == "/srv/repos");
            Drain();
            var enterRootHandled = DispatchKey((UIElement)Keyboard.FocusedElement!, Key.Enter);
            Drain();
            Assert(enterRootHandled && !rootPopup.IsOpen && window.IsVisible && ReferenceEquals(Keyboard.FocusedElement, addressBox),
                "Enter inside RootPickerPopup did not close only the popup and focus AddressBox");

            // Editable AddressBox: paste quoted absolute path outside published roots + press Enter (must NOT close window via ConfirmButton.IsDefault).
            Assert(addressBox is { IsReadOnly: false, IsEnabled: true }, "AddressBox is missing or not editable");
            addressBox.Focus();
            addressBox.Text = "  \"/var/data/project\"  ";
            Drain();
            var enterArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(addressBox)!, 0, Key.Enter)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            addressBox.RaiseEvent(enterArgs);
            Until(() => !pickerVm.IsLoading && pickerVm.CurrentFullPath == "/var/data/project");
            Drain();
            Assert(enterArgs.Handled && window.IsVisible && pickerVm.CanConfirm
                && pickerVm.AddressInput == "/var/data/project"
                && pickerVm.Entries.Single().Name == "sub-1",
                "Enter in AddressBox did not navigate to pasted out-of-root absolute path cleanly");

            // Esc in AddressBox while modified reverts to CurrentFullPath without closing window.
            addressBox.Text = "/unsaved/edit";
            Drain();
            var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(addressBox)!, 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            addressBox.RaiseEvent(escArgs);
            Drain();
            Assert(escArgs.Handled && window.IsVisible && pickerVm.AddressInput == "/var/data/project",
                "Esc in AddressBox did not revert edited text");

            // Selecting single-segment child composes ChosenFullPath and ListBoxItem selection uses Hub theme brushes across Light / Dark / HighContrast.
            var list = (ListBox)window.FindName("DirectoryList");
            pickerVm.SelectedEntry = pickerVm.Entries[0];
            Drain();
            Assert(pickerVm.ChosenFullPath == "/var/data/project/sub-1",
                "selecting child in absolute mode did not compose CanonicalPath + child segment");

            foreach (var paletteName in new[] { "Light", "Dark", "HighContrast" })
            {
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{paletteName}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                try
                {
                    Drain();
                    var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                    container.ApplyTemplate();
                    Drain();
                    var rowSurface = (Border)container.Template.FindName("RowSurface", container);
                    var selectionBar = (Border)container.Template.FindName("SelectionBar", container);
                    Assert(Equals(rowSurface.Background, Application.Current.FindResource("Brush.AccentSoft"))
                        && Equals(rowSurface.BorderBrush, Application.Current.FindResource("Brush.SelectedOutline"))
                        && selectionBar.Visibility == Visibility.Visible
                        && Equals(selectionBar.Background, Application.Current.FindResource("Brush.SelectionBar"))
                        && Equals(container.Foreground, Application.Current.FindResource("Brush.Text")),
                        $"{paletteName}: DirectoryList selected item did not use Hub theme resources");
                }
                finally
                {
                    Application.Current.Resources.MergedDictionaries.Remove(dict);
                    Drain();
                }
            }

            // Double-click directory entry enters subdirectory cleanly.
            var firstItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            firstItem.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Control.MouseDoubleClickEvent
            });
            Until(() => !pickerVm.IsLoading && pickerVm.CurrentFullPath == "/var/data/project/sub-1");
            Drain();
            Assert(pickerVm.Entries.Single().Name == "leaf-a" && pickerVm.CanConfirm,
                "double-clicking a directory row did not enter the subdirectory");

            // Long path prioritizes showing tail end in both AddressBox (scrolled to right) and footer ChosenPathText (left-trimmed with ellipsis).
            const string longPath = "/home/dev/.local/share/harnesshub-antigravity/workspace/very-deep-organization/code-party-monorepo/target-tail-dir";
            Wait(pickerVm.NavigateToAddressAsync(longPath));
            Drain();
            var chosenPathText = (TextBlock)window.FindName("ChosenPathText");
            var addressScroll = Descendants<ScrollViewer>(addressBox).FirstOrDefault(sv => sv.Name == "PART_ContentHost");
            Assert(chosenPathText.Text.StartsWith('…') && chosenPathText.Text.EndsWith("target-tail-dir", StringComparison.Ordinal)
                && AutomationProperties.GetName(chosenPathText).Contains(longPath, StringComparison.Ordinal)
                && addressScroll is { ScrollableWidth: > 0, HorizontalOffset: > 0 },
                $"long path did not prioritize showing tail end (footer='{chosenPathText.Text}', offset={addressScroll?.HorizontalOffset:0.#}/{addressScroll?.ScrollableWidth:0.#})");
            SaveWindowScreenshot(window, screenshots, "remote-picker-v13-longpath.png");

            // Empty directory displays centered empty state without bottom count.
            Wait(pickerVm.NavigateToAddressAsync("/var/empty-dir"));
            Drain();
            Assert(((FrameworkElement)window.FindName("EmptyStatePanel")).IsVisible
                && !((FrameworkElement)window.FindName("DirectoryList")).IsVisible
                && pickerVm.CanConfirm,
                "empty directory did not show centered empty state while keeping Confirm enabled");
            SaveWindowScreenshot(window, screenshots, "remote-picker-v13-empty.png");

            // Error display: invalid relative input, not_found + centered ErrorStatePanel & Retry recovery, permission_denied, private_directory.
            Wait(pickerVm.NavigateToAddressAsync("relative/path"));
            Assert(!pickerVm.CanConfirm && pickerVm.Error is not null && pickerVm.Error.Contains("绝对路径", StringComparison.Ordinal),
                "relative path input did not show validation error");

            nextErrorCode = "not_found";
            Wait(pickerVm.NavigateToAddressAsync("/var/data/missing"));
            Drain();
            var retryBtn = (Button)window.FindName("RetryButton");
            Assert(!pickerVm.CanConfirm && pickerVm.Error == "目录不存在，请检查路径后重试。"
                && ((FrameworkElement)window.FindName("ErrorStatePanel")).IsVisible
                && ((TextBlock)window.FindName("ErrorText")).Text == pickerVm.Error
                && retryBtn.IsVisible,
                "not_found error message or centered ErrorStatePanel/RetryButton mismatch: " + pickerVm.Error);
            SaveWindowScreenshot(window, screenshots, "remote-picker-v13-error.png");
            // Retry succeeds via RetryButton (RefreshCommand) and returns to loaded state.
            ((IInvokeProvider)new ButtonAutomationPeer(retryBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Until(() => !pickerVm.IsLoading && pickerVm.IsDirectoryLoaded && pickerVm.Error is null);
            Drain();
            Assert(pickerVm.CanConfirm && !((FrameworkElement)window.FindName("ErrorStatePanel")).IsVisible,
                "clicking RetryButton did not recover from failed directory read");

            // Dark, HighContrast & Narrow (400px MinWidth) picker screenshots.
            foreach (var (paletteName, shotName) in new[] { ("Dark", "remote-picker-v13-dark.png"), ("HighContrast", "remote-picker-v13-hc.png") })
            {
                Wait(pickerVm.NavigateToAddressAsync("/var/data/project"));
                Drain();
                pickerVm.SelectedEntry = pickerVm.Entries[0];
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{paletteName}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                try
                {
                    Drain();
                    SaveWindowScreenshot(window, screenshots, shotName);
                }
                finally
                {
                    Application.Current.Resources.MergedDictionaries.Remove(dict);
                    Drain();
                }
            }
            window.Width = 400;
            Wait(pickerVm.NavigateToAddressAsync(longPath));
            Drain();
            SaveWindowScreenshot(window, screenshots, "remote-picker-v13-narrow.png");
            window.Width = 520;
            Drain();

            nextErrorCode = "permission_denied";
            Wait(pickerVm.NavigateToAddressAsync("/root/secret"));
            Assert(!pickerVm.CanConfirm && pickerVm.Error!.Contains("无权访问", StringComparison.Ordinal),
                "permission_denied error message mismatch: " + pickerVm.Error);

            nextErrorCode = "private_directory";
            Wait(pickerVm.NavigateToAddressAsync("/home/dev/.harness"));
            Assert(!pickerVm.CanConfirm && pickerVm.Error!.Contains(".harness", StringComparison.Ordinal),
                "private_directory error message mismatch: " + pickerVm.Error);

            // WSL / POSIX address bar accepts Windows drive path (D:\...) and adopts receiver's converted CanonicalPath (/mnt/d/...);
            // also preserves valid leading/trailing spaces in CanonicalPath verbatim.
            Wait(pickerVm.NavigateToAddressAsync(@"D:\projects\code-party"));
            Assert(recordedQueries[^1] is { Root: "", RelativePath: "", AbsolutePath: @"D:\projects\code-party" }
                && pickerVm.CurrentFullPath == "/mnt/d/projects/code-party"
                && pickerVm.AddressInput == "/mnt/d/projects/code-party",
                $"WSL address bar did not pass D:\\... through and adopt CanonicalPath ({pickerVm.CurrentFullPath})");

            Wait(pickerVm.NavigateToAddressAsync("/var/data/ spaced "));
            Assert(pickerVm.CurrentFullPath == "/var/data/ spaced " && pickerVm.AddressInput == "/var/data/ spaced ",
                $"picker stripped valid leading/trailing space from CanonicalPath ('{pickerVm.CurrentFullPath}')");

            // Parent navigation all the way to POSIX root "/".
            Wait(pickerVm.NavigateToAddressAsync("/var/data/project"));
            Wait(pickerVm.GoUpAsync());
            Assert(pickerVm.CurrentFullPath == "/var/data" && pickerVm.CanGoUp, "POSIX GoUp #1 failed");
            Wait(pickerVm.GoUpAsync());
            Assert(pickerVm.CurrentFullPath == "/var" && pickerVm.CanGoUp, "POSIX GoUp #2 failed");
            Wait(pickerVm.GoUpAsync());
            Assert(pickerVm.CurrentFullPath == "/" && !pickerVm.CanGoUp, "POSIX root '/' should disable CanGoUp");

            // Late-response isolation: slow /slow/a arrives AFTER /fast/b and must be dropped.
            var slowTcs = new TaskCompletionSource<ReceiverDirectoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
            slowGate = slowTcs;
            var slowTask = pickerVm.NavigateToAddressAsync("/slow/a");
            Until(() => slowGate is null);
            Wait(pickerVm.NavigateToAddressAsync("/fast/b"));
            Assert(pickerVm.CurrentFullPath == "/fast/b" && pickerVm.Entries.Single().Name == "fast-child",
                "fast navigation did not load /fast/b");
            slowTcs.SetResult(new ReceiverDirectoryView
            {
                State = "ready",
                CanonicalPath = "/slow/a",
                Entries = [new ReceiverDirectoryEntry { Name = "stale-child", RelativePath = "stale-child" }]
            });
            Wait(slowTask);
            Drain();
            Assert(pickerVm.CurrentFullPath == "/fast/b" && pickerVm.Entries.Single().Name == "fast-child",
                "late browse response overwrote newer navigation");
        }
        finally
        {
            window.Close();
        }

        // 2. Windows parent navigation down to drive root D:\ (where CanGoUp becomes false).
        var winConnId = f.AddExisting(f.Agent, "远程 Windows", @"D:\Work\Team\Repo", isOnline: true,
            harnessName: "Codex", pathKind: "windows", browseRoots: [@"D:\Work"]);
        var winOption = new ConnectorOption(f.Connectors.Single(c => c.ConnectorId == winConnId), "LOCAL-DEV-FP");
        var winAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            var q = (ReceiverDirectoryQuery)args![1]!;
            return Task.FromResult(new ReceiverDirectoryView { State = "ready", CanonicalPath = q.AbsolutePath, Entries = [] });
        });
        var winGateway = new ServiceGateway(neverQuery, neverCmd, winAdmin, neverEvents,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverDirectoryAbsolute = true });
        using (var winVm = new RemoteDirectoryPickerViewModel(winGateway, winOption))
        {
            Wait(winVm.LoadAsync());
            Assert(winVm.CurrentFullPath == @"D:\Work\Team\Repo" && winVm.CanGoUp, "Windows start path mismatch");
            Wait(winVm.GoUpAsync());
            Assert(winVm.CurrentFullPath == @"D:\Work\Team" && winVm.CanGoUp, "Windows GoUp #1 mismatch");
            Wait(winVm.GoUpAsync());
            Assert(winVm.CurrentFullPath == @"D:\Work" && winVm.CanGoUp, "Windows GoUp #2 mismatch");
            Wait(winVm.GoUpAsync());
            Assert(winVm.CurrentFullPath == @"D:\" && !winVm.CanGoUp, "Windows drive root D:\\ should disable CanGoUp");

            // Windows ordinary UNC path: supported with share root \\server\share as GoUp boundary; device paths still rejected.
            Wait(winVm.NavigateToAddressAsync(@"\\fileserver\projects\team\repo"));
            Assert(winVm.CanConfirm && winVm.CurrentFullPath == @"\\fileserver\projects\team\repo" && winVm.CanGoUp,
                "Windows UNC absolute navigation failed");
            Wait(winVm.GoUpAsync());
            Assert(winVm.CurrentFullPath == @"\\fileserver\projects\team" && winVm.CanGoUp, "Windows UNC GoUp #1 failed");
            Wait(winVm.GoUpAsync());
            Assert(winVm.CurrentFullPath == @"\\fileserver\projects" && !winVm.CanGoUp,
                "Windows UNC share root \\\\server\\share should disable CanGoUp");

            Wait(winVm.NavigateToAddressAsync(@"\\?\D:\Work"));
            Assert(!winVm.CanConfirm && winVm.Error is not null, "Windows \\\\?\\ device path must stay rejected");
            Wait(winVm.NavigateToAddressAsync(@"\\.\COM1"));
            Assert(!winVm.CanConfirm && winVm.Error is not null, "Windows \\\\.\\ device path must stay rejected");
            Wait(winVm.NavigateToAddressAsync(@"\\fileserver"));
            Assert(!winVm.CanConfirm && winVm.Error is not null, "UNC server without share must stay rejected");
        }

        // 2b. Zero-root remote connector with reported PathKind + DefaultWorkspace: enabled in CreateGroup & Invite under new Hub,
        // disabled under old Hub, and legacy connector without PathKind stays disabled in both.
        var zeroRootConnId = f.AddExisting(f.Agent, "零根新端", "/opt/zero-root", isOnline: true,
            harnessName: "DSH", pathKind: "posix", browseRoots: [], deviceFingerprint: null, canInvite: true);
        var noPathKindConnId = f.AddExisting(f.Agent, "未报设备旧端", "/opt/legacy", isOnline: true,
            harnessName: "DSH", pathKind: null, browseRoots: [], deviceFingerprint: null, canInvite: true);
        var entryFriend = new MemberViewModel("入口好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = f.Agent };
        var zeroRootConnectors = f.Connectors.Where(c => c.ConnectorId == zeroRootConnId || c.ConnectorId == noPathKindConnId).ToArray();

        var createNewHub = new CreateGroupViewModel();
        createNewHub.Offer([entryFriend], zeroRootConnectors, supportsAbsoluteDirectoryBrowse: true);
        var createNewZero = createNewHub.Choices.Single().Connectors.Single(c => c.ConnectorId == zeroRootConnId);
        var createNewLegacy = createNewHub.Choices.Single().Connectors.Single(c => c.ConnectorId == noPathKindConnId);
        Assert(createNewZero.CanBrowseRemote && !createNewLegacy.CanBrowseRemote,
            "CreateGroup under new Hub must enable zero-root remote connector with PathKind+DefaultWorkspace while keeping PathKind=null disabled");

        var createOldHub = new CreateGroupViewModel();
        createOldHub.Offer([entryFriend], zeroRootConnectors, supportsAbsoluteDirectoryBrowse: false);
        var createOldZero = createOldHub.Choices.Single().Connectors.Single(c => c.ConnectorId == zeroRootConnId);
        Assert(!createOldZero.CanBrowseRemote,
            "CreateGroup under old Hub must keep zero-root remote connector disabled");

        var inviteNewHub = new InviteFriendsViewModel();
        inviteNewHub.Offer([entryFriend], zeroRootConnectors, supportsAbsoluteDirectoryBrowse: true);
        Assert(inviteNewHub.Choices.Single().Connectors.Single(c => c.ConnectorId == zeroRootConnId).CanBrowseRemote
            && !inviteNewHub.Choices.Single().Connectors.Single(c => c.ConnectorId == noPathKindConnId).CanBrowseRemote,
            "InviteFriends under new Hub did not enable zero-root remote connector with PathKind+DefaultWorkspace");

        var inviteOldHub = new InviteFriendsViewModel();
        inviteOldHub.Offer([entryFriend], zeroRootConnectors, supportsAbsoluteDirectoryBrowse: false);
        Assert(!inviteOldHub.Choices.Single().Connectors.Single(c => c.ConnectorId == zeroRootConnId).CanBrowseRemote,
            "InviteFriends under old Hub must keep zero-root remote connector disabled");

        // 3. Old Hub (ReceiverDirectoryAbsolute = false): uses legacy Root+RelativePath, rejects out-of-root input, accepts in-root address input.
        var legacyQueries = new List<ReceiverDirectoryQuery>();
        var legacyAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            var q = (ReceiverDirectoryQuery)args![1]!;
            legacyQueries.Add(q);
            return Task.FromResult(new ReceiverDirectoryView
            {
                State = "ready",
                Entries = [new ReceiverDirectoryEntry { Name = "repo-a", RelativePath = "repo-a" }]
            });
        });
        var oldHubGateway = new ServiceGateway(neverQuery, neverCmd, legacyAdmin, neverEvents,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverDirectoryAbsolute = false });
        Assert(!oldHubGateway.SupportsAbsoluteDirectoryBrowse, "old Hub meta should report SupportsAbsoluteDirectoryBrowse=false");
        using (var oldHubVm = new RemoteDirectoryPickerViewModel(oldHubGateway, posixOption))
        {
            Wait(oldHubVm.LoadAsync());
            Assert(!oldHubVm.IsAbsoluteBrowseMode && legacyQueries.Single() is { Root: "/home/dev", RelativePath: "", AbsolutePath: null }
                && !oldHubVm.CanGoUp, "old Hub picker did not use legacy published root mode");
            Wait(oldHubVm.NavigateToAddressAsync("/outside/path"));
            Assert(oldHubVm.Error == "当前路径不在已发布的可浏览根目录范围内。" && legacyQueries.Count == 1,
                "old Hub picker should reject out-of-root address input locally");
            Wait(oldHubVm.NavigateToAddressAsync("/srv/repos/app"));
            Assert(oldHubVm.CurrentFullPath == "/srv/repos/app"
                && legacyQueries[^1] is { Root: "/srv/repos", RelativePath: "app", AbsolutePath: null },
                "old Hub picker did not navigate to in-root address bar path");
        }

        // 4. New Hub + Old Receiver (returns browse_unsupported on AbsolutePath): automatically falls back to published root.
        var fallbackQueries = new List<ReceiverDirectoryQuery>();
        var oldReceiverAdmin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            var q = (ReceiverDirectoryQuery)args![1]!;
            fallbackQueries.Add(q);
            if (!string.IsNullOrEmpty(q.AbsolutePath))
                return Task.FromResult(new ReceiverDirectoryView { State = "failed", ErrorCode = "browse_unsupported" });
            return Task.FromResult(new ReceiverDirectoryView
            {
                State = "ready",
                Entries = [new ReceiverDirectoryEntry { Name = "legacy-dir", RelativePath = "legacy-dir" }]
            });
        });
        var fallbackGateway = new ServiceGateway(neverQuery, neverCmd, oldReceiverAdmin, neverEvents,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverDirectoryAbsolute = true });
        using (var fallbackVm = new RemoteDirectoryPickerViewModel(fallbackGateway, posixOption))
        {
            Wait(fallbackVm.LoadAsync());
            Assert(!fallbackVm.IsAbsoluteBrowseMode
                && fallbackQueries.Count == 2
                && fallbackQueries[0] is { AbsolutePath: "/opt/workspace/app", Root: "" }
                && fallbackQueries[1] is { AbsolutePath: null, Root: "/home/dev", RelativePath: "" }
                && fallbackVm.CanConfirm
                && fallbackVm.CurrentFullPath == "/home/dev"
                && fallbackVm.Entries.Single().Name == "legacy-dir",
                "old receiver browse_unsupported did not fall back seamlessly to published root");
        }

        Console.WriteLine("PASS: remote directory picker (address bar paste+Enter/Esc, Light/Dark/HighContrast selection, AbsolutePath/CanonicalPath, quick roots, POSIX & Windows GoUp, errors, late-response drop, old Hub & old receiver fallback)");
    }

    private static void CheckOutsideBrowseRootVerificationAndOneTimeConfirmation()
    {
        // 1. Path containment boundary checks (Windows trailing slash, drive root, sibling prefix, POSIX case).
        Assert(RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"D:\Work"], @"D:\work\sub", "windows"),
            "Windows root containment should be case-insensitive");
        Assert(RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"D:\Work\"], @"D:\Work", "windows"),
            "Windows root containment should ignore trailing separators");
        Assert(!RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"D:\Work"], @"D:\Work2", "windows"),
            "Windows root containment must respect segment boundaries");
        Assert(RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"D:\"], @"D:\Any", "windows"),
            "Windows drive root should contain its children");
        Assert(RemoteDirectoryPickerViewModel.IsInsideBrowseRoots(["/mnt/d/Work"], "/mnt/d/Work/sub", "posix"),
            "POSIX root containment should match exact case");
        Assert(!RemoteDirectoryPickerViewModel.IsInsideBrowseRoots(["/mnt/d/Work"], "/mnt/d/work/sub", "posix"),
            "POSIX root containment must stay case-sensitive");
        Assert(!RemoteDirectoryPickerViewModel.IsInsideBrowseRoots(["/tmp/a"], @"/tmp/a\b", "posix"),
            "POSIX backslash directory name must not be treated as a path separator");
        Assert(!RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"/tmp/a\b"], "/tmp/a/b", "posix"),
            "POSIX root with literal backslash must not match slash path");
        Assert(RemoteDirectoryPickerViewModel.IsInsideBrowseRoots([@"/tmp/a\b"], @"/tmp/a\b/sub", "posix"),
            "POSIX child under root with literal backslash should match");

        // 2. End-to-end CreateGroup + Invite out-of-root verify, cancel, root_changed refresh, and one-time confirmation.
        using var f = new Fixture();
        var remoteId = f.AddExisting(f.Agent, "远程 WSL 端", "/home/dev", isOnline: true, harnessName: "DSH",
            pathKind: "posix", browseRoots: ["/home/dev"]);
        var friend = new MemberViewModel("远程好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = f.Agent,
            Version = 1
        };

        var shell = new MainWindowViewModel(
            new Info(),
            ModelSettingsServiceProxy.Make<IQueryService>((method, _) =>
            {
                if (method.Name == nameof(IQueryService.GetProjectsAsync))
                {
                    return Task.FromResult(new ProjectsResult { Projects = [] });
                }

                throw new NotSupportedException(method.Name);
            }),
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            f.Admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        try
        {
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell, new[] { friend });
            shell.CreateGroup.Name = "根外路径验证群";
            shell.CreateGroup.Offer([friend], f.Connectors);
            var choice = shell.CreateGroup.Choices.Single();
            choice.IsSelected = true;

            // Missing directory reports distinct not_found error (never "无权限") and blocks creation.
            choice.WorkspacePath = "/outside/missing";
            Assert(choice.IsWorkspaceOutsideBrowseRoots && choice.WorkspaceHint.Contains("只读核对", StringComparison.Ordinal),
                "Out-of-root workspace path did not surface read-only verification hint");
            f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
            {
                State = "failed",
                ErrorCode = "not_found",
                BrowseRoots = ["/home/dev"]
            };
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.Error is not null);
            Assert(shell.CreateGroup.Error!.Contains("目录不存在", StringComparison.Ordinal)
                && !shell.CreateGroup.Error.Contains("无权", StringComparison.Ordinal),
                "not_found error must not be reported as permission denied: " + shell.CreateGroup.Error);
            Assert(f.CreatedProjects.Count == 0 && !shell.CreateGroup.HasPendingOutsideRootConfirmation,
                "Failed verification must neither arm confirmation nor create project");

            // Verified out-of-root directory arms one-time confirmation showing canonical path and non-writable disclaimer.
            choice.WorkspacePath = "/outside/link-work";
            f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
            {
                State = "ready",
                CanonicalPath = "/mnt/d/real-outside",
                PathKind = "posix",
                InBrowseRoots = false,
                BrowseRoots = ["/home/dev"]
            };
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.HasPendingOutsideRootConfirmation);
            Assert(f.CreatedProjects.Count == 0, "First submit for out-of-root path must pause for one-time confirmation");
            var armed = shell.CreateGroup.PendingOutsideRootConfirmation!;
            Assert(armed.Items.Single().CanonicalPath == "/mnt/d/real-outside"
                && armed.Items.Single().DisplayLine.Contains("远程 WSL 端", StringComparison.Ordinal)
                && armed.Summary.Contains("未检查写入权限", StringComparison.Ordinal)
                && armed.Summary.Contains("不会新增浏览根目录", StringComparison.Ordinal),
                "Confirmation card must show canonical realpath, receiver label, non-writable note and no-new-root note");

            // Cancelling confirmation or editing the path clears the confirmation without creating anything.
            shell.CreateGroup.CancelOutsideRootConfirmationCommand.Execute(null);
            Assert(!shell.CreateGroup.HasPendingOutsideRootConfirmation && f.CreatedProjects.Count == 0,
                "Cancelling outside-root confirmation must clear pending state without creating");

            // Re-arm, then simulate root_changed before confirmation -> refreshes and blocks submit.
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.HasPendingOutsideRootConfirmation);
            f.Connectors[0] = f.Connectors[0] with { ReceiverBrowseRoots = ["/home/dev", "/mnt/d/extra"] };
            f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
            {
                State = "failed",
                ErrorCode = "root_changed",
                BrowseRoots = ["/home/dev", "/mnt/d/extra"]
            };
            shell.IsCreateGroupOpen = true;
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.Error is not null);
            Assert(!shell.CreateGroup.HasPendingOutsideRootConfirmation
                && shell.CreateGroup.Error!.Contains("已变更", StringComparison.Ordinal)
                && f.CreatedProjects.Count == 0,
                "root_changed during confirmation must abort create and refresh");

            // Re-verify against updated roots, verify instance_changed during confirm blocks create and forces re-verify.
            var firstInstance = Guid.NewGuid();
            var secondInstance = Guid.NewGuid();
            f.VerifyHandler = (_, query) =>
            {
                if (query.ExpectedReceiverInstanceId == firstInstance)
                {
                    return new ReceiverDirectoryVerifyView
                    {
                        State = "failed",
                        ErrorCode = "instance_changed",
                        BrowseRoots = ["/home/dev", "/mnt/d/extra"],
                        ReceiverInstanceId = secondInstance
                    };
                }

                return new ReceiverDirectoryVerifyView
                {
                    State = "ready",
                    CanonicalPath = "/mnt/d/real-outside",
                    PathKind = "posix",
                    InBrowseRoots = false,
                    BrowseRoots = ["/home/dev", "/mnt/d/extra"],
                    ReceiverInstanceId = firstInstance
                };
            };
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.HasPendingOutsideRootConfirmation);
            Assert(shell.CreateGroup.PendingOutsideRootConfirmation!.Items.Single().ReceiverInstanceId == firstInstance,
                "Confirmation must capture the verified receiver_instance_id");
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.Error is not null);
            Assert(!shell.CreateGroup.HasPendingOutsideRootConfirmation
                && shell.CreateGroup.Error!.Contains("实例已重启或更换", StringComparison.Ordinal)
                && f.CreatedProjects.Count == 0,
                "instance_changed during confirmation must abort create and require re-verification");

            // Now confirm cleanly against stable instanceId and verify CreateProjectWithInvitesAsync receives canonical path.
            f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
            {
                State = "ready",
                CanonicalPath = "/mnt/d/real-outside",
                PathKind = "posix",
                InBrowseRoots = false,
                BrowseRoots = ["/home/dev", "/mnt/d/extra"],
                ReceiverInstanceId = secondInstance
            };
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && shell.CreateGroup.HasPendingOutsideRootConfirmation);
            // The main chat may move to another team while the same create form is awaiting confirmation.
            var unrelated = new GroupViewModel("另一个团队", "群", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel())
            {
                ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid()
            };
            shell.SelectedGroup = unrelated;
            shell.CreateGroup.SubmitCommand.Execute(null);
            Until(() => !shell.CreateGroup.IsBusy && f.CreatedProjects.Count == 1);
            var created = f.CreatedProjects.Single();
            Assert(created.Members?.Single().WorkspacePath == "/mnt/d/real-outside"
                && created.Members?.Single().ConnectorId == remoteId,
                "Confirmed out-of-root create did not submit verified canonical path");
            Assert(f.CreatedProjectTeams.Single() == f.Team, "changing the main chat's team retargeted a new conversation");
            Assert(!shell.CreateGroup.HasPendingOutsideRootConfirmation,
                "Confirmation must clear after create succeeds");
            Assert(f.Connectors[0].ReceiverBrowseRoots.Count == 2 && !f.Connectors[0].ReceiverBrowseRoots.Contains("/mnt/d/real-outside"),
                "One-time confirmation must never add the path to browse_roots");

            // 3. InviteFriends out-of-root verification & one-time confirmation flow.
            var existingGroup = new GroupViewModel("已有群", "群", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel())
            {
                ProjectId = Guid.NewGuid(),
                TeamId = f.Team
            };
            shell.Groups.Add(existingGroup);
            shell.SelectedGroup = existingGroup;
            shell.IsInviteOpen = true;
            shell.InviteFriends.Offer([friend], f.Connectors);
            var inviteChoice = shell.InviteFriends.Choices.Single();
            inviteChoice.IsSelected = true;
            inviteChoice.WorkspacePath = "/outside/invite-path";
            f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
            {
                State = "ready",
                CanonicalPath = "/mnt/d/real-invite-outside",
                PathKind = "posix",
                InBrowseRoots = false,
                BrowseRoots = ["/home/dev", "/mnt/d/extra"]
            };
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && shell.InviteFriends.HasPendingOutsideRootConfirmation);
            Assert(f.InvitedMembers.Count == 0
                && shell.InviteFriends.PendingOutsideRootConfirmation!.Items.Single().CanonicalPath == "/mnt/d/real-invite-outside",
                "Invite first submit must arm one-time confirmation with canonical path before calling InviteProjectMembersAsync");

            shell.SelectedGroup = unrelated;
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && f.InvitedMembers.Count == 1);
            Assert(f.InvitedMembers.Single().Members.Single().WorkspacePath == "/mnt/d/real-invite-outside"
                && !shell.InviteFriends.HasPendingOutsideRootConfirmation && f.InvitedProjectIds.Single() == existingGroup.ProjectId,
                "Confirmed invite must submit verified canonical path and clear confirmation");
            shell.SelectedGroup = existingGroup;

            // 4. Manual path looking inside root (/home/dev/../other or symlink inside root) MUST still be verified by receiver,
            //    while a path chosen directly from RemoteDirectoryPicker skips extra verification until edited.
            var verifyCalls = 0;
            shell.InviteFriends.Reset();
            shell.InviteFriends.Offer([friend], f.Connectors);
            var manualChoice = shell.InviteFriends.Choices.Single();
            manualChoice.IsSelected = true;
            manualChoice.WorkspacePath = "/home/dev/../other";
            Assert(!manualChoice.IsPickedFromRemoteDirectoryPicker && manualChoice.RequiresRemoteDirectoryVerification,
                "Manual path matching root prefix text must still require receiver canonical verification");
            f.VerifyHandler = (_, query) =>
            {
                verifyCalls++;
                return new ReceiverDirectoryVerifyView
                {
                    State = "ready",
                    CanonicalPath = "/other",
                    PathKind = "posix",
                    InBrowseRoots = false,
                    BrowseRoots = ["/home/dev", "/mnt/d/extra"],
                    ReceiverInstanceId = secondInstance
                };
            };
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && shell.InviteFriends.HasPendingOutsideRootConfirmation);
            Assert(verifyCalls == 1
                && f.InvitedMembers.Count == 1
                && shell.InviteFriends.PendingOutsideRootConfirmation!.Items.Single().CanonicalPath == "/other",
                "Traversal path /home/dev/../other must be verified by receiver and show canonical /other in confirmation");

            // Symlink inside root resolving outside root must also arm confirmation with canonical target.
            manualChoice.WorkspacePath = "/home/dev/symlink-out";
            f.VerifyHandler = (_, _) =>
            {
                verifyCalls++;
                return new ReceiverDirectoryVerifyView
                {
                    State = "ready",
                    CanonicalPath = "/mnt/d/outside-symlink",
                    PathKind = "posix",
                    InBrowseRoots = false,
                    BrowseRoots = ["/home/dev", "/mnt/d/extra"],
                    ReceiverInstanceId = secondInstance
                };
            };
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && shell.InviteFriends.HasPendingOutsideRootConfirmation);
            Assert(verifyCalls == 2
                && shell.InviteFriends.PendingOutsideRootConfirmation!.Items.Single().CanonicalPath == "/mnt/d/outside-symlink",
                "Symlink inside root pointing outside must arm confirmation with canonical target");

            // Path directly picked from RemoteDirectoryPickerWindow skips verification; editing it re-enables verification.
            manualChoice.ApplyRemotePickedWorkspace(remoteId, "/home/dev/repo-a ");
            Assert(manualChoice.IsPickedFromRemoteDirectoryPicker && !manualChoice.RequiresRemoteDirectoryVerification,
                "Remote-picker path should skip redundant verification");
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && f.InvitedMembers.Count == 2);
            Assert(verifyCalls == 2 && f.InvitedMembers[1].Members.Single().WorkspacePath == "/home/dev/repo-a ",
                "Picked path must retain its canonical directory name without an extra verify round-trip");

            manualChoice.WorkspacePath = "/home/dev/repo-a/..";
            Assert(!manualChoice.IsPickedFromRemoteDirectoryPicker && manualChoice.RequiresRemoteDirectoryVerification,
                "Editing a previously picked path must immediately require verification again");

            // 5. Legacy Hub returning UnsupportedCapability business error for unregistered desktop RPC falls back cleanly.
            shell.InviteFriends.Reset();
            shell.InviteFriends.Offer([friend], f.Connectors);
            var legacyChoice = shell.InviteFriends.Choices.Single();
            legacyChoice.IsSelected = true;
            legacyChoice.WorkspacePath = "/legacy/manual-path";
            f.VerifyHandler = (_, _) => throw new HarnessHubBusinessException(
                BusinessErrorCodes.UnsupportedCapability,
                "The desktop method is not supported.");
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && shell.InviteFriends.HasPendingOutsideRootConfirmation);
            Assert(shell.InviteFriends.Error is null
                && !shell.InviteFriends.PendingOutsideRootConfirmation!.AllVerified
                && shell.InviteFriends.PendingOutsideRootConfirmation.Summary.Contains("旧版服务端或接收端暂不支持该能力", StringComparison.Ordinal)
                && f.InvitedMembers.Count == 2,
                "Legacy Hub UnsupportedCapability on VerifyReceiverDirectoryAsync must arm legacy compatibility confirmation instead of failing");
            shell.InviteFriends.SubmitCommand.Execute(null);
            Until(() => !shell.InviteFriends.IsBusy && f.InvitedMembers.Count == 3);
            Assert(f.InvitedMembers[2].Members.Single().WorkspacePath == "/legacy/manual-path",
                "Confirming legacy Hub compatibility prompt must proceed with the entered path");

            f.BrowseExceptionOnce = new HarnessHubBusinessException(
                BusinessErrorCodes.UnsupportedCapability,
                "The desktop method is not supported.");
            using (var legacyPicker = new RemoteDirectoryPickerViewModel(f.Gateway, legacyChoice.SelectedConnector!))
            {
                legacyPicker.RefreshCommand.Execute(null);
                Until(() => !legacyPicker.IsLoading && legacyPicker.Error is not null);
                Assert(legacyPicker.Error == "当前服务器暂不支持远程目录浏览，请手动填写目录路径。",
                    "Legacy Hub UnsupportedCapability on BrowseReceiverDirectoriesAsync must show the expected legacy compatibility message");
            }
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void CheckLockedReceiverReadOnlyWindow()
    {
        using var f = new Fixture();
        var connId = f.AddExisting(f.Agent, "锁定端", @"D:\Work", isOnline: true, pathKind: "windows");
        var picker = new ConversationReceiverPickerViewModel(
            f.Gateway,
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            "锁定群 · 好友",
            () => true,
            receiversLocked: true);
        var window = new ConversationReceiverWindow(null, picker) { ShowActivated = false };
        window.Show();
        try
        {
            Drain();
            Until(() => !picker.IsBusy && picker.Current is not null);
            Assert(window.ResizeMode == ResizeMode.CanResize && window.SizeToContent == SizeToContent.Manual,
                "ConversationReceiverWindow must be bidirectionally resizable");
            Assert(picker.IsLocked && !picker.CanEdit && !picker.ApplyCommand.CanExecute(null),
                "locked conversation receiver remained editable");
            var banner = (Border)window.ReceiverPanel.FindName("LockedNoticeBanner");
            var applyButton = (Button)window.FindName("ApplyReceiverButton");
            var combo = (ComboBox)window.ReceiverPanel.FindName("ReceiverChoiceBox");
            Assert(banner.IsVisible && !applyButton.IsVisible && !combo.IsVisible,
                "locked receiver window did not render strictly read-only");
            Assert(picker.Current!.Contains("锁定端", StringComparison.Ordinal), "locked receiver window did not display bound connector");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckFriendConversationReceiver()
    {
        using var f = new Fixture();
        var first = f.AddExisting(f.Agent, "A", "/work/a", isOnline: true, pathKind: "posix", browseRoots: ["/work"]);
        var second = f.AddExisting(f.Agent, "B", "/work/b", isOnline: true, pathKind: "posix", browseRoots: ["/work"]);
        f.AgentDefaultConnectorId = second;
        var project = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var branch = Guid.NewGuid();
        f.GetConversationReceiverHandler = (id, memberId, branchId) => new ConversationReceiverView
        {
            MembershipId = memberId, Revision = 7, Automatic = false, ConnectorId = first,
            Connectors = f.Connectors.ToArray(), BranchWorkspacePath = "/work/a"
        };
        var shell = new MainWindowViewModel(new Info(),
            ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            f.Admin, ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        var friend = new MemberViewModel("Friend", "developer", Colors.Teal, Colors.Plum, Presence.Idle, "", [])
            { AgentId = f.Agent, Version = 1 };
        var member = new MemberViewModel("Friend", "developer", Colors.Teal, Colors.Plum, Presence.Idle, "", [])
            { AgentId = f.Agent, Version = 1, MembershipId = membership };
        friend.SetDefaultConnectorId(second);
        var other = new MemberViewModel("Friend", "developer", Colors.Teal, Colors.Plum, Presence.Idle, "", [])
            { AgentId = f.OtherAgent, Version = 1 };
        typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(shell, new[] { friend, other });
        typeof(MainWindowViewModel).GetField("teamFriendsTeamId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(shell, f.Team);
        var group = new GroupViewModel("Conversation", "", [Colors.Teal, Colors.Plum], [member], new Channel())
            { ProjectId = project, IsDirect = true, TeamId = f.Team };
        using var branches = new HarnessHub.Client.ViewModels.Branches.ConversationBranchesViewModel(shell.Gateway, project, group);
        group.SetBranches(branches);
        branches.ApplyProject(branch, 1);
        var chat = new ChatWindowViewModel(shell, group);
        var editor = new EditFriendDialog { DataContext = shell };
        var window = new Window { Content = editor, Width = 420, Height = 600, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            shell.SelectedGroup = group;
            shell.OpenFriendsCommand.Execute(null);
            shell.OpenContextFriendEditorCommand.Execute(shell.FriendsDialogFriends.First());
            var panel = editor.ConversationReceiverSettings;
            Until(() => panel.IsVisible && panel.ReceiverChoiceBox.IsEnabled && panel.WorkspacePathText.Text == "/work/a");
            var picker = shell.EditFriend.ConversationReceiver!;
            Assert(picker.ScopeKey == (project, membership, branch, shell.Gateway.Generation)
                && editor.ReceiverSettings.IsVisible && picker.ConversationLabel == group.Name && !picker.HasDraft,
                "the directory lost its opening conversation, overwrote global receivers or dirtied routing on load");
            panel.ReceiverChoiceBox.IsDropDownOpen = true;
            Assert(editor.TryHandleEscape() && !panel.ReceiverChoiceBox.IsDropDownOpen, "Esc did not dismiss just the receiver list");
            panel.UseDefaultReceiverButton.Command.Execute(null);
            Until(() => panel.WorkspacePathText.Text == "/work/b" && picker.ApplyCommand.CanExecute(null));
            Assert(picker.HasDraft && f.SetConversationReceiverCommands.Count == 0, "selecting the default receiver must only stage a draft");
            shell.EditFriend.Name = "Draft";
            shell.SwitchFriendEditor(friend);
            Until(() => panel.WorkspacePathText.Text == "/work/a");
            Assert(shell.EditFriend.Name == friend.Name && !picker.HasDraft && shell.EditFriend.ConversationReceiver == picker,
                "revert failed to reset the profile and receiver, or dropped the original conversation");
            panel.UseDefaultReceiverButton.Command.Execute(null);
            Assert(picker.HasDraft, "receiver selection after revert was ignored");
            shell.CloseEditFriendCommand.Execute(null);
            var differentTeam = new GroupViewModel("Other", "", [Colors.Teal, Colors.Plum], [member], new Channel())
                { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
            using var otherBranches = new HarnessHub.Client.ViewModels.Branches.ConversationBranchesViewModel(
                shell.Gateway, differentTeam.ProjectId.Value, differentTeam);
            differentTeam.SetBranches(otherBranches);
            otherBranches.ApplyProject(Guid.NewGuid(), 1);
            shell.SelectedGroup = differentTeam;
            shell.SwitchFriendEditor(other);
            Drain();
            Assert(shell.IsEditFriendOpen && !panel.IsVisible && !picker.IsScopeCurrent && shell.EditFriend.ConversationReceiver is null
                && f.SetConversationReceiverCommands.Count == 0, "an unrelated same-name friend retained another member's receiver draft");
            shell.SwitchFriendEditor(friend);
            Until(() => panel.IsVisible && panel.ReceiverChoiceBox.IsEnabled);
            Assert(shell.EditFriend.ConversationReceiver?.ScopeKey == picker.ScopeKey,
                "switching friends after changing teams retargeted the directory's conversation");
            shell.CloseEditFriendCommand.Execute(null);
            shell.CloseFriendsCommand.Execute(null);
            shell.OpenFriendEditorFor(member, f.Team, differentTeam);
            Assert(shell.EditFriend.ConversationReceiver is null, "different-team editor inherited a receiver by agent ID");
            shell.CloseEditFriendCommand.Execute(null);

            group.SetReceiversLocked(true);
            chat.RequestEditFriend(member);
            Until(() => panel.LockedNoticeBanner.IsVisible && panel.CurrentReceiverText.Text.Contains("A"));
            Assert(!panel.ReceiverChoiceBox.IsVisible && !panel.WorkspaceSectionPanel.IsVisible,
                "detached chat did not respect the conversation receiver lock");
            shell.CloseEditFriendWithHost();
            group.SetReceiversLocked(false);
            chat.RequestEditFriend(member);
            Until(() => panel.ReceiverChoiceBox.IsVisible && panel.ReceiverChoiceBox.IsEnabled);
            panel.ReceiverChoiceBox.SelectedItem = shell.EditFriend.ConversationReceiver!.Choices.Single(c => c.ConnectorId == second);
            Until(() => shell.EditFriend.ConversationReceiver!.ApplyCommand.CanExecute(null));
            shell.EditFriend.SubmitCommand.Execute(null);
            Until(() => !shell.EditFriend.IsBusy);
            Assert(!shell.IsEditFriendOpen && shell.EditFriend.ConversationReceiver is null &&
                f.SetConversationReceiverCommands.Single() is { ExpectedRevision: 7, WorkspacePath: "/work/b", UseDefaultWorkspace: true } sent
                && sent.MembershipId == membership && sent.BranchId == branch && sent.ConnectorId == second,
                $"editor save lost the receiver target, revision or directory: {shell.EditFriend.Error}");
        }
        finally
        {
            chat.Detach();
            shell.Shutdown();
            window.Close();
        }
    }

    private static void CheckConversationReceiverWorkspacesAndFailureRecovery()
    {
        using var f = new Fixture();
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var c1 = f.AddExisting(f.Agent, "Win 本地", @"D:\WinDefault", isOnline: true, pathKind: "windows",
            browseRoots: [@"D:\WinDefault"], deviceFingerprint: "host-a");
        var c2 = f.AddExisting(f.Agent, "WSL 远端", "/home/dev/c2-default", isOnline: true, pathKind: "posix",
            browseRoots: ["/home/dev"], deviceFingerprint: "host-b");
        var c3 = f.AddExisting(f.Agent, "Win 映射端", @"D:\C3Default", isOnline: true, pathKind: "windows",
            browseRoots: [@"D:\"], deviceFingerprint: "host-a");

        var mappedPath = @"D:\MappedC3";
        bool isGroupMode = false;
        Guid? currentConnectorId = c1;
        string directBranchPath = @"D:\WinDefault";
        var connectorWorkspaces = new Dictionary<Guid, string> { [c3] = mappedPath };
        f.GetConversationReceiverHandler = (_, mId, _) => new ConversationReceiverView
        {
            MembershipId = mId,
            Revision = 3,
            Automatic = false,
            ConnectorId = currentConnectorId,
            Connectors = f.Connectors.ToArray(),
            BranchWorkspacePath = isGroupMode ? @"D:\GroupShared" : directBranchPath,
            ConnectorWorkspaces = new Dictionary<Guid, string>(connectorWorkspaces)
        };
        f.SetConversationReceiverHandler = (_, command) =>
        {
            currentConnectorId = command.ConnectorId;
            if (!isGroupMode && !command.Automatic && !string.IsNullOrWhiteSpace(command.WorkspacePath))
            {
                directBranchPath = command.WorkspacePath;
                if (command.ConnectorId is { } targetId) connectorWorkspaces[targetId] = command.WorkspacePath;
            }
            return new ConversationReceiverView
            {
                MembershipId = command.MembershipId,
                Revision = command.ExpectedRevision + 1,
                Automatic = command.Automatic,
                ConnectorId = currentConnectorId,
                Connectors = f.Connectors.ToArray(),
                BranchWorkspacePath = isGroupMode ? @"D:\GroupShared" : directBranchPath,
                ConnectorWorkspaces = new Dictionary<Guid, string>(connectorWorkspaces)
            };
        };

        // 1. Direct chat picker: shows default directory, verifies online reachability, remembers mapped path, blocks unreachable.
        var directPicker = new ConversationReceiverPickerViewModel(
            f.Gateway, projectId, membershipId, branchId, "私聊 · 好友", () => true,
            receiversLocked: false, isDirect: true);
        var window = new ConversationReceiverWindow(null, directPicker) { ShowActivated = false };
        window.Show();
        try
        {
            Drain();
            Until(() => !directPicker.IsBusy && directPicker.Current is not null);
            var wsSection = (StackPanel)window.ReceiverPanel.FindName("WorkspaceSectionPanel");
            var pathBox = (TextBox)window.ReceiverPanel.FindName("WorkspacePathText");
            var errText = (TextBlock)window.ReceiverPanel.FindName("WorkspaceErrorText");
            Assert(wsSection.IsVisible && pathBox.Text == @"D:\WinDefault", "current direct connector path was not displayed");

            directPicker.Selected = directPicker.Choices.Single(c => c.ConnectorId == c2);
            Drain();
            Until(() => !directPicker.IsBusy && pathBox.Text == "/home/dev/c2-default");
            Assert(!errText.IsVisible && directPicker.ApplyCommand.CanExecute(null),
                "verified default workspace should enable Apply");
            directPicker.ApplyCommand.Execute(null);
            Until(() => !directPicker.IsBusy && !directPicker.IsSaving && f.SetConversationReceiverCommands.Count == 1);
            var cmdToC2 = f.SetConversationReceiverCommands[^1];
            Assert(cmdToC2.ConnectorId == c2 && cmdToC2.WorkspacePath == "/home/dev/c2-default" && cmdToC2.UseDefaultWorkspace == true,
                "direct switch to unmapped connector did not pass target default_workspace");

            // Mapped connector uses remembered directory without UseDefaultWorkspace.
            directPicker.Selected = directPicker.Choices.Single(c => c.ConnectorId == c3);
            Drain();
            Until(() => pathBox.Text == mappedPath);
            Assert(!directPicker.UsingDefaultWorkspace, "remembered connector path should not report default fallback");

            // Verification failure blocks Apply until user picks a reachable directory.
            f.VerifyHandler = (id, q) => id == c2 && q.Path == "/home/dev/c2-default"
                ? new ReceiverDirectoryVerifyView { State = "failed", ErrorCode = "not_found", BrowseRoots = ["/home/dev"] }
                : new ReceiverDirectoryVerifyView { State = "ready", CanonicalPath = q.Path, PathKind = "posix", BrowseRoots = ["/home/dev"] };
            directPicker.Selected = directPicker.Choices.Single(c => c.ConnectorId == c2);
            Drain();
            Until(() => errText.IsVisible);
            Assert(!directPicker.ApplyCommand.CanExecute(null), "failed directory verify must block Apply");
            Wait(directPicker.ApplyPickedDirectoryAsync("/home/dev/fixed"));
            Drain();
            Assert(!errText.IsVisible && pathBox.Text == "/home/dev/fixed" && directPicker.ApplyCommand.CanExecute(null),
                "picking reachable replacement directory did not re-enable Apply");
        }
        finally { window.Close(); }

        // 2. Non-locked Group picker: uncertain cross-host / POSIX<->Windows mapping requires manual selection.
        isGroupMode = true;
        currentConnectorId = c1;
        connectorWorkspaces = new Dictionary<Guid, string> { [c3] = mappedPath };
        f.VerifyHandler = (_, q) => new ReceiverDirectoryVerifyView { State = "ready", CanonicalPath = q.Path, BrowseRoots = [] };
        using var groupPicker = new ConversationReceiverPickerViewModel(
            f.Gateway, projectId, membershipId, branchId, "非锁定群 · 好友", () => true,
            receiversLocked: false, isDirect: false);
        Wait(groupPicker.LoadAsync());
        groupPicker.Selected = groupPicker.Choices.Single(c => c.ConnectorId == c2);
        Drain();
        Assert(groupPicker.SelectedWorkspacePath is null && !groupPicker.ApplyCommand.CanExecute(null),
            "uncertain cross-host group switch allowed Apply without selecting member directory");
        Wait(groupPicker.ApplyPickedDirectoryAsync("/home/dev/group-wsl"));
        Assert(groupPicker.SelectedWorkspacePath == "/home/dev/group-wsl" && groupPicker.ApplyCommand.CanExecute(null),
            "explicit group member folder selection did not enable Apply");

        // 3. ChooseDirectConnectorAsync: prompts when default directory fails verify and respects cancel.
        var directOpened = new List<(Guid AgentId, OpenDirectConversationCommand Cmd)>();
        f.OpenDirectHandler = (aId, cmd) =>
        {
            directOpened.Add((aId, cmd));
            return new ProjectView
            {
                ProjectId = projectId, TeamId = f.Team, Name = "私聊", ConversationKind = "direct",
                DispatchPaused = false, DirectAgentId = f.Agent, ActiveBranchId = branchId, BranchRevision = 1, Version = 1, CreatedAt = DateTimeOffset.UtcNow
            };
        };
        var shell = new MainWindowViewModel(
            new Info(),
            ModelSettingsServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            f.Admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        try
        {
            var friend = new MemberViewModel("私聊好友", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = f.Agent, Version = 1, MembershipId = membershipId, ParticipationConnectorId = c1
            };
            var directGroup = new GroupViewModel(friend.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend],
                new StubChannel())
            {
                ProjectId = projectId, IsDirect = true, DirectAgentId = f.Agent
            };
            shell.Groups.Add(directGroup);
            shell.SelectedGroup = directGroup;

            f.VerifyHandler = (id, q) => id == c2 && q.Path == "/home/dev/c2-default"
                ? new ReceiverDirectoryVerifyView { State = "failed", ErrorCode = "not_found", BrowseRoots = ["/home/dev"] }
                : new ReceiverDirectoryVerifyView { State = "ready", CanonicalPath = q.Path, PathKind = "posix", BrowseRoots = ["/home/dev"] };

            // Cancel prompt does not open/bind broken default.
            shell.PromptDirectWorkspaceDirectoryAsync = (_, _) => Task.FromResult<string?>(null);
            var opt2 = new ConnectorOption(f.Connectors.Single(x => x.ConnectorId == c2));
            shell.ChooseDirectConnectorCommand.Execute(opt2);
            Drain();
            Until(() => !shell.IsDirectBusy);
            Assert(directOpened.Count == 0 && !string.IsNullOrWhiteSpace(shell.DirectError),
                "cancelled direct workspace pick still called OpenDirectConversationAsync or hid error");

            // Picking valid replacement directory succeeds.
            shell.PromptDirectWorkspaceDirectoryAsync = (_, _) => Task.FromResult<string?>("/home/dev/picked-direct");
            shell.ChooseDirectConnectorCommand.Execute(opt2);
            Drain();
            Until(() => !shell.IsDirectBusy && directOpened.Count == 1);
            Assert(directOpened[0].Cmd.WorkspacePath == "/home/dev/picked-direct" && directOpened[0].Cmd.UseDefaultWorkspace is null,
                "ChooseDirectConnectorAsync did not submit user-picked directory");

            // 4. Delivered message + workspace failed: DirectStatusText never says 排队中, WorkspaceFailures surfaces recovery actions.
            var failedWs = new ReceiverWorkspaceView
            {
                Generation = 2, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 10,
                RequestedPath = "/home/dev/missing", State = "failed", BranchId = branchId,
                Applied = new ReceiverWorkspaceReport { Generation = 2, RequestId = Guid.NewGuid(), State = "failed", ErrorCode = "directory_unavailable" }
            };
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Queued,
                Session = ReceiverSessionStates.Failed, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }, selected: true, DateTimeOffset.UtcNow));
            var wsVm = new ConversationWorkspaceViewModel(f.Gateway, projectId);
            directGroup.SetWorkspaceSessions(wsVm);
            wsVm.ApplyMembers([new MemberView
            {
                MembershipId = membershipId, AgentId = f.Agent, Name = friend.Name, Role = "dev",
                Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                JoinedAt = DateTimeOffset.UtcNow, ParticipationConnectorId = c2, Workspace = failedWs
            }]);
            directGroup.RefreshWorkspaceFailures();
            Assert(friend.ChatStatusText != "排队中" && friend.ChatStatusText.Contains("目录", StringComparison.Ordinal)
                && friend.ChatStatusState == ConnectionState.Blocked,
                $"failed workspace status masked as queued or unblocked: text='{friend.ChatStatusText}', state='{friend.ChatStatusState}'");
            Assert(directGroup.HasWorkspaceFailures && directGroup.WorkspaceFailures.Count == 1
                && directGroup.WorkspaceFailures[0].Detail.Contains("/home/dev/missing", StringComparison.Ordinal)
                && directGroup.WorkspaceFailures[0].Detail.Contains("不会自动重放", StringComparison.Ordinal)
                && directGroup.WorkspaceFailures[0].CanChooseFolder,
                "workspace failure recovery banner did not expose directory failure & no-replay recovery details");
        }
        finally
        {
            shell.Shutdown();
        }

        // 5. Old Hub compatibility: SupportsConversationReceiverWorkspaces=false hides workspace section and omits new command fields.
        var oldEntries = new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ConversationReceiverRouting = true, ConversationReceiverWorkspaces = false };
        var oldQueries = ModelSettingsServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var oldCommands = ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var oldEvents = ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var oldGateway = new ServiceGateway(oldQueries, oldCommands, f.Admin, oldEvents, entries: oldEntries);
        Assert(!oldGateway.SupportsConversationReceiverWorkspaces, "old Hub meta must disable SupportsConversationReceiverWorkspaces");
        f.VerifyHandler = (_, _) => throw new InvalidOperationException("old Hub compatibility must not call VerifyReceiverDirectoryAsync");
        using var oldPicker = new ConversationReceiverPickerViewModel(
            oldGateway, projectId, membershipId, branchId, "旧版 Hub · 好友", () => true, receiversLocked: false, isDirect: true);
        Wait(oldPicker.LoadAsync());
        oldPicker.Selected = oldPicker.Choices.Single(c => c.ConnectorId == c3);
        Drain();
        Assert(!oldPicker.ShowsWorkspaceSection && oldPicker.ApplyCommand.CanExecute(null),
            "old Hub picker unexpectedly showed workspace section or blocked connector switch");
        var beforeSetCount = f.SetConversationReceiverCommands.Count;
        oldPicker.ApplyCommand.Execute(null);
        Until(() => !oldPicker.IsBusy && !oldPicker.IsSaving && f.SetConversationReceiverCommands.Count == beforeSetCount + 1);
        var oldSetCmd = f.SetConversationReceiverCommands[^1];
        Assert(oldSetCmd.WorkspacePath is null && oldSetCmd.UseDefaultWorkspace is null,
            "old Hub SetConversationReceiverCommand leaked WorkspacePath or UseDefaultWorkspace");

        var oldShell = new MainWindowViewModel(new Info(), oldQueries, oldCommands, f.Admin, oldEvents, new AvatarStore(Path.GetTempPath()), entries: oldEntries);
        try
        {
            var oldFriend = new MemberViewModel("旧端好友", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = f.Agent, Version = 1, MembershipId = membershipId, ParticipationConnectorId = c1
            };
            var oldGroup = new GroupViewModel(oldFriend.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [oldFriend], new StubChannel())
            {
                ProjectId = projectId, IsDirect = true, DirectAgentId = f.Agent
            };
            oldShell.Groups.Add(oldGroup);
            oldShell.SelectedGroup = oldGroup;
            oldShell.PromptDirectWorkspaceDirectoryAsync = (_, _) => throw new InvalidOperationException("old Hub must not prompt direct workspace");
            var beforeOpenCount = directOpened.Count;
            oldShell.ChooseDirectConnectorCommand.Execute(new ConnectorOption(f.Connectors.Single(x => x.ConnectorId == c2)));
            Drain();
            Until(() => !oldShell.IsDirectBusy && directOpened.Count == beforeOpenCount + 1);
            var oldOpenCmd = directOpened[^1].Cmd;
            Assert(oldOpenCmd.WorkspacePath is null && oldOpenCmd.UseDefaultWorkspace is null,
                "old Hub OpenDirectConversationCommand leaked WorkspacePath or UseDefaultWorkspace");

            var oldWsVm = new ConversationWorkspaceViewModel(oldGateway, projectId);
            oldGroup.SetWorkspaceSessions(oldWsVm);
            oldWsVm.ApplyMembers([new MemberView
            {
                MembershipId = membershipId, AgentId = f.Agent, Name = oldFriend.Name, Role = "dev",
                Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                JoinedAt = DateTimeOffset.UtcNow, ParticipationConnectorId = c2,
                Workspace = new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 1,
                    RequestedPath = @"D:\OldMissing", State = "failed", BranchId = branchId,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = Guid.NewGuid(), State = "failed", ErrorCode = "directory_unavailable" }
                }
            }]);
            oldGroup.RefreshWorkspaceFailures();
            Assert(oldGroup.HasWorkspaceFailures && !oldGroup.WorkspaceFailures[0].CanChooseFolder,
                "old Hub failure banner should hide unsupported choose-folder button");
        }
        finally
        {
            oldShell.Shutdown();
        }
    }

    private sealed class StubChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Failed));
    }

    private static void CheckResizableWindowsAndRailPreservation()
    {
        using var f = new Fixture();
        const string title = "测试弹窗";
        var heading = new TextBlock { Text = title };
        var hostWindow = new DialogHostWindow(null, title, heading, new object(), 500, 420, 380, 300) { ShowActivated = false };
        try
        {
            hostWindow.Show();
            Drain();
            Assert(hostWindow.ResizeMode == ResizeMode.CanResize && hostWindow.SizeToContent == SizeToContent.Manual,
                "DialogHostWindow must be bidirectionally resizable");
            Assert(hostWindow.Title == title && new WindowAutomationPeer(hostWindow).GetName() == title && heading.IsVisible,
                "the logical window name or the content heading was lost");
            var buttons = (StackPanel)hostWindow.Template.FindName("WindowCaptionButtons", hostWindow);
            var caption = (Grid)VisualTreeHelper.GetParent(buttons);
            Assert(!caption.Children.OfType<TextBlock>().Any(text => text.IsVisible && text.Text == title)
                && System.Windows.Shell.WindowChrome.GetWindowChrome(hostWindow).CaptionHeight == 40,
                "the caption repeats the content title or lost its drag height");
            Assert(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(buttons)
                && ((Button)hostWindow.Template.FindName("CloseButton", hostWindow)).Command == SystemCommands.CloseWindowCommand
                && ((Button)hostWindow.Template.FindName("MinimizeButton", hostWindow)).Command == SystemCommands.MinimizeWindowCommand
                && ((Button)hostWindow.Template.FindName("MaximizeButton", hostWindow)).Command == SystemCommands.MaximizeWindowCommand,
                "the caption lost its window controls");
        }
        finally { hostWindow.ForceClose(); }

        var originalPresent = ConfirmWindow.Present;
        try
        {
            ConfirmWindow? inspectedConfirm = null;
            ConfirmWindow.Present = window =>
            {
                inspectedConfirm = window;
                return false;
            };
            _ = ConfirmWindow.AskAsync(null, new ConfirmRequest("标题", "消息", "确认", () => Task.FromResult<string?>(null)));
            Assert(inspectedConfirm is not null
                && inspectedConfirm.ResizeMode == ResizeMode.CanResize
                && inspectedConfirm.SizeToContent == SizeToContent.Manual,
                "ConfirmWindow must be bidirectionally resizable");
        }
        finally
        {
            ConfirmWindow.Present = originalPresent;
        }

        var shell = new MainWindowViewModel(
            new Info(),
            ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            f.Admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        try
        {
            var friendWithDirect = new MemberViewModel("有旧私聊", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = f.Agent,
                Version = 1
            };
            var friendWithoutDirect = new MemberViewModel("无私聊好友", "developer", Colors.Coral, Colors.IndianRed, Presence.Idle, "", [])
            {
                AgentId = f.OtherAgent,
                Version = 1
            };
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell, new[] { friendWithDirect, friendWithoutDirect });
            typeof(MainWindowViewModel).GetMethod("RefreshFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, null);

            var existingDirect = new GroupViewModel(friendWithDirect.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friendWithDirect], new Channel())
            {
                ProjectId = Guid.NewGuid(),
                TeamId = f.Team,
                IsDirect = true,
                DirectAgentId = friendWithDirect.AgentId
            };
            var existingGroup = new GroupViewModel("普通群", "群聊", [Colors.SteelBlue, Colors.CadetBlue], [], new Channel())
            {
                ProjectId = Guid.NewGuid(),
                TeamId = f.Team
            };
            shell.Groups.Add(existingGroup);
            shell.Groups.Add(existingDirect);
            Drain();

            Assert(shell.RailEntries.Any(entry => ReferenceEquals(entry.Group, existingGroup)), "existing group missing from rail");
            Assert(shell.RailEntries.Any(entry => entry.Friend?.AgentId == friendWithDirect.AgentId && ReferenceEquals(entry.DirectGroup, existingDirect)),
                "existing direct conversation history was not preserved on rail");
            Assert(!shell.RailEntries.Any(entry => entry.Friend?.AgentId == friendWithoutDirect.AgentId),
                "friend without an existing direct conversation should not get a default private-chat slot on rail");

            f.AddExisting(friendWithDirect.AgentId!.Value, "旧私聊好友在线端", @"D:\OldDirect", isOnline: true, canInvite: true);
            f.AddExisting(friendWithoutDirect.AgentId!.Value, "无私聊好友在线端", @"D:\NoDirect", isOnline: true, canInvite: true);

            // Friend profile "发消息" uniformly opens Create Group preselected for that friend, even if an old direct chat exists on the rail.
            shell.OpenDirectChatCommand.Execute(friendWithDirect);
            Until(() => shell.IsCreateGroupOpen);
            Assert(f.OpenDirectCalls == 0 && shell.CreateGroup.Name == friendWithDirect.Name
                && shell.CreateGroup.Selections.Single().AgentId == friendWithDirect.AgentId,
                "friend profile '发消息' for a friend with existing direct history did not open preselected Create Group");
            shell.CloseCreateGroupCommand.Execute(null);

            shell.OpenDirectChatCommand.Execute(friendWithoutDirect);
            Until(() => shell.IsCreateGroupOpen);
            Assert(f.OpenDirectCalls == 0 && shell.CreateGroup.Name == friendWithoutDirect.Name
                && shell.CreateGroup.Selections.Single().AgentId == friendWithoutDirect.AgentId,
                "friend profile '发消息' for a friend without direct history did not open preselected Create Group");
            shell.CloseCreateGroupCommand.Execute(null);
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void CheckDialogHostModelessAndCloseReentrancy()
    {
        // 1. Direct re-entrancy check via Close() (title-bar X path) and Esc key:
        // onUserClose calls ForceClose() synchronously during Closing and must not throw or re-enter Close().
        foreach (var useEscape in new[] { false, true })
        {
            var closingCount = 0;
            var userCloseCount = 0;
            var closed = false;
            DialogHostWindow? host = null;
            host = new DialogHostWindow(
                null,
                useEscape ? "Esc 重入测试" : "右上角关闭重入测试",
                new Border(),
                new object(),
                420, 320, 320, 240,
                canClose: () => true,
                onUserClose: () =>
                {
                    userCloseCount++;
                    host!.ForceClose();
                })
            {
                ShowActivated = false
            };
            host.Closing += (_, _) => closingCount++;
            host.Closed += (_, _) => closed = true;
            host.Show();
            Drain();
            if (useEscape)
            {
                SendEscape(host);
            }
            else
            {
                host.Close();
            }

            Drain();
            Assert(closingCount == 1 && userCloseCount == 1 && closed,
                $"DialogHostWindow {(useEscape ? "Esc" : "Close()")} re-entrancy check failed (closing={closingCount}, userClose={userCloseCount}, closed={closed})");
        }

        // 2. Real MainWindow check: narrow Overview in resizable host, modal CreateGroup / DeleteConfirm with Esc and Close(),
        // and Settings lightweight menu kept inside MainWindow.
        using var f = new Fixture();
        var queries = ModelSettingsServiceProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name == nameof(IQueryService.GetProjectsAsync))
            {
                return Task.FromResult(new ProjectsResult { Projects = [] });
            }

            if (method.Name == nameof(IQueryService.GetConversationBranchesAsync))
            {
                return Task.FromResult(new HarnessHub.Contracts.Branches.ConversationBranchesView
                {
                    ProjectId = Guid.Empty,
                    ActiveBranchId = Guid.Empty,
                    BranchRevision = 0,
                    Branches = []
                });
            }

            throw new NotSupportedException(method.Name);
        });
        var shell = new MainWindowViewModel(
            new Info(),
            queries,
            ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            f.Admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        var group = new GroupViewModel("测试群", "群聊", [Colors.SteelBlue, Colors.CadetBlue], [], new Channel())
        {
            ProjectId = Guid.NewGuid(),
            TeamId = f.Team
        };
        shell.Groups.Add(group);
        shell.SelectedGroup = group;

        var mainWindow = new MainWindow(shell)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = ShellLayout.RightPanelCompactWidth - 32,
            Height = 680
        };
        mainWindow.Show();
        try
        {
            Drain();

            // Narrow-window Overview opens in a resizable DialogHostWindow (modeless) and closes via Esc without re-entrancy.
            shell.IsOverviewOpen = true;
            Drain();
            var overviewHost = mainWindow.OwnedWindows.OfType<DialogHostWindow>().FirstOrDefault(w => w.Title == "全景");
            Assert(overviewHost is { IsVisible: true, ResizeMode: ResizeMode.CanResize, SizeToContent: SizeToContent.Manual }
                && !ComponentDispatcher.IsThreadModal,
                "narrow Overview did not open in a bidirectionally resizable modeless DialogHostWindow");
            SendEscape(overviewHost!);
            Drain();
            Assert(!shell.IsOverviewOpen && !overviewHost!.IsVisible,
                "pressing Esc on Overview DialogHostWindow did not close it cleanly");

            // Settings lightweight menu remains hosted inside MainWindow.
            shell.IsSettingsOpen = true;
            Drain();
            var settingsLayer = (FrameworkElement)mainWindow.FindName("SettingsLayer");
            Assert(settingsLayer.IsVisible && !mainWindow.OwnedWindows.OfType<DialogHostWindow>().Any(w => w.IsVisible),
                "Settings lightweight menu should remain inside MainWindow");
            shell.IsSettingsOpen = false;
            Drain();

            // Reopening the main-window card returns to the same draft, including updated receiver capabilities.
            var friend = new MemberViewModel("目录验证", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = f.Agent, Version = 1 };
            f.AddExisting(f.Agent, "远端", null, isOnline: true, canInvite: true);
            var originalConnector = f.Connectors.Single();
            shell.CreateGroup.Offer([friend], [originalConnector]);
            shell.CreateGroup.Choices[0].WorkspacePath = "/work/manual";
            shell.IsCreateGroupOpen = true;
            Drain();
            var form = mainWindow.CreateGroupSurface!;
            Assert(form is { IsVisible: true } && !ComponentDispatcher.IsThreadModal
                && mainWindow.FindOpenDialogWindow("create-group") is null, "new conversation must stay inside its host");
            Assert(FindVisualChild<Button>(form, button => button.Name == "BrowseMemberWorkspaceButton") is { Visibility: Visibility.Collapsed },
                "the form shows a browse control before the receiver has advertised roots");
            Assert(shell.CreateGroup.Choices[0].WorkspaceHint.Contains("尚未收到接收端的目录信息", StringComparison.Ordinal),
                "the form does not explain missing directory information");
            var updatedConnector = originalConnector with { ReceiverPathKind = "posix", ReceiverBrowseRoots = ["/work"] };
            shell.CreateGroup.Offer([friend], [updatedConnector], preserveSelection: true);
            Drain();
            Assert(FindVisualChild<Button>(form, button => button.Name == "BrowseMemberWorkspaceButton") is { IsVisible: true, IsEnabled: true },
                "the browse control does not appear when the same receiver advertises roots");
            var createKey = shell.CreateGroup.Key;
            shell.OpenCreateGroupCommand.Execute(null);
            Drain();
            Assert(mainWindow.CreateGroupSurface == form && shell.CreateGroup.Key == createKey
                && shell.CreateGroup.Choices[0] is { IsSelected: true, WorkspacePath: "/work/manual" },
                "refresh or reopening discarded the selected member or manually entered directory");
            SendEscape(mainWindow);
            Drain();
            Assert(!shell.IsCreateGroupOpen && mainWindow.CreateGroupSurface is null, "Esc left the creation card active");

            // Editing a group reached from the rail keeps that explicit target even after switching the main conversation.
            var other = new GroupViewModel("另一个群", "群聊", [Colors.SteelBlue, Colors.CadetBlue], [], new Channel())
            {
                ProjectId = Guid.NewGuid(), TeamId = f.Team
            };
            shell.Groups.Add(other);
            shell.OpenGroupSettingsCommand.Execute(group);
            Drain();
            var editHost = mainWindow.GroupManagementSurface!;
            Assert(editHost.IsVisible && editHost.Owner == mainWindow && !ComponentDispatcher.IsThreadModal,
                "group management escaped its owner");
            var editKey = shell.GroupSettings.Key;
            shell.GroupSettings.Name = "仍是原群草稿";
            shell.SelectedGroup = other;
            shell.OpenGroupSettingsCommand.Execute(other);
            Drain();
            Assert(ReferenceEquals(shell.GroupSettings.Group, group) && shell.GroupSettings.Name == "仍是原群草稿"
                && shell.GroupSettings.Key == editKey && editHost == mainWindow.GroupManagementSurface,
                "switching chats or reopening the editor retargeted/reset its draft");
            Assert(ReferenceEquals(editHost.DeleteButton.CommandParameter, group),
                "group editor Delete command must target its pinned group, not the selected chat");
            editHost.Close();
            Drain();

            // Discovery is now a main-window surface and reopening it preserves the credential draft.
            shell.OpenFriendsCommand.Execute(null);
            Drain();
            var friendsHost = mainWindow.FriendSurface;
            Assert(friendsHost is { IsVisible: true } && !ComponentDispatcher.IsThreadModal
                && mainWindow.FindOpenDialogWindow("friends") is null, "discovery escaped the main window");
            shell.Discover.NewCredentialLabel = "恢复时保留的草稿";
            shell.OpenFriendsCommand.Execute(null);
            Drain();
            Assert(mainWindow.FriendSurface == friendsHost && shell.Discover.NewCredentialLabel == "恢复时保留的草稿",
                "reopening discovery reset its draft");
            SendEscape(mainWindow);
            Drain();
            Assert(!shell.IsFriendsOpen && !shell.IsEditFriendOpen && mainWindow.FriendSurface is null, "Esc left discovery or its editor alive");

            var secondFriend = new MemberViewModel("另一个好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = f.OtherAgent, Version = 1
            };
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell, new[] { friend, secondFriend });
            shell.SelectedFriend = friend;
            shell.OpenEditFriendCommand.Execute(null);
            Drain();
            var friendHost = mainWindow.FriendSurface;
            Assert(friendHost is { IsVisible: true } && mainWindow.FindOpenDialogWindow("edit-friend") is null,
                "main editor opened an independent window");
            var friendKey = shell.EditFriend.Key;
            shell.EditFriend.Name = "原好友草稿";
            shell.SelectedGroup = group;
            shell.SelectedFriend = secondFriend;
            shell.OpenContextFriendEditorCommand.Execute(secondFriend);
            Drain();
            Assert(shell.IsEditFriendOpen && mainWindow.FriendSurface == friendHost
                && shell.EditFriend.AgentId == friend.AgentId && shell.EditFriend.Key == friendKey && shell.EditFriend.Name == "原好友草稿",
                "changing the main chat discarded or retargeted the draft");
            SendEscape(mainWindow);
            Drain();

            shell.SelectedFriend = friend;
            shell.OpenAccessCommand.Execute(null);
            Until(() => shell.IsAccessOpen);
            Drain();
            var accessHost = mainWindow.OwnedWindows.OfType<DialogHostWindow>().Single(w => w.Title == "接入凭据");
            Assert(accessHost.ShowInTaskbar && !ComponentDispatcher.IsThreadModal, "access credentials blocked the main chat");
            shell.SelectedGroup = other;
            shell.SelectedFriend = secondFriend;
            accessHost.WindowState = WindowState.Minimized;
            shell.OpenAccessCommand.Execute(null);
            Drain();
            Assert(shell.Access.FriendName == friend.Name && accessHost.WindowState == WindowState.Normal,
                "reopening an access window changed its credential target");
            SendEscape(accessHost);
            Drain();

            // DeleteConfirm opens modally (ShowDialog) and closes cleanly via Close() (title-bar X path) without re-entrant Close().
            shell.OpenGroupSettingsCommand.Execute(group);
            Drain();
            shell.GroupSettings.Name = "取消删除后保留";
            Exception? deleteCheckError = null;
            var deleteModalVerified = false;
            mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try
                {
                    var host = mainWindow.OwnedWindows.OfType<DialogHostWindow>().FirstOrDefault(w => w.Title == "确认删除");
                    Assert(host is { IsVisible: true, ResizeMode: ResizeMode.CanResize, SizeToContent: SizeToContent.Manual },
                        "DeleteConfirm did not open in a resizable DialogHostWindow");
                    Assert(ComponentDispatcher.IsThreadModal, "DeleteConfirm dialog lost modal interaction");
                    deleteModalVerified = true;
                    host!.Close();
                }
                catch (Exception ex)
                {
                    deleteCheckError = ex;
                    foreach (var open in mainWindow.OwnedWindows.OfType<DialogHostWindow>().ToList())
                    {
                        open.ForceClose();
                    }
                }
            });
            shell.DeleteGroupCommand.Execute(group);
            Drain();
            if (deleteCheckError is not null)
            {
                throw new InvalidOperationException("DeleteConfirm modal check failed: " + deleteCheckError.Message, deleteCheckError);
            }

            Assert(deleteModalVerified && !shell.IsDeleteConfirmOpen && !ComponentDispatcher.IsThreadModal,
                "DeleteConfirm modal dialog did not verify or exit cleanly after Close()");
            Assert(mainWindow.GroupManagementSurface is { IsOpen: true } && shell.GroupSettings.Name == "取消删除后保留",
                "canceling delete lost the group management draft");
        }
        finally
        {
            mainWindow.Close();
            shell.Shutdown();
        }
    }

    private static void SendEscape(Window window)
    {
        var source = PresentationSource.FromVisual(window)
            ?? throw new InvalidOperationException("Window has no active PresentationSource for Esc dispatch.");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        window.RaiseEvent(args);
    }

    private static void CheckMessageWorkspaceSelectionRecovery()
    {
        var recoveryMembershipId = Guid.NewGuid();
        var recoveryBranchId = Guid.NewGuid();
        var message = new MessageItemViewModel(null, "Cross-branch send", DateTimeOffset.UtcNow, SendState.Pending)
        {
            ExpectedBranchId = recoveryBranchId
        };
        var items = new System.Collections.ObjectModel.ObservableCollection<ChatItemViewModel> { message };

        var nextOutcome = new SendOutcome(
            SendState.Failed,
            Error: "需要为此分支选择工作目录",
            WorkspaceRecoveryMembershipId: recoveryMembershipId,
            WorkspaceRecoveryBranchId: recoveryBranchId);
        var stubChannel = new StubMessageChannel(_ => Task.FromResult(nextOutcome));

        var member = new MemberViewModel("群分支好友", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), Version = 1, MembershipId = recoveryMembershipId
        };
        var otherMember = new MemberViewModel("Other friend", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), Version = 1, MembershipId = Guid.NewGuid()
        };
        var group = new GroupViewModel("测试群", "预检失败合并", [Colors.CadetBlue, Colors.SteelBlue], [member, otherMember], stubChannel)
        {
            ProjectId = Guid.NewGuid()
        };
        using var activity = new ActivityBarViewModel(group);
        void Deliver(MessageItemViewModel item) => Wait(GroupViewModel.DeliverAsync(stubChannel, item, items,
            onWorkspaceSelectionRequired: group.RecordPreflightWorkspaceSelection,
            onWorkspaceDeliverySucceeded: group.ClearPreflightWorkspaceFailure));

        Deliver(message);
        Assert(message.IsFailed
               && message.HasWorkspaceRecovery
               && message.WorkspaceRecoveryMembershipId == recoveryMembershipId
               && message.WorkspaceRecoveryBranchId == recoveryBranchId,
            "workspace_selection_required send failure did not arm workspace recovery metadata on MessageItemViewModel");
        Assert(group.WorkspaceFailures.Count == 1
               && !group.WorkspaceFailures[0].HasReceiptFailure
               && group.WorkspaceFailures[0].RequiresDirectorySelection
               && group.WorkspaceFailures[0].ShortStatusText == "需选择目录",
            "Preflight workspace_selection_required was not unified into GroupViewModel.WorkspaceFailures");
        var otherMessage = new MessageItemViewModel(null, "@Other friend", DateTimeOffset.UtcNow, SendState.Pending)
        {
            ExpectedBranchId = recoveryBranchId, MentionIds = [otherMember.AgentId!.Value]
        };
        items.Add(otherMessage);
        var successfulSend = new SendOutcome(SendState.Received, MessageId: Guid.NewGuid());
        nextOutcome = successfulSend;
        Deliver(otherMessage);
        Assert(!otherMessage.IsFailed
               && group.WorkspaceFailures.Count == 1
               && group.WorkspaceFailures[0].MembershipId == recoveryMembershipId
               && activity.AllRows.Any(row => row.Member == member && row.HasWorkspaceWarning),
            "Another member's successful send on the same branch cleared the preflight recovery entry");

        // A confirmed retry clears only the server-reported member and branch, including the
        // stream/page-confirmed path; an independent branch failure must remain.
        var otherRetry = new MessageItemViewModel(null, "@Other friend again", DateTimeOffset.UtcNow, SendState.Pending)
        {
            ExpectedBranchId = recoveryBranchId, MentionIds = [otherMember.AgentId!.Value]
        };
        items.Add(otherRetry);
        nextOutcome = new SendOutcome(SendState.Failed, Error: "workspace_selection_required",
            WorkspaceRecoveryMembershipId: otherMember.MembershipId, WorkspaceRecoveryBranchId: recoveryBranchId);
        Deliver(otherRetry);
        Assert(group.WorkspaceFailures.Count == 2, "Other member's preflight rejection was not recorded");
        var anotherBranchId = Guid.NewGuid();
        var otherBranchMessage = new MessageItemViewModel(null, "@Other friend from another branch", DateTimeOffset.UtcNow, SendState.Pending)
        {
            ExpectedBranchId = anotherBranchId, MentionIds = [otherMember.AgentId!.Value]
        };
        items.Add(otherBranchMessage);
        nextOutcome = nextOutcome with { WorkspaceRecoveryBranchId = anotherBranchId };
        Deliver(otherBranchMessage);
        nextOutcome = new SendOutcome(SendState.Received, MessageId: Guid.NewGuid());
        Deliver(otherRetry);
        Assert(group.WorkspaceFailures.Count == 2
               && group.WorkspaceFailures.Any(row => row.MembershipId == recoveryMembershipId && row.WorkspaceBranchId == recoveryBranchId)
               && group.WorkspaceFailures.Any(row => row.MembershipId == otherMember.MembershipId && row.WorkspaceBranchId == anotherBranchId),
            "Retry confirmation cleared an unrelated member or branch's recovery entry");
        otherBranchMessage.MessageId = Guid.NewGuid();
        Deliver(otherBranchMessage);
        Assert(!otherBranchMessage.IsFailed && !otherBranchMessage.HasWorkspaceRecovery
               && group.WorkspaceFailures.Count == 1 && group.WorkspaceFailures[0].MembershipId == recoveryMembershipId,
            "Previously confirmed message retry cleared an unrelated recovery entry or left its own");

        group.OnWorkspaceRecoveryApplied(recoveryMembershipId, recoveryBranchId);
        Assert(group.WorkspaceFailures.Count == 0 && message.IsFailed && message.HasWorkspaceRecovery,
            "Applying preflight recovery should clear failure indicator while preserving unsent failed message for manual retry");

        var sentMessageId = Guid.NewGuid();
        nextOutcome = new SendOutcome(SendState.Received, MessageId: sentMessageId);
        Deliver(message);
        Assert(!message.IsFailed
               && message.MessageId == sentMessageId
               && !message.HasWorkspaceRecovery
               && message.WorkspaceRecoveryMembershipId is null,
            "Successful resend did not clear workspace recovery metadata on MessageItemViewModel");

        using var f = new Fixture();
        var wslId = f.AddExisting(f.Agent, "WSL 端", "/home/wsl/default", isOnline: true, pathKind: "posix", browseRoots: ["/home/wsl"]);
        var currentBranchId = Guid.Empty;
        f.GetConversationReceiverHandler = (_, mId, bId) =>
        {
            currentBranchId = bId ?? Guid.Empty;
            return new ConversationReceiverView
            {
                MembershipId = mId,
                Revision = 3,
                Automatic = false,
                ConnectorId = wslId,
                Connectors = f.Connectors.ToArray(),
                BranchWorkspacePath = "/home/wsl/shared-from-other-host",
                ConnectorWorkspaces = new Dictionary<Guid, string>()
            };
        };
        using var branchRecoveryPicker = new ConversationReceiverPickerViewModel(
            f.Gateway,
            Guid.NewGuid(),
            recoveryMembershipId,
            recoveryBranchId,
            "群聊 · 好友",
            () => true,
            receiversLocked: false,
            isDirect: false,
            requireWorkspaceConfirmation: true);
        branchRecoveryPicker.ReloadCommand.Execute(null);
        Until(() => !branchRecoveryPicker.IsBusy && branchRecoveryPicker.Choices.Count > 1);
        Assert(currentBranchId == recoveryBranchId
               && branchRecoveryPicker.Selected is { Automatic: false } chosen && chosen.ConnectorId == wslId
               && branchRecoveryPicker.SelectedWorkspacePath is null
               && !branchRecoveryPicker.ApplyCommand.CanExecute(null),
            "Branch recovery picker with requireWorkspaceConfirmation must not auto-accept unconfirmed branch folder");

        f.VerifyHandler = (_, _) => new ReceiverDirectoryVerifyView
        {
            State = "ready",
            CanonicalPath = "/home/wsl/branch-b",
            PathKind = "posix",
            InBrowseRoots = true,
            BrowseRoots = ["/home/wsl"]
        };
        Wait(branchRecoveryPicker.ApplyPickedDirectoryAsync("/home/wsl/branch-b"));
        Drain();
        Assert(branchRecoveryPicker.SelectedWorkspacePath == "/home/wsl/branch-b" && branchRecoveryPicker.ApplyCommand.CanExecute(null),
            "Picking and verifying a branch folder in recovery picker did not enable Apply");

        var beforeSave = f.SetConversationReceiverCommands.Count;
        branchRecoveryPicker.ApplyCommand.Execute(null);
        Until(() => !branchRecoveryPicker.IsBusy && !branchRecoveryPicker.IsSaving && f.SetConversationReceiverCommands.Count == beforeSave + 1);
        var savedCmd = f.SetConversationReceiverCommands[^1];
        Assert(savedCmd.BranchId == recoveryBranchId
               && savedCmd.ConnectorId == wslId
               && savedCmd.WorkspacePath == "/home/wsl/branch-b",
            "Recovery picker Apply did not save per-branch workspace path for the target branch");
    }

    private sealed class StubMessageChannel(Func<MessageItemViewModel, Task<SendOutcome>> send) : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => send(message);
    }

    private static void CheckWorkspaceFailureRecoveryScopeGuards()
    {
        using var f = new Fixture();
        var projectId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var c1 = f.AddExisting(f.Agent, "WSL A", "/home/wsl/default", isOnline: true, pathKind: "posix", browseRoots: ["/home/wsl"]);
        var c2 = f.AddExisting(f.Agent, "WSL B", "/home/wsl/other", isOnline: true, pathKind: "posix", browseRoots: ["/home/wsl"]);

        var activeBranchId = branchA;
        var currentReqId = Guid.NewGuid();
        long currentGeneration = 5;

        var queries = ModelSettingsServiceProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name == nameof(IQueryService.GetConversationBranchesAsync))
            {
                return Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = projectId,
                    ActiveBranchId = activeBranchId,
                    BranchRevision = 1,
                    Branches =
                    [
                        new ConversationBranchView
                        {
                            BranchId = branchA, ProjectId = projectId, Ordinal = 1, Title = "Branch A",
                            IsActive = activeBranchId == branchA, MessageCount = 0, Version = 1,
                            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10), LastActiveAt = DateTimeOffset.UtcNow
                        },
                        new ConversationBranchView
                        {
                            BranchId = branchB, ProjectId = projectId, Ordinal = 2, Title = "Branch B",
                            IsActive = activeBranchId == branchB, MessageCount = 0, Version = 1,
                            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10), LastActiveAt = DateTimeOffset.UtcNow.AddMinutes(-5)
                        }
                    ]
                });
            }
            throw new NotSupportedException(method.Name);
        });
        var commands = ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var events = ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var currentSet = new ServiceSet(1, null, null, queries, commands, f.Admin, events, null);
        var gateway = new ServiceGateway(() => currentSet, null);

        MemberViewModel MakeFriend(Guid connectorId) => new("恢复测试好友", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = f.Agent, Version = 1, MembershipId = membershipId, ParticipationConnectorId = connectorId
        };

        ReceiverWorkspaceView MakeFailedWs(Guid branchId, long generation, Guid requestId) => new()
        {
            Generation = generation,
            RequestId = requestId,
            HistoryAfterEventSeq = 1,
            RequestedPath = "/home/wsl/missing",
            State = "failed",
            BranchId = branchId,
            Applied = new ReceiverWorkspaceReport
            {
                Generation = generation,
                RequestId = requestId,
                State = "failed",
                ErrorCode = "directory_unavailable"
            }
        };

        MemberView MakeMemberView(Guid connectorId, ReceiverWorkspaceView ws) => new()
        {
            MembershipId = membershipId,
            AgentId = f.Agent,
            Name = "恢复测试好友",
            Role = "dev",
            Responsibilities = string.Empty,
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            JoinedAt = DateTimeOffset.UtcNow,
            ParticipationConnectorId = connectorId,
            Workspace = ws
        };

        var friend = MakeFriend(c1);
        var group = new GroupViewModel("测试群", "作用域防护", [Colors.CadetBlue, Colors.SteelBlue], [friend], new StubMessageChannel(_ => throw new NotSupportedException()))
        {
            ProjectId = projectId, IsDirect = false
        };
        var otherGroup = new GroupViewModel("另一群", "切换目标", [Colors.CadetBlue, Colors.SteelBlue], [MakeFriend(c2)], new StubMessageChannel(_ => throw new NotSupportedException()))
        {
            ProjectId = Guid.NewGuid(), IsDirect = false
        };
        var hostView = new Border { DataContext = new StubChatHost(group) };
        bool HostScopeIsCurrent()
        {
            hostView.Dispatcher.VerifyAccess();
            return ReferenceEquals((hostView.DataContext as IChatHost)?.SelectedGroup, group);
        }
        var branches = new HarnessHub.Client.ViewModels.Branches.ConversationBranchesViewModel(gateway, projectId, group);
        var wsVm = new ConversationWorkspaceViewModel(gateway, projectId);
        group.SetBranches(branches);
        group.SetWorkspaceSessions(wsVm);

        var previousSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(hostView.Dispatcher));
        try
        {
            branches.ApplyProject(branchA, 1);
            Until(() => branches.ViewedBranchId == branchA && branches.Branches.Count == 2);

            f.GetConversationReceiverHandler = (_, mId, bId) => new ConversationReceiverView
            {
                MembershipId = mId,
                Revision = 4,
                Automatic = false,
                ConnectorId = c1,
                Connectors = f.Connectors.ToArray(),
                BranchWorkspacePath = "/home/wsl/missing"
            };

            void SeedFailure(Guid branchId, Guid connectorId, long generation, Guid requestId)
            {
                friend.UpdateProfile("恢复测试好友", "dev", "", "", [], 1, membershipId, newParticipationConnectorId: connectorId);
                wsVm.ApplyMembers([MakeMemberView(connectorId, MakeFailedWs(branchId, generation, requestId))]);
                group.RefreshWorkspaceFailures();
            }

            Task<ReceiverDirectoryVerifyView> CompleteUnrelatedOrHoldPicked(
                ReceiverDirectoryVerifyQuery query,
                TaskCompletionSource<ReceiverDirectoryVerifyView> tcs,
                ref int pickedVerifyCount)
            {
                if (string.Equals(query.Path, "/home/wsl/missing", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ReceiverDirectoryVerifyView
                    {
                        State = "ready", CanonicalPath = query.Path, PathKind = "posix", InBrowseRoots = true, BrowseRoots = ["/home/wsl"]
                    });
                }
                pickedVerifyCount++;
                return tcs.Task;
            }

            // 1. Delayed VerifyReceiverDirectoryAsync + server switch (gateway.Generation 1 -> 2): SetConversationReceiverAsync must NOT be called.
            SeedFailure(branchA, c1, currentGeneration, currentReqId);
            Assert(group.WorkspaceFailures.Count == 1, "Failed row was not created for server-switch test");
            var verifyTcs1 = new TaskCompletionSource<ReceiverDirectoryVerifyView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var verifyCount = 0;
            f.VerifyTaskHandler = (_, query) => CompleteUnrelatedOrHoldPicked(query, verifyTcs1, ref verifyCount);

            var row1 = group.WorkspaceFailures[0];
            var recover1 = row1.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/picked-1", HostScopeIsCurrent);
            Until(() => verifyCount == 1);
            currentSet = currentSet with { Generation = 2 };
            verifyTcs1.SetResult(new ReceiverDirectoryVerifyView
            {
                State = "ready", CanonicalPath = "/home/wsl/picked-1", PathKind = "posix", InBrowseRoots = true, BrowseRoots = ["/home/wsl"]
            });
            Wait(recover1);
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 0 && !row1.IsBusy && string.IsNullOrEmpty(row1.Error),
                "Server switch (gateway.Generation change) during delayed verify still called SetConversationReceiverAsync, threw, or left row busy");

            // Reset back to generation 1 for remaining subcases.
            currentSet = currentSet with { Generation = 1 };

            // 2a. Delayed Verify + original failure recovered (removed from WorkspaceFailures): Set must NOT be called.
            var verifyTcs2 = new TaskCompletionSource<ReceiverDirectoryVerifyView>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.VerifyTaskHandler = (_, query) => CompleteUnrelatedOrHoldPicked(query, verifyTcs2, ref verifyCount);
            var row2 = group.WorkspaceFailures[0];
            var recover2 = row2.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/picked-2", HostScopeIsCurrent);
            Until(() => verifyCount == 2);
            wsVm.ApplyMembers([MakeMemberView(c1, new ReceiverWorkspaceView
            {
                Generation = currentGeneration,
                RequestId = currentReqId,
                HistoryAfterEventSeq = 1,
                RequestedPath = "/home/wsl/missing",
                State = "ready",
                BranchId = branchA,
                Applied = new ReceiverWorkspaceReport { Generation = currentGeneration, RequestId = currentReqId, State = "ready", ActualPath = "/home/wsl/missing" }
            })]);
            group.RefreshWorkspaceFailures();
            Assert(group.WorkspaceFailures.Count == 0, "Recovered member did not clear WorkspaceFailures");
            verifyTcs2.SetResult(new ReceiverDirectoryVerifyView
            {
                State = "ready", CanonicalPath = "/home/wsl/picked-2", PathKind = "posix", InBrowseRoots = true, BrowseRoots = ["/home/wsl"]
            });
            Wait(recover2);
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 0,
                "Original failure recovery during delayed verify still called SetConversationReceiverAsync");

            // 2b. Delayed Verify + row refreshed with switched connector (c1 -> c2): Set must NOT be called and new row stays idle.
            SeedFailure(branchA, c1, currentGeneration, currentReqId);
            var verifyTcs3 = new TaskCompletionSource<ReceiverDirectoryVerifyView>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.VerifyTaskHandler = (_, query) => CompleteUnrelatedOrHoldPicked(query, verifyTcs3, ref verifyCount);
            var row3 = group.WorkspaceFailures[0];
            var recover3 = row3.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/picked-3", HostScopeIsCurrent);
            Until(() => verifyCount == 3);
            var nextReqId = Guid.NewGuid();
            var nextMember = MakeFriend(c2);
            row3.Refresh(nextMember, null, MakeFailedWs(branchA, currentGeneration + 1, nextReqId), "failed", true, true, true);
            verifyTcs3.SetResult(new ReceiverDirectoryVerifyView
            {
                State = "ready", CanonicalPath = "/home/wsl/picked-3", PathKind = "posix", InBrowseRoots = true, BrowseRoots = ["/home/wsl"]
            });
            Wait(recover3);
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 0 && !row3.IsBusy,
                "Failure row refresh with connector/generation change during delayed verify still called Set or left row busy");

            // 3. Delayed GetConversationReceiverAsync + branch switch (branchA -> branchB): neither Verify nor Set runs.
            SeedFailure(branchA, c1, ++currentGeneration, currentReqId = Guid.NewGuid());
            var getTcs = new TaskCompletionSource<ConversationReceiverView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var getCalled = false;
            f.GetConversationReceiverTaskHandler = (_, _, _) =>
            {
                getCalled = true;
                return getTcs.Task;
            };
            var row4 = group.WorkspaceFailures[0];
            var verifyBeforeBranchSwitch = verifyCount;
            var recover4 = row4.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/picked-4", HostScopeIsCurrent);
            Until(() => getCalled);
            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchB));
            getTcs.SetResult(new ConversationReceiverView
            {
                MembershipId = membershipId,
                Revision = 4,
                Automatic = false,
                ConnectorId = c1,
                Connectors = f.Connectors.ToArray(),
                BranchWorkspacePath = "/home/wsl/missing"
            });
            Wait(recover4);
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 0 && verifyCount == verifyBeforeBranchSwitch,
                "Branch switch during delayed GetConversationReceiverAsync still ran verify or SetConversationReceiverAsync");

            // 4. Stale WPF DependencyObject host (DataContext switches to otherGroup during delayed verify): no cross-thread exception and Set is NOT called.
            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchA));
            f.GetConversationReceiverTaskHandler = null;
            SeedFailure(branchA, c1, ++currentGeneration, currentReqId = Guid.NewGuid());
            var verifyTcsHost = new TaskCompletionSource<ReceiverDirectoryVerifyView>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.VerifyTaskHandler = (_, query) => CompleteUnrelatedOrHoldPicked(query, verifyTcsHost, ref verifyCount);
            var rowStaleHost = group.WorkspaceFailures[0];
            var beforeHostCount = verifyCount;
            var recoverStaleHost = rowStaleHost.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/picked-stale-host", HostScopeIsCurrent);
            Until(() => verifyCount == beforeHostCount + 1);
            hostView.DataContext = new StubChatHost(otherGroup);
            verifyTcsHost.SetResult(new ReceiverDirectoryVerifyView
            {
                State = "ready", CanonicalPath = "/home/wsl/picked-stale-host", PathKind = "posix", InBrowseRoots = true, BrowseRoots = ["/home/wsl"]
            });
            Wait(recoverStaleHost);
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 0 && string.IsNullOrEmpty(rowStaleHost.Error) && !rowStaleHost.IsBusy,
                "Stale WPF DependencyObject host switch threw or called SetConversationReceiverAsync");

            // 5. Switch back to active DependencyObject host and complete recovery cleanly on unchanged target -> Set runs without cross-thread exception.
            hostView.DataContext = new StubChatHost(group);
            f.VerifyTaskHandler = (_, query) => Task.FromResult(new ReceiverDirectoryVerifyView
            {
                State = "ready",
                CanonicalPath = string.Equals(query.Path, "/home/wsl/missing", StringComparison.Ordinal) ? query.Path : "/home/wsl/recovered-canonical",
                PathKind = "posix",
                InBrowseRoots = true,
                BrowseRoots = ["/home/wsl"]
            });
            SeedFailure(branchA, c1, ++currentGeneration, currentReqId = Guid.NewGuid());
            var row5 = group.WorkspaceFailures[0];
            Wait(row5.RecoverChooseFolderAsync((_, _, _, _) => "/home/wsl/recovered-picked", HostScopeIsCurrent));
            Drain();
            Assert(f.SetConversationReceiverCommands.Count == 1
                   && f.SetConversationReceiverCommands[0].MembershipId == membershipId
                   && f.SetConversationReceiverCommands[0].ConnectorId == c1
                   && f.SetConversationReceiverCommands[0].BranchId == branchA
                   && f.SetConversationReceiverCommands[0].WorkspacePath == "/home/wsl/recovered-canonical"
                   && string.IsNullOrEmpty(row5.Error),
                $"Clean WorkspaceFailureRow recovery with WPF Dispatcher.VerifyAccess host failed (error='{row5.Error}', count={f.SetConversationReceiverCommands.Count})");

            // 6. Pill/member-list unified CreateRecoveryPicker keeps identical scope guards across server switch, cleared failure, branch switch, stale host, and valid preflight recovery.
            SeedFailure(branchA, c1, ++currentGeneration, currentReqId = Guid.NewGuid());
            var rowPicker = group.WorkspaceFailures[0];
            using var gatedPicker = rowPicker.CreateRecoveryPicker(HostScopeIsCurrent);
            Assert(gatedPicker is not null && gatedPicker.IsScopeCurrent, "CreateRecoveryPicker did not build a scoped recovery picker");
            Wait(gatedPicker!.LoadAsync());
            Wait(gatedPicker.ApplyPickedDirectoryAsync("/home/wsl/picker-branch-a"));
            Assert(gatedPicker.ApplyCommand.CanExecute(null), "Scoped recovery picker was not ready to Apply");

            var countBeforeGuardedSet = f.SetConversationReceiverCommands.Count;
            hostView.DataContext = new StubChatHost(otherGroup);
            Assert(!gatedPicker.IsScopeCurrent && !WaitApply(gatedPicker),
                "CreateRecoveryPicker allowed ApplyAsync after WPF host switched away");
            hostView.DataContext = new StubChatHost(group);

            currentSet = currentSet with { Generation = 2 };
            Assert(!gatedPicker.IsScopeCurrent && !WaitApply(gatedPicker),
                "CreateRecoveryPicker allowed ApplyAsync after gateway generation switch");
            currentSet = currentSet with { Generation = 1 };

            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchB));
            Assert(!gatedPicker.IsScopeCurrent && !WaitApply(gatedPicker),
                "CreateRecoveryPicker allowed ApplyAsync after branch switch");
            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchA));

            wsVm.ApplyMembers([MakeMemberView(c1, new ReceiverWorkspaceView
            {
                Generation = currentGeneration + 1,
                RequestId = Guid.NewGuid(),
                HistoryAfterEventSeq = 2,
                RequestedPath = "/home/wsl/picker-branch-a",
                State = "ready",
                BranchId = branchA,
                Applied = new ReceiverWorkspaceReport { Generation = currentGeneration + 1, RequestId = Guid.NewGuid(), State = "ready", ActualPath = "/home/wsl/picker-branch-a" }
            })]);
            group.RefreshWorkspaceFailures();
            Assert(!gatedPicker.IsScopeCurrent && !WaitApply(gatedPicker),
                "CreateRecoveryPicker allowed ApplyAsync after workspace failure was already resolved");
            Assert(f.SetConversationReceiverCommands.Count == countBeforeGuardedSet,
                "Blocked CreateRecoveryPicker invocations unexpectedly called SetConversationReceiverAsync");

            // Preflight-only CreateRecoveryPicker succeeds when scope remains current and clears preflight row onApply.
            group.RecordPreflightWorkspaceSelection(membershipId, branchA, "需为当前分支选择目录");
            Assert(group.WorkspaceFailures.Count == 1, "Preflight failure was not registered on branchA");
            var preflightRow = group.WorkspaceFailures[0];
            using var preflightPicker = preflightRow.CreateRecoveryPicker(HostScopeIsCurrent);
            Assert(preflightPicker is not null, "CreateRecoveryPicker returned null for preflight-only row");
            Wait(preflightPicker!.LoadAsync());
            Wait(preflightPicker.ApplyPickedDirectoryAsync("/home/wsl/preflight-resolved"));
            Assert(WaitApply(preflightPicker), "Preflight-only CreateRecoveryPicker did not succeed when scope remained valid");
            Assert(group.WorkspaceFailures.Count == 0 && f.SetConversationReceiverCommands.Count == countBeforeGuardedSet + 1,
                "Preflight CreateRecoveryPicker onApplied did not clear preflight failure or persist receiver command");

            // The server can reject a send on A after the user has selected B. The preflight
            // generation must come from A's cached session, not B's visible member row.
            ReceiverWorkspaceView ReadyWorkspace(Guid branchId, long generation) =>
                MakeFailedWs(branchId, generation, Guid.NewGuid()) with { State = "ready", Applied = null };
            BranchSessionView Session(ReceiverWorkspaceView workspace) => new()
            {
                BranchId = workspace.BranchId!.Value, MembershipId = membershipId, AgentId = f.Agent,
                AgentName = friend.Name, IsBase = workspace.BranchId == branchA, State = "open",
                Workspace = workspace, Foreground = false
            };

            var aReady = ReadyWorkspace(branchA, currentGeneration + 2);
            var bReady = ReadyWorkspace(branchB, 1);
            IReadOnlyList<BranchSessionView> sessionRows = [Session(aReady), Session(bReady)];
            f.BranchSessionsHandler = id => new BranchSessionListView
            {
                ProjectId = id, Items = sessionRows, UnsupportedMembershipIds = []
            };
            branches.ApplyMembers([MakeMemberView(c1, aReady)]);
            wsVm.ApplyMembers([MakeMemberView(c1, aReady)]);
            Wait(branches.RefreshSessionsAsync());
            Until(() => branches.Members.Single().WorkspaceView?.Generation == aReady.Generation);

            var delayedOutcome = new TaskCompletionSource<SendOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateMessage = new MessageItemViewModel(null, "Send on A", DateTimeOffset.UtcNow, SendState.Pending)
            {
                ExpectedBranchId = branchA
            };
            var delivery = GroupViewModel.DeliverAsync(new StubMessageChannel(_ => delayedOutcome.Task), lateMessage,
                new List<ChatItemViewModel> { lateMessage },
                onWorkspaceSelectionRequired: group.RecordPreflightWorkspaceSelection,
                onWorkspaceDeliverySucceeded: group.ClearPreflightWorkspaceFailure);
            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchB));
            delayedOutcome.SetResult(new SendOutcome(SendState.Failed, Error: "workspace_selection_required",
                WorkspaceRecoveryMembershipId: membershipId, WorkspaceRecoveryBranchId: branchA));
            Wait(delivery);
            Assert(group.WorkspaceFailures.Count == 0, "Late branch A rejection appeared on branch B");
            branches.ViewFromRail(branches.Branches.Single(item => item.BranchId == branchA));
            Assert(group.WorkspaceFailures.Count == 1
                   && group.WorkspaceFailures[0].WorkspaceBranchId == branchA
                   && group.WorkspaceFailures[0].RequiresDirectorySelection,
                "Late branch A preflight rejection disappeared because branch B's older generation was recorded");

            aReady = ReadyWorkspace(branchA, aReady.Generation + 1);
            sessionRows = [Session(aReady), Session(bReady)];
            Wait(branches.RefreshSessionsAsync());
            Until(() => branches.Members.Single().WorkspaceView?.Generation == aReady.Generation);
            Assert(group.WorkspaceFailures.Count == 0, "A newer workspace receipt for branch A did not clear its preflight");

            // A branch member row can exist before its session is available in the branch list.
            // Keep the exact matching base-workspace receipt visible in this gap.
            var aFailed = MakeFailedWs(branchA, aReady.Generation + 1, Guid.NewGuid());
            wsVm.ApplyMembers([MakeMemberView(c1, aFailed)]);
            sessionRows = [Session(bReady)];
            Wait(branches.RefreshSessionsAsync());
            Until(() => branches.Members.Single().WorkspaceView is null);
            Assert(group.WorkspaceFailures.Count == 1 && group.WorkspaceFailures[0].HasReceiptFailure
                   && group.WorkspaceFailures[0].WorkspaceBranchId == branchA
                   && group.WorkspaceFailures[0].Generation == aFailed.Generation,
                "A matching workspace receipt was hidden by a branch member row without a session");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            branches.Dispose();
        }
    }

    private static bool WaitApply(ConversationReceiverPickerViewModel picker)
    {
        var task = picker.ApplyAsync();
        Wait(task);
        return task.Result;
    }

    private static void CheckUnifiedWorkspaceRecoveryPillMemberListAndFallback()
    {
        using var f = new Fixture();
        var projectId = Guid.NewGuid();
        var groupBranchId = Guid.NewGuid();
        var directProjectId = Guid.NewGuid();
        var directBranchId = Guid.NewGuid();
        var mAlice = Guid.NewGuid();
        var mBob = Guid.NewGuid();
        var mCarol = Guid.NewGuid();
        var mDirect = Guid.NewGuid();
        var agentAlice = f.Agent;
        var agentBob = f.OtherAgent;
        var agentCarol = Guid.NewGuid();
        var connAlice = f.AddExisting(agentAlice, "Win-A", @"D:\Work\A", isOnline: true, pathKind: "windows");
        var connBob = f.AddExisting(agentBob, "WSL-B", "/home/wsl/default", isOnline: true, pathKind: "posix", browseRoots: ["/home/wsl"]);
        var connCarol = f.AddExisting(agentCarol, "Linux-C", "/srv/c", isOnline: true, pathKind: "posix", browseRoots: ["/srv"]);

        var queries = ModelSettingsServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(new ConversationBranchesView
            {
                ProjectId = projectId,
                ActiveBranchId = groupBranchId,
                BranchRevision = 1,
                Branches =
                [
                    new ConversationBranchView
                    {
                        BranchId = groupBranchId, ProjectId = projectId, Ordinal = 1, Title = "main",
                        IsActive = true, MessageCount = 0, Version = 1,
                        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10), LastActiveAt = DateTimeOffset.UtcNow
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var commands = ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var events = ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var shell = new MainWindowViewModel(new Info(), queries, commands, f.Admin, events, new AvatarStore(Path.GetTempPath()));

        var alice = new MemberViewModel("合成Alice", "architect", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agentAlice, Version = 1, MembershipId = mAlice, ParticipationConnectorId = connAlice
        };
        var bob = new MemberViewModel("合成Bob", "developer", Colors.Coral, Colors.Goldenrod, Presence.Idle, "", [])
        {
            AgentId = agentBob, Version = 1, MembershipId = mBob, ParticipationConnectorId = connBob
        };
        var carol = new MemberViewModel("合成Carol", "reviewer", Colors.Teal, Colors.DarkCyan, Presence.Idle, "", [])
        {
            AgentId = agentCarol, Version = 1, MembershipId = mCarol, ParticipationConnectorId = connCarol
        };
        var group = new GroupViewModel("多成员研发群", "工作区失败合并与恢复", [Colors.CadetBlue, Colors.SteelBlue], [alice, bob, carol], new Channel())
        {
            ProjectId = projectId, IsDirect = false
        };
        var branches = new HarnessHub.Client.ViewModels.Branches.ConversationBranchesViewModel(shell.Gateway, projectId, group);
        var wsVm = new ConversationWorkspaceViewModel(shell.Gateway, projectId);
        group.SetBranches(branches);
        group.SetWorkspaceSessions(wsVm);
        branches.ApplyProject(groupBranchId, 1);

        MemberView MakeGroupMember(Guid mid, Guid aid, string name, Guid cid, ReceiverWorkspaceView? ws) => new()
        {
            MembershipId = mid, AgentId = aid, Name = name, Role = "dev",
            Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
            JoinedAt = DateTimeOffset.UtcNow, ParticipationConnectorId = cid, Workspace = ws
        };
        ReceiverWorkspaceView MakeFailed(Guid bId, long gen, string code, string path) => new()
        {
            Generation = gen, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 2,
            RequestedPath = path, State = "failed", BranchId = bId,
            Applied = new ReceiverWorkspaceReport { Generation = gen, RequestId = Guid.NewGuid(), State = "failed", ErrorCode = code }
        };
        ReceiverWorkspaceView MakeReady(Guid bId, long gen, string path) => new()
        {
            Generation = gen, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 2,
            RequestedPath = path, State = "ready", BranchId = bId,
            Applied = new ReceiverWorkspaceReport { Generation = gen, RequestId = Guid.NewGuid(), State = "ready", ActualPath = path }
        };

        var directFriend = new MemberViewModel("私聊单友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agentBob, Version = 1, MembershipId = mDirect, ParticipationConnectorId = connBob
        };
        var directGroup = new GroupViewModel(directFriend.Name, "私聊工作区恢复", [Colors.CadetBlue, Colors.SteelBlue], [directFriend], new Channel())
        {
            ProjectId = directProjectId, IsDirect = true, DirectAgentId = agentBob
        };
        var directWsVm = new ConversationWorkspaceViewModel(shell.Gateway, directProjectId);
        directGroup.SetWorkspaceSessions(directWsVm);

        shell.Groups.Add(group);
        shell.Groups.Add(directGroup);
        shell.SelectedGroup = group;

        var chatView = new ChatView { DataContext = shell };
        var overflowView = new ActivityOverflowView { Host = shell, FillsHost = true, ShowsClose = false };
        var hostGrid = new Grid();
        hostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        Grid.SetColumn(chatView, 0);
        Grid.SetColumn(overflowView, 1);
        hostGrid.Children.Add(chatView);
        hostGrid.Children.Add(overflowView);

        var window = new Window
        {
            Content = hostGrid,
            Width = 1360,
            Height = 760,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "HarnessHub synthetic unified workspace failure pills & member list check"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            Assert(chatView.FindName("WorkspaceFailureBanner") is null,
                "Old standalone WorkspaceFailureBanner must be removed from ChatView.xaml");

            // 1. Overlapping receipt failure + preflight selection on Bob -> single unified WorkspaceFailureRow and single warning pill; Alice/Carol stay clean.
            wsVm.ApplyMembers([
                MakeGroupMember(mAlice, agentAlice, alice.Name, connAlice, MakeReady(groupBranchId, 1, @"D:\Work\A")),
                MakeGroupMember(mBob, agentBob, bob.Name, connBob, MakeFailed(groupBranchId, 2, "directory_unavailable", "/home/wsl/missing")),
                MakeGroupMember(mCarol, agentCarol, carol.Name, connCarol, MakeReady(groupBranchId, 1, "/srv/c"))
            ]);
            bob.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Queued,
                Session = ReceiverSessionStates.Failed, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, selected: true, DateTimeOffset.UtcNow));
            group.RecordPreflightWorkspaceSelection(mBob, groupBranchId, "需要为此分支选择工作目录");

            var failedMsg = new MessageItemViewModel(null, "请检查这个分支", DateTimeOffset.UtcNow, SendState.Failed)
            {
                ExpectedBranchId = groupBranchId,
                SendError = "需要为此分支选择工作目录"
            };
            failedMsg.SetWorkspaceRecovery(mBob, groupBranchId);
            failedMsg.RetryCommand = new RelayCommand(() => { }, () => failedMsg.IsFailed);
            group.Items.Add(failedMsg);
            Drain();

            Assert(group.WorkspaceFailures.Count == 1
                   && group.WorkspaceFailures[0].MembershipId == mBob
                   && group.WorkspaceFailures[0].HasReceiptFailure
                   && group.WorkspaceFailures[0].RequiresDirectorySelection
                   && group.WorkspaceFailures[0].ShortStatusText == "需选择目录",
                "Receipt failure + preflight selection for same member/branch did not merge into a single row");

            var bobRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, bob));
            var aliceRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, alice));
            var carolRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, carol));
            Assert(bobRow.HasWorkspaceWarning
                   && bobRow.HasWorkspaceSelectionRequired
                   && bobRow.AvatarConnection == ConnectionState.Blocked
                   && bobRow.InlineIcon == "Warning"
                   && bobRow.InlineText == "需选择目录"
                   && !aliceRow.HasWorkspaceWarning && aliceRow.AvatarConnection != ConnectionState.Blocked
                   && !carolRow.HasWorkspaceWarning && carolRow.AvatarConnection != ConnectionState.Blocked,
                "Workspace failure did not mark only the affected member pill even when queued");

            // Check no duplicate folder-pick button exists inside message bubble while manual Retry button stays visible.
            var msgButtons = FindVisualChildren<Button>(chatView, b => ReferenceEquals(b.DataContext, failedMsg)).ToArray();
            Assert(msgButtons.Any(b => b.IsVisible && b.Content?.ToString() == "重试")
                   && !msgButtons.Any(b => b.Content?.ToString() == "选择目录…"),
                "Failed message bubble must retain manual Retry and remove duplicate 选择目录… button");

            // The redesigned chat has no pill bar. Verify a single recovery entry in chat and in group settings.
            var notices = (FrameworkElement)chatView.FindName("BarSessionNotice");
            var recovery = (ItemsControl)chatView.FindName("WorkspaceRecoveryFallback");
            Assert(notices.IsVisible && recovery.Items.Count == 1 && recovery.Items[0] == group.WorkspaceFailures[0],
                "chat recovery must point to the failed member");
            shell.GroupSettings.Load(group);
            var settings = new GroupSettingsDialog { DataContext = shell };
            var editor = new Window { Content = settings, Owner = window, ShowActivated = false, ShowInTaskbar = false };
            editor.Show();
            Drain();
            Assert(FindVisualChildren<Button>(settings, b => b.DataContext == group.WorkspaceFailures[0]
                && Equals(b.Content, group.WorkspaceFailures[0].PrimaryActionLabel)).Single().IsEnabled,
                "group settings dropped recovery for the failed member");
            editor.Close();
            Drain();

            // Check right-side member list (ActivityOverflowView / FriendsList) renders same single status + unified context menu.
            var overflowRows = FindVisualChildren<Grid>(overflowView, g => ReferenceEquals(g.DataContext, bobRow)).ToArray();
            var overflowWarning = FindVisualChildren<TextBlock>(overflowView, t => t.Name == "WorkspaceWarningLine" && ReferenceEquals(t.DataContext, bobRow)).FirstOrDefault();
            var overflowRecover = FindVisualChildren<Button>(overflowView, b => b.Name == "RecoverWorkspace" && ReferenceEquals(b.DataContext, bobRow)).FirstOrDefault();
            Assert(overflowRows.Length > 0 && overflowWarning is { IsVisible: true, Text: "需选择目录" }
                && overflowRecover is { IsVisible: true, IsEnabled: true },
                "Right-side member list (ActivityOverflowView) did not reflect the unified workspace warning state");

            var pillMenu = new ContextMenu { PlacementTarget = FindVisualChildren<Button>(overflowView, b => b.Name == "OverflowWho" && ReferenceEquals(b.DataContext, bobRow)).First() };
            MemberMenu.Build(pillMenu, group, bob, group.OpenMemberCommand);
            var menuHeaders = pillMenu.Items.OfType<MenuItem>()
                .Select(m => m.Header switch { TextBlock tb => tb.Text, string s => s, _ => string.Empty })
                .ToArray();
            Assert(menuHeaders.Any(h => h.Contains("选择目录", StringComparison.Ordinal))
                   && menuHeaders.Count(h => h == "重开原生会话") == 1
                   && !menuHeaders.Any(h => h == "重试恢复" || h.Contains("接收端", StringComparison.Ordinal))
                   && pillMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, Loc.T("Chat.0791"))
                       && Equals(item.ToolTip, group.WorkspaceFailures[0].Detail)
                       && item.ToolTip is string detail && detail.Contains("不会自动重放", StringComparison.Ordinal)),
                $"Unified MemberMenu lacked consolidated recovery items: [{string.Join(", ", menuHeaders)}]");

            // 2. Receipt-only failure on Bob shows concise 目录不可用, and active Thinking on Alice overrides any workspace warning while active.
            group.ClearPreflightWorkspaceFailure(mBob, groupBranchId);
            group.RefreshWorkspaceFailures();
            Assert(bobRow.HasWorkspaceWarning && !bobRow.HasWorkspaceSelectionRequired && bobRow.InlineText == "目录不可用",
                $"Receipt-only failure showed unexpected text: '{bobRow.InlineText}'");

            wsVm.ApplyMembers([
                MakeGroupMember(mAlice, agentAlice, alice.Name, connAlice, MakeFailed(groupBranchId, 3, "directory_unavailable", @"D:\Work\Bad")),
                MakeGroupMember(mBob, agentBob, bob.Name, connBob, MakeFailed(groupBranchId, 2, "directory_unavailable", "/home/wsl/missing")),
                MakeGroupMember(mCarol, agentCarol, carol.Name, connCarol, MakeFailed(groupBranchId, 4, "directory_unavailable", "/srv/c-bad"))
            ]);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Responding,
                Session = ReceiverSessionStates.Ready, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, selected: true, DateTimeOffset.UtcNow));
            carol.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Activity = ReceiverActivities.WaitingUser,
                Session = ReceiverSessionStates.Ready, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, selected: true, DateTimeOffset.UtcNow));
            group.Thinking.Update([alice]);
            Drain();
            Assert(aliceRow.IsWorking && !aliceRow.HasWorkspaceWarning && aliceRow.InlineText != "目录不可用" && aliceRow.HasWorkspaceFailure,
                "Active Thinking state on Alice was wrongly overwritten by workspace failure pill");
            Assert(!carolRow.HasWorkspaceWarning && carolRow.HasWorkspaceFailure && carolRow.InlineText != "目录不可用",
                "WaitingUser state on Carol was wrongly overwritten by workspace failure pill");
            Assert(group.Activity.Rows.Take(2).Contains(aliceRow) && group.Activity.Rows.Take(2).Contains(bobRow),
                "Workspace warning did not rank ahead of idle members");

            // ActivityDetailWindow opened for working Alice still exposes her workspace failure warning bar.
            ActivityDetailWindow.Open(group, alice, window);
            Drain();
            var detailWindow = Application.Current.Windows.OfType<ActivityDetailWindow>().Single(w => ReferenceEquals(w.Model.Member, alice));
            try
            {
                var detailBar = (FrameworkElement)detailWindow.FindName("WorkspaceFailureBar");
                Assert(detailBar.IsVisible && detailWindow.Model.HasWorkspaceFailure && detailWindow.Model.WorkspaceFailureTitle == "目录不可用",
                    "ActivityDetailWindow did not surface compact workspace failure bar for suppressed busy member");
            }
            finally
            {
                detailWindow.Close();
                Drain();
            }

            // Clear Carol failure before narrow-window check so Bob is the sole failing member in the narrow overflow.
            wsVm.ApplyMembers([
                MakeGroupMember(mAlice, agentAlice, alice.Name, connAlice, MakeFailed(groupBranchId, 3, "directory_unavailable", @"D:\Work\Bad")),
                MakeGroupMember(mBob, agentBob, bob.Name, connBob, MakeFailed(groupBranchId, 2, "directory_unavailable", "/home/wsl/missing")),
                MakeGroupMember(mCarol, agentCarol, carol.Name, connCarol, MakeReady(groupBranchId, 5, "/srv/c"))
            ]);
            carol.UpdateReceiver(ReceiverStatusViewModel.NoInformation);
            Drain();

            // 3. Recovery remains available when the affected friends are outside the visible pill band.
            window.Width = 700;
            Drain();
            Assert(notices.IsVisible && recovery.Items.Count == 2
                && FindVisualChildren<Button>(recovery, b => b.Name == "FallbackRecoverButton" && b.IsVisible).Count() == 2,
                "narrow chat did not expose both recovery actions");
            window.Width = 1360;
            group.Thinking.Reset();
            Drain();

            // 4. Resolution clears warning state across pill & member list while failed message retains manual Retry (no auto-replay).
            wsVm.ApplyMembers([
                MakeGroupMember(mAlice, agentAlice, alice.Name, connAlice, MakeReady(groupBranchId, 4, @"D:\Work\A")),
                MakeGroupMember(mBob, agentBob, bob.Name, connBob, MakeReady(groupBranchId, 3, "/home/wsl/fixed")),
                MakeGroupMember(mCarol, agentCarol, carol.Name, connCarol, MakeReady(groupBranchId, 1, "/srv/c"))
            ]);
            bob.UpdateReceiver(ReceiverStatusViewModel.NoInformation);
            Drain();
            var resolvedBobRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, bob));
            var resolvedOverflowBobWarning = FindVisualChildren<TextBlock>(overflowView, t => t.Name == "WorkspaceWarningLine" && ReferenceEquals(t.DataContext, resolvedBobRow)).FirstOrDefault();
            Assert(group.WorkspaceFailures.Count == 0
                   && !resolvedBobRow.HasWorkspaceWarning
                   && resolvedBobRow.AvatarConnection != ConnectionState.Blocked
                   && resolvedOverflowBobWarning is not { IsVisible: true }
                   && failedMsg.IsFailed
                   && failedMsg.RetryCommand!.CanExecute(null),
                $"Resolving workspace failure did not clear pill/member warning or cleared unsent message's manual Retry (failures={group.WorkspaceFailures.Count}, warn={resolvedBobRow.HasWorkspaceWarning}, conn={resolvedBobRow.AvatarConnection}, failed={failedMsg.IsFailed})");

            // 5. Direct chat has a single recovery entry.
            shell.SelectedGroup = directGroup;
            directWsVm.ApplyMembers([MakeGroupMember(mDirect, agentBob, directFriend.Name, connBob, MakeFailed(directBranchId, 2, "directory_unavailable", "/home/wsl/direct-missing"))]);
            directGroup.RefreshWorkspaceFailures();
            Drain();
            Assert(directGroup.Activity.Rows.Count == 1
                   && directGroup.Activity.Rows[0].HasWorkspaceWarning
                   && directGroup.Activity.Rows[0].InlineText == "目录不可用"
                   && directGroup.Activity.Rows[0].AvatarConnection == ConnectionState.Blocked
                   && notices.IsVisible && recovery.Items.Count == 1,
                "direct chat did not expose a single recovery action");
        }
        finally
        {
            group.Thinking.Reset();
            shell.Shutdown();
            window.Close();
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate is null || predicate(match)))
                yield return match;
            foreach (var nested in FindVisualChildren(child, predicate))
                yield return nested;
        }
    }

    private sealed class StubChatHost(GroupViewModel? selectedGroup) : IChatHost
    {
        public GroupViewModel? SelectedGroup => selectedGroup;
    }

    private static void CheckEditFriendDialogIntegration(string? screenshots)
    {
        var previous = AppLocalization.Current.Choice;
        foreach (var palette in new[] { "Light", "Dark", "HighContrast" })
        {
            var colors = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
            Application.Current.Resources.MergedDictionaries.Add(colors);
            AppLocalization.Current.Apply(palette == "Dark" ? LanguageChoice.EnUs : LanguageChoice.ZhCn);
            try
            {
                CheckEditor(palette, screenshots);
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(colors);
                AppLocalization.Current.Apply(previous);
                Drain();
            }
        }
    }

    private static void CheckEditor(string palette, string? screenshots)
    {
        using var f = new Fixture();
        const string path = "/mnt/c/Users/Synthetic/CodeParty/workspace";
        f.AgentDefaultConnectorId = f.AddExisting(f.Agent, "GN-001", path, isOnline: true, pathKind: "posix",
            browseRoots: [path], lastSeen: DateTimeOffset.Now, harnessName: "Codex");
        f.Connectors[0] = f.Connectors[0] with { HarnessVersion = "0.164.0" };
        Wait(f.Model.OpenAsync(f.Agent, f.Team, "龙娘", f.AgentDefaultConnectorId));

        var roles = new TeamRoleCatalog(f.Gateway, () => Task.FromResult<Guid?>(f.Team));
        roles.Set([new TeamRoleView
        {
            RoleKey = "dev", DisplayName = "Developer", Prompt = "", Permissions = [], Version = 1, AgentCount = 0, HolderCount = 0,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        }]);
        var friend = new MemberViewModel("龙娘", "Developer", Colors.Plum, Colors.MediumPurple, Presence.Idle, "", [])
        {
            AgentId = f.Agent, Version = 1, RoleKey = ""
        };
        friend.SetAvatar("avatar:synthetic.png", null);
        var editFriend = new EditFriendViewModel(roles) { Avatars = new AvatarStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))) };
        editFriend.Load(friend);
        var modelSettings = new FriendModelSettingsViewModel(f.Gateway);
        Wait(modelSettings.OpenAsync(f.Agent, f.Team, f.AgentDefaultConnectorId));
        Until(() => !modelSettings.IsLoading && modelSettings.Models.Count == 1);
        var host = new EditFriendDialogHost(editFriend, f.Model, modelSettings);
        var dialog = new EditFriendDialog();
        var window = new DialogHostWindow(null, Loc.T("Shell.0124"), dialog, host, palette == "Light" ? 520 : 420, 680, 420, 440)
        {
            ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        try
        {
            Drain();
            var panel = FindVisualChild<FriendReceiversPanel>(dialog)!;
            Assert(panel.IsVisible && ReferenceEquals(panel.DataContext, f.Model), "FriendReceiversPanel was not bound inside the editor");
            var receiver = f.Model.Receivers.Single();
            Assert(receiver.WorkspaceLine == path && receiver.WorkspaceToolTip == Loc.F("Member.0257", path)
                && receiver.MetaLine.StartsWith("Codex 0.164.0 · Linux / WSL · ", StringComparison.Ordinal)
                && FindVisualChildren<TextBlock>(panel, text => text.IsVisible && text.Text.Contains(path, StringComparison.Ordinal)).Count() == 1,
                "the editor duplicated equal roots, omitted the Harness version, or lost the platform");
            var avatar = (Button)dialog.FindName("PickAvatarButton");
            var name = (TextBox)dialog.FindName("NameBox");
            var role = (ComboBox)dialog.FindName("RoleBox");
            var expand = (Button)dialog.FindName("ExpandPromptButton");
            var prompt = (TextBox)dialog.FindName("PromptBox");
            var large = (TextBox)dialog.FindName("ExpandedPromptBox");
            var namePos = name.TranslatePoint(new Point(), dialog);
            var rolePos = role.TranslatePoint(new Point(), dialog);
            Assert(avatar.Focusable && avatar.IsEnabled && role.IsEnabled && role.SelectedItem == editFriend.Roles.Selected
                && namePos.X > avatar.TranslatePoint(new Point(avatar.ActualWidth, 0), dialog).X
                && rolePos.X > namePos.X + name.ActualWidth && Math.Abs(namePos.Y - rolePos.Y) < 1
                && role.ActualWidth > 90 && role.Style == dialog.FindResource("Friends.RolePicker"),
                "avatar, name and role are not aligned or usable on the narrow editor");
            Assert(prompt.IsVisible && prompt.AcceptsReturn && prompt.MaxLength == EditFriendViewModel.ExtraPromptLimit
                && expand.Focusable && !large.IsVisible, "the inline multiline prompt must be editable without expanding it");
            Assert(!dialog.IsEmbedded && !((FrameworkElement)dialog.FindName("ProfileTitle")).IsVisible
                && ((Button)dialog.FindName("SaveButton")) is { IsVisible: true, Content: HubIcon { Kind: "Check" } }
                && !((Button)dialog.FindName("CloseButton")).IsVisible,
                "the standalone editor duplicated the window title or hid its actions");
            ModelPickerWindowChecks.Save(window, screenshots, $"friend-editor-{palette}.png");

            dialog.IsEmbedded = true;
            dialog.ShowBackButton = true;
            var reset = (Button)dialog.FindName("ResetButton");
            var saveButton = (Button)dialog.FindName("SaveButton");
            var backRequested = false;
            var resetRequested = false;
            var closeRequested = false;
            dialog.BackRequested += (_, _) => backRequested = true;
            dialog.ResetRequested += (_, _) => resetRequested = true;
            dialog.CloseRequested += (_, _) => closeRequested = true;
            Drain();
            Assert(!reset.IsVisible && saveButton.IsVisible && saveButton.Command == editFriend.SubmitCommand
                && ((FrameworkElement)dialog.FindName("ProfileTitle")).IsVisible,
                "embedded editor should show header actions and hide the clean reset action");
            dialog.HasChanges = true;
            Drain();
            InvokeButton((Button)dialog.FindName("BackButton"));
            InvokeButton(reset);
            InvokeButton((Button)dialog.FindName("CloseButton"));
            Assert(backRequested && resetRequested && closeRequested, "embedded editor didn't route actions to its host");

            avatar.ContextMenu.PlacementTarget = avatar;
            avatar.ContextMenu.IsOpen = true;
            Drain();
            var clear = avatar.ContextMenu.Items.OfType<MenuItem>().Single();
            Assert(clear.IsEnabled && clear.Command == editFriend.ClearAvatarCommand, "the avatar menu lost its clear action");
            InvokeMenuItem(clear);
            Assert(editFriend.AvatarChange == "" && friend.AvatarRef is not null, "clear should only change the draft avatar");

            prompt.Text = "  Synthetic\r\nexample  ";
            InvokeButton(expand);
            Assert(large.IsVisible && large.AcceptsReturn && large.MaxLength == EditFriendViewModel.ExtraPromptLimit
                && large.Text == prompt.Text && !saveButton.IsEnabled, "expanded prompt did not isolate its draft from save");
            large.Text = "Discard this draft";
            Assert(dialog.TryHandleEscape(), "Escape did not close the expanded prompt");
            Drain();
            Assert(!large.IsVisible && !dialog.TryHandleEscape() && editFriend.ExtraPromptSummary == "Synthetic example"
                && editFriend.ResponsibilitiesChange == prompt.Text, "Escape applied a cancelled prompt or blocked parent dismissal");
            InvokeButton(expand);
            large.Text = "  Keep this\r\ntext  ";
            InvokeButton((Button)dialog.FindName("ApplyPromptButton"));
            Assert(!large.IsVisible && prompt.Text == "  Keep this\r\ntext  " && editFriend.ResponsibilitiesChange == prompt.Text,
                "applying the expanded prompt lost text or whitespace");

            role.SelectedIndex = 1;
            Drain();
            var save = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            editFriend.Submit = () => save.Task;
            InvokeButton(saveButton);
            Assert(editFriend.RoleChange == "dev" && editFriend.IsConfirmingRoleChange && !editFriend.IsBusy,
                "changing the role skipped its permission confirmation");
            InvokeButton(saveButton);
            Drain();
            Assert(editFriend.IsBusy && !name.IsEnabled && !role.IsEnabled && !avatar.IsEnabled && !panel.IsEnabled && !expand.IsEnabled && !prompt.IsEnabled
                && !FindVisualChild<FriendModelSettingsPanel>(dialog)!.IsEnabled, "saving left part of the form editable");
            save.SetResult(null);
            Until(() => !editFriend.IsBusy && name.IsEnabled);
        }
        finally
        {
            modelSettings.Close();
            window.ForceClose();
            Drain();
        }
    }

    private static void InvokeButton(Button button)
    {
        Assert(button.IsVisible && button.IsEnabled && button.Focusable, $"button '{button.Name}' is not keyboard accessible");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void InvokeMenuItem(MenuItem item)
    {
        ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void CheckDefaultReceiverAndDeleteReceiver()
    {
        using var f = new Fixture();
        var c1 = f.AddExisting(f.Agent, "日常接收端", @"D:\Work\C1", isOnline: true, harnessName: "Codex");
        var c2 = f.AddExisting(f.Agent, "备用高速端", @"D:\Work\C2", isOnline: true, harnessName: "Claude");
        var pendingId = f.AddExisting(f.Agent, null, null, isOnline: false, receiverPending: true);
        f.AgentVersion = 3;
        f.AgentDefaultConnectorId = c1;

        var modelSettings = new FriendModelSettingsViewModel(f.Gateway);
        f.Model.OnAgentUpdated = updated =>
        {
            modelSettings.SetDefaultConnectorId(updated.DefaultConnectorId, selectIfPresent: updated.DefaultConnectorId is not null);
            return Task.CompletedTask;
        };

        Wait(f.Model.OpenAsync(f.Agent, f.Team, "配置好友", c1));
        Wait(modelSettings.OpenAsync(f.Agent, f.Team, c1));
        Until(() => modelSettings.SelectedConnector?.ConnectorId == c1 && !modelSettings.IsLoading);

        var originalChoice = AppLocalization.Current.Choice;
        var previousPresent = ConfirmWindow.Present;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            var panel = new FriendReceiversPanel { DataContext = f.Model };
            var window = new Window { Content = panel, Width = 420, Height = 560, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                Drain();
                var list = (ItemsControl)panel.FindName("ReceiversList");
                Button RowAction(Guid connectorId, ICommand command)
                {
                    var receiver = f.Model.Receivers.Single(r => r.ConnectorId == connectorId);
                    var actions = FindVisualChildren<Button>(list, b => b.IsVisible && ReferenceEquals(b.DataContext, receiver)).ToArray();
                    Assert(actions.Length == (receiver.IsPending ? 1 : 2)
                        && actions.All(b => b.Focusable && b.IsEnabled && b.ContextMenu is null
                            && ReferenceEquals(b.CommandParameter, receiver)
                            && new ButtonAutomationPeer(b).GetName().Contains(receiver.ShortId)),
                        "receiver actions must be direct, accessible icon buttons targeting this receiver");
                    return actions.Single(b => b.Command == command);
                }
                Assert(f.Model.Receivers[0].ConnectorId == c1 && f.Model.Receivers[0].IsDefault
                    && !f.Model.Receivers.Single(r => r.ConnectorId == pendingId).CanSetDefault,
                    "default receiver was not sorted first or pending receiver was marked SetDefault-able");

                _ = RowAction(pendingId, f.Model.DeleteReceiverCommand);
                InvokeButton(RowAction(c1, f.Model.ClearDefaultCommand));
                Until(() => !f.Model.IsBusy && f.AgentDefaultConnectorId is null && f.Model.Receivers.All(r => !r.IsDefault));

                // Apply c2 as default receiver -> updates Agent, FriendReceivers, and FriendModelSettings immediately.
                var row2 = f.Model.Receivers.Single(r => r.ConnectorId == c2);
                Assert(f.Model.SetDefaultCommand.CanExecute(row2), "SetDefaultCommand disabled on eligible receiver");
                InvokeButton(RowAction(c2, f.Model.SetDefaultCommand));
                Until(() => !f.Model.IsBusy && f.AgentDefaultConnectorId == c2 && modelSettings.SelectedConnector?.ConnectorId == c2);
                Drain();
                Assert(f.Model.Receivers[0].ConnectorId == c2 && f.Model.Receivers[0].IsDefault
                    && f.Model.Status.Contains("已将「备用高速端」设为默认接收端", StringComparison.Ordinal),
                    $"applying default receiver did not sync UI/status: {f.Model.Status}");

                // Delete receiver: Cancel keeps c2; Confirm revokes c2, clears default, removes row, and syncs EN wording cleanly.
                ConfirmWindow.Present = confirm =>
                {
                    Assert(confirm.Model.Title.Contains(f.Model.Receivers[0].TitleLine, StringComparison.Ordinal)
                        && confirm.Model.Message.Contains("默认接收端", StringComparison.Ordinal),
                        "delete receiver confirmation did not warn about default receiver");
                    return false;
                };
                InvokeButton(RowAction(c2, f.Model.DeleteReceiverCommand));
                Drain();
                Assert(f.RevokeCalls.Count == 0 && f.Model.Receivers.Any(r => r.ConnectorId == c2),
                    "cancelling delete receiver revoked the connector anyway");

                ConfirmWindow.Present = confirm =>
                {
                    confirm.Model.SubmitCommand.Execute(null);
                    Until(() => !confirm.Model.IsBusy);
                    return true;
                };
                InvokeButton(RowAction(c2, f.Model.DeleteReceiverCommand));
                Until(() => !f.Model.IsBusy && f.RevokeCalls.Count == 1 && !f.Model.Receivers.Any(r => r.ConnectorId == c2));
                Drain();
                Assert(f.AgentDefaultConnectorId is null && f.Model.DefaultConnectorId is null
                    && !f.Model.Receivers.Any(r => r.ConnectorId == c2),
                    "confirming delete receiver did not revoke connector or clear default setting");

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(list.IsVisible, "ReceiversList hidden after switching to English");
            }
            finally
            {
                window.Close();
                Drain();
            }

            // ConversationReceiverWindow marks default receiver and provides "使用默认接收端" one-click pick.
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            var projectId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            var c3 = f.AddExisting(f.Agent, "会话端一", @"D:\Work\C3", isOnline: true);
            var c4 = f.AddExisting(f.Agent, "会话默认端", @"D:\Work\C4", isOnline: true);
            f.GetConversationReceiverHandler = (_, mId, _) => new ConversationReceiverView
            {
                MembershipId = mId, Revision = 1, Automatic = false, ConnectorId = c3, Connectors = f.Connectors.Where(x => x.AgentId == f.Agent).ToArray()
            };
            using var picker = new ConversationReceiverPickerViewModel(f.Gateway, projectId, membershipId, null, "群 · 好友",
                () => true, defaultConnectorId: c4);
            var pickerWin = new ConversationReceiverWindow(null, picker) { ShowActivated = false };
            pickerWin.Show();
            try
            {
                Until(() => !picker.IsBusy && picker.Choices.Count > 1);
                var useDefaultBtn = (Button)pickerWin.ReceiverPanel.FindName("UseDefaultReceiverButton");
                Assert(useDefaultBtn.IsVisible && picker.Choices.Any(ch => ch.ConnectorId == c4 && ch.Label.Contains("默认", StringComparison.Ordinal)),
                    "ConversationReceiverWindow did not show default badge or UseDefaultReceiver button");
                useDefaultBtn.Command!.Execute(null);
                Drain();
                Assert(picker.Selected?.ConnectorId == c4 && !useDefaultBtn.IsVisible,
                    "UseDefaultReceiverButton did not select the friend's default receiver");
            }
            finally { pickerWin.Close(); }
        }
        finally
        {
            ConfirmWindow.Present = previousPresent;
            AppLocalization.Current.Apply(originalChoice);
            modelSettings.Close();
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate is null || predicate(match)))
            {
                return match;
            }

            if (FindVisualChild(child, predicate) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static CommandResult<T> Result<T>(T data) => new()
    {
        RequestId = "synthetic",
        CommandId = Guid.NewGuid(),
        Data = data
    };

    private static void Wait(Task task)
    {
        Until(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException("Synthetic friend receivers check timed out.");
            }

            Drain();
            Thread.Sleep(1);
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private static T[] Descendants<T>(DependencyObject root) where T : DependencyObject =>
        FindVisualChildren<T>(root, _ => true).ToArray();

    private static void SaveWindowScreenshot(Window window, string? screenshots, string fileName) =>
        ModelPickerWindowChecks.Save(window, screenshots, fileName);

    private sealed class CreateGroupDialogHost(CreateGroupViewModel createGroup)
    {
        public CreateGroupViewModel CreateGroup { get; } = createGroup;
        public ICommand CloseCreateGroupCommand { get; } = new RelayCommand(() => { });
    }

    private sealed class EditFriendDialogHost(
        EditFriendViewModel editFriend,
        FriendReceiversViewModel friendReceivers,
        FriendModelSettingsViewModel friendModelSettings)
    {
        public EditFriendViewModel EditFriend { get; } = editFriend;
        public FriendReceiversViewModel FriendReceivers { get; } = friendReceivers;
        public FriendModelSettingsViewModel FriendModelSettings { get; } = friendModelSettings;
        public ICommand CloseEditFriendCommand { get; } = new RelayCommand(() => { });
    }

    private sealed class Fixture : IDisposable
    {
        private int tokenSequence;

        public Guid Team { get; } = Guid.NewGuid();
        public Guid Agent { get; } = Guid.NewGuid();
        public Guid OtherAgent { get; } = Guid.NewGuid();
        public List<ConnectorView> Connectors { get; } = [];
        public IAdminService Admin { get; }
        public ServiceGateway Gateway { get; }
        public FriendReceiversViewModel Model { get; }
        public List<(Guid AgentId, string Key)> PairingCalls { get; } = [];
        public bool FailNextPairing;
        public bool ReturnNullTokenOnce;
        public TaskCompletionSource<ReceiverDirectoryView>? PendingBrowseResult;
        public bool FailNextBrowse;
        public Exception? BrowseExceptionOnce;
        public Func<Guid, ReceiverDirectoryVerifyQuery, ReceiverDirectoryVerifyView>? VerifyHandler;
        public Func<Guid, ReceiverDirectoryVerifyQuery, Task<ReceiverDirectoryVerifyView>>? VerifyTaskHandler;
        public Func<Guid, Guid, Guid?, ConversationReceiverView>? GetConversationReceiverHandler;
        public Func<Guid, Guid, Guid?, Task<ConversationReceiverView>>? GetConversationReceiverTaskHandler;
        public Func<Guid, SetConversationReceiverCommand, ConversationReceiverView>? SetConversationReceiverHandler;
        public Func<Guid, BranchSessionListView>? BranchSessionsHandler;
        public List<SetConversationReceiverCommand> SetConversationReceiverCommands { get; } = [];
        public Func<Guid, OpenDirectConversationCommand, ProjectView>? OpenDirectHandler;
        public List<CreateProjectWithInvitesCommand> CreatedProjects { get; } = [];
        public List<Guid> CreatedProjectTeams { get; } = [];
        public List<InviteProjectMembersCommand> InvitedMembers { get; } = [];
        public List<Guid> InvitedProjectIds { get; } = [];
        public List<Guid> RevokeCalls { get; } = [];
        public int AgentVersion = 1;
        public Guid? AgentDefaultConnectorId;
        public string? LastCopiedText;
        public int ConnectorsChangedCount;
        public int OpenDirectCalls;

        public Fixture()
        {
            Admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync))
                {
                    return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = Team, Name = "Synthetic Team", CreatedAt = DateTimeOffset.UtcNow }] });
                }

                if (method.Name == nameof(IAdminService.CreateTeamAsync))
                {
                    return Task.FromResult(Result(new TeamView { TeamId = Team, Name = "Synthetic Team", CreatedAt = DateTimeOffset.UtcNow }));
                }

                if (method.Name == nameof(IAdminService.GetArchivedProjectsAsync))
                {
                    return Task.FromResult(new ProjectsResult { Projects = [] });
                }

                if (method.Name == nameof(IAdminService.GetReceiverModelSettingsAsync))
                {
                    return Task.FromResult(new ReceiverModelSettingsView
                    {
                        ConnectorId = (Guid)args![0]!, ReceiverInstanceId = Guid.NewGuid(), Online = true,
                        Catalog = new ReceiverModelCatalog
                        {
                            Version = "synthetic",
                            Models = [new() { Provider = "openai", ModelId = "gpt-6.2-sol", ReasoningEfforts = ["low", "medium", "high", "xhigh"] }],
                            NativeDefault = new ReceiverNativeModelDefault { ModelId = "gpt-6.2-sol", ReasoningEffort = "high" }
                        }
                    });
                }

                if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                {
                    if (Connectors.Any(c => c.AgentId == Agent))
                    {
                        return Task.FromResult(new AgentsResult
                        {
                            Agents =
                            [
                                new AgentAdminView
                                {
                                    AgentId = Agent, TeamId = Team, Name = "配置好友", Role = "developer", Responsibilities = "",
                                    Permissions = [], Archived = false, DefaultConnectorId = AgentDefaultConnectorId, Version = AgentVersion
                                }
                            ]
                        });
                    }
                    return Task.FromResult(new AgentsResult { Agents = [] });
                }

                if (method.Name == nameof(IAdminService.UpdateAgentAsync))
                {
                    var command = (UpdateAgentCommand)args![1]!;
                    if (command.DefaultConnectorId is { } def)
                        AgentDefaultConnectorId = def == Guid.Empty ? null : def;
                    AgentVersion++;
                    return Task.FromResult(Result(new AgentAdminView
                    {
                        AgentId = (Guid)args[0]!, TeamId = Team, Name = "配置好友", Role = "developer", Responsibilities = "",
                        Permissions = [], Archived = false, DefaultConnectorId = AgentDefaultConnectorId, Version = AgentVersion
                    }));
                }

                if (method.Name == nameof(IAdminService.RevokeConnectorAsync))
                {
                    var id = (Guid)args![0]!;
                    RevokeCalls.Add(id);
                    var index = Connectors.FindIndex(c => c.ConnectorId == id);
                    if (index >= 0) Connectors[index] = Connectors[index] with { RevokedAt = DateTimeOffset.UtcNow };
                    if (AgentDefaultConnectorId == id) { AgentDefaultConnectorId = null; AgentVersion++; }
                    return Task.FromResult(Result(new OkResult { Ok = true }));
                }

                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                {
                    return Task.FromResult(new ConnectorsResult { Connectors = Connectors.ToArray() });
                }

                if (method.Name == nameof(IAdminService.IssueReceiverPairingAsync))
                {
                    var agentId = (Guid)args![0]!;
                    var key = ((CommandOptions)args[1]!).IdempotencyKey;
                    PairingCalls.Add((agentId, key));
                    if (FailNextPairing)
                    {
                        FailNextPairing = false;
                        return Task.FromException<CommandResult<IssueAccessTokenResult>>(new IOException("SYNTHETIC_PAIRING_FAILURE"));
                    }

                    if (ReturnNullTokenOnce)
                    {
                        ReturnNullTokenOnce = false;
                        return Task.FromResult(Result(new IssueAccessTokenResult
                        {
                            AccessTokenId = Guid.NewGuid(),
                            Token = null
                        }));
                    }

                    return Task.FromResult(Result(new IssueAccessTokenResult
                    {
                        AccessTokenId = Guid.NewGuid(),
                        Token = $"SYNTHETIC_PAIRING_TOKEN_{++tokenSequence}"
                    }));
                }

                if (method.Name == nameof(IAdminService.BrowseReceiverDirectoriesAsync))
                {
                    if (PendingBrowseResult is { } pending)
                    {
                        PendingBrowseResult = null;
                        return pending.Task;
                    }

                    if (BrowseExceptionOnce is { } browseEx)
                    {
                        BrowseExceptionOnce = null;
                        return Task.FromException<ReceiverDirectoryView>(browseEx);
                    }

                    if (FailNextBrowse)
                    {
                        FailNextBrowse = false;
                        return Task.FromResult(new ReceiverDirectoryView { State = "failed", ErrorCode = "receiver_offline" });
                    }

                    var query = (ReceiverDirectoryQuery)args![1]!;
                    var isRootLevel = !string.IsNullOrEmpty(query.AbsolutePath)
                        ? string.Equals(query.AbsolutePath, "/home/dev/work", StringComparison.Ordinal)
                            || string.Equals(query.AbsolutePath, "/home/dev", StringComparison.Ordinal)
                        : string.IsNullOrEmpty(query.RelativePath);
                    var entries = isRootLevel
                        ? new[]
                        {
                            new ReceiverDirectoryEntry { Name = "repo-a", RelativePath = "repo-a" },
                            new ReceiverDirectoryEntry { Name = "repo-b", RelativePath = "repo-b" }
                        }
                        : Array.Empty<ReceiverDirectoryEntry>();
                    return Task.FromResult(new ReceiverDirectoryView
                    {
                        State = "ready",
                        CanonicalPath = query.AbsolutePath,
                        Entries = entries
                    });
                }

                if (method.Name == nameof(IAdminService.VerifyReceiverDirectoryAsync))
                {
                    var connectorId = (Guid)args![0]!;
                    var query = (ReceiverDirectoryVerifyQuery)args[1]!;
                    if (VerifyTaskHandler is not null)
                    {
                        return VerifyTaskHandler(connectorId, query);
                    }
                    if (VerifyHandler is not null)
                    {
                        return Task.FromResult(VerifyHandler(connectorId, query));
                    }

                    return Task.FromResult(new ReceiverDirectoryVerifyView
                    {
                        State = "ready",
                        CanonicalPath = query.Path,
                        PathKind = "posix",
                        InBrowseRoots = false,
                        BrowseRoots = query.ExpectedBrowseRoots ?? Array.Empty<string>()
                    });
                }

                if (method.Name == nameof(IAdminService.CreateProjectWithInvitesAsync))
                {
                    var command = (CreateProjectWithInvitesCommand)args![1]!;
                    CreatedProjects.Add(command);
                    CreatedProjectTeams.Add((Guid)args[0]!);
                    return Task.FromResult(Result(new ProjectView
                    {
                        ProjectId = Guid.NewGuid(),
                        TeamId = Team,
                        Name = command.Name,
                        Repository = command.Repository,
                        DispatchPaused = false,
                        ReceiversLocked = command.LockReceivers,
                        ExecutionApproval = "not_required",
                        ReviewPolicy = "flexible",
                        Version = 1,
                        CreatedAt = DateTimeOffset.UtcNow
                    }));
                }

                if (method.Name == nameof(IAdminService.InviteProjectMembersAsync))
                {
                    var projectId = (Guid)args![0]!;
                    var command = (InviteProjectMembersCommand)args[1]!;
                    InvitedMembers.Add(command);
                    InvitedProjectIds.Add(projectId);
                    return Task.FromResult(Result(new ProjectMembersResult { ProjectId = projectId, Members = [] }));
                }

                if (method.Name == nameof(IAdminService.GetConversationReceiverAsync))
                {
                    var projectId = (Guid)args![0]!;
                    var membershipId = (Guid)args[1]!;
                    var branchId = (Guid?)args[2];
                    if (GetConversationReceiverTaskHandler is not null)
                    {
                        return GetConversationReceiverTaskHandler(projectId, membershipId, branchId);
                    }
                    if (GetConversationReceiverHandler is not null)
                    {
                        return Task.FromResult(GetConversationReceiverHandler(projectId, membershipId, branchId));
                    }

                    var first = Connectors.FirstOrDefault(item => item.AgentId == Agent);
                    return Task.FromResult(new ConversationReceiverView
                    {
                        MembershipId = membershipId,
                        Revision = 1,
                        Automatic = false,
                        ConnectorId = first?.ConnectorId,
                        Connectors = Connectors.Where(item => item.AgentId == Agent).ToArray(),
                        Reason = "locked"
                    });
                }

                if (method.Name == nameof(IAdminService.SetConversationReceiverAsync))
                {
                    var projectId = (Guid)args![0]!;
                    var command = (SetConversationReceiverCommand)args[1]!;
                    SetConversationReceiverCommands.Add(command);
                    if (SetConversationReceiverHandler is not null)
                    {
                        return Task.FromResult(Result(SetConversationReceiverHandler(projectId, command)));
                    }

                    return Task.FromResult(Result(GetConversationReceiverHandler is not null
                        ? GetConversationReceiverHandler(projectId, command.MembershipId, command.BranchId) with
                        {
                            Revision = command.ExpectedRevision + 1,
                            Automatic = command.Automatic,
                            ConnectorId = command.ConnectorId
                        }
                        : new ConversationReceiverView
                        {
                            MembershipId = command.MembershipId,
                            Revision = command.ExpectedRevision + 1,
                            Automatic = command.Automatic,
                            ConnectorId = command.ConnectorId,
                            Connectors = Connectors.Where(item => item.AgentId == Agent).ToArray()
                        }));
                }

                if (method.Name == nameof(IAdminService.GetBranchSessionsAsync))
                {
                    var id = (Guid)args![0]!;
                    return Task.FromResult(BranchSessionsHandler?.Invoke(id) ?? new BranchSessionListView
                    {
                        ProjectId = id,
                        Items = [],
                        UnsupportedMembershipIds = []
                    });
                }

                if (method.Name == nameof(IAdminService.OpenDirectConversationAsync))
                {
                    OpenDirectCalls++;
                    if (OpenDirectHandler is not null)
                    {
                        return Task.FromResult(Result(OpenDirectHandler((Guid)args![0]!, (OpenDirectConversationCommand)args[1]!)));
                    }
                    throw new InvalidOperationException("OpenDirectConversationAsync should not be invoked for new single-friend chats.");
                }

                throw new NotSupportedException(method.Name);
            });

            Gateway = new ServiceGateway(
                ModelSettingsServiceProxy.Make<IQueryService>((method, _) =>
                {
                    if (method.Name == nameof(IQueryService.GetProjectsAsync))
                    {
                        return Task.FromResult(new ProjectsResult { Projects = [] });
                    }

                    throw new NotSupportedException(method.Name);
                }),
                ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                Admin,
                ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

            Model = new FriendReceiversViewModel(
                Gateway,
                onConnectorsChanged: () =>
                {
                    ConnectorsChangedCount++;
                    return Task.CompletedTask;
                },
                copyToClipboard: value =>
                {
                    LastCopiedText = value;
                    return true;
                });
        }

        public Guid AddExisting(
            Guid agentId,
            string? displayName,
            string? workspaceRoot,
            bool? isOnline,
            string? harnessName = null,
            int activeTokens = 1,
            DateTimeOffset? lastSeen = null,
            DateTimeOffset? revokedAt = null,
            string? pathKind = null,
            IReadOnlyList<string>? browseRoots = null,
            string? deviceFingerprint = null,
            bool receiverPending = false,
            bool? canInvite = null)
        {
            var id = Guid.NewGuid();
            Connectors.Add(new ConnectorView
            {
                ConnectorId = id,
                AgentId = agentId,
                EntryType = "receiver",
                HarnessName = harnessName,
                DisplayName = displayName,
                LocalWorkspaceRoot = workspaceRoot,
                ReceiverDefaultWorkspace = workspaceRoot,
                ReceiverPathKind = pathKind,
                ReceiverBrowseRoots = browseRoots ?? Array.Empty<string>(),
                ReceiverDeviceFingerprint = deviceFingerprint,
                IsReceiverOnline = isOnline,
                ReceiverPending = receiverPending,
                CanInvite = canInvite,
                ProjectAllowlist = [],
                Capabilities = ["http"],
                ActiveTokenCount = activeTokens,
                LastSeenAt = lastSeen,
                RevokedAt = revokedAt
            });
            return id;
        }

        public void Dispose() => Model.Close();
    }
}
