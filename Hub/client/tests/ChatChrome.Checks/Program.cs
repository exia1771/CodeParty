using System.Collections.ObjectModel;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Receivers;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--wifi-bridge-only")) return WifiBridgeChecks.RunAsync(args).GetAwaiter().GetResult();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml")
        });
        if (args.Contains("--shell-render-perf")) return ConversationBranchChecks.RunShellRender(args);
        if (args.Contains("--live-activity-perf"))
            return LiveActivityCheck.Run(args);
        if (args.Contains("--switch-benchmark")) return SwitchBenchmark.Run();
        if (args.Contains("--real-switch-benchmark")) return RealSwitchBenchmark.Run();
        if (args.Contains("--new-session-latency-only")) return NewSessionLatencyChecks.Run(assertBudgets: true, includeBranch: true, includeRail: false);
        if (args.Contains("--new-session-rail-only")) return NewSessionLatencyChecks.Run(assertBudgets: true, includeBranch: false, includeRail: true);
        if (args.Contains("--new-group-draft-only")) return NewSessionLatencyChecks.Run(assertBudgets: false, includeBranch: false, includeRail: true, deferInitialBranch: true);
        if (args.Contains("--new-session-latency-measure")) return NewSessionLatencyChecks.Run(assertBudgets: false, includeBranch: true, includeRail: true);
        if (args.Contains("--composer-perf")) return ComposerBenchmark.Run();
        if (args.Contains("--long-chat-perf")) return LongChatBenchmark.Run();
        if (args.Contains("--long-chat-profile")) return LongChatBenchmark.Run(profile: true);
        if (args.Contains("--reply-perf")) return ReplyPerfBenchmark.Run();
        if (args.Contains("--reply-profile")) return ReplyPerfBenchmark.Run(profile: true);
        var outputIndex = Array.IndexOf(args, "--screenshots");
        var output = outputIndex >= 0 && outputIndex + 1 < args.Length ? args[outputIndex + 1] : null;
        if (output is not null) Directory.CreateDirectory(output);
        var errors = new BindingErrors();
        PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        try
        {
            if (args.Contains("--member-detail-only"))
            {
                ConversationBranchChecks.RunMemberDetail(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-activity-only"))
            {
                ConversationBranchChecks.RunMemberActivity(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-hover-only"))
            {
                ConversationBranchChecks.RunMemberHoverOnly();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--running-indicator-only"))
            {
                ConversationBranchChecks.RunRunningIndicator(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-body-only"))
            {
                ChatRedesignPhase1Checks.CheckBodyFolding(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-summary-only"))
            {
                ChatRedesignPhase1Checks.CheckActivityOnlySingleLineSummary(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-compaction-only"))
            {
                ActivityFlyoutBadgeChecks.CheckCompactionMetric(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--popup-escape-only"))
            {
                PopupEscapeChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-flyout-badges-only"))
            {
                ActivityFlyoutBadgeChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--status-popup-real-mouse-only"))
            {
                StatusPopupRealMouseChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--flat-replies-only"))
            {
                FlatTimelineDeliveryChecks.Run();
                FlatReplyPopupChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--message-fold-lines-only"))
            {
                MessageFoldLinesChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--thread-blocks-only"))
            {
                UserThreadChecks.CheckThreadBlocks(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--user-threads-only"))
            {
                UserThreadChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--tail-activity-order-only"))
            {
                ChatListModeChecks.CheckThreadChronology();
                ChatTailActivityOrderChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--chat-redesign-phase1-only"))
            {
                ChatRedesignPhase1Checks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--reply-quote-only"))
            {
                ReplyQuoteChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--composer-usage-only"))
            {
                ComposerUsageChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--composer-experience-only"))
            {
                ComposerExperienceChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--composer-review-only"))
            {
                ComposerReviewChecks.Run(output);
                ConversationBranchChecks.CheckMentionPicker();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--emoji-layout-case"))
            {
                var caseIndex = int.Parse(args[Array.IndexOf(args, "--emoji-layout-case") + 1]);
                WindowComposerChecks.CheckEmojiLayoutStress(output, caseIndex);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--emoji-layout-only"))
            {
                WindowComposerChecks.CheckEmojiLayoutStress(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--dual-rail-only"))
            {
                DualRailChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--file-fold-only"))
            {
                FileFoldChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--mention-picker-only"))
            {
                ConversationBranchChecks.CheckMentionPicker();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--history-switch-only"))
            {
                ChatSwitchCoverChecks.Run(output);
                ChatLinkSwitchChecks.Run();
                ChatHistoryHostChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--composer-state-only"))
            {
                ComposerStateChecks.Run();
                return 0;
            }
            if (args.Contains("--message-basics-only"))
            {
                CheckThread(output);
                MarkdownChatChecks.Run(output);
                ReplyQuoteChecks.Run(output);
                ChatHistoryHostChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--bubble-layout-only"))
            {
                BubbleLayoutChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--bubble-transition-only"))
            {
                BubbleTransitionChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--timeline-window-only"))
            {
                ChatListModeChecks.CheckRenderWindow();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--list-mode-only"))
            {
                ChatListModeChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--bubble-layout-perf")) return BubbleLayoutChecks.RunBenchmark();
            if (args.Contains("--receiver-event-retry-only"))
            {
                ReceiverEventRetryChecks.Run();
                return 0;
            }
            if (args.Contains("--location-only"))
            {
                ConversationLocationChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--ui-phase2-navigation-only"))
            {
                UiPhase2NavigationChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--ui-phase2-cards-only"))
            {
                UiPhase2CardChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--approval-runs-only"))
            {
                ApprovalRunChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--remote-latency-only"))
            {
                RemoteLatencyChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--server-connection-only"))
            {
                ServerConnectionChecks.Run();
                UiStateChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--branch-draft-only"))
            {
                BranchDraftChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--snapshot-refresh-only"))
            {
                ChatRedesignPhase1Checks.CheckSnapshotIncrementalContinuationAndHistoryEdge();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                Console.WriteLine("PASS: snapshot cursors, report detail budget and older history navigation");
                return 0;
            }
            if (args.Contains("--context-ring-only"))
            {
                UiPhase1Checks.CheckContextRing();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--navigator-only"))
            {
                UiPhase1Checks.CheckNavigator(output);
                UserThreadChecks.CheckMessageMarkers(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--ui-phase1-only"))
            {
                UiPhase1Checks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--usage-overview-only"))
            {
                UsageOverviewChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--ui-v9-only"))
            {
                UiV9Checks.Run(output);
                RoleManagementChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--role-management-only"))
            {
                RoleManagementChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--settings-usability-only"))
            {
                SettingsUsabilityChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--dropdown-style-only"))
            {
                DropdownStyleChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--approval-only"))
            {
                InteractionApprovalChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--approval-scope-entry-only"))
            {
                ApprovalScopeEntryChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--pending-browse-send-only"))
            {
                PendingBrowseSendChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-picker-save-only"))
            {
                ModelPickerWindowChecks.CheckAutoSaveOnDismissInDirectAndGroupWindows(output);
                ConversationBranchChecks.CheckModelPicker(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-picker-state-only"))
            {
                ModelPickerWindowChecks.CheckOnDemandCatalogRefresh();
                ModelPickerWindowChecks.CheckActualModelsNoDuplicateFailureAndUnstartedMismatch();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-picker-perf-only"))
            {
                ModelPickerWindowChecks.RunTrackVisualAcceptance(null, measure: true);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-picker-track-only"))
            {
                ModelPickerWindowChecks.RunTrackVisualAcceptance(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-picker-window-only"))
            {
                ModelPickerWindowChecks.Run(output);
                ModelSpeedChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--model-speed-only"))
            {
                ModelSpeedChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--bubble-tint-only"))
            {
                BubbleTintChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-model-only"))
            {
                MemberModelMenuChecks.Run(output);
                ModelProviderChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--search-only"))
            {
                ConversationSearchChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--background-only")) { BackgroundTasksChecks.Run(output); Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages)); return 0; }
            if (args.Contains("--branch-manager-only"))
            {
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                ConversationBranchChecks.CheckBranches(output);
                ConversationBranchChecks.CheckPinned(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--branch-surfaces-only"))
            {
                ConversationBranchChecks.CheckBranchPreview();
                ConversationBranchChecks.CheckSurfaceModes(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--branch-window-lifetime-only"))
            {
                ConversationBranchChecks.CheckWindowLifetime();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--permission-menu-only"))
            {
                ConversationBranchChecks.RunPermissionMenu(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--branch-end-empty-race-only"))
            {
                ConversationBranchChecks.RunEndSwitchToNewEmptyBranchRace(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--side-question-only"))
            {
                ConversationBranchChecks.CheckSideQuestions(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-route-entry-only"))
            {
                ConversationBranchChecks.RunMemberRouteEntryReview(verifyModelEvent: true);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-sessions-only"))
            {
                ConversationBranchChecks.RunMemberSessions(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--branches-only"))
            {
                ConversationBranchChecks.Run(output);
                GroupNotificationChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--group-avatar-only"))
            {
                GroupAvatarChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--window-composer-only")) { WindowComposerChecks.Run(output); Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages)); return 0; }
            if (args.Contains("--member-removal-only"))
            {
                ConversationBranchChecks.RunMemberRemoval();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--staged-attachment-send-only")) { StagedAttachmentSendChecks.Run(); return 0; }
            if (args.Contains("--flat-shell-only"))
            {
                FlatShellChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--trace-shade-only"))
            {
                TraceShadeChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--trace-shade-real-mouse-only"))
            {
                TraceShadeChecks.Run(output, useSystemMouse: true);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--extensions-only"))
            {
                ConversationExtensionChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-only-thoughts") || args.Contains("--message-thoughts-only"))
            {
                CheckActivityOnlyThoughts(output);
                if (!args.Contains("--message-thoughts-only")) WorkPanelChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--runtime-card-only"))
            {
                MemberRuntimeCardChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--member-turn-history-only"))
            {
                MemberTurnHistoryChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--receiver-cost-only"))
            {
                ReceiverCostChecks.Run(output);
                MemberRuntimeCardChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--liquid-preview-only"))
            {
                var directory = output ?? throw new InvalidOperationException("--liquid-preview-only needs --screenshots <folder>");
                WorkPanelChecks.LiquidPreviewRun(directory);
                ConversationBranchChecks.LiquidPreviewRun(directory);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--glass-only"))
            {
                GlassEffectsChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--font-appearance-only"))
            {
                FontAppearanceChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--overview-only"))
            {
                OverviewRingChecks.Run(output);
                WorkPanelChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--overview-tiles-only"))
            {
                WorkPanelChecks.CheckOverviewTiles(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--overview-layout-only"))
            {
                OverviewRingChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--work-updates-only"))
            {
                WorkPanelChecks.CheckWorkUpdates();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--work-only"))
            {
                WorkPanelChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-bar-only"))
            {
                WorkPanelChecks.CheckMemberProjectionAndSessionFeedback();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--rail-hover-only"))
            {
                RailAvatarChecks.RunHover(output, args.Contains("--rail-real-mouse"));
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--friend-menu-only"))
            {
                FriendConversationMenuChecks.Run();
                SecondaryWindowsChecks.CheckFriendsDialog(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--rail-only"))
            {
                CheckRail(output);
                RailAvatarChecks.Run(output);
                FriendConversationMenuChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--quota-only"))
            {
                FriendLifetimeCostChecks.Run(output);
                FriendQuotaChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--priority-only"))
            {
                ConversationBranchChecks.RunPriorityRepro();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-regression-stable-only"))
            {
                ConversationBranchChecks.RunScrollRegressionStable();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-regression-pending-only"))
            {
                ConversationBranchChecks.RunScrollRegressionPending();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-regression-event-only"))
            {
                ConversationBranchChecks.RunScrollRegressionEventOnly();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-regression-folded-only"))
            {
                ConversationBranchChecks.RunScrollRegressionFoldedOnly();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-regression-only"))
            {
                ConversationBranchChecks.RunScrollRegression();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            var repeatArg = args.FirstOrDefault(a => a.StartsWith("--repeat=", StringComparison.OrdinalIgnoreCase));
            var repeatCount = repeatArg is not null && int.TryParse(repeatArg[9..], out var parsedRepeat) && parsedRepeat > 0 ? parsedRepeat : 1;
            if (args.Contains("--scroll-semantics-prepend-only"))
            {
                ScrollSemanticsAcceptanceChecks.RunPrependOnly(repeatCount);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-semantics-tail-activity-only"))
            {
                ScrollSemanticsAcceptanceChecks.RunTailActivityOnly(repeatCount);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--scroll-semantics-acceptance-only"))
            {
                ScrollSemanticsAcceptanceChecks.RunAll(repeatCount);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--long-chat-pageup-only"))
            {
                LongChatPageUpChecks.Run(repeatCount);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--turn-controls-only"))
            {
                ReceiverTurnControlsChecks.Run(output);
            TurnProgressChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--interaction-forms-only"))
            {
                InteractionFormChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--clone-only") || args.Contains("--clone-window-only"))
            {
                if (args.Contains("--clone-only")) FriendCloneChecks.Run(output);
                else FriendCloneChecks.RunWindow(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--usage-quota-view-only"))
            {
                UsageDashboardChecks.CheckQuotaView(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--usage-dashboard-only") || args.Contains("--usage-only"))
            {
                UsageDashboardChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--client-update-only"))
            {
                ClientUpdateChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--live-update-manifest-only"))
            {
                var expectedIndex = Array.IndexOf(args, "--expected-update-version");
                var expectedVersion = expectedIndex >= 0 && expectedIndex + 1 < args.Length ? args[expectedIndex + 1] : null;
                ClientUpdateChecks.RunLiveOfficialManifest(expectedVersion);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--friend-model-only"))
            {
                FriendModelSettingsChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--remote-picker-only"))
            {
                RemoteDirectoryPickerChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--friend-receivers-only"))
            {
                FriendReceiversChecks.Run(output);
                FriendModelSettingsChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--create-popup-only"))
            {
                PopupCardPlacementChecks.Run();
                PopupMotionChecks.Run();
                SecondaryWindowsChecks.CheckCreateGroupDialog(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--friends-popup-only"))
            {
                SecondaryWindowsChecks.CheckFriendsDialog(output, popup: true, measureEntrance: args.Contains("--measure-entrance"));
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--secondary-windows-only"))
            {
                SecondaryWindowsChecks.Run(output);
                ReceiverMemoryChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--memory-only"))
            {
                ReceiverMemoryChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--web-preview-only"))
            {
                WebPreviewChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--browser-preview-only"))
            {
                WebPreviewChecks.RunBrowserPreviewOnly(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--browser-preview-interaction-only"))
            {
                var scratch = Directory.CreateTempSubdirectory("hh-browser-interaction-checks-").FullName;
                BrowserPreviewInteractionChecks.Run(scratch, output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--web-draft-only"))
            {
                LiveWebDraftChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--key-vault-only"))
            {
                KeyVaultChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--decision-only"))
            {
                DecisionChecks.Run(output);
                DecisionDeleteChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--decision-delete-only"))
            {
                DecisionDeleteChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--localization-only"))
            {
                LocalizationChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--turn-progress-only"))
            {
                TurnProgressChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--activity-timer-perf-only"))
            {
                var repeat = 1;
                foreach (var arg in args)
                {
                    if (arg.StartsWith("--repeat=", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(arg["--repeat=".Length..], out var parsed))
                        repeat = Math.Max(1, parsed);
                }
                ActivityTimerPerfChecks.Run(repeat);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--mention-attention-only"))
            {
                MentionAttentionChecks.Run();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--group-management-only"))
            {
                SecondaryWindowsChecks.CheckGroupManagement(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--chat-window-edit-only"))
            {
                ChatWindowEditChecks.Run(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--friend-editor-window-only"))
            {
                ChatWindowEditChecks.RunFriendEditor(output, args.Contains("--avatar-real-mouse"));
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--quick-settings-only"))
            {
                ChatWindowEditChecks.RunQuickSettings(output, args.Contains("--quick-settings-real-mouse"));
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--shared-window-mouse-only"))
            {
                ChatWindowEditChecks.RunSharedMouse(output);
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            if (args.Contains("--shared-window-owner-only"))
            {
                ChatWindowEditChecks.RunSharedWindows();
                Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
                return 0;
            }
            CheckStatus(output);
            GroupNotificationChecks.Run(output);
            FriendReceiversChecks.Run(output);
            FriendModelSettingsChecks.Run(output);
            ConversationExtensionChecks.Run(output);
            FriendConversationMenuChecks.Run();
            ReceiverCostChecks.Run(output);
            MemberTurnHistoryChecks.Run(output);
            ComposerUsageChecks.Run(output);
            MemberRuntimeCardChecks.Run(output);
            FriendLifetimeCostChecks.Run(output);
            FriendQuotaChecks.Run(output);
            OverviewRingChecks.Run(output);
            WorkPanelChecks.Run(output);
            FileFoldChecks.Run();
            BackgroundTasksChecks.Run(output);
            InteractionApprovalChecks.Run(output);
            InteractionFormChecks.Run(output);
            ChatSwitchCoverChecks.Run(output);
            ChatLinkSwitchChecks.Run();
            ChatHistoryHostChecks.Run();
            ConversationSearchChecks.Run(output);
            ConversationLocationChecks.Run(output);
            MemberModelMenuChecks.Run(output);
            ModelProviderChecks.Run();
            PendingBrowseSendChecks.Run();
            RemoteLatencyChecks.Run();
            ReceiverTurnControlsChecks.Run(output);
            TurnProgressChecks.Run();
            ActivityTimerPerfChecks.Run();
            CheckThread(output);
            MarkdownChatChecks.Run(output);
            ReplyQuoteChecks.Run();
            CheckRail(output);
            RailAvatarChecks.Run(output);
            CheckActivityOnlyThoughts(output);
            FlatShellChecks.Run(output);
            TraceShadeChecks.Run(output);
            MentionAttentionChecks.Run();
            ChatWindowEditChecks.Run(output);
            WindowComposerChecks.Run(output);
            StagedAttachmentSendChecks.Run();
            ComposerReviewChecks.Run();
            ConversationBranchChecks.Run(output);
            ConversationBranchChecks.RunRunningIndicator(output);
            ConversationBranchChecks.RunPriorityRepro();
            FriendCloneChecks.Run(output);
            UsageDashboardChecks.Run(output);
            UsageDashboardChecks.CheckQuotaView(output);
            SecondaryWindowsChecks.Run(output);
            ReceiverMemoryChecks.Run(output);
            WebPreviewChecks.Run(output);
            LiveWebDraftChecks.Run(output);
            ServerConnectionChecks.Run();
            KeyVaultChecks.Run(output);
            DecisionChecks.Run(output);
            DecisionDeleteChecks.Run(output);
            LocalizationChecks.Run(output);
            UiStateChecks.Run();
            ClientUpdateChecks.Run(output);
            SettingsUsabilityChecks.Run(output);
            Assert(errors.Messages.Count == 0, "WPF binding errors: " + string.Join(" | ", errors.Messages));
            Console.WriteLine("PASS: group notification toggle, direct status updates, private/group thinking visibility, full-row rail hit targets, UIA actions and thoughts confined to activity");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void CheckStatus(string? output)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        Assert(member.ChatStatusText == "状态未知" && member.ChatStatusState is null, "unknown friend must not claim online");
        member.UpdateConnection(0, null, false);
        Assert(member.ChatStatusText == "未接入", "unconfigured connection must stay explicit");
        member.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        var group = new GroupViewModel("合成好友", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel())
        { IsDirect = true, DirectAgentId = member.AgentId };
        group.Append(new MessageItemViewModel(null, "这是一段固定测试消息，请检查局部选择与聊天布局。", DateTimeOffset.Now));
        group.Append(new MessageItemViewModel(member, "可以拖选这段回复中的部分文字。\n@合成好友 和 `inline code` 保持原有格式。", DateTimeOffset.Now)
        {
            CodeBlock = "var message = \"固定合成示例\";\nConsole.WriteLine(message);",
            CodeLanguage = "csharp"
        });
        group.Append(new MessageItemViewModel(member, "短句", DateTimeOffset.Now));
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 600);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            var statusCase = 0;
            foreach (var (activity, error, status, activeTurn, expected, state) in new[]
            {
                (ReceiverActivities.Responding, (string?)null, ReceiverStatuses.Live, (ReceiverActiveTurn?)null, "处理中 · 原生进展未确认", ConnectionState.Busy),
                (ReceiverActivities.Responding, (string?)null, ReceiverStatuses.Live, new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "e" + new string('0', 32), StartedAt = DateTimeOffset.UtcNow.AddSeconds(-5), NativeProgressAt = DateTimeOffset.UtcNow.AddSeconds(-2) }, "工作中", ConnectionState.Busy),
                (ReceiverActivities.WaitingUser, (string?)null, ReceiverStatuses.Live, (ReceiverActiveTurn?)null, "等你决定", ConnectionState.WaitingUser),
                (ReceiverActivities.Responding, ReceiverErrorCodes.AgentUpstreamUnavailable, ReceiverStatuses.Live, (ReceiverActiveTurn?)null, "连不上服务，重试中", ConnectionState.WaitingUser),
                (ReceiverActivities.Blocked, ReceiverErrorCodes.AgentStartFailed, ReceiverStatuses.Live, (ReceiverActiveTurn?)null, "接入受阻", ConnectionState.Blocked),
                (ReceiverActivities.Idle, (string?)null, ReceiverStatuses.Expired, (ReceiverActiveTurn?)null, "失联", ConnectionState.Lost),
                (ReceiverActivities.Idle, (string?)null, ReceiverStatuses.Live, (ReceiverActiveTurn?)null, "在线", ConnectionState.Ready)
            })
            {
                member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = status, Session = ReceiverSessionStates.Ready, Activity = activity,
                    ActiveTurn = activeTurn,
                    ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
                    Error = error is null ? null : new ReceiverError { Code = error, At = DateTimeOffset.UtcNow }
                }, true, DateTimeOffset.UtcNow));
                group.Thinking.Update([member]);
                Drain();
                Assert(member.ChatStatusText == expected, "friend receiver status disagreed: " + expected);
                Assert(member.ChatStatusState == state, "member connection state disagrees with " + expected);
                Assert(view.FindName("ActivityBar") is null, "retired bottom ActivityBar remained in ChatView");
                var row = group.Activity.AllRows.Single(item => ReferenceEquals(item.Member, member));
                Assert(row.TurnAction is null && row.LiveActivity?.HasTurn != true,
                    "private status-only fixture invented a stop/resume target");
                var dpi = VisualTreeHelper.GetDpi(view);
                Console.WriteLine($"PRIVATE STATUS case={statusCase}; member={expected}; pill={row.Status}; stopVisible={row.HasTurn}; DPI={dpi.PixelsPerInchX:F0}x{dpi.PixelsPerInchY:F0}");
                Save(window, output, $"private-status-{statusCase++}.png");
            }
            Assert(view.FindName("DirectStatusLine") is null
                && view.FindName("DirectStatusDot") is null
                && view.FindName("DirectStatusText") is null,
                "redundant direct status controls remained in ChatView header");
            Assert(view.FindName("BranchHeaderLine") is null && view.FindName("BranchUnreadBadge") is null,
                "retired branch header line or unread badge remained");
            var mine = Descendants<SelectableMessage>(view).Single(item => item.Name == "BodyText" && item.DataContext is MessageItemViewModel { IsMine: true });
            // Phase 1 outgoing bubble uses soft-green Brush.Bubble.Mine with dark readable Brush.Bubble.MineText (no inverted Palette.Mine).
            var expectedForeground = (Brush)mine.FindResource("Brush.Bubble.MineText");
            Assert(Equals(mine.Foreground, expectedForeground),
                "outgoing message did not take Brush.Bubble.MineText foreground");
            var shortBody = Descendants<SelectableMessage>(view).Single(item => item.Name == "BodyText" && item.DataContext is MessageItemViewModel { Body: "短句" });
            Assert(shortBody.ActualWidth < 100, "short main-chat text stretched across the conversation");
            CheckMessageRow(mine);
            Save(window, output, "chat-private.png");
            foreach (var palette in new[] { "Dark", "HighContrast", "Light" })
            {
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                });
                Drain();
                var paletteForeground = (Brush)mine.FindResource("Brush.Bubble.MineText");
                Assert(Equals(mine.Foreground, paletteForeground),
                    "outgoing text did not follow " + palette + " palette");
                if (palette == "Dark") Save(window, output, "chat-private-dark.png");
            }
        }
        finally { group.Thinking.Reset(); window.Close(); }

        var publicGroup = new GroupViewModel("合成群聊", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel());
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1)
        }, true, DateTimeOffset.UtcNow));
        publicGroup.Thinking.Update([member]);
        view = new ChatView { DataContext = new ChatFixture(publicGroup) };
        window = Show(view, 760, 600);
        Assert(view.FindName("ActivityBar") is null && !Descendants<FriendActivityBubbleView>(view).Any()
            && publicGroup.Activity.AllRows.Any(row => row.LiveActivity?.Member == member),
            "working friend did not move to the member row");
        Assert(view.FindName("DirectStatusLine") is null && view.FindName("BranchHeaderLine") is null
            && view.FindName("BranchUnreadBadge") is null,
            "header kept removed direct status, retired branch line, or unread badge");
        publicGroup.Thinking.Reset();
        window.Close();
    }

    /// <summary>
    /// 2026-11-02: threads unfold inline. Replies are indented bubbles inside the root's own timeline row, 回复 on a
    /// reply answers inside the same thread (never the main timeline), and folding hides them again.
    /// </summary>
    private static void CheckThread(string? output)
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var root = new MessageItemViewModel(friend, "固定话题原消息", DateTimeOffset.Now) { MessageId = Guid.NewGuid(), ReplyCount = 3 };
        group.FlatMessageTimeline = true;
        group.Append(root);
        // This fixture has the same replies in the timeline and the open conversation.
        group.ThreadOpener = _ => Task.CompletedTask;
        group.Thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var parent = root.MessageId;
        var shortReply = new MessageItemViewModel(friend, "短句", DateTimeOffset.Now) { MessageId = Guid.NewGuid(), ParentMessageId = parent, SupportsReply = false };
        group.Thread.Append(shortReply);
        group.Thread.Append(new MessageItemViewModel(friend, string.Concat(Enumerable.Repeat("固定长句应该在话题里自动换行。", 12)), DateTimeOffset.Now)
            { MessageId = Guid.NewGuid(), ParentMessageId = parent, SupportsReply = false });
        group.Thread.Append(new MessageItemViewModel(null, "我的回复", DateTimeOffset.Now) { MessageId = Guid.NewGuid(), ParentMessageId = parent, SupportsReply = false });
        foreach (var reply in group.Thread.Replies.OfType<MessageItemViewModel>()) group.Append(reply);
        Assert(group.ChatItems.OfType<MessageItemViewModel>().Count() == 4,
            "a reply shared with the thread was missing or appeared twice");
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 560, 960);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            Drain();
            var bodies = Descendants<SelectableMessage>(view).ToArray();
            var rootBody = bodies.Single(item => item.Name == "BodyText" && ReferenceEquals(item.DataContext, root));
            var shortBody = bodies.Single(item => item.Name == "BodyText" && ReferenceEquals(item.DataContext, shortReply));
            Assert(Descendants<Button>(view).Any(b => b.Name == "ReplyThreadEntry" && b.IsVisible),
                "the root lacks a reply preview entry");
            Assert(shortBody.TranslatePoint(new Point(), view).Y > rootBody.TranslatePoint(new Point(), view).Y
                && Math.Abs(shortBody.TranslatePoint(new Point(), view).X - rootBody.TranslatePoint(new Point(), view).X) <= 6,
                "Phase 1 flat reply should sit cleanly below its root without legacy nested indentation");
            Assert(shortBody.ActualWidth < 100, "short reply text stretched across the conversation");
            var longBody = bodies.Single(item => item.Name == "BodyText" && item.DataContext is MessageItemViewModel message && message.Body.Length > 100);
            Assert(longBody.ActualWidth < view.ActualWidth - 60 && longBody.ActualHeight > 60, "long reply escaped the viewport instead of wrapping");
            var mine = bodies.Single(item => item.Name == "BodyText" && item.DataContext is MessageItemViewModel { IsMine: true });
            Assert(Equals(mine.Foreground, mine.FindResource("Brush.Bubble.MineText")),
                "my reply did not take Phase 1 Brush.Bubble.MineText foreground");
            CheckMessageRow(mine);
            CheckMessageRow(shortBody);
            Save(window, output, "chat-thread.png");

            // A reply keeps both identities while appearing once in the conversation.
            var mainCount = group.Items.OfType<MessageItemViewModel>().Count();
            group.ReplyCommand.Execute(shortReply);
            Assert(ReferenceEquals(group.ReplyTarget, shortReply) && group.ReplyPreview is not null, "回复 did not quote the chosen reply");
            Drain();
            Save(window, output, "chat-thread-replying.png");
            group.Draft = "固定话题内回复";
            group.SendCommand.Execute(null);
            Drain();
            var sent = group.Items.OfType<MessageItemViewModel>().Last();
            Assert(group.Items.OfType<MessageItemViewModel>().Count() == mainCount + 1
                && group.ChatItems.Count(item => ReferenceEquals(item, sent)) == 1 && sent.Body == "固定话题内回复"
                && sent.ReplyToMessageId == shortReply.MessageId && sent.ParentMessageId == parent && group.ReplyTarget is null && group.Draft.Length == 0,
                "answering a reply did not stay inside its thread");

            group.CloseThreadCommand.Execute(null);
            Drain();
            Assert(group.ChatItems.Contains(shortReply) && group.ChatItems.Contains(sent),
                "closing the preview removed timeline messages");
        }
        finally { window.Close(); }
    }

    private static void CheckRail(string? output)
    {
        foreach (var expanded in new[] { true, false })
        {
            var fixture = new RailFixture { IsRailExpanded = expanded };
            var rail = new GroupRail { DataContext = fixture };
            var window = Show(rail, expanded ? 320 : 96, 700);
            try
            {
                var add = (Button)rail.FindName("AddAction");
                var discover = (Button)rail.FindName("DiscoverAction");
                var settings = (ToggleButton)rail.FindName("SettingsAction");
                var cards = Descendants<HarnessHub.Client.Controls.GlassCard>(rail).ToArray();
                Assert(cards.All(card => !card.IsAncestorOf(add) && !card.IsAncestorOf(settings)),
                    "bottom actions must not retain the old floating card background");
                Assert(Descendants<Rectangle>(rail).Any(line => line.Height == 1 && line.Width is >= 16 and <= 40),
                    "rail actions need a short divider above them");
                Assert(Math.Abs(((Border)rail.Content).ActualWidth - 72) < 1, "the avatar track must remain 72 DIP in both states");
                foreach (ButtonBase action in new ButtonBase[] { discover, add, settings })
                {
                    Assert(action.ActualWidth >= 40 && action.ActualHeight >= 38, "rail action lost its keyboard/pointer target");
                    var hit = action.InputHitTest(new Point(action.ActualWidth - 12, action.ActualHeight / 2)) as DependencyObject;
                    Assert(hit is not null && IsWithin(hit, action), "rail label/right edge is outside button hit target");
                    Assert(action.Focusable, "rail action lost keyboard focus");
                }
                ((IInvokeProvider)new ButtonAutomationPeer(add).GetPattern(PatternInterface.Invoke)).Invoke();
                ((IInvokeProvider)new ButtonAutomationPeer(discover).GetPattern(PatternInterface.Invoke)).Invoke();
                ((IToggleProvider)new ToggleButtonAutomationPeer(settings).GetPattern(PatternInterface.Toggle)).Toggle();
                Drain();
                Assert(fixture.AddCount == 1 && fixture.DiscoverCount == 1 && fixture.IsSettingsOpen, "rail UIA action did not execute");
                Save(window, output, expanded ? "rail-expanded.png" : "rail-collapsed.png");
            }
            finally { window.Close(); }
        }
    }

    private static void CheckActivityOnlyThoughts(string? output)
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var reads = 0;
        MessageThoughtViewModel LegacyThought(Guid id) => new(id, new MessageThoughtSummary
        {
            MessageId = id, CharCount = 4, Truncated = false, UpdatedAt = DateTimeOffset.UtcNow
        }, messageId =>
        {
            reads++;
            return Task.FromResult(new MessageThoughtView
            {
                MessageId = messageId, Text = "固定合成文字", Truncated = false, UpdatedAt = DateTimeOffset.UtcNow
            });
        });
        var root = new MessageItemViewModel(friend, "固定话题原消息", DateTimeOffset.Now)
        {
            MessageId = Guid.NewGuid(), ReplyCount = 1
        };
        root.Thought = LegacyThought(root.MessageId.Value);
        group.Append(root);
        group.ThreadOpener = _ => Task.CompletedTask;
        group.Thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var reply = new MessageItemViewModel(friend, "固定话题回复", DateTimeOffset.Now)
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, SupportsReply = false
        };
        reply.Thought = LegacyThought(reply.MessageId.Value);
        group.Thread.Append(reply);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 600, 700);
        try
        {
            Assert(Descendants<SelectableMessage>(view).Count(body => body.Name == "BodyText") >= 2, "root and thread reply did not render");
            Assert(!Descendants<ThoughtFold>(view).Any(), "message or thread reply still renders a thought fold");
            Assert(!Descendants<ContentControl>(view).Any(control => control.Content is MessageThoughtViewModel), "legacy thoughts still enter the chat visual tree");
            foreach (var message in new[] { root, reply })
            {
                Assert(!message.AccessibleText.Contains("思考过程", StringComparison.Ordinal), "chat accessibility still offers the removed thought entry");
                foreach (var key in new[] { "MessageMenu", "BubbleMenu" })
                {
                    var menu = (ContextMenu)view.Resources[key];
                    menu.DataContext = message;
                    Drain();
                    Assert(menu.Items.OfType<MenuItem>().All(item => !ReferenceEquals(item.Command, message.Thought!.ToggleCommand)
                        && !ReferenceEquals(item.Command, message.Thought.CopyCommand)), "message menu still exposes thought commands");
                }
            }
            var row = Descendants<ListBoxItem>(view).Single(item => ReferenceEquals(item.DataContext, root));
            foreach (var key in new[] { Key.Enter, Key.Space })
            {
                row.Focus();
                row.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(row), Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.KeyDownEvent
                });
                Drain();
                Assert(reads == 0 && !root.Thought.IsExpanded, "row keyboard action still opened historical message thoughts");
            }
            Assert(reads == 0, "rendering chat queried historical message thought text");
            Assert(friend.ShowThoughts, "hiding message thoughts disabled the preference used by activity");
            Save(window, output, "activity-only-thoughts-chat.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: message and thread thought folds/menus/accessibility removed; activity preference retained (synthetic data)");
    }

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = "HarnessHub synthetic UI check" };
        window.Show(); Drain(); window.UpdateLayout(); Drain(); return window;
    }
    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    /// <summary>
    /// 2026-11-02 second pass: a message is one opaque, rounded, outlined bubble that carries its own speaker header
    /// (avatar + name + time) above the body; incoming bubbles align left, outgoing right within the centered column.
    /// </summary>
    internal static void CheckMessageRow(SelectableMessage text)
    {
        DependencyObject? current = text;
        while (current is not null && current is not Grid { Name: "Row" }) current = VisualTreeHelper.GetParent(current);
        var row = current as Grid ?? throw new InvalidOperationException("message has no realized row");
        var body = Descendants<StackPanel>(row).First(panel => panel.Name == "Body");
        var header = Descendants<Panel>(row).First(panel => panel.Name == "Header");
        var surface = Descendants<Border>(row).First(border => border.Name == "Bubble");
        static bool Opaque(Brush? brush) => brush switch
        {
            SolidColorBrush solid => solid.Color.A == 255,
            GradientBrush gradient => gradient.GradientStops.All(stop => stop.Color.A == 255),
            _ => false
        };
        Assert(surface.CornerRadius.BottomRight > 0 && surface.BorderThickness.Left >= 1 && Opaque(surface.Background),
            "message lost its opaque, rounded bubble");
        Assert(surface.IsAncestorOf(text) && body.HorizontalAlignment == HorizontalAlignment.Stretch
            && text.HorizontalAlignment == HorizontalAlignment.Left
            && surface.HorizontalAlignment == (text.DataContext is MessageItemViewModel { IsMine: true }
                ? HorizontalAlignment.Right : HorizontalAlignment.Left),
            "incoming/outgoing bubbles must align left/right within the column while their text remains left-aligned");
        if (header.IsVisible)
        {
            var headerTop = header.TranslatePoint(new Point(), row).Y;
            var surfaceTop = surface.TranslatePoint(new Point(), row).Y;
            Assert(headerTop + header.ActualHeight <= surfaceTop + 2,
                "Phase 1 outer speaker header must sit cleanly above the bubble surface");
        }
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        Drain();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(System.IO.Path.Combine(folder, name)); encoder.Save(stream);
    }
    private static bool IsWithin(DependencyObject child, DependencyObject ancestor)
    {
        for (DependencyObject? item = child; item is not null; item = VisualTreeHelper.GetParent(item)) if (ReferenceEquals(item, ancestor)) return true;
        return false;
    }
    internal static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (message is not null) Messages.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
    private sealed class Channel : IMessageChannel
    { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
}

public sealed class ChatFixture(GroupViewModel group, ConversationSearchViewModel? search = null) : ObservableObject, IChatHost
{
    public UsageDashboardViewModel? UsageDashboard { get; init; }
    private GroupViewModel selectedGroup = group;
    public GroupViewModel SelectedGroup
    {
        get => selectedGroup;
        set
        {
            search?.SetConversation(value);
            SetProperty(ref selectedGroup, value);
        }
    }
    public ConversationSearchViewModel? Search => search;
    public SettingsViewModel Settings { get; } = new();
    private bool membersTileVisible;
    public bool IsMembersTileVisible { get => membersTileVisible; private set => SetProperty(ref membersTileVisible, value); }
    public void ShowMembersTile() => IsMembersTileVisible = true;
    public void HideMembersTile() => IsMembersTileVisible = false;
    public bool HasGroup => true;
    public bool ShowFirstRun => false;
    public bool IsLoading => false;
    public bool ShowsGroupTools => false;
    public bool CanPopOut => false;
    public bool ShowsDirectSetup => false;
    public bool DirectNeedsAccess => false;
    public string? ServiceErrorText => null;
    public string? DirectSetupText => null;
    public string? DirectError => null;
    public ObservableCollection<object> DirectConnectors { get; } = [];
    private static readonly ICommand NoOp = new RelayCommand(() => { });
    public ICommand OpenGroupSettingsCommand => NoOp;
    public ICommand OpenWorkspaceCommand => NoOp;
    public ICommand PopOutCommand { get; set; } = NoOp;
    public ICommand? OpenMemberCommand { get; set; }
    public ICommand? OpenInviteCommand { get; set; }
    public ICommand OpenCreateGroupCommand => NoOp;
    public ICommand RetryCommand => NoOp;
    public ICommand ChooseDirectConnectorCommand => NoOp;
    public ICommand SetUpDirectAccessCommand => NoOp;
    public Func<bool>? CanOpenWebsiteSettingsOverride { get; set; }
    public Action<string?, string?>? OnOpenWebsiteSettings { get; set; }
    public bool CanOpenWebsiteSettings => CanOpenWebsiteSettingsOverride?.Invoke() ?? false;
    public void OpenWebsiteSettings(string? siteOrigin = null, string? accountLabel = null) =>
        OnOpenWebsiteSettings?.Invoke(siteOrigin, accountLabel);
}

public sealed class RailFixture
{
        public ListCollectionView RailEntries { get; } = new(new ArrayList());
        public object? SelectedRailEntry { get; set; }
        public bool IsOverviewOpen { get; set; }
        public bool ShowsOverviewButton => false;
        public string RightPanelTitle => "Overview";
        public int DiscoverCount { get; private set; }
        public ICommand OpenCreateGroupCommand => new RelayCommand(() => AddCount++);
        public ICommand OpenFriendsCommand => new RelayCommand(() => DiscoverCount++);
        public ICommand OpenUsageDashboardCommand { get; } = new RelayCommand(() => { });
        public ICommand OpenSearchCommand { get; } = new RelayCommand(() => { });
    public bool IsRailExpanded { get; set; }
    public bool IsSettingsOpen { get; set; }
    public bool IsDemo => false;
    public bool IsConversationsSection { get; set; } = true;
    public bool IsGroupsSection { get; set; }
    public bool IsFriendsSection { get; set; }
    public object? SelectedConversationEntry { get; set; }
    public object? SelectedGroupEntry { get; set; }
    public object? SelectedFriend { get; set; }
    public ListCollectionView ConversationEntries { get; } = new(new ArrayList());
    public ListCollectionView GroupEntries { get; } = new(new ArrayList());
    public ListCollectionView Friends { get; } = new(new ArrayList());
    public string AddInSectionText => "新建群";
    public int AddCount { get; private set; }
    public ICommand AddInSectionCommand => new RelayCommand(() => AddCount++);
    public ICommand PopOutCommand { get; } = new RelayCommand(() => { });
}
