using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Lists one friend's receivers in "编辑好友资料", exposes a standalone pairing-token window factory
/// (Token -> receiver connects -> user clicks Refresh), and keeps the model picker's connector list in sync.
/// </summary>
public sealed class FriendReceiversViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Func<Task>? onConnectorsChanged;
    private readonly Func<string, bool> copyToClipboard;
    private readonly Func<ConnectorView, ConnectorMetadata> readMetadata;

    private long epoch;
    private long generation;
    private long readSequence;
    private bool opened;
    private Guid? currentAgentId;
    private Guid? currentTeamId;
    private string currentFriendName = string.Empty;
    private bool loading;
    private string status = Loc.T("Member.0250");
    private string? error;
    private ReceiverPairingViewModel? activePairing;

    public FriendReceiversViewModel(
        ServiceGateway gateway,
        Func<Task>? onConnectorsChanged = null,
        Func<string, bool>? copyToClipboard = null,
        Func<ConnectorView, ConnectorMetadata>? readMetadata = null)
    {
        this.gateway = gateway;
        this.onConnectorsChanged = onConnectorsChanged;
        this.copyToClipboard = copyToClipboard ?? ClipboardText.TrySet;
        this.readMetadata = readMetadata ?? ConnectorContractFields.Read;

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => opened && !loading);
    }

    public ObservableCollection<FriendReceiverItemViewModel> Receivers { get; } = [];

    public ICommand RefreshCommand { get; }

    public bool HasReceivers => Receivers.Count > 0;
    public bool IsLoading => loading;
    public bool IsSubmitting => activePairing is { IsBusy: true, IsDisposed: false };
    public bool IsBusy => loading || IsSubmitting;
    public bool CanOpenPairing => opened && generation == gateway.Generation && currentAgentId is not null;

    public string Status
    {
        get => status;
        private set => SetProperty(ref status, value);
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public ReceiverPairingViewModel? CreatePairingViewModel()
    {
        if (!CanOpenPairing || currentAgentId is not { } agentId)
        {
            return null;
        }

        if (activePairing is { IsDisposed: false }) return activePairing;
        ReleasePairing();
        var owner = epoch;
        activePairing = new ReceiverPairingViewModel(
            gateway,
            agentId,
            currentFriendName,
            refreshReceivers: () => Current(owner) ? RefreshAsync() : Task.CompletedTask,
            copyToClipboard: copyToClipboard);
        activePairing.PropertyChanged += OnPairingChanged;
        return activePairing;
    }

    private void OnPairingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ReceiverPairingViewModel.IsBusy) or nameof(ReceiverPairingViewModel.CanIssue))
            Changed();
    }

    private void ReleasePairing()
    {
        if (activePairing is not { } pairing) return;
        activePairing = null;
        pairing.PropertyChanged -= OnPairingChanged;
        pairing.Dispose();
    }

    internal Task PairingClosedAsync(ReceiverPairingViewModel pairing)
    {
        if (!ReferenceEquals(activePairing, pairing)) return Task.CompletedTask;
        ReleasePairing();
        Changed();
        return Current(epoch) ? RefreshAsync() : Task.CompletedTask;
    }

    public async Task OpenAsync(Guid agentId, Guid? teamId, string? friendName = null)
    {
        Close();
        opened = true;
        generation = gateway.Generation;
        currentAgentId = agentId;
        currentTeamId = teamId;
        currentFriendName = string.IsNullOrWhiteSpace(friendName) ? string.Empty : friendName.Trim();
        loading = true;
        Status = Loc.T("Member.0251");
        Changed();

        var owner = epoch;
        var sequence = ++readSequence;
        try
        {
            var resolvedTeam = await EnsureTeamIdAsync(owner);
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            var connectors = resolvedTeam is { } team
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors
                : [];
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            ApplyConnectors(connectors, agentId);
            Error = null;
            Status = DescribeSummary();
        }
        catch (Exception exception)
        {
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            Error = UiError.From(exception).Message;
            Status = Loc.T("Member.0252");
        }
        finally
        {
            if (Current(owner) && sequence == readSequence)
            {
                loading = false;
                Changed();
            }
        }
    }

    public async Task RefreshAsync()
    {
        if (!opened || currentAgentId is not { } agentId)
        {
            return;
        }

        var owner = epoch;
        var sequence = ++readSequence;
        loading = true;
        Error = null;
        Changed();
        try
        {
            var resolvedTeam = await EnsureTeamIdAsync(owner);
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            var connectors = resolvedTeam is { } team
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors
                : [];
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            ApplyConnectors(connectors, agentId);
            Status = DescribeSummary();
            if (onConnectorsChanged is not null && Current(owner))
            {
                try
                {
                    await onConnectorsChanged();
                }
                catch
                {
                    // Keep the refreshed receiver list intact if downstream reload fails.
                }
            }
        }
        catch (Exception exception)
        {
            if (!Current(owner) || sequence != readSequence)
            {
                return;
            }

            Error = UiError.From(exception).Message;
            Status = Loc.T("Member.0253");
        }
        finally
        {
            if (Current(owner) && sequence == readSequence)
            {
                loading = false;
                Changed();
            }
        }
    }

    public void Close()
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.Invoke(Close);
            return;
        }

        opened = false;
        epoch++;
        ReleasePairing();
        readSequence++;
        currentAgentId = null;
        currentTeamId = null;
        currentFriendName = string.Empty;
        loading = false;
        error = null;
        Receivers.Clear();
        OnPropertyChanged(nameof(Error));
        Changed();
    }

    private string DescribeSummary()
    {
        if (Receivers.Count == 0)
        {
            return Loc.T("Member.0254");
        }

        var pending = Receivers.Count(item => item.IsPending);
        var online = Receivers.Count(item => item.IsOnline);
        return pending > 0
            ? Loc.F("Member.0255", Receivers.Count, online, pending)
            : Loc.F("Member.0256", Receivers.Count, online);
    }

    private async Task<Guid?> EnsureTeamIdAsync(long owner)
    {
        if (currentTeamId is not null)
        {
            return currentTeamId;
        }

        var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
        if (!Current(owner))
        {
            return null;
        }

        currentTeamId = teams.Teams.FirstOrDefault()?.TeamId;
        return currentTeamId;
    }

    private void ApplyConnectors(IReadOnlyList<ConnectorView> connectors, Guid agentId)
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => ApplyConnectors(connectors, agentId));
            return;
        }

        var items = connectors
            .Where(item => item.AgentId == agentId && item.RevokedAt is null)
            .Select(item => FriendReceiverItemViewModel.From(item, readMetadata(item)))
            .OrderByDescending(item => item.IsOnline)
            .ThenBy(item => item.IsPending ? 1 : 0)
            .ThenByDescending(item => item.LastSeenAt ?? DateTimeOffset.MinValue)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.ConnectorId)
            .ToList();

        Receivers.Clear();
        foreach (var item in items)
        {
            Receivers.Add(item);
        }

        OnPropertyChanged(nameof(HasReceivers));
    }

    private bool Current(long owner) => opened && epoch == owner && generation == gateway.Generation;

    private void Changed()
    {
        foreach (var property in new[]
        {
            nameof(HasReceivers),
            nameof(IsLoading),
            nameof(IsSubmitting),
            nameof(IsBusy),
            nameof(CanOpenPairing)
        })
        {
            OnPropertyChanged(property);
        }

        CommandManager.InvalidateRequerySuggested();
    }
}

