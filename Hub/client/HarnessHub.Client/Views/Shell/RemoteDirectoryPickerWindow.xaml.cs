using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Shell;

public partial class RemoteDirectoryPickerWindow : Window
{
    private readonly RemoteDirectoryPickerViewModel model;

    public RemoteDirectoryPickerWindow(Window? owner, RemoteDirectoryPickerViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        if (owner is not null && owner.IsLoaded)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        model.PropertyChanged += OnModelPropertyChanged;
        Loaded += (_, _) =>
        {
            UpdateChosenPathDisplay();
            ScrollAddressToEnd(force: true);
            _ = model.LoadAsync();
        };
        Closed += (_, _) =>
        {
            model.PropertyChanged -= OnModelPropertyChanged;
            model.Dispose();
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    public string? SelectedPath { get; private set; }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(RemoteDirectoryPickerViewModel.ChosenFullPath))
        {
            UpdateChosenPathDisplay();
        }

        if (args.PropertyName is null or "" or nameof(RemoteDirectoryPickerViewModel.CurrentFullPath))
        {
            ScrollAddressToEnd(force: true);
        }
        else if (args.PropertyName == nameof(RemoteDirectoryPickerViewModel.AddressInput) && !AddressBox.IsKeyboardFocused)
        {
            ScrollAddressToEnd(force: false);
        }
    }

    private void OnAddressLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args) => ScrollAddressToEnd(force: false);

    private void OnAddressSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!AddressBox.IsKeyboardFocused)
        {
            ScrollAddressToEnd(force: false);
        }
    }

    private void ScrollAddressToEnd(bool force)
    {
        if (!IsLoaded) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!force && AddressBox.IsKeyboardFocused) return;
            if (AddressBox.IsKeyboardFocused)
            {
                AddressBox.CaretIndex = AddressBox.Text?.Length ?? 0;
            }
            AddressBox.ScrollToHorizontalOffset(double.MaxValue);
        });
    }

    private void OnChosenPathHostSizeChanged(object sender, SizeChangedEventArgs args) => UpdateChosenPathDisplay();

    private void UpdateChosenPathDisplay()
    {
        var full = model.ChosenFullPath ?? string.Empty;
        if (string.IsNullOrEmpty(full))
        {
            ChosenPathText.Text = string.Empty;
            return;
        }

        // Reserve icon width (14 + 7 margin) inside ChosenPathHost; fall back cleanly before layout.
        var available = ChosenPathHost.ActualWidth > 24 ? ChosenPathHost.ActualWidth - 24 : 260;
        ChosenPathText.Text = TrimPathStart(full, available, ChosenPathText);
    }

    internal static string TrimPathStart(string path, double maxWidth, TextBlock target)
    {
        if (string.IsNullOrEmpty(path) || maxWidth <= 16) return path;
        var dpi = VisualTreeHelper.GetDpi(target).PixelsPerDip;
        var typeface = new Typeface(target.FontFamily, target.FontStyle, target.FontWeight, target.FontStretch);
        double Measure(string text) => new FormattedText(
            text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, target.FontSize, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;

        if (Measure(path) <= maxWidth) return path;

        const string ellipsis = "…";
        var low = 1;
        var high = path.Length;
        var best = path[^1..];
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var candidate = ellipsis + path[^mid..];
            if (Measure(candidate) <= maxWidth)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        // Prefer starting cleanly on a path separator if it keeps at least half the fitted tail readable.
        if (best.Length > 2)
        {
            var suffix = best[1..];
            var sep = suffix.IndexOfAny(['/', '\\']);
            if (sep > 0 && sep < suffix.Length - 2 && suffix.Length - sep >= suffix.Length / 2)
            {
                return ellipsis + suffix[sep..];
            }
        }

        return best;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && RootPickerPopup.IsOpen)
        {
            CloseRootPickerPopup(restoreToButton: true);
            args.Handled = true;
        }
    }

    private void OnRootPickerButtonPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && RootPickerPopup.IsOpen)
        {
            CloseRootPickerPopup(restoreToButton: true);
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Down && !RootPickerPopup.IsOpen)
        {
            RootPickerButton.IsChecked = true;
            args.Handled = true;
        }
    }

    private void OnRootPickerPopupOpened(object? sender, EventArgs args)
    {
        FocusRootPickerItem();
        if (!RootPicker.IsKeyboardFocusWithin)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusRootPickerItem);
        }
    }

    private void FocusRootPickerItem()
    {
        if (!RootPickerPopup.IsOpen)
        {
            return;
        }

        RootPicker.ApplyTemplate();
        RootPicker.UpdateLayout();

        var targetIndex = RootPicker.SelectedIndex >= 0
            ? RootPicker.SelectedIndex
            : (RootPicker.Items.Count > 0 ? 0 : -1);

        if (targetIndex >= 0)
        {
            RootPicker.ScrollIntoView(RootPicker.Items[targetIndex]);
            RootPicker.UpdateLayout();
            if (RootPicker.ItemContainerGenerator.ContainerFromIndex(targetIndex) is ListBoxItem item)
            {
                item.Focus();
                Keyboard.Focus(item);
                if (item.IsKeyboardFocused)
                {
                    return;
                }
            }
        }

        RootPicker.Focus();
        Keyboard.Focus(RootPicker);
    }

    private void CloseRootPickerPopup(bool restoreToButton)
    {
        if (RootPickerPopup.IsOpen)
        {
            RootPickerPopup.IsOpen = false;
        }

        RootPickerButton.IsChecked = false;
        if (restoreToButton)
        {
            RootPickerButton.Focus();
            Keyboard.Focus(RootPickerButton);
        }
        else
        {
            AddressBox.Focus();
            Keyboard.Focus(AddressBox);
        }
    }

    private void OnRootPickerMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && FindAncestor<ListBoxItem>(source) is not null)
        {
            CloseRootPickerPopup(restoreToButton: false);
        }
    }

    private void OnRootPickerPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            CloseRootPickerPopup(restoreToButton: true);
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Enter)
        {
            if (Keyboard.FocusedElement is ListBoxItem { DataContext: string focusedRoot })
            {
                if (!string.Equals(model.SelectedRoot, focusedRoot, StringComparison.Ordinal))
                {
                    model.SelectedRoot = focusedRoot;
                }
                else if (!string.Equals(model.CurrentFullPath, focusedRoot, StringComparison.Ordinal))
                {
                    _ = model.NavigateToAddressAsync(focusedRoot);
                }
            }

            CloseRootPickerPopup(restoreToButton: false);
            args.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs args)
    {
        if (!model.CanConfirm)
        {
            return;
        }

        SelectedPath = model.ChosenFullPath;
        DialogResult = true;
        Close();
    }

    private void OnDirectoryItemDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (sender is ListBoxItem { DataContext: ReceiverDirectoryEntry entry })
        {
            args.Handled = true;
            _ = model.EnterEntryAsync(entry);
        }
    }

    private void OnDirectoryKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && DirectoryList.SelectedItem is ReceiverDirectoryEntry entry)
        {
            args.Handled = true;
            _ = model.EnterEntryAsync(entry);
        }
    }

    private void OnAddressPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            // Intercept before ConfirmButton (IsDefault=True) so Enter navigates to the typed/pasted path.
            args.Handled = true;
            _ = model.NavigateToAddressAsync();
            return;
        }

        if (args.Key == Key.Escape && model.RevertAddressInput())
        {
            args.Handled = true;
        }
    }
}
