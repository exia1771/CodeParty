using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Resources;

/// <summary>
/// One row of a folder tree in 群资源: a directory that lists its children the first time
/// it is expanded (on a worker thread), or a file that opens with the default program on
/// double-click / Enter. Nothing is read or executed by the Hub itself.
/// </summary>
public sealed class FileNodeViewModel : ObservableObject
{
    private static readonly FileNodeViewModel[] Placeholder = [new FileNodeViewModel(string.Empty, string.Empty, isDirectory: false, isPlaceholder: true)];

    private readonly string name;
    private bool isExpanded;
    private bool isLoaded;
    private bool isLoading;
    private bool isSelected;
    private string? error;
    private bool isOpening;
    private readonly Func<string, Task<List<FileNodeViewModel>>>? remoteList;
    private readonly Func<string, Task>? remoteOpen;
    private readonly Func<bool>? isCurrent;

    public FileNodeViewModel(string name, string fullPath, bool isDirectory, bool isPlaceholder = false,
        Func<string, Task<List<FileNodeViewModel>>>? remoteList = null, Func<string, Task>? remoteOpen = null, Func<bool>? isCurrent = null)
    {
        this.name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsPlaceholder = isPlaceholder;
        this.remoteList = remoteList;
        this.remoteOpen = remoteOpen;
        this.isCurrent = isCurrent;
        if (isDirectory)
        {
            Children = new ObservableCollection<FileNodeViewModel>(Placeholder);
        }

        OpenCommand = new RelayCommand(Open, () => !IsPlaceholder && !isOpening && (isCurrent?.Invoke() ?? true));
        RevealCommand = new RelayCommand(() => WorkspaceIndex.RevealInExplorer(FullPath), () => !IsPlaceholder && !IsRemote);
        CopyPathCommand = new RelayCommand(() => Presentation.ClipboardText.TrySet(FullPath), () => !IsPlaceholder);
        ObserveLanguage(nameof(Name), nameof(OpenLabel));
    }

    public string Name => IsPlaceholder ? Loc.T("Common.Loading") : name;

    public string FullPath { get; }
    public bool IsRemote => remoteList is not null;
    public string? DragPath => IsRemote ? null : FullPath;
    public string OpenLabel => IsRemote && !IsDirectory ? Loc.T("Ui.0249") : Loc.T("Chat.0058");

    public bool IsDirectory { get; }

    /// <summary>The "正在读取…" row shown under a directory before its listing arrives.</summary>
    public bool IsPlaceholder { get; }

    public ObservableCollection<FileNodeViewModel> Children { get; } = [];

    public string Glyph => IsPlaceholder ? "" : IsDirectory ? (IsExpanded ? "" : "") : GlyphFor(Name);

