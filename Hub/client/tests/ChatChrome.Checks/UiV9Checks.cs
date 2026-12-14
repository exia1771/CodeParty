using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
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
        Console.WriteLine("PASS: UI v9 (BrandToggleIcon collapse/expand, 2-line session list with trace summary & idle icon hidden, Material settings cards/pill switches/color-only nav icons/layered fonts/no redundant status/no Deleted nav)");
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
            Assert(appearanceToggles.Length == 5, $"expected 5 Appearance toggles, got {appearanceToggles.Length}");
            Assert(appearanceToggles.All(t => t.ToolTip is null),
                "Appearance toggles still have verbose hover tooltips");

            // 4. Pill ToggleSwitch geometry (Track CornerRadius=11, Thumb CornerRadius=8).
            var firstToggle = appearanceToggles[0];
            var track = (Border)firstToggle.Template.FindName("Track", firstToggle);
            var thumb = (Border)firstToggle.Template.FindName("Thumb", firstToggle);
            Assert(Math.Abs(track.CornerRadius.TopLeft - 11) < 0.1 && Math.Abs(thumb.CornerRadius.TopLeft - 8) < 0.1,
                $"ToggleSwitch is not pill-shaped (track={track.CornerRadius.TopLeft}, thumb={thumb.CornerRadius.TopLeft})");

            // 5. Three independent rounded font cards (upper: name + size + reset; lower: Attachment 2 recessed sub-area with stacked Chinese/English rows).
            var options = (ItemsControl)window.FindName("FontOptions");
            var fontCards = Descendants<Border>(options).Where(b => b.Name == "FontCard" && b.IsVisible).ToArray();
            var pickers = Descendants<ComboBox>(options).Where(c => c.Name == "FamilyPicker" && c.IsVisible).ToArray();
            var chinese = Descendants<ComboBox>(options).Where(c => c.Name == "ChineseFamilyPicker" && c.IsVisible).ToArray();
            var inputs = Descendants<TextBox>(options).Where(c => c.Name == "FontPixels" && c.IsVisible).ToArray();
            Assert(fontCards.Length == 3 && pickers.Length == 3 && chinese.Length == 3 && inputs.Length == 3,
                $"Expected 3 independent FontCard rows with 3 pickers/inputs each (cards={fontCards.Length}, en={pickers.Length}, zh={chinese.Length}, px={inputs.Length})");
            for (var i = 0; i < fontCards.Length; i++)
            {
                Assert(Math.Abs(fontCards[i].CornerRadius.TopLeft - 12) < 0.1,
                    $"FontCard[{i}] corner radius expected 12, got {fontCards[i].CornerRadius.TopLeft}");
                var cnBounds = chinese[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(chinese[i].RenderSize));
                var enBounds = pickers[i].TransformToAncestor(fontCards[i]).TransformBounds(new Rect(pickers[i].RenderSize));
                Assert(enBounds.Top >= cnBounds.Bottom + 4,
                    $"FontCard[{i}] Chinese/English rows should be stacked vertically (cn.Bottom={cnBounds.Bottom:F1}, en.Top={enBounds.Top:F1})");
                Assert(Math.Abs(cnBounds.Width - enBounds.Width) < 1.0 && Math.Abs(cnBounds.Right - enBounds.Right) < 1.0,
                    $"FontCard[{i}] Chinese/English pickers should align on right edge with matching widths (cn={cnBounds.Width:F1}, en={enBounds.Width:F1})");
                if (i > 0)
                {
                    var prev = fontCards[i - 1].TransformToAncestor(options).TransformBounds(new Rect(fontCards[i - 1].RenderSize));
                    var curr = fontCards[i].TransformToAncestor(options).TransformBounds(new Rect(fontCards[i].RenderSize));
                    Assert(curr.Top - prev.Bottom >= 10,
                        $"FontCard[{i}] missing vertical gap from previous card (gap={curr.Top - prev.Bottom:F1})");
                }
            }
            Assert(pickers.Concat(chinese).All(p => p.ActualWidth >= 220),
                $"Wide font pickers too narrow: min={pickers.Concat(chinese).Min(p => p.ActualWidth):F1}");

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
