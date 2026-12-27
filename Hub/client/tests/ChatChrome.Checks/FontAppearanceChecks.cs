using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;

/// <summary>
/// Real-window checks for the shared 3-group font/size resource system, AllSettingsWindow
/// left+right live updates, 「同时用于输入框」 toggle, shared floating surfaces, and host
/// WindowPreferencesStore persistence.
/// </summary>
internal static class FontAppearanceChecks
{
    public static void Run(string? screenshots)
    {
        CheckSharedResourcesAndHierarchy();
        CheckSettingsWindowAndComposerToggle(screenshots);
        CheckHostPreferencesPersistence();
        using var fixture = Phase1MainWindowFixture.Open(width: 1400, height: 1150, theme: ThemeChoice.Light, railExpanded: true);
        CheckMemberPanels(fixture, screenshots);
        ChatRedesignPhase1Checks.CheckFontSettings(fixture, screenshots);
        Console.WriteLine("PASS: font appearance (3-group derived sizes, immutable base fonts, AllSettingsWindow live left+right, ChatFont composer toggle, shared ToolTip/HubWindow/ActivityFlyout, host JSON persistence)");
    }

    private static void CheckMemberPanels(Phase1MainWindowFixture fixture, string? screenshots)
    {
        var menu = fixture.Shell.Settings.MenuFont;
        var originalFamily = menu.Family;
        var originalSize = menu.Size;
        var chatWindow = new ChatWindow(new ChatWindowViewModel(fixture.Shell, fixture.Group))
            { Width = 1100, Height = 800, ShowInTaskbar = false, ShowActivated = false };
        chatWindow.Show();
        try
        {
            Drain();
            var panels = new[] { fixture.ChatView, (ChatView)chatWindow.FindName("Chat") }.Select(chat =>
            {
                var panel = chat.MemberPanel!;
                if (!panel.IsVisible)
                {
                    var toggle = (Button)chat.FindName("MembersAndTasksButton");
                    ((IInvokeProvider)new ButtonAutomationPeer(toggle).GetPattern(PatternInterface.Invoke)!).Invoke();
                    Drain();
                }
                var labels = Descendants<TextBlock>(panel).Where(t => t.IsVisible).ToArray();
                return (Panel: panel, Heading: (TextBlock)panel.FindName("OverflowHeading"),
                    Section: labels.First(t => t.Name == "SectionHeaderTitle"), Name: labels.First(t => t.Name == "OverflowName"));
            }).ToArray();
            Assert(panels[0].Panel != panels[1].Panel && panels.All(p => p.Panel.IsVisible && p.Name.FontSize == 13.5),
                "both member panels must be visible at the original size");
            Phase1MainWindowFixture.SaveElement(panels[0].Panel, screenshots, "menu-members-original.png");
            menu.Family = PickFont(menu, "Georgia", "Consolas");
            menu.Size = 18;
            Drain();
            foreach (var p in panels)
            {
                Assert(p.Heading.IsVisible && p.Section.IsVisible && p.Name.IsVisible && p.Heading.FontSize == 18.5
                    && p.Section.FontSize == 16.5 && p.Name.FontSize == 18.5
                    && ReferenceEquals(p.Name.FontFamily, p.Panel.FindResource("Font.Menu"))
                    && ReferenceEquals(p.Heading.FontFamily, p.Panel.FindResource("Font.MenuDisplay")),
                    $"open member list did not scale immediately: {p.Heading.FontSize}, {p.Section.FontSize}, {p.Name.FontSize}");
            }
            Phase1MainWindowFixture.SaveElement(panels[0].Panel, screenshots, "menu-members-main.png");
            Phase1MainWindowFixture.SaveElement(panels[1].Panel, screenshots, "menu-members-chat.png");
            menu.Size = 24;
            Drain();
            Assert(panels.All(p => p.Heading.FontSize == 24.5 && p.Name.FontSize == 24.5 && p.Section.FontSize == 22.5),
                "member panels did not follow a second menu size change");
        }
        finally
        {
            menu.Family = originalFamily;
            menu.Size = originalSize;
            chatWindow.Close();
            Drain();
        }
    }

