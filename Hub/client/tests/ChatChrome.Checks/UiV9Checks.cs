using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Targeted WPF verification for UI refactor v9 (Items 1, 2, 4):
/// - Item 1: double-bubble BrandToggleIcon collapse/expand toggle on left rail, no CollapseDetailsButton inside details list.
/// - Item 2: two-line session rows with latest_trace_summary, idle status icons hidden, only main IsViewed row highlighted.
/// - Item 4: Material rounded settings groups, pill ToggleSwitch, non-bold color-only nav icons, layered font settings at 920/560px,
///           removed redundant status texts & verbose tooltips, removed Deleted nav entry while preserving archive semantics.
/// </summary>
internal static class UiV9Checks
{
    public static void Run(string? screenshots)
    {
        CheckRailBrandIconAndTwoLineSessionList(screenshots);
        CheckSettingsVisualOverhaulAndFonts(screenshots);
        // Role loading awaits the service gateway before adding to a WPF-bound collection.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try { CheckSettingsProfileRolesAndNavScrollbar(screenshots); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        CheckProfileTeamAndGenerationRace();
        Console.WriteLine("PASS: UI v9 (BrandToggleIcon collapse/expand, 2-line session list with trace summary & idle icon hidden, Material settings cards/pill switches/color-only nav icons/3 independent font rows/no redundant status/no Deleted nav/profile auto-save & team-generation isolation/roles empty state & error/left nav independent scrollbar)");
    }

    private static void CheckRailBrandIconAndTwoLineSessionList(string? screenshots)
    {
        var member = new MemberViewModel("哈基米", "developer", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "实现中", [])
        { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("Code Party", "主研发群", [Color.FromRgb(0x28, 0x66, 0x53), Color.FromRgb(0x42, 0x7F, 0x70)], [member], new NullChannel())
        {
            ProjectId = projectId,
            TeamId = Guid.NewGuid()
        };

        var mainBranchId = Guid.NewGuid();
        var bgBranchId = Guid.NewGuid();
        var idleBranchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = projectId,
            BranchRevision = 3,
            ActiveBranchId = mainBranchId,
            Branches =
            [
                new ConversationBranchView
                {
                    ProjectId = projectId, Ordinal = 1, BranchId = mainBranchId, Title = "UI 重构 v9", TitleIsCustom = true, IsActive = true,
                    MessageCount = 18, CreatedAt = now.AddHours(-2), LastActiveAt = now.AddMinutes(-1), Version = 3,
                    LatestTraceSummary = "哈基米：已完成双气泡图标与设置圆角卡片重构"
                },
                new ConversationBranchView
                {
                    ProjectId = projectId, Ordinal = 2, BranchId = bgBranchId, Title = "全局搜索联调", TitleIsCustom = true, IsActive = false,
                    MessageCount = 7, CreatedAt = now.AddHours(-4), LastActiveAt = now.AddMinutes(-8), Version = 2,
                    LatestTraceSummary = "Astra：已对齐左轨搜索入口绑定"
                },
                new ConversationBranchView
                {
                    ProjectId = projectId, Ordinal = 3, BranchId = idleBranchId, Title = "历史归档方案", TitleIsCustom = true, IsActive = false,
                    MessageCount = 4, CreatedAt = now.AddDays(-1), LastActiveAt = now.AddHours(-6), Version = 1,
                    LatestTraceSummary = "龙娘：删除语义保持归档不丢失本机历史"
                }
            ]
        }, now);

        var mainItem = group.RailBranches.Single(item => item.BranchId == mainBranchId);
        var bgItem = group.RailBranches.Single(item => item.BranchId == bgBranchId);
        var idleItem = group.RailBranches.Single(item => item.BranchId == idleBranchId);
        mainItem.SetViewed(true);

        mainItem.ApplySession(new BranchSessionSummary(1, true, null, 0, false, now, Working: 1));
        bgItem.ApplySession(new BranchSessionSummary(1, false, null, 0, false, now, Working: 0));
        idleItem.ApplySession(null);

        var tempDir = Path.Combine(Path.GetTempPath(), "hh-ui-v9-rail-" + Guid.NewGuid().ToString("N"));
        var shell = CreateShell(tempDir);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        shell.IsRailExpanded = true;

        var rail = new GroupRail { DataContext = shell };
        var details = new GroupRailDetails { DataContext = shell };
        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(details, 1);
        host.Children.Add(rail);
        host.Children.Add(details);

