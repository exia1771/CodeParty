using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Shell;

public partial class FriendsDialog : UserControl
{
    public static readonly DependencyProperty EditingIdProperty = DependencyProperty.Register(
        nameof(EditingId), typeof(Guid?), typeof(FriendsDialog));
    public static readonly DependencyProperty ShowRevokedProperty = DependencyProperty.Register(
        nameof(ShowRevoked), typeof(bool), typeof(FriendsDialog));

    public Guid? EditingId { get => (Guid?)GetValue(EditingIdProperty); set => SetValue(EditingIdProperty, value); }
    public bool ShowRevoked { get => (bool)GetValue(ShowRevokedProperty); set => SetValue(ShowRevokedProperty, value); }
    public ICommand SelectCommand { get; }
    public ICommand EditCommand { get; }
    internal event Action<MemberViewModel, bool>? EditRequested;

    public FriendsDialog()
    {
        SelectCommand = new RelayCommand(member => Edit(member, false), CanEdit);
        EditCommand = new RelayCommand(member => Edit(member, true), CanEdit);
        InitializeComponent();
    }

    private bool CanEdit(object? member) => DataContext is MainWindowViewModel shell
        && shell.OpenContextFriendEditorCommand.CanExecute(member)
        && (!shell.IsEditFriendOpen || shell.CloseEditFriendCommand.CanExecute(null));

    private void Edit(object? member, bool focus)
    {
        if (member is not MemberViewModel friend || !CanEdit(member)) return;
        if (EditRequested is { } edit) edit(friend, focus);
        else ((MainWindowViewModel)DataContext).OpenContextFriendEditorCommand.Execute(friend);
    }

    public void FocusFirst()
    {
        if (SearchField.IsVisible) SearchText.Focus();
        else Find.Focus();
    }

    private void OnFilterFriend(object sender, FilterEventArgs e)
    {
        var text = SearchText?.Text.Trim();
        if (string.IsNullOrEmpty(text) || e.Item is not MemberViewModel friend) return;
        e.Accepted = friend.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || friend.FriendConnectionSummary.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || friend.Role.Contains(text, StringComparison.CurrentCultureIgnoreCase);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) =>
        ((CollectionViewSource)Resources["FilteredFriends"]).View?.Refresh();

    private void OnFind(object sender, RoutedEventArgs e) => StartSearch();

    internal void StartSearch()
    {
        if (!SearchField.IsVisible)
        {
            Heading.Visibility = Visibility.Hidden;
            SearchField.Visibility = Visibility.Visible;
            if (!Motion.IsReduced && SearchSlot.ActualWidth > 32)
            {
                SearchField.BeginAnimation(WidthProperty, new DoubleAnimation(32, SearchSlot.ActualWidth, Motion.Expand)
                    { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
            }
        }
        SearchText.Focus();
        SearchText.SelectAll();
    }

    private void OnClear(object sender, RoutedEventArgs e) => EndSearch();

    internal bool EndSearch()
    {
        if (!SearchField.IsVisible) return false;
        SearchField.BeginAnimation(WidthProperty, null);
        SearchText.Clear();
        SearchField.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        Find.Focus();
        return true;
    }

    private async void OnRefresh(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        Refresh.IsEnabled = false;
        try { await vm.Discover.RefreshNowAsync(); }
        finally { Refresh.IsEnabled = true; }
    }

    internal bool CloseSubform()
    {
        if (DataContext is not MainWindowViewModel vm) return false;
        var d = vm.Discover;
        var pending = d.Pending.Concat(d.Dismissed).FirstOrDefault(r => r.IsAccepting);
        var credential = d.Credentials.FirstOrDefault(c => c.IsConfirmingRevoke);
        if (pending is not null) { if (pending.CancelAcceptCommand.CanExecute(null)) pending.CancelAcceptCommand.Execute(null); }
        else if (credential is not null) { if (credential.CancelRevokeCommand.CanExecute(null)) credential.CancelRevokeCommand.Execute(null); }
        else if (d.IsCredentialExpanded) { if (!d.IsIssuing) d.IsCredentialExpanded = false; }
        else if (d.IsManualExpanded) { if (!vm.AddFriend.IsBusy) d.IsManualExpanded = false; }
        else return EndSearch();
        return true;
    }

    private void OnNameBoxShown(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is TextBox { IsVisible: true } box)
        {
            box.Focus();
            box.SelectAll();
        }
    }
}

public sealed class FriendBrandConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ModelPickerRowState.ResolveBrand(null, value as string ?? "", value as string);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class EditedFriendConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [Guid id, Guid editing] && id == editing;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
