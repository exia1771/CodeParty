using System.IO;
using System.Windows;

namespace HarnessHub.Client.Data;

/// <summary>
/// Reusable static entry point for opening standalone web preview windows (single HTML, transient remote HTML,
/// <c>.hhweb</c> multi-file artifacts, verified artifact directories) and live Receiver Browser Use observer windows.
/// </summary>
public static class WebPreviewLauncher
{
    private static Func<WebPreviewTarget, WebPreviewOpenOptions, Window?, Window?>? handler;

    /// <summary>Registers the default window opener (wired by <c>WebPreviewWindow</c>).</summary>
    internal static void RegisterDefault(Func<WebPreviewTarget, WebPreviewOpenOptions, Window?, Window?> opener)
    {
        handler ??= opener;
    }

    /// <summary>Test seam: overrides preview launching during automated checks.</summary>
    internal static Action<WebPreviewTarget, WebPreviewOpenOptions, Window?>? Override { get; set; }

    /// <summary>Opens or activates the standalone non-modal preview window for <paramref name="target"/>.</summary>
    public static Window? Open(WebPreviewTarget target, WebPreviewOpenOptions? options = null, Window? opener = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var resolvedOptions = options ?? new WebPreviewOpenOptions();
        if (Override is not null)
        {
            Override(target, resolvedOptions, opener);
            return null;
        }

        if (handler is not null)
        {
            return handler(target, resolvedOptions, opener);
        }

        return Views.Preview.WebPreviewWindow.Open(target, resolvedOptions, opener);
    }

    /// <summary>
    /// Opens a local workspace <c>.html</c>/<c>.htm</c> file in the reusable standalone preview window,
    /// isolating the single file without modifying the workspace. Returns false for non-HTML, private,
    /// or missing files.
    /// </summary>
    public static bool TryOpenLocalHtml(string fullPath, Window? opener = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath)
            || !WebArtifactPackage.HasHtmlExtension(fullPath)
            || WorkspaceIndex.IsPrivatePath(fullPath)
            || !File.Exists(fullPath))
        {
            return false;
        }

        string resolved;
        long byteSize;
        try
        {
            resolved = Path.GetFullPath(fullPath);
            byteSize = new FileInfo(resolved).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        var fileName = Path.GetFileName(resolved);
        var target = new SingleHtmlPreviewTarget(
            Key: $"local-html:{resolved}",
            Title: fileName,
            FileName: fileName,
            LocalPath: resolved,
            Files: null,
            ByteSize: byteSize);
        Open(target, new WebPreviewOpenOptions(WebPreviewTab.Preview), opener ?? ResolveDefaultOpener());
        return true;
    }

    private static Window? ResolveDefaultOpener() =>
        Application.Current?.MainWindow is { IsLoaded: true, IsVisible: true } main ? main : null;

    /// <summary>
    /// Reusable entry for opening an already-verified artifact directory and relative HTML entry path.
    /// </summary>
    public static void OpenVerifiedDirectory(
        string key,
        string title,
        string rootDirectory,
        string relativeEntryPath,
        string? revision = null,
        string? parentRevision = null,
        string? subtitle = null,
        WebPreviewOpenOptions? options = null,
        Window? opener = null)
    {
        var target = new VerifiedDirectoryPreviewTarget(
            key,
            title,
            rootDirectory,
            relativeEntryPath,
            revision,
            parentRevision,
            subtitle);
        Open(target, options, opener);
    }

    /// <summary>Opens or activates the real live read-only Browser Use observer window for a conversation branch.</summary>
    public static void OpenBrowserPreviews(
        ServiceGateway gateway,
        Guid projectId,
        Guid branchId,
        string conversation,
        Window? opener = null)
    {
        Views.Preview.BrowserPreviewWindow.Open(gateway, projectId, branchId, conversation, opener);
    }
}
