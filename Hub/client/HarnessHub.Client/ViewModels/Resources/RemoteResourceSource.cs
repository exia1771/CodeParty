using System.IO;
using System.Windows;
using HarnessHub.Client.Data;
using HarnessHub.Client.Views.Resources;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Resources;

/// <summary>A disposable snapshot of one confirmed receiver root; no local filesystem access.</summary>
public sealed class RemoteResourceSource(ServiceGateway gateway, Guid projectId, string key, string root,
    ReceiverResourceQuery target, Func<string?> unavailable) : IDisposable
{
    private readonly Guid previewScopeId = Guid.NewGuid();
    private CancellationTokenSource cancellation = new();
    private readonly List<Window> previews = [];
    private readonly Dictionary<string, Window> previewPaths = new(StringComparer.Ordinal);
    private bool disposed;
    private bool suspended;
    private (string Directory, DateTimeOffset ExpiresAt, Task<ReceiverResourceResult> Result)? mentionListing;
    public string Key { get; } = key;
    public string Root { get; } = root;
    public bool IsCurrent => !disposed && !suspended;
    public string? Unavailable => unavailable();
    public string? Notice { get; private set; }

    public async Task<List<FileNodeViewModel>> ListAsync(string relativePath = "")
    {
        var result = await RequestAsync("list", relativePath);
        Notice = result.Truncated ? "此目录项目较多，仅显示部分项目。" : null;
        var nodes = (result.Entries ?? []).OrderByDescending(item => item.IsDirectory).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => new FileNodeViewModel(item.Name, DisplayPath(item.RelativePath), item.IsDirectory,
                remoteList: _ => ListAsync(item.RelativePath), remoteOpen: _ => OpenAsync(item), isCurrent: () => IsCurrent)).ToList();
        if (result.Truncated) nodes.Add(new FileNodeViewModel("仅显示部分项目，请在接收端查看完整目录", "", false, true,
            remoteList: _ => Task.FromResult(new List<FileNodeViewModel>())));
        return nodes;
    }

    public async Task<(string[] Paths, string? Notice)> FindMentionsAsync(string query)
    {
        cancellation.Token.ThrowIfCancellationRequested();
        if (Unavailable is { } reason) throw new IOException(reason);

        var path = query.Replace('\\', '/');
        var separator = path.LastIndexOf('/');
        var directory = separator < 0 ? "" : path[..separator];
        if (path.StartsWith('/') || path.Contains(':') ||
            (separator >= 0 && directory.Split('/').Any(part => part is "" or "." or "..")))
        {
            return ([], "请输入相对于工作区的路径。");
        }

        var term = path[(separator + 1)..];
        var now = DateTimeOffset.UtcNow;
        if (mentionListing is not { } cached || cached.Directory != directory || cached.Result.IsFaulted ||
            cached.Result.IsCanceled || (cached.Result.IsCompleted && cached.ExpiresAt <= now))
        {
            mentionListing = (directory, now.AddSeconds(5), RequestAsync("list", directory));
        }

        var result = await mentionListing.Value.Result;
        var paths = (result.Entries ?? [])
            .Select(entry => (Entry: entry, Score: term.Length == 0 ? 0 : FuzzyPath.Score(term, entry.Name)))
            .Where(match => match.Score is not null)
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(match => match.Entry.RelativePath + (match.Entry.IsDirectory ? "/" : ""))
            .ToArray();
        return (paths, result.Truncated ? "此目录项目较多，仅搜索了接入端返回的部分项目。" : null);
    }

    private async Task OpenAsync(ReceiverResourceEntry entry)
    {
        if (previewPaths.TryGetValue(entry.RelativePath, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var result = await RequestAsync("read", entry.RelativePath);
        if (result.ContentBase64 is not { Length: <= 1_398_104 } encoded) throw new IOException("接入端没有返回可预览的文件内容。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new IOException("接入端返回的文件内容无效。"); }
        if (bytes.Length > 1_048_576) throw new IOException("文件超过 1 MiB，无法在此预览。");
        cancellation.Token.ThrowIfCancellationRequested();
        if (previewPaths.TryGetValue(entry.RelativePath, out existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var displayPath = DisplayPath(entry.RelativePath);
        Window window;
        if (WebArtifactPackage.HasHtmlExtension(entry.RelativePath))
        {
            var fileName = Path.GetFileName(entry.RelativePath);
            var resolvedName = string.IsNullOrWhiteSpace(fileName) ? entry.Name : fileName;
            var previewTarget = new TransientHtmlPreviewTarget(
                Key: $"remote:{previewScopeId:N}:{entry.RelativePath}",
                Title: resolvedName,
                FileName: resolvedName,
                DisplayPath: displayPath,
                Bytes: bytes,
                MaxBytes: 1_048_576);
            var opened = WebPreviewLauncher.Open(previewTarget, new WebPreviewOpenOptions(WebPreviewTab.Preview));
            if (opened is null)
            {
                return;
            }

            window = opened;
        }
        else
        {
            window = new RemoteFilePreviewWindow(displayPath, bytes);
            window.Show();
        }

        previews.Add(window);
        previewPaths[entry.RelativePath] = window;
        window.Closed += (_, _) => { previews.Remove(window); previewPaths.Remove(entry.RelativePath); };
    }

    private async Task<ReceiverResourceResult> RequestAsync(string operation, string relativePath)
    {
        var token = cancellation.Token;
        token.ThrowIfCancellationRequested();
        if (Unavailable is { } reason) throw new IOException(reason);
        ReceiverResourceResult result;
        try { result = await gateway.ResourceAsync(projectId, target with { Operation = operation, RelativePath = relativePath }, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new IOException("接入端读取超时，请稍后刷新重试。"); }
        catch (TimeoutException) { throw new IOException("接入端读取超时，请稍后刷新重试。"); }
        catch (Exception exception) { throw new IOException(UiError.From(exception).Message); }
        token.ThrowIfCancellationRequested();
        if (result.State != "ready") throw new IOException(result.ErrorCode switch
        {
            "unsupported" => "此接入端尚不支持远端文件浏览。",
            "stale" => "会话或工作区已变化，请刷新后重试。",
            "forbidden" => "此路径不可公开浏览。",
            "invalid_path" => "文件或目录已不存在，或路径不可访问。",
            "too_large" => "文件超过 1 MiB，无法在此预览。",
            _ => "接入端离线或读取超时，请稍后刷新重试。"
        });
        return result;
    }

    private string DisplayPath(string relative) => Root.TrimEnd('/', '\\') + (Root.Contains('\\') ? "\\" : "/")
        + (Root.Contains('\\') ? relative.Replace('/', '\\') : relative);

    public void Suspend()
    {
        suspended = true;
        cancellation.Cancel();
        mentionListing = null;
        foreach (var preview in previews.ToArray()) preview.Close();
        previews.Clear();
        previewPaths.Clear();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public void Resume()
    {
        if (!suspended || disposed) return;
        cancellation = new CancellationTokenSource();
        suspended = false;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Suspend();
    }
}