    private static void CheckSharedResourcesAndHierarchy()
    {
        var app = Application.Current;
        var baseUi = (FontFamily)app.FindResource("Font.Ui");
        var baseDisplay = (FontFamily)app.FindResource("Font.Display");
        var baseMention = (FontFamily)app.FindResource("Font.Mention");
        var baseIcon = (FontFamily)app.FindResource("Font.Icon");
        var baseCode = (FontFamily)app.FindResource("Font.Code");

        var settings = new SettingsViewModel();
        try
        {
            FontAppearance.Apply(settings);

            Assert(Equals(app.FindResource("Font.Menu"), baseUi), "default Font.Menu must equal Font.Ui");
            Assert(Equals(app.FindResource("Font.MenuDisplay"), baseDisplay), "default Font.MenuDisplay must equal Font.Display");
            Assert(Equals(app.FindResource("Font.Composer"), baseUi), "default Font.Composer must follow Font.Menu");
            Assert(DoubleRes("Size.Menu") == 13.0 && DoubleRes("Size.MenuSub") == 12.0 && DoubleRes("Size.MenuHeading") == 15.5
                && DoubleRes("Size.MenuCaption") == 12.5 && DoubleRes("Line.MenuCaption") == 19.0,
                $"unexpected default Menu derived sizes: Menu={DoubleRes("Size.Menu")}, Sub={DoubleRes("Size.MenuSub")}, Heading={DoubleRes("Size.MenuHeading")}, CaptionLine={DoubleRes("Line.MenuCaption")}");
            Assert(DoubleRes("Size.Composer") == 13.5 && DoubleRes("Size.ComposerHint") == 13.0 && DoubleRes("Line.Composer") == 22.0,
                $"unexpected default Composer sizes: Size={DoubleRes("Size.Composer")}, Hint={DoubleRes("Size.ComposerHint")}, Line={DoubleRes("Line.Composer")}");
            Assert(DoubleRes("Size.ChatBody") == 14.5 && DoubleRes("Size.TimelineBody") == 13.0 && DoubleRes("Size.TimelineName") == 15.0,
                "unexpected default ChatBody / TimelineBody sizes");

            // Visually distinct CJK + Latin fonts and sizes across all 3 groups.
            var cjkA = PickFont(settings.MenuFont, "SimSun", "NSimSun", "FangSong", "KaiTi");
            var cjkB = PickFont(settings.ChatFont, "KaiTi", "FangSong", "SimHei", "SimSun");
            var latinA = PickFont(settings.MenuFont, "Consolas", "Courier New", "Georgia");
            var latinB = PickFont(settings.ChatFont, "Georgia", "Times New Roman", "Arial");
            var latinC = PickFont(settings.TimelineFont, "Courier New", "Consolas", "Arial");

            settings.MenuFont.ChineseFamily = cjkA;
            settings.MenuFont.Family = latinA;
            settings.MenuFont.Size = 17;
            settings.ChatFont.ChineseFamily = cjkB;
            settings.ChatFont.Family = latinB;
            settings.ChatFont.Size = 19;
            settings.TimelineFont.ChineseFamily = cjkA;
            settings.TimelineFont.Family = latinC;
            settings.TimelineFont.Size = 16;
            FontAppearance.Apply(settings);

            var menuFont = (FontFamily)app.FindResource("Font.Menu");
            var menuDisplayFont = (FontFamily)app.FindResource("Font.MenuDisplay");
            var chatFont = (FontFamily)app.FindResource("Font.ChatBody");
            var timelineFont = (FontFamily)app.FindResource("Font.TimelineBody");

            Assert(menuFont.FamilyMaps.Count == 2 && menuFont.FamilyMaps[0].Target.StartsWith(cjkA + ",", StringComparison.Ordinal)
                && menuFont.FamilyMaps[1].Target.StartsWith(latinA + ",", StringComparison.Ordinal),
                "Font.Menu did not compose distinct CJK + Latin families");
            Assert(menuDisplayFont.FamilyMaps.Count == 2 && menuDisplayFont.FamilyMaps[0].Target.StartsWith(cjkA + ",", StringComparison.Ordinal)
                && menuDisplayFont.FamilyMaps[1].Target.StartsWith(latinA + ",", StringComparison.Ordinal),
                "Font.MenuDisplay did not follow MenuFont CJK + Latin families");
            Assert(chatFont.FamilyMaps[0].Target.StartsWith(cjkB + ",", StringComparison.Ordinal)
                && chatFont.FamilyMaps[1].Target.StartsWith(latinB + ",", StringComparison.Ordinal),
                "Font.ChatBody did not compose distinct CJK + Latin families");
            Assert(timelineFont.FamilyMaps[1].Target.StartsWith(latinC + ",", StringComparison.Ordinal),
                "Font.TimelineBody did not compose distinct Latin family");

            // Strict monotonic Menu derived size hierarchy at m=17 (+4px over default 13).
            double[] menuLadder =
            [
                DoubleRes("Size.Menu9"), DoubleRes("Size.MenuMicro"), DoubleRes("Size.MenuBadge"),
                DoubleRes("Size.MenuTiny"), DoubleRes("Size.MenuSmall"), DoubleRes("Size.MenuCompact"),
                DoubleRes("Size.MenuSub"), DoubleRes("Size.MenuCaption"), DoubleRes("Size.Menu"),
                DoubleRes("Size.MenuBody"), DoubleRes("Size.MenuMedium"), DoubleRes("Size.MenuLead"),
                DoubleRes("Size.MenuSubtitle"), DoubleRes("Size.MenuHeading"), DoubleRes("Size.MenuLarge"),
                DoubleRes("Size.MenuLargePlus"), DoubleRes("Size.MenuTitle"), DoubleRes("Size.MenuMetric"),
                DoubleRes("Size.MenuPageTitle"), DoubleRes("Size.MenuSectionTitle"), DoubleRes("Size.MenuHero"),
                DoubleRes("Size.MenuHeroLarge"), DoubleRes("Size.MenuDisplay"), DoubleRes("Size.MenuKpi"),
                DoubleRes("Size.MenuKpiLarge")
            ];
            for (var i = 1; i < menuLadder.Length; i++)
                Assert(menuLadder[i] > menuLadder[i - 1], $"Menu size ladder not strictly monotonic at index {i}: {menuLadder[i - 1]} -> {menuLadder[i]}");
            Assert(DoubleRes("Size.MenuHeading") == 19.5 && DoubleRes("Size.MenuPageTitle") == 22.5 && DoubleRes("Size.MenuSub") == 16.0
                && DoubleRes("Size.MenuCaption") == 16.5 && DoubleRes("Line.MenuCaption") == 25.0,
                $"Menu derived sizes at m=17 mismatch: Heading={DoubleRes("Size.MenuHeading")}, PageTitle={DoubleRes("Size.MenuPageTitle")}, Sub={DoubleRes("Size.MenuSub")}, CaptionLine={DoubleRes("Line.MenuCaption")}");
            Assert(DoubleRes("WorkTimeline.Font.Body") == 16.0 && DoubleRes("WorkTimeline.Font.Title") == 16.5,
                "WorkTimeline.Font.* did not track MenuFont size");

            // Chat & Timeline derived sizes independent of Menu.
            Assert(DoubleRes("Size.ChatBody") == 19.0 && DoubleRes("Size.ChatBodyMedium") == 18.5 && DoubleRes("Size.ChatBodyCaption") == 17.0 && DoubleRes("Size.ChatBodySub") == 15.5,
                "ChatBody derived sizes did not track ChatFont.Size=19");
            Assert(DoubleRes("Size.TimelineBody") == 16.0 && DoubleRes("Size.TimelineName") == 18.0 && DoubleRes("Size.TimelineSub") == 15.0 && DoubleRes("Size.TimelineSmall") == 14.0,
                "Timeline derived sizes did not track TimelineFont.Size=16");

            // Composer follows Menu when toggle is OFF, ChatBody when toggle is ON.
            Assert(ReferenceEquals(app.FindResource("Font.Composer"), menuFont) && DoubleRes("Size.Composer") == 17.5 && DoubleRes("Size.ComposerHint") == 17.0,
                "Composer did not follow MenuFont while UseChatFontForComposer=false");

            settings.UseChatFontForComposer = true;
            FontAppearance.Apply(settings);
            Assert(ReferenceEquals(app.FindResource("Font.Composer"), chatFont) && DoubleRes("Size.Composer") == 19.0
                && DoubleRes("Line.Composer") == Math.Round(19.0 * 1.6) && DoubleRes("Size.ComposerHint") == 18.5,
                "Composer did not switch to ChatFont when UseChatFontForComposer=true");

            // Small-size lower clamp safety (m=9).
            settings.MenuFont.Size = 9;
            settings.UseChatFontForComposer = false;
            FontAppearance.Apply(settings);
            Assert(DoubleRes("Size.Menu9") == 7.0 && DoubleRes("Size.MenuSub") == 9.5 && DoubleRes("Size.Composer") == 9.5,
                $"small-size clamping mismatch: Menu9={DoubleRes("Size.Menu9")}, Sub={DoubleRes("Size.MenuSub")}");

            // Immutable base keys must NEVER be overwritten and must never name Segoe UI Emoji (WindowComposerChecks.cs:647).
            Assert(ReferenceEquals(app.FindResource("Font.Ui"), baseUi), "Font.Ui was mutated");
            Assert(ReferenceEquals(app.FindResource("Font.Display"), baseDisplay), "Font.Display was mutated");
            Assert(ReferenceEquals(app.FindResource("Font.Mention"), baseMention), "Font.Mention was mutated");
            Assert(ReferenceEquals(app.FindResource("Font.Icon"), baseIcon), "Font.Icon was mutated");
            Assert(ReferenceEquals(app.FindResource("Font.Code"), baseCode), "Font.Code was mutated");
            foreach (var key in new[] { "Font.Ui", "Font.Display", "Font.Mention", "Font.Code" })
                Assert(!((FontFamily)app.FindResource(key)).Source.Contains("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase),
                    $"{key} unexpectedly referenced Segoe UI Emoji");

            // English-only MenuFont preserves Font.Ui source as the CJK FamilyMap target (ChatRedesignPhase1Checks.cs:3157).
            settings.MenuFont.ChineseFamily = string.Empty;
            settings.MenuFont.Family = latinA;
            settings.MenuFont.Size = 15;
            FontAppearance.Apply(settings);
            var englishOnlyMenu = (FontFamily)app.FindResource("Font.Menu");
            Assert(englishOnlyMenu.FamilyMaps[0].Target == baseUi.Source,
                $"English-only MenuFont CJK target drifted: '{englishOnlyMenu.FamilyMaps[0].Target}' vs '{baseUi.Source}'");
        }
        finally
        {
            FontAppearance.Apply(new SettingsViewModel());
        }
    }

    private static void CheckSettingsWindowAndComposerToggle(string? screenshots)
    {
        var originalChoice = AppLocalization.Current.Choice;
        var originalSystem = AppLocalization.Current.SystemCulture;
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-font-appearance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher);
            var model = new MainWindowViewModel(connection, new AvatarStore(tempDir, connection), new AttachmentFiles(tempDir, connection));
            model.Settings.IsReducedMotion = true;
            model.AllSettings.IsAppearance = true;

            var main = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 1040, Height = 720 };
            main.Show();
            Drain();
            model.AllSettings.IsAppearance = true;
            Drain();