    public string AccessibleName => IsPlaceholder ? Name : IsRemote
        ? IsDirectory ? Loc.F("Ui.0250", Name) : Loc.F("Ui.0251", Name)
        : IsDirectory ? Loc.F("Ui.0252", Name) : Loc.F("Ui.0253", Name);

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(Glyph));
                if (value && IsDirectory && !isLoaded && !isLoading)
                {
                    _ = LoadChildrenAsync();
                }
            }
        }
    }

    /// <summary>Double-click / Enter: a file opens with its default program; a directory toggles.</summary>
    public ICommand OpenCommand { get; }

    public ICommand RevealCommand { get; }

    public ICommand CopyPathCommand { get; }

    /// <summary>Lists one directory, sorted folders first; enumeration failures remain visible to the caller.</summary>
    public static Task<List<FileNodeViewModel>> ListAsync(string directory) => Task.Run(() => List(directory));

    internal static void Reconcile(ObservableCollection<FileNodeViewModel> current, IReadOnlyList<FileNodeViewModel> desired)
    {
        var retained = desired.Select(node => current.FirstOrDefault(old => old.FullPath == node.FullPath && old.IsDirectory == node.IsDirectory
            && old.IsPlaceholder == node.IsPlaceholder && (!node.IsPlaceholder || old.Name == node.Name)) ?? node).ToArray();
        for (var index = 0; index < retained.Length; index++)
        {
            var oldIndex = current.IndexOf(retained[index]);
            if (oldIndex < 0) current.Insert(index, retained[index]);
            else if (oldIndex != index) current.Move(oldIndex, index);
        }
        while (current.Count > retained.Length) current.RemoveAt(current.Count - 1);
    }

    internal async Task RefreshExpandedAsync()
    {
        if (!IsDirectory || !IsExpanded || isLoading) return;
        try
        {
            var nodes = await ListChildrenAsync();
            if (!(isCurrent?.Invoke() ?? true)) return;
            Reconcile(Children, nodes);
            isLoaded = true;
            Error = null;
            foreach (var child in Children.Where(child => child.IsExpanded).ToArray()) await child.RefreshExpandedAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsRemote || exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (isCurrent?.Invoke() ?? true) Error = IsRemote ? exception.Message : Loc.T("Ui.0254");
        }
    }

    private static List<FileNodeViewModel> List(string directory)
    {
        var result = new List<FileNodeViewModel>();
        if (WorkspaceIndex.IsPrivatePath(directory))
        {
            return result;
        }
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.System };
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            if (WorkspaceIndex.IsPrivatePath(entry.FullName))
            {
                continue;
            }
            var isDirectory = entry is DirectoryInfo && (entry.Attributes & FileAttributes.ReparsePoint) == 0;
            result.Add(new FileNodeViewModel(entry.Name, entry.FullName, isDirectory));
        }

        result.Sort((left, right) => left.IsDirectory != right.IsDirectory
            ? (left.IsDirectory ? -1 : 1)
            : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private async Task LoadChildrenAsync()
    {
        isLoading = true;
        Error = null;
        Children.Clear();
        Children.Add(new FileNodeViewModel(Loc.T("Common.Loading"), string.Empty, isDirectory: false, isPlaceholder: true));
        List<FileNodeViewModel> children;
        try
        {
            children = await ListChildrenAsync().ConfigureAwait(true);
            if (!(isCurrent?.Invoke() ?? true)) return;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (IsRemote || exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!(isCurrent?.Invoke() ?? true)) return;
            Children.Clear();
            Error = IsRemote ? exception.Message : Loc.T("Ui.0255");
            Children.Add(new FileNodeViewModel(Error, string.Empty, isDirectory: false, isPlaceholder: true));
            return;
        }
        finally
        {
            isLoading = false;
        }

        isLoaded = true;
        Children.Clear();
        foreach (var child in children)
        {
            Children.Add(child);
        }

        if (children.Count == 0)
        {
            Children.Add(new FileNodeViewModel(Loc.T("Ui.0256"), string.Empty, isDirectory: false, isPlaceholder: true));
        }
    }

    private void Open()
    {
        if (!(isCurrent?.Invoke() ?? true)) return;
        if (IsDirectory)
        {
            IsExpanded = !IsExpanded;
            return;
        }

        if (remoteOpen is not null) { _ = OpenRemoteAsync(); return; }
        if (WebArtifactPackage.HasHtmlExtension(FullPath))
        {
            if (WebPreviewLauncher.TryOpenLocalHtml(FullPath))
            {
                Error = null;
                return;
            }

            Error = Loc.T("Ui.0257");
            return;
        }
        if (!WorkspaceIndex.OpenWithDefaultApp(FullPath))
        {
            Error = Loc.T("Ui.0257");
        }
    }

    private Task<List<FileNodeViewModel>> ListChildrenAsync() => remoteList is null ? ListAsync(FullPath) : remoteList(FullPath);

    private async Task OpenRemoteAsync()
    {
        if (isOpening) return;
        isOpening = true;
        CommandManager.InvalidateRequerySuggested();
        try { await remoteOpen!(FullPath); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (isCurrent?.Invoke() ?? true) Error = exception.Message; }
        finally { isOpening = false; CommandManager.InvalidateRequerySuggested(); }
    }

    private static string GlyphFor(string name)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return extension switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => "",
            ".md" or ".txt" or ".rst" or ".adoc" or ".log" => "",
            ".json" or ".xml" or ".yaml" or ".yml" or ".toml" or ".ini" or ".config" or ".props" or ".targets" or ".env" => "",
            ".cs" or ".xaml" or ".js" or ".mjs" or ".ts" or ".tsx" or ".py" or ".rs" or ".go" or ".java" or ".kt" or ".c" or ".cpp" or ".h" or ".sh" or ".ps1" => "",
            ".csproj" or ".sln" or ".slnx" => "",
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => "",
            _ => ""
        };
    }
}
