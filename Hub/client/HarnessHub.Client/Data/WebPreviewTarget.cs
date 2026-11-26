namespace HarnessHub.Client.Data;

/// <summary>Kind of content opened inside the reusable standalone web preview window.</summary>
public enum WebPreviewKind
{
    SingleHtml,
    TransientHtml,
    WebArtifactPackage,
    VerifiedDirectory
}

/// <summary>Primary tab shown in <c>WebPreviewWindow</c>.</summary>
public enum WebPreviewTab
{
    Preview,
    Source
}

/// <summary>Viewport preset in <c>WebPreviewWindow</c>.</summary>
public enum WebPreviewViewport
{
    Desktop,
    Narrow
}

/// <summary>One file inside a materialized HTML or web-artifact preview root.</summary>
public sealed record WebPreviewSourceFile(
    string RelativePath,
    string FullPath,
    long ByteSize,
    string? Sha256 = null)
{
    public string SizeText => ComposerAttachmentReader.FormatSize(ByteSize);
}

/// <summary>Options passed when opening or activating a <c>WebPreviewWindow</c>.</summary>
public sealed record WebPreviewOpenOptions(
    WebPreviewTab InitialTab = WebPreviewTab.Preview,
    WebPreviewViewport InitialViewport = WebPreviewViewport.Desktop,
    bool Interactive = false);

/// <summary>
/// Reusable descriptor for static/interactive web content hosted by <c>WebPreviewWindow</c>:
/// supports single HTML attachments, <c>.hhweb</c> multi-file artifact attachments, and
/// pre-verified artifact directories + relative entry paths.
/// Live Receiver browser observation uses <see cref="Views.Preview.BrowserPreviewWindow"/>.
/// </summary>
public abstract record WebPreviewTarget(string Key, string Title, WebPreviewKind Kind);

/// <summary>A single HTML file attachment (local or fetched on demand via <see cref="AttachmentFiles"/>).</summary>
public sealed record SingleHtmlPreviewTarget(
    string Key,
    string Title,
    string FileName,
    string LocalPath,
    AttachmentFiles? Files,
    long ByteSize,
    string? MediaType = "text/html")
    : WebPreviewTarget(Key, Title, WebPreviewKind.SingleHtml);

/// <summary>
/// In-memory authorized single-file HTML bytes (for example, one file read from a friend's remote workspace).
/// Materialized only into a per-window isolated transient folder that is deleted when the window closes;
/// never saved to a workspace, never handed to the OS shell, and never fetches relative sibling assets.
/// </summary>
public sealed record TransientHtmlPreviewTarget(
    string Key,
    string Title,
    string FileName,
    string DisplayPath,
    byte[] Bytes,
    long MaxBytes = WebArtifactPackage.MaxRemoteSingleHtmlBytes)
    : WebPreviewTarget(Key, Title, WebPreviewKind.TransientHtml);

/// <summary>A <c>.hhweb</c> (<c>harnesshub.web-artifact/1</c>) attachment unpacked into the isolated preview cache.</summary>
public sealed record WebArtifactPackagePreviewTarget(
    string Key,
    string Title,
    string FileName,
    string LocalPath,
    AttachmentFiles? Files,
    long ByteSize)
    : WebPreviewTarget(Key, Title, WebPreviewKind.WebArtifactPackage);

/// <summary>
/// A verified artifact directory and relative entry HTML path (reusable entry point for versioned
/// web-artifact contracts and Receiver-synced workspaces).
/// </summary>
public sealed record VerifiedDirectoryPreviewTarget(
    string Key,
    string Title,
    string RootDirectory,
    string RelativeEntryPath,
    string? Revision = null,
    string? ParentRevision = null,
    string? Subtitle = null)
    : WebPreviewTarget(Key, Title, WebPreviewKind.VerifiedDirectory);
