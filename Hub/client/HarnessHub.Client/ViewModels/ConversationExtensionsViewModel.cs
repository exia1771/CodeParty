using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>One membership's complete native extension selection; no definitions or secrets.</summary>
public sealed class ConversationExtensionsViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private ExtensionMemberChoice? selectedMember;
    private ReceiverExtensionsView? snapshot;
    private bool opened, loading, submitting, refreshing, updatingMembers;
    private long epoch, read;
    private string? error;
    private string? attemptSignature;
    private string attemptKey = Guid.NewGuid().ToString("N");
    public ConversationExtensionsViewModel(ServiceGateway gateway, Guid projectId)
    {
        this.gateway = gateway; this.projectId = projectId;
        timer.Tick += async (_, _) => await RefreshAsync();
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => opened && !loading && !submitting);
    }
    public ObservableCollection<ExtensionMemberChoice> Members { get; } = [];
    public ObservableCollection<ExtensionChoice> Entries { get; } = [];
    public ICommand ApplyCommand { get; }
    public ICommand RefreshCommand { get; }
    public Action<Guid, ReceiverWorkspaceView>? WorkspaceChanged { get; set; }
    public Func<bool>? IsReadOnly { get; set; }
    internal Func<Guid?>? ViewedBranchId { get; set; }
    public bool HasMembers => Members.Count > 0;
    public bool HasMemberChoices => Members.Count > 1;
    public bool IsLoading => loading;
    public bool CanEdit => opened && !loading && !submitting && snapshot is { Online: true, Catalog.ExclusiveSelection: true };
    public bool CanApply => CanEdit && (selectedMember?.CanRequest == true || IsSelectionStale && selectedMember?.CanReplaceStaleSelection == true)
        && snapshot?.ReceiverInstanceId is not null && IsReadOnly?.Invoke() != true;
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string EmptyText => !loading && snapshot?.Catalog is not null && Entries.Count == 0 ? Loc.T("Settings.0047") : "";
    public string Status => selectedMember is null ? Loc.T("Settings.0048")
        : IsReadOnly?.Invoke() == true ? Loc.T("Settings.0049")
        : loading ? Loc.T("Settings.0050")
        : snapshot?.Catalog is null ? Loc.T("Settings.0051")
        : snapshot.Online == false ? Loc.T("Settings.0052")
        : !snapshot.Catalog.ExclusiveSelection ? Loc.T("Settings.0053")
        : selectedMember.Member.Workspace is { State: "pending", Extensions: not null } ? Loc.T("Settings.0054")
        : selectedMember.Member.Workspace is { State: "failed" } ? Loc.T("Settings.0055")
        : IsSelectionStale ? Loc.T("Settings.0056")
        : !selectedMember.CanRequest ? Loc.T("Settings.0057")
        : ActualSelection is { } applied
            ? Loc.F("Settings.0058", applied.ExtensionIds.Count)
            : Loc.T("Settings.0059");
    private ReceiverExtensionReport? ActualSelection => IsSelectionStale ? null : ConfirmedSelection;
    private ReceiverExtensionReport? ConfirmedSelection => selectedMember?.Member.Workspace is { State: "ready", Applied: { Extensions: { State: "applied" } applied } receipt } workspace
        && receipt.Generation == workspace.Generation && receipt.RequestId == workspace.RequestId
        && workspace.Extensions is { } desired && desired.CatalogVersion == applied.CatalogVersion
        && desired.ExtensionIds.Order(StringComparer.Ordinal).SequenceEqual(applied.ExtensionIds.Order(StringComparer.Ordinal)) ? applied : null;
    private bool IsSelectionStale
    {
        get
        {
            if (ConfirmedSelection is null || selectedMember?.Member.Workspace?.Extensions is not { } desired || snapshot?.Catalog is not { } catalog) return false;
            if (desired.DefinitionVersions is not { } versions) return desired.CatalogVersion != catalog.Version;
            return desired.ExtensionIds.Any(id => !versions.TryGetValue(id, out var expected)
                || catalog.Entries.FirstOrDefault(item => item.ExtensionId == id)?.DefinitionVersion != expected);
        }
    }
    public ExtensionMemberChoice? SelectedMember
    {
        get => selectedMember;
        set
        {
            if (value is not null && !Members.Contains(value)) return;
            if (!SetProperty(ref selectedMember, value)) return;
            epoch++; read++; snapshot = null; Entries.Clear(); loading = false; submitting = false; refreshing = false;
            attemptSignature = null; Error = null; Changed();
            if (opened && value is not null && !updatingMembers) _ = RefreshAsync();
        }
    }
    public void UpdateMembers(IReadOnlyList<MemberView> members) => UpdateMembers(members, true);
    internal void PruneToViewedBranch()
    {
        var branchId = ViewedBranchId?.Invoke();
        var stale = Members.Where(item => !MemberVisibility.InBranch(item.Member, branchId)).ToArray();
        if (stale.Length == 0) return;
        updatingMembers = true;
        foreach (var item in stale) Members.Remove(item);
        if (selectedMember is null || !Members.Contains(selectedMember)) SelectedMember = Members.FirstOrDefault();
        updatingMembers = false;
        Changed();
    }
    private void UpdateMembers(IReadOnlyList<MemberView> members, bool refreshAfterChange)
    {
        var branchId = ViewedBranchId?.Invoke();
        members = members.Where(member => MemberVisibility.InBranch(member, branchId)).ToArray();
        var before = epoch;
        updatingMembers = true;
        var previous = selectedMember?.Member;
        foreach (var stale in Members.Where(item => members.All(member => member.MembershipId != item.Member.MembershipId || member.Archived || member.ParticipationConnectorId is null)).ToArray()) Members.Remove(stale);
        foreach (var member in members.Where(member => !member.Archived && member.ParticipationConnectorId is not null && member.MembershipId != Guid.Empty))
        {
            var choice = Members.FirstOrDefault(item => item.Member.MembershipId == member.MembershipId);
            if (choice is null) Members.Add(new ExtensionMemberChoice(member)); else choice.Update(member);
        }
        if (selectedMember is null || !Members.Contains(selectedMember)) SelectedMember = Members.FirstOrDefault();
        else if (previous?.ParticipationConnectorId != selectedMember.Member.ParticipationConnectorId || previous?.Workspace?.Generation != selectedMember.Member.Workspace?.Generation)
        {
            epoch++; read++; snapshot = null; Entries.Clear(); loading = false; submitting = false; refreshing = false;
        }
        updatingMembers = false;
        Changed();
        if (opened && refreshAfterChange && epoch != before) _ = RefreshAsync();
    }
    public async Task OpenAsync() { opened = true; timer.Start(); await RefreshAsync(); }
    public void Close() { opened = false; epoch++; read++; timer.Stop(); loading = false; submitting = false; refreshing = false; Changed(); }
    public async Task RefreshAsync()
    {
        if (!opened || refreshing || submitting || selectedMember?.Member.ParticipationConnectorId is not { } connector) return;
        var owner = epoch; var sequence = ++read; var member = selectedMember;
        refreshing = true; loading = snapshot is null; Changed();
        try
        {
            // This window outlives a main-chat selection. Read its own scope rather than
            // relying on whichever ProjectConnection happens to be visible now.
            var members = await gateway.QueryAsync((query, token) => query.GetMembersAsync(projectId, token), CancellationToken.None);
            if (!Current(owner, sequence, member)) return;
            UpdateMembers(members.Members, false);
            owner = epoch; sequence = ++read;
            if (selectedMember is not { } selected || selected.Member.ParticipationConnectorId is not { } selectedConnector) return;
            member = selected; connector = selectedConnector; refreshing = true; loading = snapshot is null;
            var value = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connector));
            if (!Current(owner, sequence, member)) return;
            var replace = snapshot?.Catalog?.Version != value.Catalog?.Version || snapshot?.ReceiverInstanceId != value.ReceiverInstanceId;
            var checkedIds = snapshot is not null && snapshot.ReceiverInstanceId == value.ReceiverInstanceId
                ? Entries.Where(item => item.IsSelected).Select(item => item.Id).ToArray() : null;
            snapshot = value; Error = null;
            if (replace)
            {
                Entries.Clear();
                var desired = checkedIds ?? member.Member.Workspace?.Extensions?.ExtensionIds ?? [];
                foreach (var item in value.Catalog?.Entries ?? []) Entries.Add(new ExtensionChoice(item, desired.Contains(item.ExtensionId, StringComparer.Ordinal)));
            }
        }
        catch (Exception exception) { if (Current(owner, sequence, member)) { snapshot = null; Entries.Clear(); Error = UiError.From(exception).Message; } }
        finally { if (Current(owner, sequence, member)) { refreshing = false; loading = false; Changed(); } }
    }
    public async Task ApplyAsync()
    {
        if (!CanApply || selectedMember is not { } member || snapshot?.Catalog is not { } catalog || snapshot.ReceiverInstanceId is not { } instance) return;
        var owner = epoch; var sequence = ++read;
        var command = new RequestReceiverExtensionsCommand { MembershipId = member.Member.MembershipId,
            ExpectedGeneration = member.Member.Workspace?.Generation ?? 0, ExpectedConnectorId = snapshot.ConnectorId,
            ExpectedReceiverInstanceId = instance, ExpectedCatalogVersion = catalog.Version,
            ExtensionIds = Entries.Where(item => item.IsSelected).Select(item => item.Id).Order(StringComparer.Ordinal).ToArray() };
        var signature = System.Text.Json.JsonSerializer.Serialize(command);
        if (signature != attemptSignature) { attemptSignature = signature; attemptKey = Guid.NewGuid().ToString("N"); }
        refreshing = false; submitting = true; Error = null; Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverExtensionsAsync(projectId, command, new CommandOptions { IdempotencyKey = $"extensions-{attemptKey}" }));
            if (!Current(owner, sequence, member)) return;
            member.Update(member.Member with { Workspace = result.Data });
            WorkspaceChanged?.Invoke(member.Member.MembershipId, result.Data);
            attemptSignature = null;
        }
        catch (Exception exception) { if (Current(owner, sequence, member)) Error = UiError.From(exception).Message; }
        finally { if (Current(owner, sequence, member)) { submitting = false; Changed(); } }
    }
    private bool Current(long owner, long sequence, ExtensionMemberChoice member) => opened && epoch == owner && read == sequence && selectedMember == member;
    private void Changed() { foreach (var name in new[] { nameof(HasMembers), nameof(HasMemberChoices), nameof(IsLoading), nameof(CanEdit), nameof(CanApply), nameof(Status), nameof(EmptyText) }) OnPropertyChanged(name); CommandManager.InvalidateRequerySuggested(); }
}

