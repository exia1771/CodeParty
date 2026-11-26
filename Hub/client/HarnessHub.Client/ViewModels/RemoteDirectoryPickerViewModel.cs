using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Browses directories on a remote (or WSL) receiver via <c>IAdminService.BrowseReceiverDirectoriesAsync</c>.
/// Supports the absolute-path browse mode (<see cref="ReceiverDirectoryQuery.AbsolutePath"/>, gated on
/// <see cref="ServiceGateway.SupportsAbsoluteDirectoryBrowse"/>) with automatic fallback to published roots
/// when talking to an older Hub or an older receiver (<c>browse_unsupported</c>).
/// </summary>
public sealed class RemoteDirectoryPickerViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Guid connectorId;
    private readonly bool isWindowsPath;
    private CancellationTokenSource? loadCts;
    private long loadGeneration;
    private bool disposed;

    private bool useAbsoluteMode;
    private string currentAbsolutePath = string.Empty;
    private string? selectedRoot;
    private string relativePath = string.Empty;
    private string addressInput = string.Empty;
    private ReceiverDirectoryEntry? selectedEntry;
    private bool isLoading;
    private bool isDirectoryLoaded;
    private bool isTruncated;
    private string? status;
    private string? error;

    public RemoteDirectoryPickerViewModel(
        ServiceGateway gateway,
        ConnectorOption connector,
        string? initialPath = null)
    {
        this.gateway = gateway;
        connectorId = connector.ConnectorId;
        ConnectorLabel = connector.Label;
        isWindowsPath = string.Equals(connector.PathKind, "windows", StringComparison.OrdinalIgnoreCase);

        var roots = connector.BrowseRoots
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(isWindowsPath ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

        Roots = roots;
        useAbsoluteMode = gateway.SupportsAbsoluteDirectoryBrowse;
        if (useAbsoluteMode)
        {
            currentAbsolutePath = ResolveAbsoluteStartPath(initialPath, connector.DefaultWorkspace, roots, isWindowsPath);
            selectedRoot = FindExactRootMatch(roots, currentAbsolutePath, isWindowsPath);
        }
        else
        {
            selectedRoot = MatchInitialRoot(roots, initialPath, isWindowsPath, out var initialRelative) ?? roots.FirstOrDefault();
            relativePath = initialRelative;
        }

        addressInput = CurrentFullPath;

        RefreshCommand = new RelayCommand(() => _ = LoadAsync(), () => !isLoading && (useAbsoluteMode ? !string.IsNullOrWhiteSpace(currentAbsolutePath) : HasRoots));
        GoUpCommand = new RelayCommand(() => _ = GoUpAsync(), () => CanGoUp);
        OpenSelectedCommand = new RelayCommand(() => _ = EnterSelectedAsync(), () => !isLoading && isDirectoryLoaded && SelectedEntry is not null);
        NavigateToAddressCommand = new RelayCommand(() => _ = NavigateToAddressAsync(), () => !isLoading);
    }

    public string ConnectorLabel { get; }
    public IReadOnlyList<string> Roots { get; }
    public bool IsAbsoluteBrowseMode => useAbsoluteMode;
    public bool HasRoots => Roots.Count > 0;
    public bool HasMultipleRoots => Roots.Count > 1;
    public bool ShowsRootPicker => HasMultipleRoots || (useAbsoluteMode && HasRoots);
    public string RootsHeaderText => useAbsoluteMode ? "快捷位置" : $"根目录（已发布 {Roots.Count}/16）";
    public ObservableCollection<ReceiverDirectoryEntry> Entries { get; } = [];
    public bool HasEntries => Entries.Count > 0;

    public ICommand RefreshCommand { get; }
    public ICommand GoUpCommand { get; }
    public ICommand OpenSelectedCommand { get; }
    public ICommand NavigateToAddressCommand { get; }

    public string AddressPlaceholder => isWindowsPath
        ? @"输入或粘贴绝对路径（如 D:\Work\Repo 或 \\server\share），按 Enter 前往"
        : useAbsoluteMode
            ? @"输入或粘贴绝对路径（如 /home/dev/repo 或 D:\Work\Repo），按 Enter 前往"
            : "输入或粘贴绝对路径，例如 /home/dev/repo，按 Enter 前往";

    public string AddressInput
    {
        get => addressInput;
        set
        {
            if (SetProperty(ref addressInput, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? SelectedRoot
    {
        get => selectedRoot;
        set
        {
            if (!SetProperty(ref selectedRoot, value))
            {
                return;
            }

            if (useAbsoluteMode)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return;
                }

                currentAbsolutePath = value;
                selectedEntry = null;
                isDirectoryLoaded = false;
                addressInput = CurrentFullPath;
                RaiseNavigationProperties();
                _ = LoadAsync();
                return;
            }

            relativePath = string.Empty;
            selectedEntry = null;
            isDirectoryLoaded = false;
            addressInput = CurrentFullPath;
            RaiseNavigationProperties();
            _ = LoadAsync();
        }
    }

    public string RelativePath
    {
        get => relativePath;
        private set
        {
            if (SetProperty(ref relativePath, value))
            {
                addressInput = CurrentFullPath;
                OnPropertyChanged(nameof(CurrentFullPath));
                OnPropertyChanged(nameof(ChosenFullPath));
                OnPropertyChanged(nameof(AddressInput));
                OnPropertyChanged(nameof(CanGoUp));
                OnPropertyChanged(nameof(CanConfirm));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public ReceiverDirectoryEntry? SelectedEntry
    {
        get => selectedEntry;
        set
        {
            if (SetProperty(ref selectedEntry, value))
            {
                OnPropertyChanged(nameof(ChosenFullPath));
                OnPropertyChanged(nameof(CanConfirm));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(CanGoUp));
                OnPropertyChanged(nameof(CanConfirm));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsDirectoryLoaded
    {
        get => isDirectoryLoaded;
        private set
        {
            if (SetProperty(ref isDirectoryLoaded, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsTruncated
    {
        get => isTruncated;
        private set => SetProperty(ref isTruncated, value);
    }

    public string? Status
    {
        get => status;
        private set => SetProperty(ref status, value);
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanGoUp => !isLoading && (useAbsoluteMode
        ? TryGetParentPath(currentAbsolutePath, isWindowsPath, out _)
        : !string.IsNullOrEmpty(relativePath));

    public bool CanConfirm => !isLoading && isDirectoryLoaded && string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(ChosenFullPath);

    public string CurrentFullPath => useAbsoluteMode
        ? currentAbsolutePath
        : SelectedRoot is { Length: > 0 } root
            ? JoinPath(root, relativePath, isWindowsPath)
            : string.Empty;

    public string ChosenFullPath
    {
        get
        {
            if (useAbsoluteMode)
            {
                if (string.IsNullOrWhiteSpace(currentAbsolutePath))
                {
                    return string.Empty;
                }

                return SelectedEntry is { } entry
                    ? JoinPath(currentAbsolutePath, ChildSegment(entry), isWindowsPath)
                    : currentAbsolutePath;
            }

            return SelectedRoot is { Length: > 0 } root
                ? JoinPath(root, SelectedEntry?.RelativePath ?? relativePath, isWindowsPath)
                : string.Empty;
        }
    }

    public async Task LoadAsync()
    {
        if (disposed)
        {
            return;
        }

        if (useAbsoluteMode)
        {
            if (string.IsNullOrWhiteSpace(currentAbsolutePath))
            {
                RunOnUi(() =>
                {
                    Entries.Clear();
                    IsDirectoryLoaded = false;
                    OnPropertyChanged(nameof(HasEntries));
                    Error = "请输入目录绝对路径，按 Enter 前往。";
                    Status = "等待输入远程目录路径。";
                });
                return;
            }
        }
        else if (SelectedRoot is not { Length: > 0 })
        {
            RunOnUi(() =>
            {
                Entries.Clear();
                IsDirectoryLoaded = false;
                OnPropertyChanged(nameof(HasEntries));
                Error = "该接收端尚未上报可浏览的根目录，请在文本框中手动填写路径。";
                Status = "无法读取远程目录。";
            });
            return;
        }

        var generation = ++loadGeneration;
        loadCts?.Cancel();
        loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        loadCts = cts;

        var requestedAbsolute = useAbsoluteMode;
        var targetAbsolute = currentAbsolutePath;
        var targetRoot = selectedRoot ?? string.Empty;
        var targetRelative = relativePath;

        RunOnUi(() =>
        {
            IsLoading = true;
            IsDirectoryLoaded = false;
            Error = null;
            IsTruncated = false;
            Status = "正在读取远程目录…";
            SelectedEntry = null;
        });

        bool IsCurrent() => !disposed && !cts.IsCancellationRequested && generation == loadGeneration && ReferenceEquals(loadCts, cts);

        try
        {
            var query = requestedAbsolute
                ? new ReceiverDirectoryQuery { Root = string.Empty, RelativePath = string.Empty, AbsolutePath = targetAbsolute }
                : new ReceiverDirectoryQuery { Root = targetRoot, RelativePath = targetRelative };

            var view = await gateway.AdminAsync(admin => admin.BrowseReceiverDirectoriesAsync(connectorId, query, cts.Token));
            if (!IsCurrent())
            {
                return;
            }

            // Old receiver returned browse_unsupported for AbsolutePath -> fall back transparently to published roots.
            if (requestedAbsolute && string.Equals(view.ErrorCode, "browse_unsupported", StringComparison.OrdinalIgnoreCase))
            {
                var fallbackRoot = MatchInitialRoot(Roots, targetAbsolute, isWindowsPath, out var fallbackRelative)
                    ?? Roots.FirstOrDefault();
                RunOnUi(() =>
                {
                    useAbsoluteMode = false;
                    selectedRoot = fallbackRoot;
                    relativePath = fallbackRoot is not null ? fallbackRelative : string.Empty;
                    addressInput = CurrentFullPath;
                    RaiseModeAndNavigationProperties();
                });

                if (fallbackRoot is null)
                {
                    RunOnUi(() => ApplyLoadFailure("该接收端版本较旧且尚未上报可浏览的根目录，请在文本框中手动填写路径。"));
                    return;
                }

                var legacyView = await gateway.AdminAsync(admin => admin.BrowseReceiverDirectoriesAsync(
                    connectorId,
                    new ReceiverDirectoryQuery { Root = fallbackRoot, RelativePath = fallbackRelative },
                    cts.Token));
                if (!IsCurrent())
                {
                    return;
                }

                RunOnUi(() => ApplyDirectoryResult(legacyView.Entries, legacyView.ErrorCode, legacyView.State, legacyView.Truncated, legacyView.CanonicalPath, absolute: false));
                return;
            }

            RunOnUi(() => ApplyDirectoryResult(view.Entries, view.ErrorCode, view.State, view.Truncated, view.CanonicalPath, absolute: requestedAbsolute));
        }
        catch (OperationCanceledException) when (disposed || cts.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is NotSupportedException
            || (exception is HarnessHubBusinessException business
                && string.Equals(business.Code, BusinessErrorCodes.UnsupportedCapability, StringComparison.OrdinalIgnoreCase)))
        {
            if (IsCurrent())
            {
                RunOnUi(() => ApplyLoadFailure("当前服务器暂不支持远程目录浏览，请手动填写目录路径。"));
            }
        }
        catch (Exception exception)
        {
            if (IsCurrent())
            {
                RunOnUi(() => ApplyLoadFailure(UiError.From(exception).Message));
            }
        }
        finally
        {
            if (IsCurrent())
            {
                RunOnUi(() => IsLoading = false);
            }
        }
    }

    private void RunOnUi(Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    private void ApplyLoadFailure(string message)
    {
        Entries.Clear();
        IsDirectoryLoaded = false;
        IsTruncated = false;
        OnPropertyChanged(nameof(HasEntries));
        Error = message;
        Status = "读取未成功，可点击重试或返回上一级。";
    }

    private void ApplyDirectoryResult(
        IReadOnlyList<ReceiverDirectoryEntry> entries,
        string? errorCode,
        string? state,
        bool truncated,
        string? canonicalPath,
        bool absolute)
    {
        Entries.Clear();
        var isReady = string.Equals(state, "ready", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(errorCode);
        if (!isReady)
        {
            IsDirectoryLoaded = false;
            IsTruncated = false;
            Error = DescribeErrorCode(errorCode);
            Status = "读取未成功，可点击重试或返回上一级。";
            OnPropertyChanged(nameof(HasEntries));
            return;
        }

        if (absolute && !string.IsNullOrWhiteSpace(canonicalPath))
        {
            // Keep receiver's CanonicalPath verbatim so valid leading/trailing spaces in directory names are preserved.
            currentAbsolutePath = canonicalPath;
            selectedRoot = FindExactRootMatch(Roots, currentAbsolutePath, isWindowsPath);
            addressInput = currentAbsolutePath;
            OnPropertyChanged(nameof(SelectedRoot));
            OnPropertyChanged(nameof(CurrentFullPath));
            OnPropertyChanged(nameof(ChosenFullPath));
            OnPropertyChanged(nameof(AddressInput));
            OnPropertyChanged(nameof(CanGoUp));
        }

        foreach (var entry in entries)
        {
            Entries.Add(entry);
        }

        IsTruncated = truncated;
        Error = null;
        IsDirectoryLoaded = true;
        OnPropertyChanged(nameof(HasEntries));
        Status = Entries.Count == 0
            ? "此目录下没有子目录，可直接选择当前目录。"
            : truncated
                ? $"显示前 {Entries.Count} 个子目录（结果已截断）；双击进入子目录，或直接选择目录。"
                : $"共 {Entries.Count} 个子目录；双击进入子目录，或直接选择目录。";
    }

    public Task EnterEntryAsync(ReceiverDirectoryEntry entry)
    {
        if (isLoading)
        {
            return Task.CompletedTask;
        }

        if (useAbsoluteMode)
        {
            currentAbsolutePath = JoinPath(currentAbsolutePath, ChildSegment(entry), isWindowsPath);
            selectedRoot = FindExactRootMatch(Roots, currentAbsolutePath, isWindowsPath);
            selectedEntry = null;
            isDirectoryLoaded = false;
            addressInput = CurrentFullPath;
            RaiseNavigationProperties();
            return LoadAsync();
        }

        RelativePath = entry.RelativePath.Trim('/');
        SelectedEntry = null;
        return LoadAsync();
    }

    public Task EnterSelectedAsync() =>
        SelectedEntry is { } entry ? EnterEntryAsync(entry) : Task.CompletedTask;

    public Task GoUpAsync()
    {
        if (!CanGoUp)
        {
            return Task.CompletedTask;
        }

        if (useAbsoluteMode)
        {
            if (!TryGetParentPath(currentAbsolutePath, isWindowsPath, out var parent))
            {
                return Task.CompletedTask;
            }

            currentAbsolutePath = parent;
            selectedRoot = FindExactRootMatch(Roots, currentAbsolutePath, isWindowsPath);
            selectedEntry = null;
            isDirectoryLoaded = false;
            addressInput = CurrentFullPath;
            RaiseNavigationProperties();
            return LoadAsync();
        }

        var trimmed = relativePath.Trim('/');
        var slash = trimmed.LastIndexOf('/');
        RelativePath = slash > 0 ? trimmed[..slash] : string.Empty;
        SelectedEntry = null;
        return LoadAsync();
    }

    /// <summary>
    /// Navigates to an absolute path typed or pasted into the address bar.
    /// In absolute-browse mode, any valid absolute path (including outside published roots) is sent to the receiver;
    /// in legacy mode, targets resolve against published roots.
    /// </summary>
    public Task NavigateToAddressAsync(string? rawInput = null)
    {
        if (disposed)
        {
            return Task.CompletedTask;
        }

        var candidate = CleanAddressInput(rawInput ?? addressInput);
        if (candidate.Length == 0)
        {
            Error = "请输入目录绝对路径。";
            return Task.CompletedTask;
        }

        if (!TryNormalizeAbsoluteAddress(candidate, isWindowsPath, out var normalized, allowWindowsDriveOnPosix: useAbsoluteMode))
        {
            Error = isWindowsPath
                ? @"请输入有效的 Windows 绝对路径（例如 D:\Work\Repo 或 \\server\share）。"
                : useAbsoluteMode
                    ? @"请输入有效的绝对路径（例如 /home/dev/repo 或 D:\Work\Repo）。"
                    : "请输入有效的绝对路径（以 / 开头，例如 /home/dev/repo）。";
            return Task.CompletedTask;
        }

        if (useAbsoluteMode)
        {
            currentAbsolutePath = normalized;
            selectedRoot = FindExactRootMatch(Roots, currentAbsolutePath, isWindowsPath);
            selectedEntry = null;
            isDirectoryLoaded = false;
            addressInput = CurrentFullPath;
            RaiseNavigationProperties();
            return LoadAsync();
        }

        var matchedRoot = MatchInitialRoot(Roots, normalized, isWindowsPath, out var nextRelative);
        if (matchedRoot is null)
        {
            Error = HasRoots
                ? "当前路径不在已发布的可浏览根目录范围内。"
                : "该接收端尚未上报可浏览的根目录。";
            return Task.CompletedTask;
        }

        selectedRoot = matchedRoot;
        relativePath = nextRelative;
        selectedEntry = null;
        isDirectoryLoaded = false;
        addressInput = CurrentFullPath;
        RaiseNavigationProperties();
        return LoadAsync();
    }

    /// <summary>Restores the editable address bar to the currently loaded path (used on Esc while editing).</summary>
    public bool RevertAddressInput()
    {
        var changed = !string.Equals(addressInput, CurrentFullPath, StringComparison.Ordinal);
        if (changed)
        {
            AddressInput = CurrentFullPath;
        }

        if (isDirectoryLoaded && !string.IsNullOrWhiteSpace(error))
        {
            Error = null;
            return true;
        }

        return changed;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        loadGeneration++;
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = null;
    }

    private void RaiseNavigationProperties()
    {
        OnPropertyChanged(nameof(SelectedRoot));
        OnPropertyChanged(nameof(RelativePath));
        OnPropertyChanged(nameof(SelectedEntry));
        OnPropertyChanged(nameof(IsDirectoryLoaded));
        OnPropertyChanged(nameof(CurrentFullPath));
        OnPropertyChanged(nameof(ChosenFullPath));
        OnPropertyChanged(nameof(AddressInput));
        OnPropertyChanged(nameof(CanGoUp));
        OnPropertyChanged(nameof(CanConfirm));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseModeAndNavigationProperties()
    {
        OnPropertyChanged(nameof(IsAbsoluteBrowseMode));
        OnPropertyChanged(nameof(ShowsRootPicker));
        OnPropertyChanged(nameof(RootsHeaderText));
        RaiseNavigationProperties();
    }

    private string ChildSegment(ReceiverDirectoryEntry entry)
    {
        var segment = !string.IsNullOrEmpty(entry.RelativePath) ? entry.RelativePath : entry.Name;
        return isWindowsPath ? segment.Trim('/', '\\') : segment.Trim('/');
    }

    private static string ResolveAbsoluteStartPath(string? initialPath, string? defaultWorkspace, IReadOnlyList<string> roots, bool windows)
    {
        foreach (var candidate in new[] { initialPath, defaultWorkspace, roots.FirstOrDefault() })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (TryNormalizeAbsoluteAddress(CleanAddressInput(candidate), windows, out var normalized, allowWindowsDriveOnPosix: true))
            {
                return normalized;
            }
        }

        return windows ? string.Empty : "/";
    }

    private static string? FindExactRootMatch(IReadOnlyList<string> roots, string path, bool windows)
    {
        if (string.IsNullOrWhiteSpace(path) || roots.Count == 0)
        {
            return null;
        }

        var key = NormalizePathKey(path, windows);
        return roots.FirstOrDefault(root => string.Equals(NormalizePathKey(root, windows), key, StringComparison.Ordinal));
    }

    internal static string CleanAddressInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // Strip copy-paste newlines/tabs; strip surrounding quotes if wrapped (e.g. Windows "Copy as path"),
        // while keeping legitimate leading/trailing spaces inside an already rooted path.
        var trimmedEdge = raw.Trim('\r', '\n', '\t');
        var outerTrimmed = trimmedEdge.Trim();
        if (outerTrimmed.Length >= 2
            && ((outerTrimmed[0] == '"' && outerTrimmed[^1] == '"') || (outerTrimmed[0] == '\'' && outerTrimmed[^1] == '\'')))
        {
            return outerTrimmed[1..^1];
        }

        return trimmedEdge.StartsWith('/') || trimmedEdge.StartsWith(@"\\", StringComparison.Ordinal)
            || (trimmedEdge.Length >= 2 && char.IsAsciiLetter(trimmedEdge[0]) && trimmedEdge[1] == ':')
            ? trimmedEdge
            : outerTrimmed;
    }

    internal static bool TryNormalizeAbsoluteAddress(string candidate, bool windows, out string normalized, bool allowWindowsDriveOnPosix = false)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Any(char.IsControl))
        {
            return false;
        }

        if (windows)
        {
            return TryNormalizeWindowsAbsoluteAddress(candidate, out normalized, allowUnc: true);
        }

        if (candidate[0] == '/')
        {
            var posixSegments = candidate[1..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (posixSegments.Any(segment => segment is "." or ".."))
            {
                return false;
            }

            normalized = posixSegments.Length == 0
                ? "/"
                : "/" + string.Join('/', posixSegments);
            return true;
        }

        if (allowWindowsDriveOnPosix && TryNormalizeWindowsAbsoluteAddress(candidate, out normalized, allowUnc: false))
        {
            return true;
        }

        return false;
    }

    private static bool TryNormalizeWindowsAbsoluteAddress(string candidate, out string normalized, bool allowUnc)
    {
        normalized = string.Empty;
        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal) || candidate.StartsWith(@"\\.\", StringComparison.Ordinal)
            || candidate.StartsWith("//?/", StringComparison.Ordinal) || candidate.StartsWith("//./", StringComparison.Ordinal))
        {
            return false;
        }

        if (allowUnc && (candidate.StartsWith(@"\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal)))
        {
            var uncSegments = candidate[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (uncSegments.Length < 2
                || uncSegments[0] is "?" or "." or ".."
                || uncSegments.Any(segment => segment is "." or ".."))
            {
                return false;
            }

            normalized = @"\\" + string.Join('\\', uncSegments);
            return true;
        }

        if (candidate.Length < 2 || !char.IsAsciiLetter(candidate[0]) || candidate[1] != ':')
        {
            return false;
        }

        if (candidate.Length == 2)
        {
            normalized = candidate + @"\";
            return true;
        }

        if (candidate[2] is not ('\\' or '/'))
        {
            return false;
        }

        var segments = candidate[3..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".."))
        {
            return false;
        }

        normalized = segments.Length == 0
            ? $"{candidate[0]}:\\"
            : $"{candidate[0]}:\\{string.Join('\\', segments)}";
        return true;
    }

    internal static bool TryGetParentPath(string? path, bool windows, out string parent)
    {
        parent = string.Empty;
        if (string.IsNullOrWhiteSpace(path)
            || !TryNormalizeAbsoluteAddress(path, windows, out var normalized, allowWindowsDriveOnPosix: !windows))
        {
            return false;
        }

        if (windows || (normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\'))
        {
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var uncSegments = normalized[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                // UNC share root (\\server\share) has no parent.
                if (uncSegments.Length <= 2)
                {
                    return false;
                }

                parent = @"\\" + string.Join('\\', uncSegments[..^1]);
                return true;
            }

            // Drive root (e.g. D:\) has no parent.
            if (normalized.Length == 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
            {
                return false;
            }

            var slash = normalized.LastIndexOf('\\');
            if (slash < 2)
            {
                return false;
            }

            parent = slash == 2 ? normalized[..3] : normalized[..slash];
            return true;
        }

        if (normalized == "/")
        {
            return false;
        }

        var posixSlash = normalized.LastIndexOf('/');
        parent = posixSlash <= 0 ? "/" : normalized[..posixSlash];
        return true;
    }

    public static string JoinPath(string root, string relative, bool windows)
    {
        if (windows)
        {
            var cleanRel = relative.Trim('/', '\\');
            if (cleanRel.Length == 0)
            {
                return root;
            }

            var normalizedRel = cleanRel.Replace('/', '\\');
            return root.EndsWith('\\') || root.EndsWith('/')
                ? root + normalizedRel
                : root + "\\" + normalizedRel;
        }

        var cleanPosixRel = relative.Trim('/');
        if (cleanPosixRel.Length == 0)
        {
            return root;
        }

        return root == "/"
            ? "/" + cleanPosixRel
            : root.TrimEnd('/') + "/" + cleanPosixRel;
    }

    public static string NormalizePathKey(string value, bool windows)
    {
        var trimmed = value.Trim();
        if (windows)
        {
            var slashed = trimmed.Replace('\\', '/');
            string normalized;
            if (slashed == "/" || (slashed.Length > 0 && slashed.All(c => c == '/')))
            {
                normalized = "/";
            }
            else if (slashed.Length >= 3 && char.IsAsciiLetter(slashed[0]) && slashed[1] == ':' && slashed[2..].All(c => c == '/'))
            {
                normalized = $"{slashed[0]}:/";
            }
            else
            {
                normalized = slashed.TrimEnd('/');
            }

            return normalized.ToLowerInvariant();
        }

        if (trimmed == "/" || (trimmed.Length > 0 && trimmed.All(c => c == '/')))
        {
            return "/";
        }

        return trimmed.TrimEnd('/');
    }

    public static bool IsInsideBrowseRoots(IReadOnlyList<string> roots, string? candidate, string? pathKind)
    {
        if (string.IsNullOrWhiteSpace(candidate) || roots.Count == 0)
        {
            return false;
        }

        var windows = string.Equals(pathKind, "windows", StringComparison.OrdinalIgnoreCase);
        var candidateKey = NormalizePathKey(candidate, windows);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var rootKey = NormalizePathKey(root, windows);
            if (string.Equals(candidateKey, rootKey, StringComparison.Ordinal))
            {
                return true;
            }

            if (rootKey == "/" || (windows && rootKey.Length == 3 && char.IsAsciiLetter(rootKey[0]) && rootKey[1] == ':' && rootKey[2] == '/'))
            {
                if (candidateKey.StartsWith(rootKey, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (candidateKey.StartsWith(rootKey + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string DescribeVerifyError(string? code) => code switch
    {
        "not_found" => "目录不存在，请检查路径后重试。",
        "not_directory" => "目标路径不是目录，请填写目录绝对路径。",
        "permission_denied" => "接收端无权访问该目录（缺少读取或遍历权限）。",
        "unsupported_path_kind" => "路径格式与该接收端系统不匹配（例如 POSIX / WSL 接收端不支持未映射的 Windows / UNC 路径）。",
        "private_directory" => "工作目录路径不能包含 .harness。",
        "invalid_path" => "请填写有效的绝对目录路径（不能包含控制字符或 Windows 设备路径）。",
        "offline" or "receiver_offline" => "接收端当前离线，暂无法核对该目录，请确认在线后重试。",
        "verify_busy" => "该接收端正在核对另一个目录，请稍后重试。",
        "verify_timeout" or "stale" => "等待接收端核对目录超时，请重试。",
        "root_changed" => "接收端的可浏览根目录已变更，已刷新列表，请重新确认。",
        "instance_changed" => "接收端实例已重启或更换，已刷新列表，请重新核对并确认。",
        "invalid_receipt" => "接收端返回的目录核对结果无效，请重试。",
        "directory_unavailable" or "verify_unavailable" => "接收端暂无法访问该目录，请检查后重试。",
        "unsupported" => "该接收端暂不支持在线目录核对。",
        _ => "未能完成目录核对，请检查路径或稍后重试。"
    };

    private static string? MatchInitialRoot(IReadOnlyList<string> roots, string? initialPath, bool windows, out string initialRelative)
    {
        initialRelative = string.Empty;
        if (string.IsNullOrWhiteSpace(initialPath) || roots.Count == 0)
        {
            return null;
        }

        var candidateNormalized = windows ? initialPath.Trim().Replace('\\', '/') : initialPath.Trim();
        var candidateKey = NormalizePathKey(initialPath, windows);
        foreach (var root in roots.OrderByDescending(item => NormalizePathKey(item, windows).Length))
        {
            var rootKey = NormalizePathKey(root, windows);
            if (string.Equals(candidateKey, rootKey, StringComparison.Ordinal))
            {
                return root;
            }

            var isDriveOrPosixRoot = rootKey == "/" || (windows && rootKey.Length == 3 && char.IsAsciiLetter(rootKey[0]) && rootKey[1] == ':' && rootKey[2] == '/');
            var prefix = isDriveOrPosixRoot ? rootKey : rootKey + "/";
            if (candidateKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                var rel = candidateNormalized.Length >= prefix.Length
                    ? candidateNormalized[prefix.Length..].Trim('/')
                    : string.Empty;
                initialRelative = rel;
                return root;
            }
        }

        return null;
    }

    private static string DescribeErrorCode(string? code) => code switch
    {
        "not_found" => "目录不存在，请检查路径后重试。",
        "not_directory" => "目标路径不是目录，请填写目录绝对路径。",
        "permission_denied" => "接收端无权访问该目录（缺少读取或遍历权限）。",
        "private_directory" => "工作目录路径不能包含 .harness。",
        "unsupported_path_kind" => "路径格式与该接收端系统不匹配。",
        "offline" or "receiver_offline" => "接收端当前离线，暂无法访问目录，请确认在线后重试。",
        "unavailable" or "browse_unavailable" => "该接收端暂不可浏览目录，请确认已上报浏览根目录后重试。",
        "browse_busy" => "该接收端正在处理另一个目录浏览请求，请稍后重试。",
        "timeout" or "browse_timeout" => "等待接收端返回目录列表超时，请重试。",
        "root_changed" => "接收端的可浏览根目录已变更，请刷新建群窗口后重试。",
        "forbidden" => "目录不在接收端允许浏览的根范围内。",
        "invalid_path" => "目录路径无效，请返回上一级或重试。",
        "invalid_receipt" => "接收端返回的目录结果无效，请重试。",
        "unsupported" or "browse_unsupported" => "该接收端暂不支持远程目录浏览。",
        _ => "未能读取远程目录，请重试或手动填写路径。"
    };
}
