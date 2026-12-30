using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels;

/// <summary>Local presentation preferences. Close action, friend activity, and language are saved locally.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private ThemeChoice theme = ThemeChoice.System;
    private LanguageChoice language = AppLocalization.Current.Choice;
    private bool isMaterialEnabled = true;
    private bool isSeeThroughGlass;
    private bool isReducedMotion;
    private bool isAmbientMotion;
    private bool closeToTray = true;
    private bool restorePopOuts = true;
    private bool enterSends = true;
    private bool useChatFontForComposer;
    private bool attachLongPastes = true;
    private int pasteCharacterLimit = 1000;
    public const int DefaultTimelineRenderCount = 20;
    private int timelineRenderCount = DefaultTimelineRenderCount;
    private int pasteLineLimit = 50;
    public const int DefaultMessageFoldLines = MessageBodyFold.DefaultPreviewLines;
    private int messageFoldLines = DefaultMessageFoldLines;
    private string materialStatus = string.Empty;
    private string seeThroughStatus = string.Empty;

    public SettingsViewModel()
    {
        ObserveLanguage(nameof(CloseHint), nameof(SendHint), nameof(LanguageStatus));
        TextFonts = [MenuFont, ChatFont, TimelineFont];
        foreach (var font in TextFonts)
            font.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(FontPreference.Family) or nameof(FontPreference.ChineseFamily) or nameof(FontPreference.Size))
                    OnPropertyChanged(nameof(TextFonts));
            };
    }

    public FontPreference MenuFont { get; } = new("Settings.MenuFont", 13);
    public FontPreference ChatFont { get; } = new("Settings.ChatFont", 14.5, showsComposerToggle: true);
    public FontPreference TimelineFont { get; } = new("Settings.TimelineFont", 13);
    public IReadOnlyList<FontPreference> TextFonts { get; }

    public bool UseChatFontForComposer
    {
        get => useChatFontForComposer;
        set => SetProperty(ref useChatFontForComposer, value);
    }

    public IReadOnlyList<int> TimelineRenderCountChoices { get; } = [10, 20, 50, 100, 200];

    public int TimelineRenderCount
    {
        get => timelineRenderCount;
        set { if (TimelineRenderCountChoices.Contains(value)) SetProperty(ref timelineRenderCount, value); }
    }

    public LanguageChoice Language
    {
        get => language;
        set
        {
            if (SetProperty(ref language, value))
            {
                OnPropertyChanged(nameof(IsSystemLanguage));
                OnPropertyChanged(nameof(IsChineseLanguage));
                OnPropertyChanged(nameof(IsEnglishLanguage));
                OnPropertyChanged(nameof(LanguageStatus));
            }
        }
    }

    public bool IsSystemLanguage
    {
        get => Language == LanguageChoice.System;
        set
        {
            if (value)
            {
                Language = LanguageChoice.System;
            }
        }
    }

    public bool IsChineseLanguage
    {
        get => Language == LanguageChoice.ZhCn;
        set
        {
            if (value)
            {
                Language = LanguageChoice.ZhCn;
            }
        }
    }

    public bool IsEnglishLanguage
    {
        get => Language == LanguageChoice.EnUs;
        set
        {
            if (value)
            {
                Language = LanguageChoice.EnUs;
            }
        }
    }

    public string LanguageStatus => Language == LanguageChoice.System
        ? Loc.F("Language.CurrentStatus", Loc.IsEnglish ? Loc.T("Language.EnUs") : Loc.T("Language.ZhCn"))
        : string.Empty;

    public ThemeChoice Theme
    {
        get => theme;
        set
        {
            if (SetProperty(ref theme, value))
            {
                OnPropertyChanged(nameof(IsSystemTheme));
                OnPropertyChanged(nameof(IsLightTheme));
                OnPropertyChanged(nameof(IsDarkTheme));
            }
        }
    }

    public bool IsSystemTheme
    {
        get => Theme == ThemeChoice.System;
        set
        {
            if (value)
            {
                Theme = ThemeChoice.System;
            }
        }
    }

    public bool IsLightTheme
    {
        get => Theme == ThemeChoice.Light;
        set
        {
            if (value)
            {
                Theme = ThemeChoice.Light;
            }
        }
    }

    public bool IsDarkTheme
    {
        get => Theme == ThemeChoice.Dark;
        set
        {
            if (value)
            {
                Theme = ThemeChoice.Dark;
            }
        }
    }

    public bool IsMaterialEnabled
    {
        get => isMaterialEnabled;
        set => SetProperty(ref isMaterialEnabled, value);
    }

    /// <summary>
    /// Window-wide see-through glass (2026-11-09 Exia: frosted / liquid glass that shows the windows or
    /// wallpaper behind). Needs the glass material on; Windows decides whether it can actually show.
    /// </summary>
    public bool IsSeeThroughGlass
    {
        get => isSeeThroughGlass;
        set => SetProperty(ref isSeeThroughGlass, value);
    }

    public bool IsReducedMotion
    {
        get => isReducedMotion;
        set => SetProperty(ref isReducedMotion, value);
    }

    public bool RestorePopOuts
    {
        get => restorePopOuts;
        set => SetProperty(ref restorePopOuts, value);
    }

    /// <summary>Closing the window hides it to the tray; the local service keeps running.</summary>
    public bool CloseToTray
    {
        get => closeToTray;
        set
        {
            if (SetProperty(ref closeToTray, value))
            {
                OnPropertyChanged(nameof(IsTrayCloseSelected));
                OnPropertyChanged(nameof(CloseExits));
                OnPropertyChanged(nameof(CloseHint));
            }
        }
    }

    /// <summary>
    /// Radio-button projection of the persisted preference. Only selection commits a change:
    /// WPF also writes false while unchecking the other radio, including during window creation.
    /// Treating that notification as a preference change can recursively select the other radio.
    /// </summary>
    public bool IsTrayCloseSelected
    {
        get => CloseToTray;
        set
        {
            if (value) CloseToTray = true;
        }
    }

    /// <summary>The exit radio commits only when selected, just like the tray radio.</summary>
    public bool CloseExits
    {
        get => !CloseToTray;
        set
        {
            if (value) CloseToTray = false;
        }
    }

    public string CloseHint => CloseToTray
        ? Loc.T("Settings.0123")
        : Loc.T("Settings.0124");

    /// <summary>Background glow keeps drifting; off by default because it costs CPU continuously.</summary>
    public bool IsAmbientMotion
    {
        get => isAmbientMotion;
        set => SetProperty(ref isAmbientMotion, value);
    }

    /// <summary>True: Enter sends and Shift+Enter breaks a line. False: Ctrl+Enter sends.</summary>
    public bool EnterSends
    {
        get => enterSends;
        set
        {
            if (SetProperty(ref enterSends, value))
            {
                OnPropertyChanged(nameof(SendHint));
            }
        }
    }

    public string SendHint => EnterSends ? Loc.T("Settings.0125") : Loc.T("Settings.0126");

    public bool AttachLongPastes
    {
        get => attachLongPastes;
        set => SetProperty(ref attachLongPastes, value);
    }

    public IReadOnlyList<int> PasteCharacterLimitChoices { get; } = [500, 1000, 2000, 5000, 10000, 32000];
    public IReadOnlyList<int> PasteLineLimitChoices { get; } = [20, 50, 100, 200, 500];

    public int PasteCharacterLimit
    {
        get => pasteCharacterLimit;
        set { if (PasteCharacterLimitChoices.Contains(value)) SetProperty(ref pasteCharacterLimit, value); }
    }

    public int PasteLineLimit
    {
        get => pasteLineLimit;
        set { if (PasteLineLimitChoices.Contains(value)) SetProperty(ref pasteLineLimit, value); }
    }

    public IReadOnlyList<int> MessageFoldLinesChoices { get; } = [5, 10, 15, 20, 30, 50];

    /// <summary>
    /// 消息自动收起行数（默认 10，超出才折叠）。改动后主聊天与回复浮窗里已显示的长消息按新值重新测量。
    /// 超出可保存范围的值不生效，保留当前值。
    /// </summary>
    public int MessageFoldLines
    {
        get => messageFoldLines;
        set
        {
            if (value < MessageBodyFold.MinPreviewLines || value > MessageBodyFold.MaxPreviewLines) return;
            SetProperty(ref messageFoldLines, value);
            // 每次赋值都同步共享值：恢复保存的偏好时即使与当前值相同，也要让共享折叠行为回到该值。
            MessageBodyFold.PreviewLines = value;
        }
    }

    /// <summary>Rows of the ⌄ branch quick list (default 10); the branch window always lists every branch.</summary>
    public int BranchQuickListLimit
    {
        get => Branches.ConversationBranchesViewModel.QuickListLimit;
        set
        {
            if (value < 1 || value == Branches.ConversationBranchesViewModel.QuickListLimit) return;
            Branches.ConversationBranchesViewModel.QuickListLimit = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<int> BranchQuickListLimitChoices => Branches.ConversationBranchesViewModel.QuickListLimitChoices;

    /// <summary>What the material setting resolved to on this machine, set by the view.</summary>
    public string MaterialStatus
    {
        get => materialStatus;
        set => SetProperty(ref materialStatus, value);
    }

    /// <summary>What the see-through glass setting resolved to on this machine, set by the view.</summary>
    public string SeeThroughStatus
    {
        get => seeThroughStatus;
        set => SetProperty(ref seeThroughStatus, value);
    }
}
