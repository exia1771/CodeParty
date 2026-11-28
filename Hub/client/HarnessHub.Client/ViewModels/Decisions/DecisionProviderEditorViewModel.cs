using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>
/// The Provider create / edit window. Fields come from the selected type's descriptor (no vendor field is hard-coded
/// here). Credentials are write-only: the window only knows whether one is stored (<c>has_secret</c>) and submits an
/// explicit keep / replace / clear per field. Typed credential text lives only in this draft (fed from a PasswordBox),
/// is never shown, logged or bound back, and is dropped when the window closes. 「测试」 sends the draft without saving.
/// </summary>
public sealed class DecisionProviderEditorViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<int> currentVersion;
    private readonly Action<DecisionProviderCatalogView> saved;
    private DecisionProviderView? basis;
    private DecisionProviderTypeView? selectedType;
    private string name;
    private string proxyMode;
    private string timeoutText;
    private string? error, testResult;
    private bool testSucceeded, busy, testing, confirmDiscard, allowClose, dirty;
    private string saveKey = NewKey();
    private CancellationTokenSource? testCancellation;

    public DecisionProviderEditorViewModel(
        ServiceGateway gateway,
        IReadOnlyList<DecisionProviderTypeView> types,
        DecisionProviderView? basis,
        Func<int> currentVersion,
        Action<DecisionProviderCatalogView> saved)
    {
        this.gateway = gateway;
        this.basis = basis;
        this.currentVersion = currentVersion;
        this.saved = saved;
        Types = types;
        name = basis?.Name ?? string.Empty;
        proxyMode = basis?.ProxyMode == "direct" ? "direct" : "inherit";
        timeoutText = ((basis?.TimeoutMs ?? DecisionContract.DefaultTimeoutMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        selectedType = basis is null ? types.FirstOrDefault() : types.FirstOrDefault(type => type.TypeKey == basis.TypeKey);
        BuildFields();
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        TestCommand = new RelayCommand(() => _ = TestAsync(), () => !busy && !testing && selectedType is not null);
        DiscardCommand = new RelayCommand(() => { allowClose = true; CloseRequested?.Invoke(); });
        KeepEditingCommand = new RelayCommand(() => ConfirmDiscard = false);
        dirty = false;
    }

    public Guid? ProviderId => basis?.ProviderId;
    public bool IsNew => basis is null;
    public string Title => IsNew ? Loc.T("Decision.0048") : Loc.F("Decision.0049", basis!.Name);
    public IReadOnlyList<DecisionProviderTypeView> Types { get; }
    public bool CanChooseType => IsNew && Types.Count > 1;
    public bool IsTypeKnown => selectedType is not null;
    public string UnknownTypeText => Loc.F("Decision.0050", basis?.TypeKey);

    /// <summary>Chosen when creating; an existing provider never changes type.</summary>
    public DecisionProviderTypeView? SelectedType
    {
        get => selectedType;
        set
        {
            if (!IsNew || ReferenceEquals(selectedType, value) || value is null) return;
            selectedType = value;
            OnPropertyChanged();
            BuildFields();
            Changed();
        }
    }

    public string TypeName => selectedType?.DisplayName ?? basis?.TypeKey ?? string.Empty;
    public string? TypeDescription => selectedType?.Description;
    public bool HasTypeDescription => !string.IsNullOrWhiteSpace(TypeDescription);
    public bool IsExperimental => selectedType?.Experimental == true;
    public string? DocumentationUrl => SafeHttpUrl(selectedType?.DocumentationUrl);
    public string? DataTermsUrl => SafeHttpUrl(selectedType?.DataTermsUrl);
    public bool HasDocumentation => DocumentationUrl is not null;
    public bool HasDataTerms => DataTermsUrl is not null;
    public string DataNotice => Loc.T("Decision.0051");

    public ObservableCollection<DecisionFieldViewModel> Fields { get; } = [];

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value ?? string.Empty)) Changed();
        }
    }

    public bool IsInheritProxy
    {
        get => proxyMode == "inherit";
        set
        {
            if (value && proxyMode != "inherit")
            {
                proxyMode = "inherit";
                ProxyChanged();
            }
        }
    }

    public bool IsDirectProxy
    {
        get => proxyMode == "direct";
        set
        {
            if (value && proxyMode != "direct")
            {
                proxyMode = "direct";
                ProxyChanged();
            }
        }
    }

    /// <summary>Request timeout in seconds (1–60).</summary>
    public string TimeoutText
    {
        get => timeoutText;
        set
        {
            if (SetProperty(ref timeoutText, value ?? string.Empty)) Changed();
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public string? TestResult
    {
        get => testResult;
        private set => SetProperty(ref testResult, value);
    }

    public bool TestSucceeded
    {
        get => testSucceeded;
        private set => SetProperty(ref testSucceeded, value);
    }

    public bool IsBusy => busy || testing;
    public bool IsTesting => testing;
    public bool CanEdit => !busy && IsTypeKnown;
    public bool CanSave => !busy && !testing && IsTypeKnown && Name.Trim().Length > 0;
    public string SaveText => busy ? Loc.T("Settings.0177") : IsNew ? Loc.T("Settings.0118") : Loc.T("Common.Save");

    public bool ConfirmDiscard
    {
        get => confirmDiscard;
        private set => SetProperty(ref confirmDiscard, value);
    }

    public ICommand SaveCommand { get; }
    public ICommand TestCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand KeepEditingCommand { get; }
    public event Action? CloseRequested;
    public event Action? WindowClosed;

    /// <summary>Window closing: unsaved edits ask first; a save in flight keeps the window open.</summary>
    public bool TryClose()
    {
        if (busy) return false;
        if (allowClose || !dirty) return true;
        ConfirmDiscard = true;
        return false;
    }

    public void Closed()
    {
        testCancellation?.Cancel();
        foreach (var field in Fields) field.ForgetSecret();
        WindowClosed?.Invoke();
    }

    internal void FieldChanged() => Changed();

    private void BuildFields()
    {
        Fields.Clear();
        if (selectedType is null) return;
        foreach (var descriptor in selectedType.Fields)
        {
            JsonElement? saved = basis?.Values.TryGetValue(descriptor.Key, out var value) == true ? value : null;
            var hasSecret = basis?.HasSecrets.GetValueOrDefault(descriptor.Key) == true;
            Fields.Add(new DecisionFieldViewModel(this, descriptor, IsNew ? descriptor.DefaultValue : saved, hasSecret));
        }

        foreach (var property in new[]
                 {
                     nameof(TypeName), nameof(TypeDescription), nameof(HasTypeDescription), nameof(IsExperimental), nameof(DocumentationUrl),
                     nameof(DataTermsUrl), nameof(HasDocumentation), nameof(HasDataTerms), nameof(IsTypeKnown)
                 })
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>The draft sent for both 测试 and 保存; null with <see cref="Error"/> set when a value is unusable.</summary>
    private DecisionProviderDraft? Draft()
    {
        if (selectedType is null)
        {
            Error = UnknownTypeText;
            return null;
        }

        if (!double.TryParse(TimeoutText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || seconds * 1000 < DecisionContract.MinTimeoutMs || seconds * 1000 > DecisionContract.MaxTimeoutMs)
        {
            Error = Loc.F("Decision.0052", DecisionContract.MinTimeoutMs / 1000, DecisionContract.MaxTimeoutMs / 1000);
            return null;
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, DecisionSecretEdit>(StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            if (field.IsSecret)
            {
                if (field.SecretEdit() is { } edit) secrets[field.Key] = edit;
                continue;
            }

            if (!field.TryValue(out var value, out var problem))
            {
                Error = problem;
                return null;
            }

            if (value is { } element) values[field.Key] = element;
        }

        return new DecisionProviderDraft
        {
            Name = Name.Trim(),
            TypeKey = selectedType.TypeKey,
            Values = values,
            Secrets = secrets,
            ProxyMode = proxyMode,
            TimeoutMs = DecisionText.Clamp((int)Math.Round(seconds * 1000))
        };
    }

    private async Task TestAsync()
    {
        Error = null;
        TestResult = null;
        if (Draft() is not { } draft) return;
        testCancellation?.Cancel();
        var cancellation = testCancellation = new CancellationTokenSource();
        testing = true;
        Changed(markDirty: false);
        try
        {
            var request = new TestDecisionProviderRequest { ProviderId = basis?.ProviderId, Draft = draft };
            var result = await gateway.AdminAsync(admin => admin.TestDecisionProviderAsync(request, cancellation.Token));
            if (cancellation.IsCancellationRequested) return;
            TestSucceeded = result.Ok;
            var label = result.Ok ? Loc.T("Decision.0053") : DecisionText.ErrorKindLabel(result.ErrorKind);
            var detail = string.IsNullOrWhiteSpace(result.Message) ? string.Empty : $"：{result.Message}";
            TestResult = Loc.F("Decision.0054", label, detail, result.ElapsedMs);
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested)
        {
            TestSucceeded = false;
            TestResult = UiError.From(exception).Message;
        }
        catch (Exception)
        {
            // The window closed or the draft changed: an abandoned test has no result.
        }
        finally
        {
            if (ReferenceEquals(testCancellation, cancellation)) testCancellation = null;
            cancellation.Dispose();
            testing = false;
            Changed(markDirty: false);
        }
    }

    private async Task SaveAsync()
    {
        Error = null;
        if (Draft() is not { } draft) return;
        busy = true;
        Changed(markDirty: false);
        try
        {
            var command = new SaveDecisionProviderCommand { ProviderId = basis?.ProviderId, ExpectedVersion = currentVersion(), Draft = draft };
            var key = saveKey;
            var result = await gateway.AdminAsync(admin => admin.SaveDecisionProviderAsync(command, new CommandOptions { IdempotencyKey = key }));
            saved(result.Data);
            foreach (var field in Fields) field.ForgetSecret();
            dirty = false;
            allowClose = true;
            busy = false;
            CloseRequested?.Invoke();
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict
                ? Loc.T("Decision.0055")
                : failure.Message;
            if (!failure.Retryable) saveKey = NewKey();
        }
        finally
        {
            busy = false;
            Changed(markDirty: false);
        }
    }

    private void ProxyChanged()
    {
        OnPropertyChanged(nameof(IsInheritProxy));
        OnPropertyChanged(nameof(IsDirectProxy));
        Changed();
    }

    private void Changed(bool markDirty = true)
    {
        if (markDirty)
        {
            dirty = true;
            ConfirmDiscard = false;
            saveKey = NewKey();
            testCancellation?.Cancel();
            TestResult = null;
        }

        foreach (var property in new[] { nameof(IsBusy), nameof(IsTesting), nameof(CanEdit), nameof(CanSave), nameof(SaveText) })
        {
            OnPropertyChanged(property);
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private static string? SafeHttpUrl(string? raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.AbsoluteUri : null;

    private static string NewKey() => "decision-provider-save-" + Guid.NewGuid().ToString("N");
}

/// <summary>One descriptor field in the Provider window (text, url, number, select or write-only secret).</summary>
public sealed class DecisionFieldViewModel : ObservableObject
{
    private readonly DecisionProviderEditorViewModel owner;
    private readonly DecisionProviderField descriptor;
    private readonly bool hasSecret;
    private string text;
    private DecisionProviderOption? selected;
    private string secretDraft = string.Empty;
    private bool clearing;

    public DecisionFieldViewModel(DecisionProviderEditorViewModel owner, DecisionProviderField descriptor, JsonElement? value, bool hasSecret)
    {
        this.owner = owner;
        this.descriptor = descriptor;
        this.hasSecret = hasSecret;
        text = IsSecret ? string.Empty : Display(value);
        selected = IsSelect ? descriptor.Options.FirstOrDefault(option => option.Value == text) ?? (descriptor.Required ? descriptor.Options.FirstOrDefault() : null) : null;
        ClearSecretCommand = new RelayCommand(() => IsClearing = true, () => hasSecret && !clearing);
        UndoClearCommand = new RelayCommand(() => IsClearing = false, () => clearing);
    }

    public string Key => descriptor.Key;
    public string Label => descriptor.Required ? descriptor.Label + " *" : descriptor.Label;
    public string AccessibleLabel => descriptor.Required ? descriptor.Label + Loc.T("Decision.0056") : descriptor.Label;
    public string? Description => descriptor.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string Kind => descriptor.Kind;
    public bool IsSecret => Kind == "secret";
    public bool IsSelect => Kind == "select";
    public bool IsText => !IsSecret && !IsSelect;
    public IReadOnlyList<DecisionProviderOption> Options => descriptor.Options;
    public ICommand ClearSecretCommand { get; }
    public ICommand UndoClearCommand { get; }

    public string Text
    {
        get => text;
        set
        {
            if (SetProperty(ref text, value ?? string.Empty)) owner.FieldChanged();
        }
    }

    public DecisionProviderOption? SelectedOption
    {
        get => selected;
        set
        {
            if (SetProperty(ref selected, value)) owner.FieldChanged();
        }
    }

    /// <summary>Whether a credential is stored on the server; the value itself is never sent to the client.</summary>
    public bool HasStoredSecret => hasSecret;

    public string SecretStatus => clearing
        ? Loc.T("Decision.0057")
        : secretDraft.Length > 0 ? Loc.T("Decision.0058")
        : hasSecret ? Loc.T("Decision.0059") : Loc.T("Decision.0060");

    /// <summary>Set from the PasswordBox; never bound back or shown.</summary>
    public string SecretDraft
    {
        set
        {
            var next = value ?? string.Empty;
            if (next == secretDraft) return;
            secretDraft = next;
            if (next.Length > 0) clearing = false;
            OnPropertyChanged(nameof(SecretStatus));
            OnPropertyChanged(nameof(IsClearing));
            owner.FieldChanged();
        }
    }

    public bool IsClearing
    {
        get => clearing;
        set
        {
            if (clearing == value) return;
            clearing = value;
            if (value) ClearRequested?.Invoke();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SecretStatus));
            CommandManager.InvalidateRequerySuggested();
            owner.FieldChanged();
        }
    }

    /// <summary>Asks the view to empty the PasswordBox (clearing and typing a replacement are exclusive).</summary>
    public event Action? ClearRequested;

    internal DecisionSecretEdit? SecretEdit() => clearing
        ? new DecisionSecretEdit { Action = "clear" }
        : secretDraft.Trim().Length > 0
            ? new DecisionSecretEdit { Action = "replace", Value = secretDraft.Trim() }
            : new DecisionSecretEdit { Action = "keep" };

    internal void ForgetSecret()
    {
        secretDraft = string.Empty;
        ClearRequested?.Invoke();
    }

    internal bool TryValue(out JsonElement? value, out string? problem)
    {
        value = null;
        problem = null;
        if (IsSelect)
        {
            if (selected is not null) value = JsonSerializer.SerializeToElement(selected.Value);
            return true;
        }

        var trimmed = text.Trim();
        if (trimmed.Length == 0) return true;
        if (Kind == "number")
        {
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
            {
                value = JsonSerializer.SerializeToElement(whole);
                return true;
            }

            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
            {
                value = JsonSerializer.SerializeToElement(real);
                return true;
            }

            problem = Loc.F("Decision.0061", descriptor.Label);
            return false;
        }

        if (Kind == "url" && !Uri.TryCreate(trimmed, UriKind.Absolute, out _))
        {
            problem = Loc.F("Decision.0062", descriptor.Label);
            return false;
        }

        value = JsonSerializer.SerializeToElement(trimmed);
        return true;
    }

    private static string Display(JsonElement? value) => value switch
    {
        null => string.Empty,
        { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => string.Empty,
        { } element => element.GetRawText()
    };
}