            var settingsWindow = new AllSettingsWindow(model, _ => { })
            {
                Width = 920,
                Height = 680,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            settingsWindow.Show();
            try
            {
                Drain();
                settingsWindow.UpdateLayout();
                Drain();

                // 1. Composer toggle appears ONLY under 「会话正文字体」 card, default OFF.
                var fontOptions = (ItemsControl)settingsWindow.FindName("FontOptions");
                var fontCards = Descendants<Border>(fontOptions).Where(b => b.Name == "FontCard" && b.IsVisible).ToArray();
                Assert(fontCards.Length == 3, $"expected 3 FontCards, got {fontCards.Length}");
                var visibleToggles = Descendants<CheckBox>(fontOptions).Where(c => c.Name == "ChatFontComposerToggle" && c.IsVisible).ToArray();
                Assert(visibleToggles.Length == 1, $"expected exactly 1 visible ChatFontComposerToggle, got {visibleToggles.Length}");
                var composerToggle = visibleToggles[0];
                Assert(IsDescendantOf(composerToggle, fontCards[1])
                    && !IsDescendantOf(composerToggle, fontCards[0])
                    && !IsDescendantOf(composerToggle, fontCards[2]),
                    "ChatFontComposerToggle must sit only inside the ChatFont card (index 1)");
                Assert(composerToggle.IsChecked == false && !model.Settings.UseChatFontForComposer,
                    "ChatFontComposerToggle must default to OFF");
                Assert(Equals(composerToggle.Content, "同时用于输入框"),
                    $"unexpected zh-CN toggle label: '{composerToggle.Content}'");

                // Search keywords find Appearance for 「输入框」 / 「composer」.
                model.AllSettings.SearchText = "输入框";
                Drain();
                Assert(model.AllSettings.Nav["Appearance"], "search '输入框' did not match Appearance");
                model.AllSettings.SearchText = "composer";
                Drain();
                Assert(model.AllSettings.Nav["Appearance"], "search 'composer' did not match Appearance");
                model.AllSettings.SearchText = string.Empty;
                Drain();

                // Language switch updates toggle label live.
                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(Equals(composerToggle.Content, "Also use in message input"),
                    $"unexpected en-US toggle label: '{composerToggle.Content}'");
                AppLocalization.Current.Apply(LanguageChoice.ZhCn);
                Drain();

                Save(settingsWindow, screenshots, "font-settings-default.png");

                // 2. Live update on ALREADY-OPEN AllSettingsWindow (left rail + right panel) & shared ToolTip + ActivityFlyoutView.
                var cjk = PickFont(model.Settings.MenuFont, "SimSun", "NSimSun", "FangSong");
                var latin = PickFont(model.Settings.MenuFont, "Consolas", "Courier New", "Georgia");
                var chatCjk = PickFont(model.Settings.ChatFont, "KaiTi", "FangSong", "SimHei", "SimSun");
                var chatLatin = PickFont(model.Settings.ChatFont, "Georgia", "Times New Roman", "Arial");

                var navFirst = (RadioButton)settingsWindow.FindName("FirstCategory");
                var navMcp = (RadioButton)settingsWindow.FindName("McpCategory");
                var themeTitle = (TextBlock)settingsWindow.FindName("ThemeSectionTitle");
                var areaLabel = Descendants<TextBlock>(fontCards[1]).Single(t => t.Name == "AreaLabel");
                var cnLabel = Descendants<TextBlock>(fontCards[1]).Single(t => t.Name == "ChineseFontLabel");
                var glassToggle = (CheckBox)settingsWindow.FindName("GlassMaterialToggle");
                var glassHint = (TextBlock)settingsWindow.FindName("GlassMaterialHint");
                var searchBox = (TextBox)settingsWindow.FindName("SettingsSearchBox");
                var serverUrlBox = (TextBox)settingsWindow.FindName("ServerUrlBox");
                var releaseNotes = (SelectableMessage)settingsWindow.FindName("ReleaseNotesText");
                var navIcon = Descendants<TextBlock>(navFirst).First();

                var tip = new ToolTip { Content = "菜单字体提示", PlacementTarget = navFirst };
                tip.IsOpen = true;
                var flyout = new ActivityFlyoutView();
                var flyoutHost = new Window
                {
                    Style = (Style)Application.Current.FindResource("HubWindow"),
                    Content = flyout,
                    Width = 440,
                    Height = 320,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                flyoutHost.Show();
                Drain();

                try
                {
                    var expectedMenuFontBefore = (FontFamily)Application.Current.FindResource("Font.Ui");
                    Assert(Equals(settingsWindow.FontFamily, expectedMenuFontBefore) && settingsWindow.FontSize == 12.0,
                        $"default AllSettingsWindow root font/size mismatch (size={settingsWindow.FontSize})");
                    Assert(Equals(flyoutHost.FontFamily, expectedMenuFontBefore) && flyoutHost.FontSize == 12.0,
                        $"default HubWindow root font/size mismatch (size={flyoutHost.FontSize})");
                    Assert(Equals(tip.FontFamily, expectedMenuFontBefore) && tip.FontSize == 12.5,
                        "default ToolTip did not start on Font.Menu / Size.MenuCaption");
                    Assert(Equals(releaseNotes.FontFamily, expectedMenuFontBefore)
                        && releaseNotes.FontSize == 12.5 && releaseNotes.LineHeight == 19.0,
                        $"default ReleaseNotesText density mismatch (size={releaseNotes.FontSize}, line={releaseNotes.LineHeight})");
                    Assert(Equals(flyout.Resources["WorkTimeline.Font.Body"], 15.0),
                        $"default ActivityFlyoutView WorkTimeline.Font.Body mismatch: {flyout.Resources["WorkTimeline.Font.Body"]}");

                    // Switch MenuFont family + size live while windows and tooltip are open.
                    model.Settings.MenuFont.ChineseFamily = cjk;
                    model.Settings.MenuFont.Family = latin;
                    model.Settings.MenuFont.Size = 17;
                    Drain();
                    settingsWindow.UpdateLayout();
                    Drain();

                    var expectedMenu = (FontFamily)Application.Current.FindResource("Font.Menu");
                    Assert(ReferenceEquals(settingsWindow.FontFamily, expectedMenu) && settingsWindow.FontSize == 16.0,
                        $"AllSettingsWindow root did not update live to Font.Menu / Size.MenuSub (16), got {settingsWindow.FontSize}");
                    Assert(ReferenceEquals(navFirst.FontFamily, expectedMenu) && navFirst.FontSize == 17.0 && navMcp.FontSize == 16.0,
                        $"left rail did not update live (top={navFirst.FontSize}, sub={navMcp.FontSize})");
                    Assert(ReferenceEquals(themeTitle.FontFamily, expectedMenu) && themeTitle.FontSize == 19.5,
                        $"right-panel primary heading did not update live (size={themeTitle.FontSize})");
                    Assert(ReferenceEquals(areaLabel.FontFamily, expectedMenu) && areaLabel.FontSize == 19.5
                        && ReferenceEquals(cnLabel.FontFamily, expectedMenu) && cnLabel.FontSize == 17.0
                        && ReferenceEquals(glassToggle.FontFamily, expectedMenu) && glassToggle.FontSize == 18.5
                        && ReferenceEquals(glassHint.FontFamily, expectedMenu) && glassHint.FontSize == 16.5
                        && ReferenceEquals(searchBox.FontFamily, expectedMenu) && searchBox.FontSize == 17.0,
                        "right-panel cards/labels/toggles/inputs did not scale live with MenuFont");
                    Assert(areaLabel.FontSize > glassToggle.FontSize && glassToggle.FontSize > cnLabel.FontSize && cnLabel.FontSize > glassHint.FontSize,
                        "reading hierarchy broken after MenuFont size increase");
                    Assert(Equals(navIcon.FontFamily, Application.Current.FindResource("Font.Icon")),
                        "NavIcon lost Font.Icon exception");
                    Assert(Equals(serverUrlBox.FontFamily, Application.Current.FindResource("Font.Code")),
                        "ServerUrlBox lost Font.Code monospace exception");
                    Assert(ReferenceEquals(releaseNotes.FontFamily, expectedMenu)
                        && releaseNotes.FontSize == 16.5
                        && releaseNotes.LineHeight == 25.0,
                        $"ReleaseNotesText did not follow MenuFont/Size/Line.MenuCaption (size={releaseNotes.FontSize}, line={releaseNotes.LineHeight})");
                    Assert(ReferenceEquals(tip.FontFamily, expectedMenu) && tip.FontSize == 16.5,
                        $"open ToolTip did not update live (size={tip.FontSize})");
                    Assert(ReferenceEquals(flyoutHost.FontFamily, expectedMenu) && flyoutHost.FontSize == 16.0,
                        $"HubWindow style did not update live to Font.Menu / Size.MenuSub (16), got {flyoutHost.FontSize}");
                    Assert(((TextBlock)flyout.FindName("FlyoutEmpty")).FontSize == 19
                        && ReferenceEquals(flyout.FontFamily, expectedMenu), "activity popup labels missed the new menu font");
                    Assert(Equals(flyout.Resources["WorkTimeline.Font.Body"], 19.0) && Equals(flyout.Resources["WorkTimeline.Font.Title"], 19.5),
                        $"open ActivityFlyoutView did not update local WorkTimeline.Font.* live (Body={flyout.Resources["WorkTimeline.Font.Body"]})");

                    // 3. Toggle 「同时用于输入框」 ON & OFF via the real CheckBox in AllSettingsWindow.
                    model.Settings.ChatFont.ChineseFamily = chatCjk;
                    model.Settings.ChatFont.Family = chatLatin;
                    model.Settings.ChatFont.Size = 19;
                    Drain();

                    Assert(ReferenceEquals(Application.Current.FindResource("Font.Composer"), expectedMenu)
                        && DoubleRes("Size.Composer") == 17.5,
                        "Composer changed while toggle was still OFF");

                    composerToggle.IsChecked = true;
                    Drain();
                    var expectedChat = (FontFamily)Application.Current.FindResource("Font.ChatBody");
                    Assert(model.Settings.UseChatFontForComposer
                        && ReferenceEquals(Application.Current.FindResource("Font.Composer"), expectedChat)
                        && DoubleRes("Size.Composer") == 19.0
                        && DoubleRes("Size.ComposerHint") == 18.5,
                        "toggling ChatFontComposerToggle ON did not switch Font.Composer / Size.Composer to ChatFont");

                    // Changing ChatFont updates Composer live; changing MenuFont does not disturb Composer while ON.
                    model.Settings.ChatFont.Size = 21;
                    model.Settings.MenuFont.Size = 15;
                    Drain();
                    Assert(DoubleRes("Size.Composer") == 21.0 && DoubleRes("Size.ComposerHint") == 20.5,
                        "Composer did not track ChatFont size independently while toggle ON");

                    var samples = Descendants<TextBlock>(fontOptions).Where(t => t.Name == "Sample").ToArray();
                    Assert(samples.Length == 3 && ReferenceEquals(samples[0].FontFamily, expectedMenu)
                        && ReferenceEquals(samples[1].FontFamily, expectedChat)
                        && ReferenceEquals(samples[2].FontFamily, Application.Current.FindResource("Font.TimelineBody"))
                        && samples.Select(s => s.FontSize).SequenceEqual(model.Settings.TextFonts.Select(f => f.Size)),
                        "each preview must reflect its own live family and size");
                    Save(settingsWindow, screenshots, "font-settings-custom-toggle-on.png");

                    // Toggle OFF reverts Composer immediately to MenuFont (m=15 -> 15.5 / 15).
                    composerToggle.IsChecked = false;
                    Drain();
                    Assert(!model.Settings.UseChatFontForComposer
                        && ReferenceEquals(Application.Current.FindResource("Font.Composer"), Application.Current.FindResource("Font.Menu"))
                        && DoubleRes("Size.Composer") == 15.5
                        && DoubleRes("Size.ComposerHint") == 15.0,
                        "toggling ChatFontComposerToggle OFF did not revert Composer to MenuFont");
                }
                finally
                {
                    tip.IsOpen = false;
                    flyoutHost.Close();
                    Drain();
                }
            }
            finally
            {
                settingsWindow.Close();
                main.Close();
                Drain();
            }
        }
        finally
        {
            FontAppearance.Apply(new SettingsViewModel());
            AppLocalization.Current.SetSystemCultureForTesting(originalSystem);
            AppLocalization.Current.Apply(originalChoice);
            TryDeleteDirectory(tempDir);
        }
    }

