using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

internal sealed class ConversationReceiverPickerViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Guid membershipId;
    private readonly Guid? branchId;
    private readonly Func<bool> scopeIsCurrent;
    private readonly bool receiversLocked;
    private readonly long connectionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private ConversationReceiverView? view;
    private IReadOnlyList<Choice> choices = [];
    private Choice? selected;
    private string? feedback;
    private string? error;
    private bool isBusy;
    private bool isSaving;
    private bool disposed;
    private (SetConversationReceiverCommand Command, string Key)? attempt;

    internal ConversationReceiverPickerViewModel(ServiceGateway gateway, Guid projectId, Guid membershipId,
        Guid? branchId, string conversationMember, Func<bool> scopeIsCurrent, bool receiversLocked = false)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.membershipId = membershipId;
        this.branchId = branchId;
        this.scopeIsCurrent = scopeIsCurrent;
        this.receiversLocked = receiversLocked;
        connectionGeneration = gateway.Generation;
        ConversationMember = conversationMember;
        ReloadCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsBusy && IsCurrent);
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
    }

    public string ConversationMember { get; }
    internal (Guid ProjectId, Guid MembershipId, Guid? BranchId, long Generation) ScopeKey =>
        (projectId, membershipId, branchId, connectionGeneration);
    internal bool IsScopeCurrent => IsCurrent;
    public ICommand ReloadCommand { get; }
    public ICommand ApplyCommand { get; }
    public bool IsLocked => receiversLocked || string.Equals(view?.Reason, "locked", StringComparison.OrdinalIgnoreCase);
    public bool CanEdit => !IsLocked && !IsBusy;
    public string? LockNotice => IsLocked ? Loc.T("Member.0232") : null;
    public bool IsSaving { get => isSaving; private set => SetProperty(ref isSaving, value); }
    public bool IsBusy { get => isBusy; private set { if (SetProperty(ref isBusy, value)) { OnPropertyChanged(nameof(CanEdit)); CommandManager.InvalidateRequerySuggested(); } } }
    public string? Feedback { get => feedback; private set => SetProperty(ref feedback, value); }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public IReadOnlyList<Choice> Choices { get => choices; private set => SetProperty(ref choices, value); }
    public Choice? Selected
    {
        get => selected;
        set
        {
            if (SetProperty(ref selected, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public string? Current
    {
        get
        {
            if (view is null) return null;
            var endpoint = Choices.FirstOrDefault(choice => !choice.Automatic && choice.ConnectorId == view.ConnectorId);
            if (view.Automatic) return endpoint is null ? Loc.T("Member.0233") : Loc.F("Member.0234", endpoint.Label);
            return endpoint?.Label ?? (view.ConnectorId is null ? Loc.T("Member.0235") : Loc.T("Member.0236"));
        }
    }

    public string? MatchNote => IsLocked
        ? null
        : view?.Reason switch
        {
            "ambiguous" => Loc.T("Member.0237"),
            "no_match" => Loc.T("Member.0238"),
            "offline" => Loc.T("Member.0239"),
            "workspace_required" => Loc.T("Member.0240"),
            _ => null
        };

    private bool IsCurrent => !disposed && gateway.Generation == connectionGeneration && scopeIsCurrent();
    private bool CanApply => !IsLocked && !IsBusy && IsCurrent && view is { } current && Selected is { } choice
        && (choice.Automatic != current.Automatic || !choice.Automatic && choice.ConnectorId != current.ConnectorId);

    internal async Task LoadAsync()
    {
        if (!Begin(Loc.T("Member.0241"))) return;
        var cancellation = lifetime.Token;
        try
        {
            var result = await gateway.AdminAsync(admin =>
                admin.GetConversationReceiverAsync(projectId, membershipId, branchId, cancellation));
            if (CheckScope()) SetView(result);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception exception)
        {
            if (!disposed) Error = Describe(exception);
        }
        finally
        {
            Feedback = null;
            IsBusy = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (view is not { } current || Selected is not { } choice || !CanApply || !Begin(Loc.T("Member.0242"))) return;
        IsSaving = true;
        var command = new SetConversationReceiverCommand
        {
            MembershipId = membershipId,
            ExpectedRevision = current.Revision,
            BranchId = branchId,
            Automatic = choice.Automatic,
            ConnectorId = choice.ConnectorId
        };
        if (attempt is not { } prior || prior.Command != command)
            attempt = (command, $"conversation-receiver-{Guid.NewGuid():N}");
        var key = attempt.Value.Key;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.SetConversationReceiverAsync(projectId, command,
                new CommandOptions { IdempotencyKey = key }));
            attempt = null;
            if (CheckScope())
            {
                SetView(result.Data);
                Feedback = Loc.T("Member.0243");
            }
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict ? Loc.T("Member.0244") : Describe(exception);
            if (failure.IsVersionConflict)
            {
                view = null;
                OnPropertyChanged(nameof(Current));
                OnPropertyChanged(nameof(MatchNote));
            }
        }
        finally
        {
            if (Error is not null) Feedback = null;
            IsSaving = false;
            IsBusy = false;
        }
    }

    private bool Begin(string message)
    {
        if (IsBusy || !CheckScope()) return false;
        IsBusy = true;
        Error = null;
        Feedback = message;
        return true;
    }

    private bool CheckScope()
    {
        if (IsCurrent) return true;
        if (!disposed) Error = Loc.T("Member.0245");
        return false;
    }

    private void SetView(ConversationReceiverView value)
    {
        if (value.MembershipId != membershipId) throw new InvalidOperationException("Unexpected receiver membership.");
        view = value;
        Choices = [new Choice(null, true, Loc.T("Member.0233")),
            .. value.Connectors.Where(connector => connector.RevokedAt is null).Select(ForConnector)];
        Selected = value.Automatic ? Choices[0] : Choices.FirstOrDefault(choice =>
            !choice.Automatic && choice.ConnectorId == value.ConnectorId);
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(LockNotice));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(MatchNote));
        CommandManager.InvalidateRequerySuggested();
    }

    private static Choice ForConnector(ConnectorView connector)
    {
        var label = connector.DisplayName ?? new ConnectorOption(connector).Label;
        var status = connector.IsReceiverOnline switch { true => Loc.T("Member.0246"), false => Loc.T("Member.0247"), _ => Loc.T("Member.0248") };
        return new Choice(connector.ConnectorId, false, $"{label} · {status}");
    }

    private static string Describe(Exception exception) => exception is NotSupportedException
        ? Loc.T("Member.0249")
        : UiError.From(exception).Message;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    public sealed record Choice(Guid? ConnectorId, bool Automatic, string Label);
}
