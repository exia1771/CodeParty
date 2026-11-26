using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Manual access setup for one friend: an HTTP access token for the selected group. The plaintext
/// token is held only while the dialog is open and is never written to disk or logs.
/// </summary>
public sealed class AccessSetupViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly TeamRoleCatalog roles;
    private MemberViewModel? friend;
    private string? rolePrompt;
    private Guid? projectId;
    private Guid? teamId;
    private string projectName = string.Empty;
    private string accessKey = Guid.NewGuid().ToString("N");
    private long generation;
    private ConnectorView? activeConnector;
    private bool isBusy;
    private bool loading;
    private string? token;
    private string? error;
    private string? copyStatus;

    public AccessSetupViewModel(ServiceGateway gateway, TeamRoleCatalog roles)
    {
        this.gateway = gateway;
        this.roles = roles;
        GenerateCommand = new RelayCommand(() => _ = GenerateAsync(), () => CanGenerate);
        CopyTokenCommand = new RelayCommand(() => Copy(Token, "Token 已复制"), () => HasToken);
        CopyPromptCommand = new RelayCommand(() => Copy(HarnessPromptText, "提示词已复制，直接粘贴给 Harness 即可"), () => HasToken);
        CloseCommand = new RelayCommand(Reset, () => !IsBusy);
    }

    public ICommand GenerateCommand { get; }

    public ICommand CopyTokenCommand { get; }

    /// <summary>Copies the standard setup prompt (HTTP API, identity, allowed work) for the friend's Harness.</summary>
    public ICommand CopyPromptCommand { get; }

    /// <summary>The text to paste into the Harness; contains the token, so it exists only while the token is shown.</summary>
    public string? HarnessPromptText => HasToken && friend is not null
        ? HarnessPrompt.Build(friend, Token!, HttpEndpoint, projectId, projectName, rolePrompt)
        : null;

    /// <summary>Close is owned by the shell; this guards the form while a token is being issued.</summary>
    public ICommand CloseCommand { get; }

    public ObservableCollection<ConnectionEntry> Connections { get; } = [];

    public string FriendName => friend?.Name ?? string.Empty;

    public string ProjectName => string.IsNullOrWhiteSpace(projectName) ? "尚未绑定群" : projectName;

    /// <summary>The friend's automatic receiver in the open chat; null when no chat with them is open (receivers report per chat).</summary>
    public ReceiverStatusViewModel? Receiver { get; private set; }

    public bool HasReceiver => Receiver is not null;

    public string ProjectId => projectId?.ToString() ?? "—";

    public bool HasProject => projectId is not null;

    public string HttpEndpoint => "http://127.0.0.1:5617/api/v1";

    public string AuthorizationHeader => HasToken
        ? $"Authorization: Bearer {Token}"
        : "Authorization: Bearer <token>";

    public string ConnectionHint
    {
        get
        {
            if (activeConnector is null)
            {
                return "还没有接入记录。生成时会为这个群创建接入端和一次性 Token。";
            }

            if (activeConnector.ActiveTokenCount == 0)
            {
                return "已经有接入记录，但还没有可用 Token；生成后即可连接。";
            }

            return "已经有可用凭据。重新生成会给这位好友再发一把钥匙，旧 Token 仍然可用。";
        }
    }

    public bool HasConnections => Connections.Count > 0;

    public bool HasToken => !string.IsNullOrEmpty(token);

    public string? Token
    {
        get => token;
        private set
        {
            if (SetProperty(ref token, value))
            {
                OnPropertyChanged(nameof(HasToken));
                OnPropertyChanged(nameof(HarnessPromptText));
                OnPropertyChanged(nameof(AuthorizationHeader));
                OnPropertyChanged(nameof(ConnectionHint));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public string? CopyStatus
    {
        get => copyStatus;
        private set => SetProperty(ref copyStatus, value);
    }

    public bool CanGenerate => !IsBusy && !loading && !HasToken && friend?.AgentId is not null && teamId is not null
        && generation == gateway.Generation;

    private bool IsCurrent(string key) => accessKey == key && friend is not null && generation == gateway.Generation;

    public void SetContext(MemberViewModel member, Guid? project, Guid team, string name, ReceiverStatusViewModel? receiver = null)
    {
        Reset();
        generation = gateway.Generation;
        friend = member;
        projectId = project;
        teamId = team;
        projectName = name;
        Receiver = receiver;
        OnPropertyChanged(nameof(Receiver));
        OnPropertyChanged(nameof(HasReceiver));
        OnPropertyChanged(nameof(FriendName));
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(ProjectId));
        OnPropertyChanged(nameof(HasProject));
        CommandManager.InvalidateRequerySuggested();
    }

    public async Task LoadAsync()
    {
        if (teamId is not { } team || friend?.AgentId is not { } agentId)
        {
            return;
        }

        // The role prompt goes into the Harness prompt; read it fresh in case 角色管理 changed it.
        var member = friend;
        var key = accessKey;
        loading = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            try
            {
                await roles.LoadAsync(team);
                if (IsCurrent(key) && ReferenceEquals(friend, member))
                {
                    rolePrompt = roles.Find(member.RoleKey)?.Prompt;
                    OnPropertyChanged(nameof(HarnessPromptText));
                }
            }
            catch (Exception exception)
            {
                if (IsCurrent(key) && ReferenceEquals(friend, member))
                {
                    rolePrompt = null;
                    Error = $"没读到角色提示词，复制的提示词里不会带上它：{UiError.From(exception).Message}";
                }
            }

            if (!IsCurrent(key)) return;
            var result = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team));
            if (!IsCurrent(key)) return;
            var relevant = result.Connectors
                .Where(connector => connector.AgentId == agentId)
                .Where(connector => projectId is null || connector.ProjectAllowlist.Contains(projectId.Value))
                .OrderByDescending(connector => connector.LastSeenAt ?? DateTimeOffset.MinValue)
                .ToList();

            activeConnector = relevant.FirstOrDefault(connector => connector.RevokedAt is null);
            Connections.Clear();
            foreach (var connector in relevant)
            {
                Connections.Add(ConnectionEntry.From(connector));
            }

            OnPropertyChanged(nameof(HasConnections));
            OnPropertyChanged(nameof(ConnectionHint));
        }
        catch (Exception exception)
        {
            if (IsCurrent(key)) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (accessKey == key)
            {
                loading = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private async Task GenerateAsync()
    {
        if (!CanGenerate || friend?.AgentId is not { } agentId)
        {
            return;
        }

        var key = accessKey;
        IsBusy = true;
        Error = null;
        CopyStatus = null;
        try
        {
            var connector = activeConnector;
            if (connector is null)
            {
                var created = await gateway.AdminAsync(admin => admin.CreateConnectorAsync(
                    agentId,
                    new CreateConnectorCommand
                    {
                        EntryType = "http",
                        Capabilities = ["http"],
                        ProjectAllowlist = projectId is { } project ? [project] : []
                    },
                    Options($"access-connector-{key}")));
                if (!IsCurrent(key)) return;
                connector = created.Data;
            }

            var issued = await gateway.AdminAsync(admin => admin.IssueAccessTokenAsync(
                connector.ConnectorId,
                new IssueAccessTokenCommand(),
                Options($"access-token-{key}")));
            if (!IsCurrent(key)) return;

            var plaintext = issued.Data.Token;
            if (plaintext is null)
            {
                // A replay redacts the secret. Issue a fresh token rather than showing an empty result.
                issued = await gateway.AdminAsync(admin => admin.IssueAccessTokenAsync(
                    connector.ConnectorId,
                    new IssueAccessTokenCommand(),
                    Options($"access-token-{key}-{Guid.NewGuid():N}")));
                if (!IsCurrent(key)) return;
                plaintext = issued.Data.Token;
            }

            Token = plaintext ?? throw new InvalidOperationException("服务器没有返回 Token，请重试。");
            await LoadAsync();
        }
        catch (Exception exception)
        {
            if (IsCurrent(key)) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (accessKey == key) IsBusy = false;
        }
    }

    private void Copy(string? value, string done)
    {
        if (!IsCurrent(accessKey) || value is not { Length: > 0 })
        {
            return;
        }

        if (ClipboardText.TrySet(value))
        {
            CopyStatus = done;
            Error = null;
            return;
        }

        CopyStatus = null;
        Error = ClipboardText.BusyMessage;
    }

    private static CommandOptions Options(string key) => new() { IdempotencyKey = key };

    public void Reset()
    {
        friend = null;
        rolePrompt = null;
        projectId = null;
        teamId = null;
        projectName = string.Empty;
        activeConnector = null;
        accessKey = Guid.NewGuid().ToString("N");
        Connections.Clear();
        Token = null;
        Error = null;
        CopyStatus = null;
        IsBusy = false;
        loading = false;
        OnPropertyChanged(nameof(FriendName));
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(ProjectId));
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(HasConnections));
        OnPropertyChanged(nameof(ConnectionHint));
        CommandManager.InvalidateRequerySuggested();
    }
}