        var window = new Window
        {
            Content = host,
            Width = 372,
            Height = 560,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            // Item 1: double-bubble BrandToggleIcon replaces hamburger button; CollapseDetailsButton removed.
            var expand = (ToggleButton)rail.FindName("ExpandAction");
            var brandIcon = (BrandToggleIcon)rail.FindName("BrandIcon");
            var searchBtn = (Button)rail.FindName("RailSearchButton");
            Assert(expand.IsVisible && brandIcon.IsVisible && searchBtn.IsVisible,
                "left rail brand toggle or search button missing");
            Assert(details.FindName("CollapseDetailsButton") is null,
                "CollapseDetailsButton should be removed from GroupRailDetails");
            Assert(brandIcon.IsExpanded && brandIcon.ExpansionProgress >= 0.9,
                $"BrandToggleIcon should be expanded (IsExpanded={brandIcon.IsExpanded}, progress={brandIcon.ExpansionProgress:F2})");

            // Item 2: two-line branch rows with LatestTraceSummary ONLY on line 2 (no status prefix text),
            // status stays in StatusIndicator icon (collapsed for idle rows), only main IsViewed highlighted.
            var branchButtons = Descendants<Button>(details).Where(b => b.Name == "BranchMain").ToArray();
            Assert(branchButtons.Length == 3, $"expected 3 branch rows, got {branchButtons.Length}");
            Assert(branchButtons.All(b => b.ToolTip is null), "BranchMain should not show redundant hover tooltips");
            Assert(!Descendants<TextBlock>(details).Any(t => t.Name == "BranchStatus"),
                "BranchStatus prefix text should be removed from subtitle row");
            Assert(!Descendants<TextBlock>(details).Any(t => t.IsVisible && t.Text.Contains("工作中", StringComparison.Ordinal)),
                "Subtitle row should not render '工作中' status prefix; status stays in the small icon");

            var cardBrush = (Brush)Application.Current.FindResource("Brush.Surface.Card");
            foreach (var button in branchButtons)
            {
                var item = (ConversationBranchItemViewModel)button.DataContext;
                var fill = (Border)button.Template.FindName("Fill", button);
                var indicator = Descendants<Grid>(button).Single(g => g.Name == "StatusIndicator");
                var summary = Descendants<TextBlock>(button).Single(t => t.Name == "BranchSummary");
                Assert(summary.IsVisible && summary.Text == item.LatestTraceSummary,
                    $"branch '{item.Title}' missing visible trace summary (got '{summary.Text}')");

                if (item.BranchId == mainBranchId)
                {
                    Assert(Equals(fill.Background, cardBrush) && Math.Abs(fill.Opacity - 1) < 0.01,
                        "main viewed session row did not receive Brush.Surface.Card highlight");
                    Assert(indicator.IsVisible, "running session row must show active status indicator");
                }
                else if (item.BranchId == bgBranchId)
                {
                    Assert(fill.Opacity == 0, "background non-viewed row must not be highlighted");
                    Assert(indicator.IsVisible, "background session row must show background status indicator");
                }
                else
                {
                    Assert(fill.Opacity == 0, "idle non-viewed row must not be highlighted");
                    Assert(!indicator.IsVisible, "ordinary idle row must hide status indicator");
                }
            }

            // Historical message loaded on currently opened branch must NOT overwrite a newer server trace summary.
            group.AppendTimeline(new MessageItemViewModel(member, "旧的历史消息", now.AddMinutes(-2)), now.AddMinutes(-2));
            Drain();
            Assert(mainItem.LatestTraceSummary == "哈基米：已完成双气泡图标与设置圆角卡片重构",
                $"historical message overwrote newer server trace summary (got '{mainItem.LatestTraceSummary}')");

            // Live message newer than LastActiveAt updates viewed branch trace summary immediately.
            group.AppendTimeline(new MessageItemViewModel(member, "实时新消息同步到侧栏摘要", now.AddSeconds(5)), now.AddSeconds(5));
            Drain();
            Assert(mainItem.LatestTraceSummary == "哈基米：实时新消息同步到侧栏摘要",
                $"live message did not update viewed branch trace summary (got '{mainItem.LatestTraceSummary}')");

            // Newer normal edit tool activity (Kind=tool, Subtype=edit, Summary=null) on currently opened branch
            // replaces the older message summary immediately in both VM and rendered BranchSummary.
            using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => mainBranchId);
            group.SetTimelineActivities(feed);
            var summaryChanges = 0;
            void CountSummary(object? _, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ConversationBranchItemViewModel.LatestTraceSummary)) summaryChanges++;
            }
            mainItem.PropertyChanged += CountSummary;
            try
            {
                feed.ApplyPage(new TimelineActivityPage(
                    projectId,
                    mainBranchId,
                    [
                        new TimelineActivityView
                        {
                            Sequence = 1,
                            BranchId = mainBranchId,
                            AgentId = member.AgentId!.Value,
                            MembershipId = member.MembershipId!.Value,
                            SessionKey = "sess-live-v9",
                            ActivityId = "act-read-null-1",
                            Kind = "tool",
                            Subtype = "read",
                            Summary = null,
                            Status = "completed",
                            StartedAt = now.AddSeconds(7),
                            EndedAt = now.AddSeconds(8),
                            ObservedAt = now.AddSeconds(8),
                            TimeSource = "receiver_observed"
                        },
                        new TimelineActivityView
                        {
                            Sequence = 2,
                            BranchId = mainBranchId,
                            AgentId = member.AgentId!.Value,
                            MembershipId = member.MembershipId!.Value,
                            SessionKey = "sess-live-v9",
                            ActivityId = "act-edit-null-2",
                            Kind = "tool",
                            Subtype = "edit",
                            Summary = null,
                            Status = "completed",
                            StartedAt = now.AddSeconds(9),
                            EndedAt = now.AddSeconds(10),
                            ObservedAt = now.AddSeconds(10),
                            TimeSource = "receiver_observed"
                        }
                    ],
                    HasMore: false,
                    LatestSequence: 2));
                Drain();
            }
            finally
            {
                mainItem.PropertyChanged -= CountSummary;
            }
            var mainSummaryBlock = Descendants<TextBlock>(details)
                .Single(t => t.Name == "BranchSummary" && ReferenceEquals(t.DataContext, mainItem));
            Assert(summaryChanges == 1,
                $"multi-item ApplyPage should update LatestTraceSummary once on PageApplied (got {summaryChanges})");
            Assert(mainItem.LatestTraceSummary == "哈基米：编辑文件" && mainSummaryBlock.Text == "哈基米：编辑文件",
                $"newer edit activity (Summary=null) did not replace message summary on viewed branch (vm='{mainItem.LatestTraceSummary}', ui='{mainSummaryBlock.Text}')");

            Save(host, screenshots, "ui-v9-rail-expanded-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                Save(host, screenshots, "ui-v9-rail-expanded-dark.png");
            });

            // Server branch refresh with a newer summary replaces stale liveTraceSummary, and prepending older history does not regress it.
            mainItem.Apply(new ConversationBranchView
            {
                ProjectId = projectId, Ordinal = 1, BranchId = mainBranchId, Title = "UI 重构 v9", TitleIsCustom = true, IsActive = true,
                MessageCount = 19, CreatedAt = now.AddHours(-2), LastActiveAt = now.AddSeconds(5), Version = 4,
                LatestTraceSummary = "哈基米：执行命令"
            });
            Drain();
            Assert(mainItem.LatestTraceSummary == "哈基米：执行命令",
                $"server branch refresh did not replace live summary (got '{mainItem.LatestTraceSummary}')");
            group.PrependTimeline([(new MessageItemViewModel(member, "更早的历史消息", now.AddHours(-1)), now.AddHours(-1))], 0);
            Drain();
            Assert(mainItem.LatestTraceSummary == "哈基米：执行命令",
                $"prepending older history regressed server trace summary (got '{mainItem.LatestTraceSummary}')");
            group.SetTimelineActivities(null);

            // Toggle collapsed -> BrandToggleIcon animates smoothly down to overlapped bubbles (0.0).
            expand.IsChecked = false;
            WaitFor(() => !brandIcon.IsExpanded && brandIcon.ExpansionProgress <= 0.05);
            Assert(!shell.IsRailExpanded && !brandIcon.IsExpanded && brandIcon.ExpansionProgress <= 0.05,
                $"BrandToggleIcon did not collapse (IsExpanded={brandIcon.IsExpanded}, progress={brandIcon.ExpansionProgress:F2})");
            Save(rail, screenshots, "ui-v9-rail-collapsed-light.png");

            // Toggle expanded back -> BrandToggleIcon animates smoothly to split bubbles (1.0).
            expand.IsChecked = true;
            WaitFor(() => brandIcon.IsExpanded && brandIcon.ExpansionProgress >= 0.95);
            Assert(shell.IsRailExpanded && brandIcon.IsExpanded && brandIcon.ExpansionProgress >= 0.95,
                $"BrandToggleIcon did not expand back (IsExpanded={brandIcon.IsExpanded}, progress={brandIcon.ExpansionProgress:F2})");
        }
        finally
        {
            window.Close();
            Drain();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSettingsVisualOverhaulAndFonts(string? screenshots)
    {
        var previousLanguage = AppLocalization.Current.Choice;
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-ui-v9-settings-" + Guid.NewGuid().ToString("N"));
        var shell = CreateShell(tempDir);
        shell.Settings.MaterialStatus = "已启用 Mica 与局部玻璃";
        shell.Settings.SeeThroughStatus = "已关闭";
        shell.AllSettings.Category = SettingsCategory.Appearance;

        var window = new AllSettingsWindow(shell, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            // 1. Deleted settings nav entry removed; searching it finds no results; setting Category redirects safely.
            Assert(!shell.AllSettings.Nav["Deleted"], "Deleted nav entry should be removed");
            Assert(!Descendants<RadioButton>(window).Any(r => Equals(r.AutomationPropertiesGetName(), "已删除")),
                "Deleted RadioButton still exists in AllSettingsWindow");
            shell.AllSettings.Category = SettingsCategory.Deleted;
            Drain();
            Assert(shell.AllSettings.Category == SettingsCategory.Appearance,
                $"Setting Category=Deleted should redirect to Appearance, got {shell.AllSettings.Category}");
            shell.AllSettings.SearchText = "已删除";
            Drain();
            Assert(shell.AllSettings.HasNoSearchResults, "Searching '已删除' should not match removed Deleted entry");
            shell.AllSettings.SearchText = string.Empty;
            Drain();

            // 1b. Delete confirmation copy updated: no "留在本机" / "on this PC" / "on this device", preserves non-read/write & active-runs warnings.
            var zhDeleteConfirm = Loc.T("Shell.0085");
            var zhDeleteSettings = Loc.T("Settings.0536");
            Assert(zhDeleteConfirm.Contains("历史记录会保留", StringComparison.Ordinal)
                && zhDeleteConfirm.Contains("不能再读写", StringComparison.Ordinal)
                && zhDeleteConfirm.Contains("还有执行在进行时不能删除", StringComparison.Ordinal)
                && !zhDeleteConfirm.Contains("本机", StringComparison.Ordinal),
                $"zh-CN Shell.0085 copy mismatch: '{zhDeleteConfirm}'");
            Assert(zhDeleteSettings.Contains("聊天记录和文件会保留", StringComparison.Ordinal)
                && !zhDeleteSettings.Contains("本机", StringComparison.Ordinal),
                $"zh-CN Settings.0536 copy mismatch: '{zhDeleteSettings}'");

            // 2. Nav icon highlight uses color ONLY (FontWeight stays Normal, Foreground == Brush.AccentStrong when checked).
            var appearanceNav = (RadioButton)window.FindName("FirstCategory");
            var appearanceIcon = Descendants<TextBlock>(appearanceNav).First();
            var accentStrong = (Brush)Application.Current.FindResource("Brush.AccentStrong");
            Assert(appearanceNav.IsChecked == true, "Appearance nav item should be checked");
            Assert(appearanceIcon.FontWeight == FontWeights.Normal,
                $"Active nav icon must NOT be bolded (got {appearanceIcon.FontWeight})");
            Assert(Equals(appearanceIcon.Foreground, accentStrong),
                "Active nav icon must highlight using Brush.AccentStrong color");

            // 3. Attachment 6 redundant status texts & verbose tooltips removed from Appearance.
            Assert(window.FindName("LanguageStatusText") is null, "LanguageStatusText should be removed");
            var visibleTexts = Descendants<TextBlock>(window)
                .Where(t => t.IsVisible && !string.IsNullOrEmpty(t.Text))
                .Select(t => t.Text)
                .ToArray();
            Assert(!visibleTexts.Contains("已启用 Mica 与局部玻璃")
                && !visibleTexts.Contains("已关闭")
                && !visibleTexts.Any(t => t.StartsWith("当前使用：", StringComparison.Ordinal)),
                "Redundant status lines from Attachment 6 are still visible in Appearance");

            var appearanceToggles = Descendants<CheckBox>((FrameworkElement)window.FindName("ContentScroll"))
                .Where(c => c.IsVisible)
                .ToArray();
            Assert(appearanceToggles.Length == 6 && appearanceToggles.Count(t => t.Name == "ChatFontComposerToggle") == 1,
                $"expected the composer switch and five window effect switches, got {appearanceToggles.Length}");
            Assert(appearanceToggles.All(t => t.ToolTip is null),
                "Appearance toggles still have verbose hover tooltips");

            // 4. Pill ToggleSwitch geometry (Track CornerRadius=11, Thumb CornerRadius=8).
            var firstToggle = appearanceToggles[0];
            var track = (Border)firstToggle.Template.FindName("Track", firstToggle);
            var thumb = (Border)firstToggle.Template.FindName("Thumb", firstToggle);
            Assert(Math.Abs(track.CornerRadius.TopLeft - 11) < 0.1 && Math.Abs(thumb.CornerRadius.TopLeft - 8) < 0.1,
                $"ToggleSwitch is not pill-shaped (track={track.CornerRadius.TopLeft}, thumb={thumb.CornerRadius.TopLeft})");

            // 5. Three rows in one card with independent Chinese, Latin and size controls.
            var options = (ItemsControl)window.FindName("FontOptions");
            var fontCards = Descendants<Border>(options).Where(b => b.Name == "FontCard" && b.IsVisible).ToArray();
            var pickers = Descendants<ComboBox>(options).Where(c => c.Name == "FamilyPicker" && c.IsVisible).ToArray();
            var chinese = Descendants<ComboBox>(options).Where(c => c.Name == "ChineseFamilyPicker" && c.IsVisible).ToArray();
            var inputs = Descendants<TextBlock>(options).Where(c => c.Name == "FontPixels" && c.IsVisible).ToArray();
            Assert(fontCards.Length == 3 && pickers.Length == 3 && chinese.Length == 3 && inputs.Length == 3,
                $"Expected 3 independent FontCard rows with 3 pickers/inputs each (cards={fontCards.Length}, en={pickers.Length}, zh={chinese.Length}, px={inputs.Length})");
            for (var i = 0; i < fontCards.Length; i++)
            {
                var cn = chinese[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(chinese[i].RenderSize));
                var en = pickers[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(pickers[i].RenderSize));
                var sizeField = Descendants<FontSizePicker>(fontCards[i]).Single();
                var size = sizeField.TransformToAncestor(fontCards[i]).TransformBounds(new Rect(sizeField.RenderSize));
                Assert(cn.Width >= 130 && Math.Abs(cn.Width - en.Width) <= 1 && en.Left - cn.Right >= 6
                    && size.Left - en.Right >= 4 && Math.Abs(cn.Bottom - en.Bottom) <= 1
                    && Math.Abs(en.Bottom - size.Bottom) <= 1 && size.Right <= fontCards[i].ActualWidth + 1,
                    $"font row {i} must align two usable family pickers and the size picker ({cn}, {en}, {size})");
                Assert(i == 0 ? fontCards[i].BorderThickness.Top == 0 : fontCards[i].BorderThickness.Top == 1,
                    $"font row {i} has a missing or extra separator");
            }

            Save(window, screenshots, "ui-v9-settings-appearance-light.png");
            var scroll = (ScrollViewer)window.FindName("ContentScroll");
            scroll.ScrollToVerticalOffset(190);
            Drain();
            Save(window, screenshots, "ui-v9-settings-fonts-light.png");
            scroll.ScrollToBottom();
            Drain();
            Save(window, screenshots, "ui-v9-settings-appearance-switches-light.png");
            scroll.ScrollToTop();
            Drain();

            // Chat Input tab screenshot (matches Attachment 4 settings.src.html).
            shell.AllSettings.IsInput = true;
            SettleReveal();
            Save(window, screenshots, "ui-v9-settings-input-light.png");
            WithPalette("Dark", () =>
            {
                Drain();
                Save(window, screenshots, "ui-v9-settings-input-dark.png");
                shell.AllSettings.IsAppearance = true;
                SettleReveal();
                scroll.ScrollToVerticalOffset(190);
                Drain();
                Save(window, screenshots, "ui-v9-settings-fonts-dark.png");
                scroll.ScrollToBottom();
                Drain();
                Save(window, screenshots, "ui-v9-settings-appearance-switches-dark.png");
                scroll.ScrollToTop();
                Drain();
            });

            // Narrow width (560px) font layout check + language selector check.
            shell.AllSettings.IsAppearance = true;
            SettleReveal();
            window.Width = 560;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(pickers.Concat(chinese).All(p => p.ActualWidth >= 150),
                $"Narrow 560px font pickers collapsed: min={pickers.Concat(chinese).Min(p => p.ActualWidth):F1}");
            for (var i = 0; i < fontCards.Length; i++)
            {
                var cnBounds = chinese[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(chinese[i].RenderSize));
                var enBounds = pickers[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(pickers[i].RenderSize));
                Assert(cnBounds.Right <= fontCards[i].ActualWidth + 0.5 && enBounds.Right <= fontCards[i].ActualWidth + 0.5,
                    $"Narrow 560px FontCard[{i}] picker overflowed card width ({fontCards[i].ActualWidth:F1})");
            }
            scroll.ScrollToVerticalOffset(190);
            Drain();
            Save(window, screenshots, "ui-v9-settings-appearance-narrow560.png");
            scroll.ScrollToTop();
            Drain();

            // Bilingual live switch check (also verifies narrow 560px English font pickers stay within card bounds).
            var enRadio = (RadioButton)window.FindName("LanguageEnglishOption");
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(enRadio).GetPattern(PatternInterface.SelectionItem)!).Select();
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(AppLocalization.Current.IsEnglish && window.Title == "All Settings",
                $"English live switch failed (title='{window.Title}')");
            Assert(pickers.Concat(chinese).All(p => p.ActualWidth >= 140),
                $"Narrow 560px English font pickers too narrow: min={pickers.Concat(chinese).Min(p => p.ActualWidth):F1}");
            var enDeleteConfirm = Loc.T("Shell.0085");
            var enDeleteSettings = Loc.T("Settings.0536");
            Assert(enDeleteConfirm.Contains("will be kept", StringComparison.Ordinal)
                && enDeleteConfirm.Contains("lose access", StringComparison.Ordinal)
                && enDeleteConfirm.Contains("Cannot delete while runs are active", StringComparison.Ordinal)
                && !enDeleteConfirm.Contains("this PC", StringComparison.OrdinalIgnoreCase)
                && !enDeleteConfirm.Contains("this device", StringComparison.OrdinalIgnoreCase),
                $"en-US Shell.0085 copy mismatch: '{enDeleteConfirm}'");
            Assert(enDeleteSettings.Contains("will be kept", StringComparison.Ordinal)
                && !enDeleteSettings.Contains("this PC", StringComparison.OrdinalIgnoreCase)
                && !enDeleteSettings.Contains("this device", StringComparison.OrdinalIgnoreCase),
                $"en-US Settings.0536 copy mismatch: '{enDeleteSettings}'");
            var sysRadio = (RadioButton)window.FindName("LanguageSystemOption");
            window.Width = 920;
            Drain();
            Assert(sysRadio.ActualWidth >= 90, $"English system language radio too narrow: {sysRadio.ActualWidth:F1}");
            Save(window, screenshots, "ui-v9-settings-appearance-en-light.png");
        }
        finally
        {
            AppLocalization.Current.Apply(previousLanguage);
            window.Close();
            Drain();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSettingsProfileRolesAndNavScrollbar(string? screenshots)
    {
        var previousLanguage = AppLocalization.Current.Choice;
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-ui-v9-polish-" + Guid.NewGuid().ToString("N"));
        var teamA = Guid.NewGuid();
        var teamB = Guid.NewGuid();
        var activeTeam = teamA;
        var serverCallNames = new Dictionary<Guid, string?> { [teamA] = "Exia", [teamB] = "TeamBUser" };
        var savedCalls = new List<(Guid TeamId, string? CallName, string Key)>();
        TaskCompletionSource<CommandResult<UserCallNameView>>? saveGate = null;
        Exception? nextSaveError = null;
        var rolesList = new List<TeamRoleView>();
        Exception? rolesError = null;

        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult
            {
                Projects =
                [
                    new ProjectView
                    {
                        ProjectId = Guid.NewGuid(), TeamId = activeTeam, Name = "Code Party",
                        DispatchPaused = false, Version = 1, CreatedAt = DateTimeOffset.UtcNow,
                        UserCallName = serverCallNames[activeTeam]
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = activeTeam, Name = "Main Team", CreatedAt = DateTimeOffset.UtcNow, UserCallName = serverCallNames[activeTeam] }]
            }),
            nameof(IAdminService.UpdateUserCallNameAsync) => HandleUpdateCallName((Guid)args![0]!, (UpdateUserCallNameCommand)args[1]!, (CommandOptions)args[2]!),
            nameof(IAdminService.GetTeamRolesAsync) => rolesError is not null
                ? Task.FromException<TeamRolesResult>(rolesError)
                : Task.FromResult(new TeamRolesResult { Roles = rolesList.ToArray() }),
            _ => throw new NotSupportedException(method.Name)
        });

        Task<CommandResult<UserCallNameView>> HandleUpdateCallName(Guid teamId, UpdateUserCallNameCommand cmd, CommandOptions opts)
        {
            savedCalls.Add((teamId, cmd.CallName, opts.IdempotencyKey));
            if (nextSaveError is not null)
            {
                var err = nextSaveError;
                nextSaveError = null;
                return Task.FromException<CommandResult<UserCallNameView>>(err);
            }
            if (saveGate is not null)
            {
                var gate = saveGate;
                saveGate = null;
                return gate.Task;
            }
            serverCallNames[teamId] = cmd.CallName;
            return Task.FromResult(new CommandResult<UserCallNameView>
            {
                RequestId = "req-call-name",
                CommandId = Guid.NewGuid(),
                Data = new UserCallNameView { TeamId = teamId, CallName = cmd.CallName }
            });
        }

        var shell = new MainWindowViewModel(new NullInfo(), queries,
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(tempDir));

        var window = new AllSettingsWindow(shell, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();
        try
        {
            // === 1. Profile ("我"): remove Save button; auto-save on blur / category switch / close; protect concurrent typing & same-team retry ===
            shell.AllSettings.Category = SettingsCategory.Profile;
            WaitFor(() => shell.AllSettings.Profile.SavedName == "Exia");
            SettleReveal();
            Assert(window.FindName("SaveCallName") is null, "SaveCallName button should be removed from Profile");
            var callNameBox = (TextBox)window.FindName("CallNameBox");
            var callNameError = (TextBlock)window.FindName("CallNameError");
            var callNameNotice = (TextBlock)window.FindName("CallNameNotice");
            Assert(callNameBox.IsVisible && callNameBox.Text == "Exia", $"CallNameBox expected 'Exia', got '{callNameBox.Text}'");
            Save(window, screenshots, "ui-v9-settings-profile-light.png");

            // Typing without blur must NOT submit mid-typing text.
            shell.AllSettings.Profile.Draft = "ExiaEdited";
            Drain();
            Assert(savedCalls.Count == 0, $"Typing alone should not trigger save (got {savedCalls.Count})");

            // Blur (LostKeyboardFocus) commits the valid edit once.
            callNameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, callNameBox, (IInputElement)window.FindName("SettingsSearchBox"))
            {
                RoutedEvent = UIElement.LostKeyboardFocusEvent
            });
            WaitFor(() => shell.AllSettings.Profile.SavedName == "ExiaEdited");
            Assert(savedCalls.Count == 1 && savedCalls[0].CallName == "ExiaEdited",
                $"Blur save mismatch (count={savedCalls.Count})");
            Assert(callNameNotice.IsVisible, "Expected saved notice after auto-save");

            // In-flight save + user resumes typing: returning request keeps newer user draft and does NOT auto-send half-typed text!
            var pendingGate = new TaskCompletionSource<CommandResult<UserCallNameView>>();
            saveGate = pendingGate;
            shell.AllSettings.Profile.Draft = "FirstCommit";
            Drain();
            callNameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, callNameBox, (IInputElement)window.FindName("SettingsSearchBox"))
            {
                RoutedEvent = UIElement.LostKeyboardFocusEvent
            });
            WaitFor(() => savedCalls.Count == 2 && shell.AllSettings.Profile.IsBusy);
            shell.AllSettings.Profile.Draft = "HalfTyp";
            Drain();
            serverCallNames[teamA] = "FirstCommit";
            pendingGate.SetResult(new CommandResult<UserCallNameView>
            {
                RequestId = "req-first",
                CommandId = Guid.NewGuid(),
                Data = new UserCallNameView { TeamId = teamA, CallName = "FirstCommit" }
            });
            WaitFor(() => !shell.AllSettings.Profile.IsBusy);
            Drain();
            Assert(shell.AllSettings.Profile.SavedName == "FirstCommit",
                $"In-flight save did not update SavedName (got '{shell.AllSettings.Profile.SavedName}')");
            Assert(shell.AllSettings.Profile.Draft == "HalfTyp" && callNameBox.Text == "HalfTyp",
                $"Returning request clobbered newer user input (draft='{shell.AllSettings.Profile.Draft}')");
            Assert(savedCalls.Count == 2, $"Half-typed draft must not auto-send on return (count={savedCalls.Count})");

            // Leaving Profile when Hub save FAILS -> re-entering same team preserves unsaved draft, error, and idempotency key for retry!
            nextSaveError = new InvalidOperationException("模拟网络中断");
            shell.AllSettings.Category = SettingsCategory.Appearance;
            WaitFor(() => savedCalls.Count == 3 && !shell.AllSettings.Profile.IsBusy);
            Assert(shell.AllSettings.Profile.HasError && shell.AllSettings.Profile.Draft == "HalfTyp",
                $"Failed category-switch save lost error or draft (err='{shell.AllSettings.Profile.Error}', draft='{shell.AllSettings.Profile.Draft}')");
            var failedKey = savedCalls[2].Key;

            shell.AllSettings.Category = SettingsCategory.Profile;
            Drain();
            Thread.Sleep(60);
            Drain();
            Assert(shell.AllSettings.Profile.Draft == "HalfTyp" && shell.AllSettings.Profile.HasError && callNameError.IsVisible,
                $"Same-team re-entry wiped unsaved draft or failure feedback (draft='{shell.AllSettings.Profile.Draft}', err='{shell.AllSettings.Profile.Error}')");

            // Retrying on blur succeeds with the SAME idempotency key!
            callNameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, callNameBox, (IInputElement)window.FindName("SettingsSearchBox"))
            {
                RoutedEvent = UIElement.LostKeyboardFocusEvent
            });
            WaitFor(() => shell.AllSettings.Profile.SavedName == "HalfTyp" && !shell.AllSettings.Profile.IsBusy);
            Assert(savedCalls.Count == 4 && savedCalls[3].Key == failedKey,
                $"Retry did not reuse idempotency key (prev={failedKey}, retry={savedCalls.Last().Key})");

            // Server validation error stays visible even when a background Observe arrives.
            nextSaveError = new HarnessHubBusinessException(BusinessErrorCodes.ValidationError, "invalid",
                new Dictionary<string, object?> { ["field"] = "call_name" });
            shell.AllSettings.Profile.Draft = "BadServerName";
            Drain();
            callNameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, callNameBox, (IInputElement)window.FindName("SettingsSearchBox"))
            {
                RoutedEvent = UIElement.LostKeyboardFocusEvent
            });
            WaitFor(() => savedCalls.Count == 5 && !shell.AllSettings.Profile.IsBusy);
            Assert(shell.AllSettings.Profile.HasError && callNameError.IsVisible,
                "Server call_name validation error did not stay visible");
            shell.AllSettings.Profile.Observe("HalfTyp");
            Drain();
            Assert(shell.AllSettings.Profile.HasError && shell.AllSettings.Profile.Draft == "BadServerName",
                "Background Observe wiped server validation error or draft");

            // Switching to a DIFFERENT team resets draft & error and loads the new team's value!
            activeTeam = teamB;
            shell.AllSettings.Category = SettingsCategory.Appearance;
            Drain();
            shell.AllSettings.Category = SettingsCategory.Profile;
            WaitFor(() => shell.AllSettings.Profile.SavedName == "TeamBUser");
            Assert(shell.AllSettings.Profile.Draft == "TeamBUser" && !shell.AllSettings.Profile.HasError,
                $"Team switch did not reset draft/error (draft='{shell.AllSettings.Profile.Draft}', err='{shell.AllSettings.Profile.Error}')");

            // === 2. Roles ("角色管理"): purpose text, single-button empty state, load error preservation, populated single top button ===
            shell.AllSettings.Category = SettingsCategory.Roles;
            WaitFor(() => !shell.AllSettings.Roles.IsLoading && shell.AllSettings.Roles.ShowsEmpty);
            SettleReveal();
            var rolesDesc = (TextBlock)window.FindName("RolesDescription");
            var rolesEmpty = (Border)window.FindName("RolesEmptyState");
            var rolesEmptyDesc = (TextBlock)window.FindName("RolesEmptyDescription");
            var rolesTopBtn = (Button)window.FindName("RolesTopNewButton");
            var rolesEmptyBtn = (Button)window.FindName("RolesEmptyNewButton");
            var rolesErrBlock = (TextBlock)window.FindName("RolesError");
            Assert(rolesEmpty.IsVisible && rolesEmptyDesc.IsVisible && rolesEmptyDesc.Text == Loc.T("Settings.0444")
                && !rolesDesc.IsVisible && rolesEmptyBtn.IsVisible && !rolesTopBtn.IsVisible,
                $"Roles empty state should use single concise guidance and one create button (empty={rolesEmpty.IsVisible}, emptyDesc={rolesEmptyDesc.IsVisible}, topDesc={rolesDesc.IsVisible}, topBtn={rolesTopBtn.IsVisible})");
            var visibleNewRoleButtons = Descendants<Button>(window)
                .Where(b => b.IsVisible && ReferenceEquals(b.Command, shell.AllSettings.Roles.NewRoleCommand))
                .ToArray();
            Assert(visibleNewRoleButtons.Length == 1, $"Expected 1 visible New Role button in empty state, got {visibleNewRoleButtons.Length}");
            Save(window, screenshots, "ui-v9-settings-roles-empty-light.png");
            window.Width = 560;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(rolesEmptyDesc.ActualHeight <= 24,
                $"Roles empty guidance wrapped into orphan second line at 560 DIP (height={rolesEmptyDesc.ActualHeight:F1})");
            Save(window, screenshots, "ui-v9-settings-roles-empty-narrow560.png");
            window.Width = 920;
            Drain();
            WithPalette("Dark", () =>
            {
                Drain();
                Save(window, screenshots, "ui-v9-settings-roles-empty-dark.png");
            });

            // Load failure preserves error and hides misleading empty state.
            rolesError = new InvalidOperationException("角色列表读取失败");
            _ = shell.AllSettings.Roles.LoadAsync();
            WaitFor(() => !shell.AllSettings.Roles.IsLoading && shell.AllSettings.Roles.HasError);
            Drain();
            Assert(rolesErrBlock.IsVisible && !rolesEmpty.IsVisible,
                $"Roles load error must stay visible without empty state (errVisible={rolesErrBlock.IsVisible}, emptyVisible={rolesEmpty.IsVisible})");

            // Populated roles: empty state hidden, top guidance + single create button visible.
            rolesError = null;
            rolesList.Add(new TeamRoleView
            {
                RoleKey = "custom-reviewer", DisplayName = "代码审查", Prompt = "关注回归风险与契约一致。",
                Permissions = ["messages.send", "runs.execute"], AgentCount = 1, HolderCount = 1, Version = 1,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            _ = shell.AllSettings.Roles.LoadAsync();
            WaitFor(() => !shell.AllSettings.Roles.IsLoading && shell.AllSettings.Roles.HasItems);
            Drain();
            Assert(!rolesEmpty.IsVisible && rolesTopBtn.IsVisible && rolesDesc.IsVisible,
                "Populated roles page should hide empty state and show top guidance + create button");

            var rolesCatalog = (ItemsControl)window.FindName("RolesCatalog");
            Assert(!shell.AllSettings.Roles.HasError && !rolesErrBlock.IsVisible && rolesCatalog.Items.Count == 1
                && Descendants<TextBlock>(rolesCatalog).Any(t => t.IsVisible && t.Text == rolesList[0].DisplayName),
                "a successful refresh must clear the earlier error and render the loaded role");
            SettingsHeaderChecks.Check(window, window, screenshots, "roles", "RolesCard", "RolesHeader",
                "RolesCatalog", ["RolesTopNewButton"]);
            SettingsHeaderChecks.Invoke(rolesTopBtn);
            var newRoleWindow = SettingsEditorChecks.Require<RoleEditWindow>(window);
            SettingsUsabilityChecks.CheckHint(newRoleWindow, "RoleNameHelp", "Settings.0472");
            SettingsUsabilityChecks.CheckHint(newRoleWindow, "RolePromptHelp", "Settings.0477");
            var roleName = (TextBox)newRoleWindow.FindName("NameBox");
            roleName.Text = "待确认的草稿";
            var closeRole = SettingsEditorChecks.ActionButton(newRoleWindow, "CloseButton");
            SettingsHeaderChecks.Invoke(closeRole);
            Assert(newRoleWindow.IsOpen && ((Button)newRoleWindow.FindName("KeepEditingButton")).IsVisible,
                "closing a changed role popup must ask before discarding");
            SettingsHeaderChecks.Invoke((Button)newRoleWindow.FindName("KeepEditingButton"));
            Assert(newRoleWindow.IsOpen && roleName.Text == "待确认的草稿", "keeping the role draft lost changes");
            roleName.Clear();
            SettingsHeaderChecks.Invoke(closeRole);
            Assert(!newRoleWindow.IsOpen && window.IsVisible, "role popup close must leave settings open");

            // === 3. Left Nav DialogScrollViewer independent scrollbar column (wide & narrow 560 DIP) ===
            var navScroll = (ScrollViewer)window.FindName("NavScroll");
            var navScrollBar = (ScrollBar)navScroll.Template.FindName("PART_VerticalScrollBar", navScroll);
            Assert(Grid.GetColumn(navScrollBar) == 1,
                $"NavScroll scrollbar should live in dedicated Grid.Column 1 (got {Grid.GetColumn(navScrollBar)})");

            void AssertNavItemsClearOfScrollBar(string label)
            {
                Drain();
                window.UpdateLayout();
                Drain();
                Assert(navScrollBar.IsVisible, $"{label}: expected NavScroll vertical scrollbar to be visible at short height");
                var barBounds = navScrollBar.TransformToAncestor(navScroll).TransformBounds(new Rect(navScrollBar.RenderSize));
                var navButtons = Descendants<RadioButton>(navScroll).Where(r => r.IsVisible).ToArray();
                Assert(navButtons.Length >= 5, $"{label}: expected visible nav items");
                foreach (var rb in navButtons)
                {
                    var frame = (Border)rb.Template.FindName("Frame", rb);
                    var frameBounds = frame.TransformToAncestor(navScroll).TransformBounds(new Rect(frame.RenderSize));
                    Assert(frameBounds.Right <= barBounds.Left - 4,
                        $"{label}: nav item '{rb.AutomationPropertiesGetName()}' highlight overlaps scrollbar (frame.Right={frameBounds.Right:F1}, bar.Left={barBounds.Left:F1})");
                }
            }

            shell.AllSettings.Category = SettingsCategory.Input;
            SettleReveal();
            window.Height = 320;
            window.Width = 920;
            AssertNavItemsClearOfScrollBar("wide-920x320");
            Save(window, screenshots, "ui-v9-settings-nav-scroll-light.png");

            window.Width = 560;
            AssertNavItemsClearOfScrollBar("narrow-560x320");
            Save(window, screenshots, "ui-v9-settings-nav-scroll-narrow560.png");

            // === 4. Window close clears call name when draft is blank ===
            shell.AllSettings.Category = SettingsCategory.Profile;
            WaitFor(() => shell.AllSettings.Profile.SavedName == "TeamBUser");
            shell.AllSettings.Profile.Draft = "   ";
            Drain();
            var callsBeforeClose = savedCalls.Count;
            window.Close();
            WaitFor(() => savedCalls.Count == callsBeforeClose + 1 && !shell.AllSettings.Profile.IsBusy);
            Assert(savedCalls.Last().CallName is null && shell.AllSettings.Profile.SavedName is null,
                $"Window close did not commit clear call name (last='{savedCalls.Last().CallName}', saved='{shell.AllSettings.Profile.SavedName}')");
        }
        finally
        {
            AppLocalization.Current.Apply(previousLanguage);
            if (window.IsVisible) window.Close();
            Drain();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckProfileTeamAndGenerationRace()
    {
        var teamA = Guid.NewGuid();
        var teamB = Guid.NewGuid();
        var currentTeam = teamA;
        var currentGenName = new Dictionary<(long Gen, Guid Team), string?>
        {
            [(1, teamA)] = "Alpha",
            [(1, teamB)] = "Beta",
            [(2, teamA)] = "Gen2Alpha"
        };
        var sentKeys = new List<string>();
        var savedEvents = new List<string?>();
        TaskCompletionSource<CommandResult<UserCallNameView>>? pendingGate = null;
        TaskCompletionSource<ProjectsResult>? pendingProjectsGate = null;

        ServiceSet MakeSet(long gen)
        {
            var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => pendingProjectsGate is { } projectsGate
                    ? ConsumeProjectsGate(projectsGate)
                    : Task.FromResult(new ProjectsResult
                    {
                        Projects =
                        [
                            new ProjectView
                            {
                                ProjectId = Guid.NewGuid(), TeamId = currentTeam, Name = $"Team-{gen}",
                                DispatchPaused = false, Version = 1, CreatedAt = DateTimeOffset.UtcNow,
                                UserCallName = currentGenName[(gen, currentTeam)]
                            }
                        ]
                    }),
                _ => throw new NotSupportedException(method.Name)
            });
            var commands = ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var events = ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
            var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.UpdateUserCallNameAsync) => HandleSave((Guid)args![0]!, (UpdateUserCallNameCommand)args[1]!, (CommandOptions)args[2]!),
                _ => throw new NotSupportedException(method.Name)
            });
            return new ServiceSet(gen, null, null, queries, commands, admin, events, null);
        }

        Task<ProjectsResult> ConsumeProjectsGate(TaskCompletionSource<ProjectsResult> gate)
        {
            pendingProjectsGate = null;
            return gate.Task;
        }

        Task<CommandResult<UserCallNameView>> HandleSave(Guid teamId, UpdateUserCallNameCommand cmd, CommandOptions opts)
        {
            Assert(!string.IsNullOrWhiteSpace(opts.IdempotencyKey), "IdempotencyKey must be captured before send");
            sentKeys.Add(opts.IdempotencyKey);
            if (pendingGate is { } gate)
            {
                pendingGate = null;
                return gate.Task;
            }
            return Task.FromResult(new CommandResult<UserCallNameView>
            {
                RequestId = "req-race",
                CommandId = Guid.NewGuid(),
                Data = new UserCallNameView { TeamId = teamId, CallName = cmd.CallName }
            });
        }

        ServiceSet? activeSet = MakeSet(1);
        var gateway = new ServiceGateway(() => activeSet, null);
        var profile = new UserProfileViewModel(gateway, () => Task.FromResult<Guid?>(currentTeam))
        {
            Saved = value => savedEvents.Add(value)
        };

        // 1. Team A save in flight -> switch to Team B & LoadAsync lands Team B -> late Team A success must NOT overwrite Team B.
        var loadA = profile.LoadAsync();
        WaitFor(() => loadA.IsCompleted);
        Assert(profile.SavedName == "Alpha" && profile.Draft == "Alpha", $"Initial Team A load failed: '{profile.SavedName}'");

        var gateA = new TaskCompletionSource<CommandResult<UserCallNameView>>();
        pendingGate = gateA;
        profile.Draft = "AlphaSlow";
        var saveA = profile.CommitPendingAsync();
        WaitFor(() => sentKeys.Count == 1 && profile.IsBusy);

        currentTeam = teamB;
        var loadB = profile.LoadAsync();
        WaitFor(() => loadB.IsCompleted);
        Assert(profile.SavedName == "Beta" && profile.Draft == "Beta" && !profile.IsBusy,
            $"Team B read failed to land while Team A save was in flight (saved='{profile.SavedName}', draft='{profile.Draft}', busy={profile.IsBusy})");

        gateA.SetResult(new CommandResult<UserCallNameView>
        {
            RequestId = "req-late-a",
            CommandId = Guid.NewGuid(),
            Data = new UserCallNameView { TeamId = teamA, CallName = "AlphaSlow" }
        });
        WaitFor(() => saveA.IsCompleted);
        Drain();
        Assert(profile.SavedName == "Beta" && profile.Draft == "Beta" && !profile.HasError && profile.Notice is null && savedEvents.Count == 0,
            $"Late Team A response clobbered Team B (saved='{profile.SavedName}', draft='{profile.Draft}', savedEvents={savedEvents.Count})");

        // 2. Team B save in flight -> switch back to Team A & LoadAsync lands Team A -> late Team B failure must NOT attach error to Team A.
        var gateBFail = new TaskCompletionSource<CommandResult<UserCallNameView>>();
        pendingGate = gateBFail;
        profile.Draft = "BetaFail";
        var saveB = profile.CommitPendingAsync();
        WaitFor(() => sentKeys.Count == 2 && profile.IsBusy);

        currentTeam = teamA;
        var loadA2 = profile.LoadAsync();
        WaitFor(() => loadA2.IsCompleted);
        Assert(profile.SavedName == "Alpha" && profile.Draft == "Alpha" && !profile.IsBusy,
            "Team A reload failed while Team B save was in flight");

        gateBFail.SetException(new InvalidOperationException("stale Team B failure"));
        WaitFor(() => saveB.IsCompleted);
        Drain();
        Assert(profile.SavedName == "Alpha" && profile.Draft == "Alpha" && !profile.HasError,
            $"Late Team B failure leaked error onto Team A (err='{profile.Error}')");

        // 3. Same team across connection generation switch (Gen 1 -> Gen 2): late Gen 1 response must NOT overwrite Gen 2!
        var gateGen1 = new TaskCompletionSource<CommandResult<UserCallNameView>>();
        pendingGate = gateGen1;
        profile.Draft = "Gen1Slow";
        var saveGen1 = profile.CommitPendingAsync();
        WaitFor(() => sentKeys.Count == 3 && profile.IsBusy);

        activeSet = MakeSet(2);
        var loadGen2 = profile.LoadAsync();
        WaitFor(() => loadGen2.IsCompleted);
        Assert(profile.SavedName == "Gen2Alpha" && profile.Draft == "Gen2Alpha" && !profile.IsBusy,
            $"Gen 2 load failed while Gen 1 save was in flight (saved='{profile.SavedName}', busy={profile.IsBusy})");

        gateGen1.SetResult(new CommandResult<UserCallNameView>
        {
            RequestId = "req-late-gen1",
            CommandId = Guid.NewGuid(),
            Data = new UserCallNameView { TeamId = teamA, CallName = "Gen1Slow" }
        });
        WaitFor(() => saveGen1.IsCompleted);
        Drain();
        Assert(profile.SavedName == "Gen2Alpha" && profile.Draft == "Gen2Alpha" && !profile.HasError && savedEvents.Count == 0,
            $"Late Gen 1 response clobbered Gen 2 (saved='{profile.SavedName}', savedEvents={savedEvents.Count})");

        // 4. Switching to a new team whose initial GetProjectsAsync is delayed: old team's unsaved draft must NOT be sent to new team on blur/close!
        currentGenName[(2, teamB)] = "Gen2Beta";
        profile.Draft = "UnsavedOldTeamDraft";
        Drain();
        var keysBeforeSwitch = sentKeys.Count;
        var delayedProjectsGate = new TaskCompletionSource<ProjectsResult>();
        pendingProjectsGate = delayedProjectsGate;
        currentTeam = teamB;
        var delayedLoadB = profile.LoadAsync();
        WaitFor(() => pendingProjectsGate is null); // resolveTeam finished and GetProjectsAsync is awaiting
        Assert(!profile.CanSave, "CanSave must stay false while new team's initial read is still in flight");

        // Blur / window close while Team B's initial read is still pending must NOT commit Team A's unsaved draft to Team B!
        var blockedCommit = profile.CommitPendingAsync();
        WaitFor(() => blockedCommit.IsCompleted);
        Assert(sentKeys.Count == keysBeforeSwitch,
            $"Old team's unsaved draft leaked to new team during delayed initial read (keys={sentKeys.Count}, expected={keysBeforeSwitch})");

        // Even a second LoadAsync for Team B before the first completes must NOT adopt Team A's unsaved draft as Team B's draft!
        var secondLoadB = profile.LoadAsync();
        WaitFor(() => secondLoadB.IsCompleted);
        delayedProjectsGate.SetResult(new ProjectsResult { Projects = [] });
        WaitFor(() => delayedLoadB.IsCompleted);
        Assert(profile.SavedName == "Gen2Beta" && profile.Draft == "Gen2Beta",
            $"Team B initial read did not settle draft cleanly (saved='{profile.SavedName}', draft='{profile.Draft}')");

        // Once settled on Team B, normal edits and same-team retry work as expected!
        profile.Draft = "TeamBEdited";
        Assert(profile.CanSave, "CanSave should be enabled after new team's initial read settles");
        var validCommitB = profile.CommitPendingAsync();
        WaitFor(() => validCommitB.IsCompleted);
        Assert(sentKeys.Count == keysBeforeSwitch + 1 && profile.SavedName == "TeamBEdited",
            $"Commit after settled Team B load failed (keys={sentKeys.Count}, saved='{profile.SavedName}')");
    }

    private static MainWindowViewModel CreateShell(string dataDir) =>
        new(new NullInfo(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dataDir));

    private static string AutomationPropertiesGetName(this DependencyObject element) =>
        System.Windows.Automation.AutomationProperties.GetName(element) ?? string.Empty;

    private static void WithPalette(string name, Action body)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try { body(); }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(palette);
            Drain();
        }
    }

    private static void Save(FrameworkElement element, string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        Drain();
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(dir, fileName));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var grand in Descendants<T>(child)) yield return grand;
        }
    }

    private static void SettleReveal()
    {
        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(45);
            Drain();
        }
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs = 1500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(20);
            Drain();
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("UiV9Checks: " + message);
    }

    private sealed class NullInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new(ContractInfo.ProductName, "1.0");
    }

    private sealed class NullChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
