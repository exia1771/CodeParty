using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Contracts;
using MessageBox = System.Windows.MessageBox;

namespace HarnessHub.Host;

/// <summary>
/// The desktop client process (2026-11-08 server / client split). It only runs the WPF client and connects
/// to the separately running HarnessHub service through the authenticated desktop protocol. It never starts,
/// stops or migrates the service, never opens a database and never reads the service's data directory.
/// The window opens whether or not the service is online; closing it only ends this client.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string DefaultSingleInstanceName = @"Local\HarnessHub.SingleInstance";
    private const string DefaultActivationName = @"Local\HarnessHub.Activate";

    private ServerConnection? server;
    private UiStateStore? uiState;
    private Mutex? singleInstance;
    private EventWaitHandle? activationEvent;
    private Thread? activationThread;
    private TrayIcon? trayIcon;
    private MentionAttentionCoordinator? mentionAttention;
    private string clientDirectory = string.Empty;
    private bool exitOnClose;
    private bool explicitExit;

    protected override void OnStartup(StartupEventArgs eventArgs)
    {
        base.OnStartup(eventArgs);

        exitOnClose = eventArgs.Args.Contains("--exit-on-close", StringComparer.Ordinal);
        var openUpdates = eventArgs.Args.Contains("--open-updates", StringComparer.Ordinal);
        if (!TryAcquireSingleInstance())
        {
            Shutdown(0);
            return;
        }

        try
        {
            clientDirectory = ClientDataPaths.Prepare();
            AppLocalization.Current.Apply(LanguagePreferencesStore.LoadFrom(clientDirectory));
            server = new ServerConnection(new ServerConnectionStore(clientDirectory), Dispatcher);
            uiState = new UiStateStore(Path.Combine(clientDirectory, "data"));
            var viewModel = new MainWindowViewModel(
                server,
                new AvatarStore(clientDirectory, server),
                new AttachmentFiles(clientDirectory, server),
                new WindowsUpdateInstallerLauncher())
            {
                UiState = uiState
            };
            viewModel.SetExitForUpdateHandler(ExitApplication);

            var window = new MainWindow(viewModel);
            MainWindow = window;
            WindowPlacementStore.Apply(window, WindowPlacementStore.Load(clientDirectory));
            FollowClosePreference(viewModel.Settings, clientDirectory);
            window.Closing += OnMainWindowClosing;
            window.Closed += OnMainWindowClosed;
            window.Show();
            if (openUpdates)
            {
                viewModel.OpenUpdateSettings();
            }

            if (!exitOnClose)
            {
                try
                {
                    trayIcon = new TrayIcon(ShowMainWindow, ExitApplication);
                }
                catch
                {
                    // If the tray cannot be created, closing the window falls back to a normal exit.
                    trayIcon = null;
                }
            }

            // Always attach mention attention (taskbar flash + optional tray balloon), even without a tray icon.
            mentionAttention = new MentionAttentionCoordinator(window, viewModel, NotifyTrayMention, RevealMainWindow);
            viewModel.UserMentioned += OnUserMentioned;

            StartActivationListener();
            // Connect in the background; the window already works (settings, demo) without the service.
            server.Start();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Loc.F("Host.0001", exception.Message),
                Loc.F("Host.0002", ContractInfo.ProductName),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs eventArgs)
    {
        if (MainWindow is { } window && clientDirectory.Length > 0)
        {
            WindowPlacementStore.Save(clientDirectory, window);
        }

        if (explicitExit || exitOnClose)
        {
            return;
        }

        // Do not hide the only window while Explorer has temporarily lost its tray icon.
        if (MainWindow?.DataContext is MainWindowViewModel { Settings.CloseToTray: true } && trayIcon is { IsAvailable: true })
        {
            eventArgs.Cancel = true;
            MainWindow.Hide();
            trayIcon.NotifyHiddenOnce();
        }
    }

    /// <summary>Restores the saved local preferences and saves them again whenever the user changes one.</summary>
    private static void FollowClosePreference(SettingsViewModel settings, string directory)
    {
        if (WindowPreferencesStore.Load(directory) is { } saved)
        {
            settings.CloseToTray = saved.CloseToTray;
            settings.RestorePopOuts = saved.RestorePopOuts ?? true;
            settings.AttachLongPastes = saved.AttachLongPastes ?? true;
            settings.PasteCharacterLimit = saved.PasteCharacterLimit ?? 1000;
            settings.PasteLineLimit = saved.PasteLineLimit ?? 50;
            settings.TimelineRenderCount = saved.TimelineRenderCount ?? SettingsViewModel.DefaultTimelineRenderCount;
            settings.MenuFont.Restore(saved.MenuFont, saved.MenuFontSize, saved.MenuChineseFont);
            settings.ChatFont.Restore(saved.ChatFont, saved.ChatFontSize, saved.ChatChineseFont);
            settings.TimelineFont.Restore(saved.TimelineFont, saved.TimelineFontSize, saved.TimelineChineseFont);
            settings.UseChatFontForComposer = saved.UseChatFontForComposer ?? false;
            settings.MessageFoldLines = saved.MessageFoldLines ?? SettingsViewModel.DefaultMessageFoldLines;
        }

        settings.PropertyChanged += (_, changed) =>
        {
            if (changed.PropertyName is nameof(SettingsViewModel.CloseToTray) or nameof(SettingsViewModel.RestorePopOuts)
                or nameof(SettingsViewModel.TextFonts) or nameof(SettingsViewModel.UseChatFontForComposer)
                or nameof(SettingsViewModel.TimelineRenderCount)
                or nameof(SettingsViewModel.AttachLongPastes) or nameof(SettingsViewModel.PasteCharacterLimit) or nameof(SettingsViewModel.PasteLineLimit)
                or nameof(SettingsViewModel.MessageFoldLines))
            {
                WindowPreferencesStore.Save(directory,
                    new WindowPreferencesStore.Preferences(settings.CloseToTray,
                        settings.AttachLongPastes, settings.PasteCharacterLimit, settings.PasteLineLimit,
                        settings.MenuFont.Family, settings.MenuFont.Size, settings.ChatFont.Family, settings.ChatFont.Size,
                        settings.TimelineFont.Family, settings.TimelineFont.Size,
                        settings.MenuFont.ChineseFamily, settings.ChatFont.ChineseFamily, settings.TimelineFont.ChineseFamily,
                        settings.TimelineRenderCount, settings.UseChatFontForComposer, settings.RestorePopOuts,
                        settings.MessageFoldLines));
            }
        };
    }

    /// <summary>
    /// A friend's new message mentions the user (“@称呼”, 全部设置 → 我): flashes the target conversation window's
    /// taskbar icon (3 times then steady highlight until activated) and shows a tray balloon when the target
    /// conversation does not have focus. The preview is shown to the user only (never logged).
    /// </summary>
    private void OnUserMentioned(GroupViewModel group, MessageItemViewModel message) =>
        mentionAttention?.HandleMention(group, message);

    private void NotifyTrayMention(string title, string preview, Action onClick) =>
        trayIcon?.NotifyMention(title, preview, onClick);

    private void ShowMainWindow() => RevealMainWindow(restoreLastChat: true);

    private void RevealMainWindow(bool restoreLastChat)
    {
        if (MainWindow is not { } window)
        {
            return;
        }

        var wasHidden = !window.IsVisible;
        if (wasHidden)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        if (wasHidden && restoreLastChat && window is MainWindow shell)
            _ = shell.RestoreLastChatWindowAsync();
    }

    private void ExitApplication()
    {
        explicitExit = true;
        if (MainWindow is { } window)
        {
            window.Close();
        }
        else
        {
            Shutdown();
        }
    }

    /// <summary>
    /// One client per Windows session and client directory; a second launch asks the first one to show its
    /// window. An explicit HARNESSHUB_CLIENT_DIR (isolated trials and checks) gets its own names derived from
    /// the normalized directory, so it neither activates nor blocks the user's normal client.
    /// </summary>
    private bool TryAcquireSingleInstance()
    {
        var (mutexName, activationName) = InstanceNames();
        try
        {
            singleInstance = new Mutex(true, mutexName, out var created);
            if (!created)
            {
                try
                {
                    using var gate = EventWaitHandle.OpenExisting(activationName);
                    gate.Set();
                }
                catch
                {
                    // The first instance may still be starting its activation listener.
                }

                singleInstance.Dispose();
                singleInstance = null;
                return false;
            }

            activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activationName);
            return true;
        }
        catch (AbandonedMutexException)
        {
            // The previous owner crashed; this process owns the mutex now.
            activationEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset, activationName);
            return true;
        }
    }

    private static (string Mutex, string Activation) InstanceNames()
    {
        var configured = Environment.GetEnvironmentVariable(ClientDataPaths.DirectoryVariable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return (DefaultSingleInstanceName, DefaultActivationName);
        }

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)).ToUpperInvariant();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = configured.Trim().ToUpperInvariant();
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        return ($@"Local\HarnessHub.SingleInstance.{hash}", $@"Local\HarnessHub.Activate.{hash}");
    }

    private void StartActivationListener()
    {
        if (activationEvent is null)
        {
            return;
        }

        activationThread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    activationEvent.WaitOne();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                Dispatcher.BeginInvoke(ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "HarnessHub single-instance activation"
        };
        activationThread.Start();
    }

    protected override void OnExit(ExitEventArgs eventArgs)
    {
        mentionAttention?.Dispose();
        mentionAttention = null;
        trayIcon?.Dispose();
        trayIcon = null;
        activationEvent?.Dispose();
        activationEvent = null;
        try
        {
            singleInstance?.ReleaseMutex();
        }
        catch
        {
            // Not the owner (second instance) or already released.
        }

        singleInstance?.Dispose();
        singleInstance = null;
        base.OnExit(eventArgs);
    }

    /// <summary>Closing the client only drops its connection (and desktop session); the service keeps running.</summary>
    private async void OnMainWindowClosed(object? sender, EventArgs eventArgs)
    {
        mentionAttention?.Dispose();
        mentionAttention = null;
        trayIcon?.Dispose();
        trayIcon = null;
        try
        {
            if (server is not null)
            {
                var closing = server.DisposeAsync().AsTask();
                // A best-effort release of the desktop session; never hold the exit for an unreachable server.
                await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(3)));
                server = null;
            }

            if (uiState is not null)
            {
                // Drafts / read positions queued by the window's shutdown are written before exit.
                var preferences = sender is MainWindow { DataContext: MainWindowViewModel model }
                    ? model.WaitForPreferenceSavesAsync() : Task.CompletedTask;
                await Task.WhenAny(Task.WhenAll(uiState.DisposeAsync().AsTask(), preferences), Task.Delay(TimeSpan.FromSeconds(3)));
                uiState = null;
            }
        }
        catch
        {
            // Exiting anyway.
        }
        finally
        {
            Shutdown();
        }
    }
}
