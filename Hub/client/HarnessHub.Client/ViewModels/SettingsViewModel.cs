using HarnessHub.Client.Appearance;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels;

/// <summary>Local presentation preferences. Only the close-button choice is saved (by the host).</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private ThemeChoice theme = ThemeChoice.System;
    private bool isMaterialEnabled = true;
    private bool isSeeThroughGlass;
    private bool isReducedMotion;
    private bool isAmbientMotion;
    private bool closeToTray = true;
    private bool showFriendActivity = true;
    private bool enterSends = true;
    private string materialStatus = string.Empty;
    private string seeThroughStatus = string.Empty;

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
        ? "窗口收进托盘，接入服务继续接收好友消息；从托盘菜单选“退出应用”才会停止。"
        : "点关闭就退出应用，接入服务一起停止，好友这时发不进消息。";

    /// <summary>Background glow keeps drifting; off by default because it costs CPU continuously.</summary>
    public bool IsAmbientMotion
    {
        get => isAmbientMotion;
        set => SetProperty(ref isAmbientMotion, value);
    }

    /// <summary>
    /// The friend pills above the composer (2026-11-24). On by default; off removes the whole band,
    /// including its reserved backdrop, so the chat behind it is fully visible. Applies to every chat.
    /// </summary>
    public bool ShowFriendActivity
    {
        get => showFriendActivity;
        set => SetProperty(ref showFriendActivity, value);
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

    public string SendHint => EnterSends ? "Enter 发送 · Shift+Enter 换行" : "Ctrl+Enter 发送 · Enter 换行";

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
