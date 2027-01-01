using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Branches;

namespace HarnessHub.Client.Views.Chat;

public partial class BranchForm : PopupSurface
{
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string?, Task<string?>> submit;
    private readonly string? initialPlaceholder;
    private bool Busy { get; set; }

    internal BranchForm(ConversationBranchItemViewModel? rename, string initial, Func<string?, Task<string?>> save)
        : this(save)
    {
        if (rename is null)
        {
            initialPlaceholder = initial;
            SubmitButton.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = Heading });
            SubmitButton.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(TextBlock.Text)) { Source = Heading });
        }
        else
        {
            TitleIcon.Kind = "Edit";
            Heading.SetBinding(TextBlock.TextProperty, new Binding("[Branch.Manager.Rename]") { Source = AppLocalization.Current });
            CreateHint.Visibility = Visibility.Collapsed;
            if (rename.TitleIsCustom) ResetButton.Visibility = Visibility.Visible;
            ResetButton.Click += async (_, _) => await SubmitAsync(null);
        }

        TitleEditor.MaxLength = ConversationBranchLimits.TitleMaxLength;
        TitleEditor.Text = initial;
        TitleEditor.TextChanged += (_, _) =>
        {
            SubmitButton.IsEnabled = !string.IsNullOrWhiteSpace(TitleEditor.Text);
            Validation.Visibility = Visibility.Collapsed;
        };
    }

    internal BranchForm(ConfirmRequest request) : this(_ => request.Submit())
    {
        Fields.Visibility = Visibility.Collapsed;
        TitleIcon.Kind = SubmitIcon.Kind = "Trash";
        Heading.Text = request.Title;
        Description.Visibility = Visibility.Visible;
        Description.Text = request.Message;
        SubmitButton.IsDefault = false;
        SubmitButton.ToolTip = request.ConfirmText;
        AutomationProperties.SetName(SubmitButton, request.ConfirmText);
        SubmitButton.SetResourceReference(StyleProperty, "DangerButton");
        SubmitButton.Width = 37;
        SubmitButton.Height = 32;
        SubmitButton.Padding = new Thickness(0);
    }

    private BranchForm(Func<string?, Task<string?>> submit)
    {
        this.submit = submit;
        InitializeComponent();
        Motion.AttachDialog(this, Card);
        CancelButton.Click += (_, _) => Cancel();
        SubmitButton.Click += async (_, _) =>
        {
            var value = TitleEditor.Text.Trim();
            if (Fields.IsVisible && (value.Length is 0 or > ConversationBranchLimits.TitleMaxLength || value.Any(char.IsControl)))
            {
                ShowError(Loc.F("Branch.0147", ConversationBranchLimits.TitleMaxLength));
                return;
            }
            // Preserve server-generated titles when the suggestion was left untouched.
            await SubmitAsync(value == initialPlaceholder ? null : value);
        };
    }

    // The manager embeds this form in its own layer. The rail hosts it directly over its window.
    internal static async Task<bool> AskDeleteAsync(Window? owner, ConfirmRequest request)
    {
        if (owner is not { IsLoaded: true } || Find<BranchForm>(owner) is not null) return false;
        var form = new BranchForm(request);
        form.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            form.Cancel();
        };
        form.Closed += (_, _) => form.Cancel(force: true);
        form.ShowSurface(owner);
        try { return await form.ShowAsync(); }
        finally { form.Close(); }
    }

    internal Task<bool> ShowAsync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible) return;
            if (TitleEditor.IsVisible) { TitleEditor.Focus(); TitleEditor.SelectAll(); }
            else CancelButton.Focus();
        });
        return result.Task;
    }

    internal void Cancel(bool force = false)
    {
        if (!Busy || force) result.TrySetResult(false);
    }

    private async Task SubmitAsync(string? value)
    {
        if (Busy || result.Task.IsCompleted) return;
        Busy = true;
        IsEnabled = false;
        try
        {
            var error = await submit(value);
            if (error is null) result.TrySetResult(true);
            else ShowError(error);
        }
        finally
        {
            Busy = false;
            IsEnabled = true;
            if (!result.Task.IsCompleted && IsVisible)
            {
                if (TitleEditor.IsVisible) TitleEditor.Focus();
                else CancelButton.Focus();
            }
        }
    }

    private void ShowError(string message)
    {
        Validation.Text = message;
        Validation.Visibility = Visibility.Visible;
        Validation.BringIntoView();
    }
}
