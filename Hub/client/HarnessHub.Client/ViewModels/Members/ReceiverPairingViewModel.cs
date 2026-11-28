using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Commands;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Standalone pairing-token generator for one friend: issues a one-time pairing token via
/// <c>IssueReceiverPairingAsync</c>, lets the user copy it, and refreshes the friend's receiver list
/// once the receiver connects. The plaintext token lives only in memory while the window is open.
/// </summary>
public sealed class ReceiverPairingViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly long generation;
    private readonly Guid agentId;
    private readonly Func<Task>? refreshReceivers;
    private readonly Func<string, bool> copyToClipboard;

    private string issueKey = Guid.NewGuid().ToString("N");
    private bool isBusy;
    private bool isRefreshing;
    private bool disposed;
    private string? issuedToken;
    private string? copyStatus;
    private string? status;
    private string? error;

    public ReceiverPairingViewModel(
        ServiceGateway gateway,
        Guid agentId,
        string friendName,
        Func<Task>? refreshReceivers = null,
        Func<string, bool>? copyToClipboard = null)
    {
        this.gateway = gateway;
        generation = gateway.Generation;
        this.agentId = agentId;
        this.refreshReceivers = refreshReceivers;
        this.copyToClipboard = copyToClipboard ?? ClipboardText.TrySet;
        FriendName = string.IsNullOrWhiteSpace(friendName) ? Loc.T("Ui.0046") : friendName.Trim();

        IssueCommand = new RelayCommand(() => _ = IssueAsync(), () => CanIssue);
        CopyTokenCommand = new RelayCommand(CopyToken, () => HasIssuedToken);
        RefreshReceiversCommand = new RelayCommand(() => _ = RefreshReceiversAsync(), () => CanRefresh);
    }

    public string FriendName { get; }
    public string Subtitle => Loc.F("Member.0389", FriendName);

    public ICommand IssueCommand { get; }
    public ICommand CopyTokenCommand { get; }
    public ICommand RefreshReceiversCommand { get; }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(CanIssue));
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(IssueButtonText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsRefreshing
    {
        get => isRefreshing;
        private set
        {
            if (SetProperty(ref isRefreshing, value))
            {
                OnPropertyChanged(nameof(CanRefresh));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    internal bool IsDisposed => disposed;
    private bool IsCurrent => !disposed && generation == gateway.Generation;
    public bool CanIssue => IsCurrent && !isBusy;
    public bool CanRefresh => IsCurrent && !isBusy && !isRefreshing && refreshReceivers is not null;
    public bool HasIssuedToken => !string.IsNullOrEmpty(issuedToken);

    public string IssueButtonText => isBusy
        ? Loc.T("Member.0390")
        : HasIssuedToken ? Loc.T("Member.0391") : Loc.T("Member.0392");

    public string? IssuedToken
    {
        get => issuedToken;
        private set
        {
            if (SetProperty(ref issuedToken, value))
            {
                OnPropertyChanged(nameof(HasIssuedToken));
                OnPropertyChanged(nameof(IssueButtonText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? CopyStatus
    {
        get => copyStatus;
        private set => SetProperty(ref copyStatus, value);
    }

    public string? Status
    {
        get => status;
        private set => SetProperty(ref status, value);
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public async Task IssueAsync()
    {
        if (!CanIssue)
        {
            return;
        }

        if (HasIssuedToken)
        {
            // Explicitly requesting another token starts a fresh idempotency key.
            issueKey = Guid.NewGuid().ToString("N");
        }

        IsBusy = true;
        Error = null;
        CopyStatus = null;
        Status = Loc.T("Member.0393");
        try
        {
            var result = await gateway.AdminAsync(admin => admin.IssueReceiverPairingAsync(
                agentId,
                new CommandOptions { IdempotencyKey = $"receiver-pairing-{issueKey}" }));
            if (!IsCurrent)
            {
                return;
            }

            var plaintext = result.Data.Token;
            if (plaintext is null)
            {
                // Replay redacts the plaintext secret; rotate the key once to obtain a usable token.
                issueKey = Guid.NewGuid().ToString("N");
                result = await gateway.AdminAsync(admin => admin.IssueReceiverPairingAsync(
                    agentId,
                    new CommandOptions { IdempotencyKey = $"receiver-pairing-{issueKey}" }));
                if (!IsCurrent)
                {
                    return;
                }

                plaintext = result.Data.Token;
            }

            if (string.IsNullOrEmpty(plaintext))
            {
                throw new InvalidOperationException(Loc.T("Member.0394"));
            }

            IssuedToken = plaintext;
            Status = Loc.T("Member.0395");
            Error = null;
            if (refreshReceivers is not null)
            {
                try
                {
                    await refreshReceivers();
                }
                catch
                {
                    // Never clear the generated token if background refresh fails.
                }
            }
        }
        catch (NotSupportedException)
        {
            if (!disposed)
            {
                Error = Loc.T("Member.0396");
                Status = null;
            }
        }
        catch (Exception exception)
        {
            if (!disposed)
            {
                Error = exception is InvalidOperationException
                    ? exception.Message
                    : UiError.From(exception).Message;
                Status = null;
            }
        }
        finally
        {
            if (!disposed)
            {
                IsBusy = false;
            }
        }
    }

    public void CopyToken()
    {
        if (!IsCurrent || issuedToken is not { Length: > 0 })
        {
            return;
        }

        if (copyToClipboard(issuedToken))
        {
            CopyStatus = Loc.T("Ui.0145");
            Error = null;
            return;
        }

        CopyStatus = null;
        Error = ClipboardText.BusyMessage;
    }

    public async Task RefreshReceiversAsync()
    {
        if (!CanRefresh || refreshReceivers is null)
        {
            return;
        }

        IsRefreshing = true;
        Error = null;
        try
        {
            await refreshReceivers();
            if (!disposed)
            {
                Status = Loc.T("Member.0397");
            }
        }
        catch (Exception exception)
        {
            if (!disposed)
            {
                Error = UiError.From(exception).Message;
            }
        }
        finally
        {
            if (!disposed)
            {
                IsRefreshing = false;
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        issuedToken = null;
        copyStatus = null;
        OnPropertyChanged(nameof(IssuedToken));
        OnPropertyChanged(nameof(HasIssuedToken));
        OnPropertyChanged(nameof(CopyStatus));
        OnPropertyChanged(nameof(CanIssue));
        OnPropertyChanged(nameof(CanRefresh));
    }
}