public sealed record FriendReceiverItemViewModel(
    Guid ConnectorId,
    string Title,
    string ShortId,
    string? DefaultWorkspace,
    string? PathKindLabel,
    IReadOnlyList<string> BrowseRoots,
    bool? IsReceiverOnline,
    bool IsPending,
    string OnlineStatusText,
    string MetaLine,
    DateTimeOffset? LastSeenAt,
    int ActiveTokenCount)
{
    public bool HasDefaultWorkspace => !string.IsNullOrWhiteSpace(DefaultWorkspace);
    public bool HasPathKind => !string.IsNullOrWhiteSpace(PathKindLabel);
    public bool HasBrowseRoots => BrowseRoots.Count > 0;
    public bool IsOnline => !IsPending && IsReceiverOnline == true;
    public bool IsOffline => !IsPending && IsReceiverOnline == false;

    public string WorkspaceLine => HasDefaultWorkspace ? Loc.F("Member.0257", DefaultWorkspace) : string.Empty;
    public string BrowseRootsLine => BrowseRoots.Count switch
    {
        0 => string.Empty,
        1 => Loc.F("Member.0258", BrowseRoots[0]),
        _ => Loc.F("Member.0259", BrowseRoots[0], BrowseRoots.Count)
    };
    public string BrowseRootsToolTip => string.Join(Environment.NewLine, BrowseRoots);

    public string AccessibleText => HasDefaultWorkspace
        ? $"{Title}，{OnlineStatusText}，{WorkspaceLine}，{MetaLine}"
        : $"{Title}，{OnlineStatusText}，{MetaLine}";

    public static FriendReceiverItemViewModel From(ConnectorView connector, ConnectorMetadata metadata)
    {
        var shortId = ConnectorContractFields.ShortId(connector.ConnectorId);
        var title = metadata.ReceiverPending && metadata.DisplayName is null
            ? Loc.F("Member.0260", shortId)
            : ConnectorContractFields.PreferredName(connector, metadata);
        var onlineText = metadata.ReceiverPending
            ? Loc.T("Member.0261")
            : metadata.IsReceiverOnline switch
            {
                true => Loc.T("Member.0246"),
                false => Loc.T("Member.0247"),
                null => connector.LastSeenAt is null ? Loc.T("Member.0262") : Loc.T("Member.0263")
            };

        var parts = new List<string> { shortId };
        if (metadata.DisplayName is { Length: > 0 } && !string.IsNullOrWhiteSpace(connector.HarnessName))
        {
            var harness = string.IsNullOrWhiteSpace(connector.HarnessVersion)
                ? connector.HarnessName.Trim()
                : $"{connector.HarnessName.Trim()} {connector.HarnessVersion.Trim()}";
            parts.Add(harness);
        }

        parts.Add(Loc.F("Member.0264", connector.ActiveTokenCount));
        parts.Add(FormatLastSeen(connector.LastSeenAt, connector.ActiveTokenCount, metadata.ReceiverPending));

        var defaultWorkspace = ConnectorContractFields.EffectiveDefaultWorkspace(connector, metadata);
        var pathKindLabel = ConnectorContractFields.PathKindLabel(metadata.ReceiverPathKind);

        return new FriendReceiverItemViewModel(
            connector.ConnectorId,
            title,
            shortId,
            defaultWorkspace,
            pathKindLabel,
            metadata.ReceiverBrowseRoots,
            metadata.IsReceiverOnline,
            metadata.ReceiverPending,
            onlineText,
            string.Join(" · ", parts),
            connector.LastSeenAt,
            connector.ActiveTokenCount);
    }

    private static string FormatLastSeen(DateTimeOffset? lastSeenAt, int activeTokenCount, bool pending)
    {
        if (pending && lastSeenAt is null)
        {
            return Loc.T("Member.0265");
        }

        if (lastSeenAt is not { } seen)
        {
            return activeTokenCount > 0 ? Loc.T("Member.0266") : Loc.T("Member.0267");
        }

        var ago = DateTimeOffset.Now - seen;
        return ago switch
        {
            { TotalMinutes: < 1 } => Loc.T("Conn.0088"),
            { TotalHours: < 1 } => Loc.F("Conn.0089", (int)ago.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("Conn.0090", (int)ago.TotalHours),
            _ => Loc.F("Conn.0091", seen.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture))
        };
    }
}
