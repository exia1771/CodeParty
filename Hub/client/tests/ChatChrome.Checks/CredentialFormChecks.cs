using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.Views.Settings;
using static Phase1MainWindowFixture;

internal static class CredentialFormChecks
{
    internal static void Check(Window owner, KeyVaultEntryEditorWindow dialog, KeyVaultViewModel model, string? screenshots)
    {
        var editor = model.Editor!;
        var token = dialog.TokenBox;
        var username = dialog.UsernameBox;
        var password = dialog.PasswordBox;
        var options = dialog.KindOptions.Children.Cast<RadioButton>().ToArray();
        Require(options.Length == 3 && options.All(o => o.IsVisible && o.IsEnabled && !string.IsNullOrEmpty(AutomationProperties.GetName(o)))
            && dialog.TokenOption.IsChecked == true && token.IsVisible && !password.IsVisible && !username.IsVisible,
            "New credentials must offer three named choices with Token selected");

        dialog.DisplayNameBox.Text = "构建服务";
        dialog.AccountLabelBox.Text = "工作账号";
        token.Password = "synthetic-token";
        CheckPurposes(dialog, editor);
        SettingsUsabilityChecks.SaveElement(owner, screenshots, "key-vault-credential-tags.png");
        Press(dialog.TokenOption, Key.Right);
        Require(editor.IsApiKey && dialog.ApiKeyBox.IsVisible && !token.IsVisible && token.Password.Length == 0 && string.IsNullOrEmpty(editor.Token),
            "Switching to API key retained a Token value");
        dialog.ApiKeyBox.Password = "sample-key";
        SettingsHeaderChecks.Invoke(dialog.ClearSecretButton);
        Require(string.IsNullOrEmpty(editor.ApiKey) && dialog.ApiKeyBox.Password.Length == 0 && !dialog.ClearSecretButton.IsVisible,
            "The clear action must discard the typed API key");
        Press(dialog.ApiKeyOption, Key.End);
        username.Text = "test@example.org";
        password.Password = "sample-password";
        Require(editor.IsUsernamePassword && username.IsVisible && password.IsVisible && !dialog.ApiKeyBox.IsVisible
            && editor.TryBuildDraft(out var draft) && draft is { Username: "test@example.org", Password: "sample-password", ApiKey: null, Token: null },
            "The username/password choice must accept a visible username and a write-only password");
        CheckNarrow(owner, dialog, screenshots);

        Press(dialog.PairOption, Key.Home);
        Require(editor.IsToken && username.Text.Length == 0 && password.Password.Length == 0
            && string.IsNullOrEmpty(editor.Username) && string.IsNullOrEmpty(editor.Password),
            "The pair must be cleared when changing kinds");

        var pair = model.Entries.Single() with
        {
            Kind = KeyVaultKinds.UsernamePassword, HasUsername = true, HasPassword = true,
            Username = "test@example.org", UsernameHint = "t••••@••••", SecretHint = "••••••••", Purposes = ["ci", "site,read"]
        };
        editor.Reset(pair, pair.Kind, rotate: false);
        Drain();
        Require(options.All(o => !o.IsEnabled) && dialog.PairOption.IsChecked == true
            && dialog.UsernameSummary.IsVisible && dialog.UsernameSummary.Text == pair.Username && dialog.SecretSummary.Text == pair.SecretHint
            && !pair.ToString().Contains("test@example.org", StringComparison.Ordinal)
            && username.Text.Length == 0 && password.Password.Length == 0
            && editor.TryBuildDraft(out var unchanged) && unchanged is { ReplaceSecret: false, Username: null, Password: null }
            && unchanged.Purposes.SequenceEqual(pair.Purposes),
            "An edit must show the saved username without logging or submitting it, and keep original purposes");
        SettingsUsabilityChecks.SaveElement(owner, screenshots, "key-vault-credential-edit-username.png");
        editor.Reset(pair with { Username = null }, pair.Kind, rotate: false);
        Drain();
        Require(dialog.UsernameSummary.Text == pair.UsernameHint && username.Text.Length == 0 && string.IsNullOrEmpty(editor.Username),
            "Older gateways may provide only a display hint, which must stay out of the draft");
        password.Password = "updated-password";
        Require(!editor.TryBuildDraft(out _), "A masked username hint cannot satisfy password replacement");
        username.Text = "updated@example.org";
        Drain();
        Require(!dialog.UsernameSummary.IsVisible && editor.TryBuildDraft(out var updated)
            && updated is { ReplaceSecret: true, Username: "updated@example.org", Password: "updated-password" },
            "Replacing the saved pair must use the entered username");
        foreach (var kind in new[] { KeyVaultKinds.Token, KeyVaultKinds.ApiKey, KeyVaultKinds.UsernamePassword })
        {
            editor.Reset(pair with { Kind = kind }, kind, rotate: true);
            Drain();
            Require(!dialog.KindOptions.IsEnabled && dialog.DisplayNameBox.IsReadOnly && !dialog.PurposeInput.IsVisible
                && !editor.TryBuildDraft(out _), "A rotation needs a new credential and a fixed kind");
        }
        editor.Reset(null, KeyVaultKinds.Token, rotate: false);
        Drain();
    }

