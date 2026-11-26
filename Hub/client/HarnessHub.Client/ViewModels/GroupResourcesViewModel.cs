using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Resources;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// "群资源": the group's folder (as a lazily expanded tree) and what friends
/// handed in. Files open only on the user's double-click; artifacts are reporter claims, so they
/// are labeled as such and never executed or fetched.
/// </summary>
public sealed class GroupResourcesViewModel : ObservableObject
{
    private bool isLoading;
    private bool isLoaded;
    private string? error;
    private string? folder;
    private string? branch;
    private bool isTreeLoading;
    private bool treeLoaded;
    private bool treeRequested;
    private int folderGeneration;
    private string? treeError;
    private RemoteResourceSource? remoteSource;

    public GroupResourcesViewModel(string? folder, string? branch)
    {
        SetFolder(folder, branch);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => FolderExists);
        CopyLocationCommand = new RelayCommand(parameter =>
        {
            if (parameter is ArtifactEntry entry)
            {
                CopyText(entry.Location);
            }
        });
        OpenLocationCommand = new RelayCommand(
            parameter =>
            {
                if (parameter is ArtifactEntry { FullPath: { } path })
                {
                    if (!WebPreviewLauncher.TryOpenLocalHtml(path))
                    {
                        WorkspaceIndex.OpenWithDefaultApp(path);
                    }
                }
            },
            parameter => parameter is ArtifactEntry { FullPath: not null });
        RefreshTreeCommand = new RelayCommand(() => _ = LoadTreeAsync(force: true), () => HasFolder && !IsTreeLoading);
    }

    public string? Folder => remoteSource?.Root ?? folder;
    public bool IsRemote => remoteSource is not null;
    public string TreeHint => IsRemote ? "接入端文件只读浏览；双击文件预览，右键可复制远端路径。" : "拖拽文件或文件夹到输入框即可 @ 提及；双击文件打开，右键可显示或复制路径。";
    public string FolderHint => IsRemote ? "接入端实际路径，可选中后 Ctrl+C 复制；文件在下方展开或只读预览。" : "双击或按 Enter 打开文件夹；选中文字后 Ctrl+C 复制";
    public string? TreeNotice => remoteSource?.Unavailable ?? remoteSource?.Notice;

    public bool HasFolder => Folder is not null;

    public string FolderName => Folder is null ? string.Empty : Path.GetFileName(Folder.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : Folder;

    public string? Branch => branch;

    public string BranchText => Branch is null ? "默认分支未填写" : $"默认分支 {Branch}";

    public bool FolderExists => !IsRemote && Folder is not null && Directory.Exists(Folder);

    public string FolderStatus => IsRemote ? TreeNotice ?? "接入端的实际工作区（只读浏览）" : Folder is null ? string.Empty : FolderExists ? "这台电脑上能找到这个文件夹" : "这台电脑上找不到这个文件夹";

    public ObservableCollection<ArtifactEntry> Artifacts { get; } = [];

    public bool HasArtifacts => Artifacts.Count > 0;

    public bool IsLoading
    {
        get => isLoading;
        set => SetProperty(ref isLoading, value);
    }

    /// <summary>Loaded at least once; later artifact events refresh it.</summary>
    public bool IsLoaded
    {
        get => isLoaded;
        set => SetProperty(ref isLoaded, value);
    }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    public ICommand OpenFolderCommand { get; }

    public ICommand CopyLocationCommand { get; }

    /// <summary>Opens an artifact's location with the default program when it is a file under the folder.</summary>
    public ICommand OpenLocationCommand { get; }

    public ICommand RefreshTreeCommand { get; }

    /// <summary>Top level of the group's folder; directories list their children when expanded.</summary>
    public ObservableCollection<FileNodeViewModel> FileTree { get; } = [];

    public bool IsTreeLoading
    {
        get => isTreeLoading;
        private set
        {
            if (SetProperty(ref isTreeLoading, value)) OnPropertyChanged(nameof(IsTreeEmpty));
        }
    }

    public string? TreeError
    {
        get => treeError;
        private set
        {
            if (SetProperty(ref treeError, value)) OnPropertyChanged(nameof(IsTreeEmpty));
        }
    }

    public bool HasTree => FileTree.Count > 0;

    public bool IsTreeEmpty => HasFolder && treeLoaded && !IsTreeLoading && TreeError is null && !HasTree;

    /// <summary>Refresh a visible fixed tree without losing expanded folders, selection or row identities.</summary>
    public async Task RefreshVisibleTreeAsync()
    {
        if (IsTreeLoading || !HasFolder) return;
        var generation = folderGeneration;
        try
        {
            var nodes = remoteSource is { } remote ? await remote.ListAsync() : await FileNodeViewModel.ListAsync(Folder!);
            if (generation != folderGeneration) return;
            FileNodeViewModel.Reconcile(FileTree, nodes);
            treeLoaded = true;
            TreeError = null;
            foreach (var child in FileTree.Where(child => child.IsExpanded).ToArray()) await child.RefreshExpandedAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (generation != folderGeneration) return;
            TreeError = IsRemote ? exception.Message : "任务目录不存在或无法访问，请检查原路径。";
        }
        if (generation == folderGeneration)
        {
            OnPropertyChanged(nameof(HasTree)); OnPropertyChanged(nameof(IsTreeEmpty)); OnPropertyChanged(nameof(FolderExists));
            OnPropertyChanged(nameof(TreeNotice));
        }
    }

    /// <summary>Lists the folder's top level once per folder; <paramref name="force"/> re-reads it.</summary>
    public async Task LoadTreeAsync(bool force = false)
    {
        treeRequested = true;
        if (IsTreeLoading || (treeLoaded && !force))
        {
            return;
        }

        if (!HasFolder)
        {
            FileTree.Clear();
            OnPropertyChanged(nameof(HasTree));
            OnPropertyChanged(nameof(IsTreeEmpty));
            return;
        }

        IsTreeLoading = true;
        TreeError = null;
        var generation = folderGeneration;
        var path = Folder!;
        if (force && !IsRemote)
        {
            // Completion shares the same refresh action, but its recursive scan must not
            // delay the visible tree's shallow listing or keep its loading indicator open.
            _ = WorkspaceIndex.For(path)?.RefreshAsync();
        }

        try
        {
            var nodes = remoteSource is { } remote ? await remote.ListAsync() : await FileNodeViewModel.ListAsync(path).ConfigureAwait(true);
            if (generation != folderGeneration)
            {
                return;
            }

            FileNodeViewModel.Reconcile(FileTree, nodes);
            if (force) foreach (var child in FileTree.Where(item => item.IsExpanded).ToArray()) await child.RefreshExpandedAsync();
            if (generation != folderGeneration) return;
            treeLoaded = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (generation == folderGeneration)
            {
                FileTree.Clear();
                treeLoaded = false;
                TreeError = IsRemote ? exception.Message : exception is DirectoryNotFoundException
                    ? "群文件夹已不存在或暂时无法访问，请检查路径后刷新，或在“编辑群信息”里更换文件夹。"
                    : "读不了这个文件夹的内容，请检查访问权限后刷新。";
            }
        }
        finally
        {
            if (generation == folderGeneration)
            {
                IsTreeLoading = false;
                OnPropertyChanged(nameof(HasTree));
                OnPropertyChanged(nameof(IsTreeEmpty));
                OnPropertyChanged(nameof(FolderExists));
                OnPropertyChanged(nameof(FolderStatus));
                OnPropertyChanged(nameof(TreeNotice));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public void SetRemoteSource(RemoteResourceSource? source)
    {
        if (ReferenceEquals(remoteSource, source))
        {
            OnPropertyChanged(nameof(TreeNotice)); OnPropertyChanged(nameof(FolderStatus));
            return;
        }
        var reload = treeRequested || treeLoaded || IsTreeLoading;
        remoteSource = source;
        folderGeneration++;
        treeLoaded = false;
        IsTreeLoading = false;
        TreeError = null;
        FileTree.Clear();
        foreach (var name in new[] { nameof(Folder), nameof(HasFolder), nameof(FolderName), nameof(FolderExists), nameof(FolderStatus), nameof(IsRemote), nameof(TreeHint), nameof(FolderHint), nameof(TreeNotice), nameof(HasTree), nameof(IsTreeEmpty) }) OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
        if (reload && HasFolder) _ = LoadTreeAsync();
    }

    /// <summary>The group's folder changed (renamed or re-pointed by the user).</summary>
    public void SetFolder(string? newFolder, string? newBranch)
    {
        newFolder = string.IsNullOrWhiteSpace(newFolder) || WorkspaceIndex.IsPrivatePath(newFolder) ? null : WorkspaceIndex.MapWslPath(newFolder);
        newBranch = string.IsNullOrWhiteSpace(newBranch) ? null : newBranch;
        var folderChanged = !string.Equals(folder, newFolder, StringComparison.OrdinalIgnoreCase);
        branch = newBranch;
        OnPropertyChanged(nameof(Branch));
        OnPropertyChanged(nameof(BranchText));
        if (!folderChanged)
        {
            return;
        }

        var reloadTree = treeRequested || treeLoaded || IsTreeLoading || TreeError is not null;
        folder = newFolder;
        folderGeneration++;
        OnPropertyChanged(nameof(Folder));
        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(FolderName));
        OnPropertyChanged(nameof(FolderExists));
        OnPropertyChanged(nameof(FolderStatus));
        treeLoaded = false;
        IsTreeLoading = false;
        TreeError = null;
        FileTree.Clear();
        OnPropertyChanged(nameof(HasTree));
        OnPropertyChanged(nameof(IsTreeEmpty));
        CommandManager.InvalidateRequerySuggested();
        if (reloadTree && HasFolder)
        {
            _ = LoadTreeAsync();
        }
    }

    public void ReplaceArtifacts(IEnumerable<ArtifactEntry> entries)
    {
        Artifacts.Clear();
        var index = IsRemote ? null : WorkspaceIndex.For(Folder);
        foreach (var entry in entries)
        {
            // A location that is a file under the folder becomes clickable, like a path in a message.
            var fullPath = index is not null && index.FileExists(WorkspaceIndex.MapWslPath(entry.Location), out var path) ? path : null;
            Artifacts.Add(entry with { FullPath = fullPath });
        }

        OnPropertyChanged(nameof(HasArtifacts));
    }

    private void OpenFolder()
    {
        // Only a directory that exists, only on click, handed to Explorer as a path — never as a command line.
        if (!FolderExists)
        {
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Folder! }, UseShellExecute = false });
    }

    private static void CopyText(string text)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Thread.Sleep(30);
            }
        }
    }
}

/// <summary>One artifact a friend submitted for a task.</summary>
public sealed record ArtifactEntry(string TaskTitle, string Revision, string Location, DateTimeOffset CreatedAt, int EvidenceCount, bool IsCurrent)
{
    /// <summary>Set when the location names an existing file under the group's folder; then it can be opened.</summary>
    public string? FullPath { get; init; }

    public bool CanOpen => FullPath is not null;

    public string TimeText => CreatedAt.ToLocalTime().ToString(CreatedAt.ToLocalTime().Date == DateTime.Today ? "HH:mm" : "M月d日 HH:mm");

    public string Detail => EvidenceCount > 0
        ? $"{Revision} · 附 {EvidenceCount} 项检查记录 · 接入端报告，平台未运行测试"
        : $"{Revision} · 接入端报告，平台未运行测试";

    public override string ToString() => $"{TaskTitle}，{Location}，{Detail}";
}