    private static void CheckHostPreferencesPersistence()
    {
        var hostDll = FindBuiltHostAssembly();
        Assert(hostDll is not null, "could not locate built HarnessHub.Host.dll for persistence verification");

        var hostAssembly = Assembly.LoadFrom(hostDll!);
        var storeType = hostAssembly.GetType("HarnessHub.Host.WindowPreferencesStore", throwOnError: true)!;
        var appType = hostAssembly.GetType("HarnessHub.Host.App", throwOnError: true)!;
        var loadMethod = storeType.GetMethod("Load", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var followMethod = appType.GetMethod("FollowClosePreference", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        var tempDir = Path.Combine(Path.GetTempPath(), "hh-host-prefs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var prefsPath = Path.Combine(tempDir, "window-preferences.json");

            File.WriteAllText(prefsPath, """{"menu_font_size":72,"chat_font_size":36,"timeline_font_size":24.5}""");
            var oversized = new SettingsViewModel();
            followMethod.Invoke(null, [oversized, tempDir]);
            FontAppearance.Apply(oversized);
            Assert(oversized.TextFonts.All(font => font.Size == 24)
                && DoubleRes("Size.Menu") == 24 && DoubleRes("Size.ChatBody") == 24 && DoubleRes("Size.TimelineBody") == 24,
                "oversized persisted fonts must be capped before applying menu, chat and timeline resources");

            // 1. Legacy JSON without use_chat_font_for_composer defaults to false.
            File.WriteAllText(prefsPath, """{"close_to_tray":true,"chat_font":"Georgia","chat_font_size":18}""");
            var legacySettings = new SettingsViewModel();
            followMethod.Invoke(null, [legacySettings, tempDir]);
            Assert(legacySettings.RestorePopOuts, "legacy preferences must keep independent window restore enabled");
            legacySettings.RestorePopOuts = false;
            var disabled = new SettingsViewModel();
            followMethod.Invoke(null, [disabled, tempDir]);
            Assert(!disabled.RestorePopOuts && disabled.CloseToTray, "restore preference was lost or changed the tray preference");
            legacySettings.RestorePopOuts = true;
            Assert(!legacySettings.UseChatFontForComposer && legacySettings.ChatFont.Size == 18,
                "legacy preferences did not default UseChatFontForComposer to false");

            // 2. Enabling toggle persists use_chat_font_for_composer=true to disk.
            legacySettings.UseChatFontForComposer = true;
            var jsonAfterOn = File.ReadAllText(prefsPath);
            Assert(jsonAfterOn.Contains("\"use_chat_font_for_composer\":true", StringComparison.Ordinal),
                $"expected persisted true flag in JSON, got: {jsonAfterOn}");

            // 3. Reopen/restart restores UseChatFontForComposer=true and applies Font.Composer -> Font.ChatBody.
            var reopened = new SettingsViewModel();
            followMethod.Invoke(null, [reopened, tempDir]);
            FontAppearance.Apply(reopened);
            Assert(reopened.RestorePopOuts && reopened.UseChatFontForComposer && reopened.ChatFont.Size == 18
                && ReferenceEquals(Application.Current.FindResource("Font.Composer"), Application.Current.FindResource("Font.ChatBody"))
                && DoubleRes("Size.Composer") == 18.0,
                "reopened session did not restore UseChatFontForComposer=true into Font.Composer/Size.Composer");

            // 4. Disabling toggle persists false and restores false on next reopen.
            reopened.UseChatFontForComposer = false;
            var loaded = loadMethod.Invoke(null, [tempDir]);
            var prop = loaded!.GetType().GetProperty("UseChatFontForComposer")!;
            Assert(Equals(prop.GetValue(loaded), false), "WindowPreferencesStore.Load did not read back false");

            var reopenedOff = new SettingsViewModel();
            followMethod.Invoke(null, [reopenedOff, tempDir]);
            FontAppearance.Apply(reopenedOff);
            Assert(!reopenedOff.UseChatFontForComposer
                && ReferenceEquals(Application.Current.FindResource("Font.Composer"), Application.Current.FindResource("Font.Menu")),
                "reopened session did not restore UseChatFontForComposer=false");
        }
        finally
        {
            FontAppearance.Apply(new SettingsViewModel());
            TryDeleteDirectory(tempDir);
        }
    }

    private static string? FindBuiltHostAssembly()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var hubDir = Path.Combine(dir.FullName, "app", "HarnessHub.Host", "bin");
            if (!Directory.Exists(hubDir)) continue;
            var checksBin = Path.Combine(dir.FullName, "client", "tests", "ChatChrome.Checks", "bin");
            var matching = Path.Combine(hubDir, Path.GetRelativePath(checksBin, AppContext.BaseDirectory), "HarnessHub.Host.dll");
            if (File.Exists(matching)) return matching;
            var release = Path.Combine(hubDir, "Release", "net10.0-windows", "HarnessHub.Host.dll");
            if (File.Exists(release)) return release;
            var debug = Path.Combine(hubDir, "Debug", "net10.0-windows", "HarnessHub.Host.dll");
            if (File.Exists(debug)) return debug;
        }
        return null;
    }

    private static string PickFont(FontPreference preference, params string[] candidates)
    {
        foreach (var candidate in candidates)
            if (preference.Families.Contains(candidate)) return candidate;
        return preference.Families.First(name => name.Length > 0);
    }

    private static double DoubleRes(string key) => (double)Application.Current.FindResource(key);

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        Drain();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(content.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(content.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FontAppearanceChecks: " + message);
    }
}