    private static void CheckPurposes(KeyVaultEntryEditorWindow dialog, KeyVaultEntryEditor editor)
    {
        var input = dialog.PurposeInput;
        input.Text = "持续集成";
        Press(input, Key.Enter);
        input.Text = "发布预览";
        input.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, input, "，"))
            { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
        input.Text = "replace";
        input.SelectAll();
        var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, " CI;ci，发布预览；review\r\nship"), false, DataFormats.UnicodeText);
        input.RaiseEvent(paste);
        Drain();
        Require(paste.CommandCancelled && input.Text.Length == 0 && dialog.PurposeCount.Text == "5 / 16"
            && editor.Purposes.SequenceEqual(["持续集成", "发布预览", "CI", "review", "ship"]),
            "Enter, full-width punctuation and multiline paste must trim and de-duplicate tags");
        Press(input, Key.Back);
        var chip = (ContentPresenter)dialog.PurposeChips.ItemContainerGenerator.ContainerFromIndex(2);
        var remove = (Button)dialog.PurposeChips.ItemTemplate.FindName("RemovePurposeButton", chip);
        Require(AutomationProperties.GetName(remove).Contains("CI", StringComparison.Ordinal), "Remove actions need a purpose-specific name");
        SettingsHeaderChecks.Invoke(remove);
        Require(editor.Purposes.SequenceEqual(["持续集成", "发布预览", "review"]), "Chip deletion removed the wrong item");

        input.Text = new string('x', 81);
        SettingsHeaderChecks.Invoke(dialog.AddPurposeButton);
        Require(input.Text.Length == 81 && dialog.PurposeChips.Items.Count == 3 && !editor.TryBuildDraft(out _)
            && editor.Error == Loc.T("KeyVault.Editor.PurposesInvalid"), "An invalid purpose must stay editable and block saving");
        input.Text = string.Join(",", Enumerable.Range(1, 14));
        Press(input, Key.Enter);
        Require(dialog.PurposeCount.Text == "3 / 16" && !editor.TryBuildDraft(out _), "Excess purposes must be rejected as a batch");
        input.Text = string.Join(",", Enumerable.Range(1, 13));
        SettingsHeaderChecks.Invoke(dialog.AddPurposeButton);
        Require(dialog.PurposeCount.Text == "16 / 16" && editor.Error is null, "All 16 allowed purposes must be accepted");
        editor.PurposesText = "持续集成";
        input.Text = "发布预览";
        Require(editor.TryBuildDraft(out var draft) && draft.Purposes.SequenceEqual(["持续集成", "发布预览"]),
            "Save must include pending input even when Enter was not pressed");
        Drain();
    }

    private static void CheckNarrow(Window owner, KeyVaultEntryEditorWindow dialog, string? screenshots)
    {
        var size = new Size(owner.Width, owner.Height);
        var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") };
        Application.Current.Resources.MergedDictionaries.Add(dark);
        try
        {
            owner.Width = 560;
            owner.Height = 480;
            Drain();
            owner.UpdateLayout();
            var visible = new FrameworkElement[] { dialog.KindOptions, dialog.UsernameBox, dialog.PasswordBox, dialog.AddPurposeButton, dialog.DescriptionBox };
            Require(visible.All(el => el.IsVisible && el.ActualWidth > 0 && el.TranslatePoint(new Point(el.ActualWidth, 0), dialog).X <= dialog.ActualWidth + 1),
                "Credential fields must fit a narrow window");
            SettingsUsabilityChecks.SaveElement(owner, screenshots, "key-vault-credential-pair-narrow-dark.png");
        }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(dark);
            owner.Width = size.Width;
            owner.Height = size.Height;
            Drain();
        }
    }

    private static void Press(UIElement source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        source.RaiseEvent(args);
        Drain();
        Require(args.Handled, $"Credential editor did not handle {key}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