public sealed class ExtensionMemberChoice(MemberView member) : ObservableObject
{
    public MemberView Member { get; private set; } = member;
    public string Name => Member.Name;
    public bool CanRequest => Member.ActiveRunCount == 0 && Member.Receiver?.Queue?.Unknown == 0 && new WorkspaceMemberViewModel(Member).CanRequest;
    public bool CanReplaceStaleSelection => Member.ActiveRunCount == 0 && Member.Workspace?.State == "ready"
        && Member.Receiver is { Status: ReceiverStatuses.Live, Session: not ReceiverSessionStates.Starting,
            Activity: ReceiverActivities.Idle or ReceiverActivities.Blocked,
            Queue: { InFlight: 0, Queued: 0, WaitingUser: 0, Unknown: 0 } } receiver
        && receiver.ExpiresAt > DateTimeOffset.UtcNow
        && receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceSessions)?.State == ReceiverCapabilityStates.Supported;
    public void Update(MemberView value) { Member = value; OnPropertyChanged(nameof(Name)); }
}
public sealed class ExtensionChoice(ReceiverExtensionOption option, bool selected = false) : ObservableObject
{
    private bool isSelected = selected;
    public string Id => option.ExtensionId;
    public string Name => option.DisplayName;
    public string RawKind => option.Kind;
    public bool IsMcp => string.Equals(option.Kind, "mcp", StringComparison.Ordinal);
    public bool IsSkill => string.Equals(option.Kind, "skill", StringComparison.Ordinal);
    public string Kind => IsMcp ? "MCP" : "Skill";
    public string DefinitionVersion => option.DefinitionVersion;
    public string ShortDigest => option.DefinitionVersion is { Length: >= 8 } ? $"#{option.DefinitionVersion[..8]}" : option.DefinitionVersion;
    public string? Description => option.Description;
    public bool IsSelected { get => isSelected; set => SetProperty(ref isSelected, value); }
}
