using System.IO;
using System.Runtime.InteropServices;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using Microsoft.Web.WebView2.Core;

namespace HarnessHub.Client.Views.Preview;

/// <summary>Result of probing Microsoft Edge WebView2 Runtime availability on this machine.</summary>
public sealed record WebPreviewRuntimeProbeResult(
    bool IsAvailable,
    string? Version,
    string? UnavailableReason);

/// <summary>Abstraction for probing WebView2 runtime availability so tests can exercise missing-runtime fallback deterministically.</summary>
public interface IWebPreviewRuntimeProbe
{
    WebPreviewRuntimeProbeResult Probe();
}

internal sealed class DefaultWebPreviewRuntimeProbe : IWebPreviewRuntimeProbe
{
    public WebPreviewRuntimeProbeResult Probe()
    {
        try
        {
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(version))
            {
                return new WebPreviewRuntimeProbeResult(false, null, "未检测到可用的 Microsoft Edge WebView2 运行时。");
            }

            return new WebPreviewRuntimeProbeResult(true, version.Trim(), null);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return new WebPreviewRuntimeProbeResult(false, null, "当前系统未安装 Microsoft Edge WebView2 运行时，已自动降级为只读源码查看。");
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or COMException or FileNotFoundException)
        {
            return new WebPreviewRuntimeProbeResult(false, null, "WebView2 运行时无法加载，已自动降级为只读源码查看。");
        }
    }
}

/// <summary>Shared WebView2 runtime probe, virtual-host URI helpers and isolated user-data folder path.</summary>
public static class WebPreviewRuntime
{
    /// <summary>Reserved non-routable virtual host mapped exclusively to one verified preview directory.</summary>
    public const string VirtualHostName = "hhpreview.invalid";

    private static readonly IWebPreviewRuntimeProbe DefaultProbe = new DefaultWebPreviewRuntimeProbe();

    /// <summary>Test seam: overrides WebView2 runtime detection.</summary>
    internal static IWebPreviewRuntimeProbe? ProbeOverride { get; set; }

    /// <summary>Test seam: when true, skips real native WebView2 control instantiation inside synthetic headless checks.</summary>
    internal static bool SkipNativeHostCreationForTests { get; set; }

    public static WebPreviewRuntimeProbeResult Probe() => (ProbeOverride ?? DefaultProbe).Probe();

    /// <summary>Isolated WebView2 user-data folder inside the client's cache directory, never touching the user's browser profile.</summary>
    public static string ResolveUserDataFolder()
    {
        var baseDir = WebArtifactPackage.PreviewCacheRootOverride is { Length: > 0 } overrideRoot
            ? Path.Combine(overrideRoot, "webview2-userdata")
            : Path.Combine(ClientDataPaths.ResolveDirectory(), "cache", "webview2-preview");
        Directory.CreateDirectory(baseDir);
        return baseDir;
    }

    /// <summary>Builds the virtual-host HTTPS URI for a validated relative POSIX path inside the mapped preview root.</summary>
    public static Uri BuildVirtualEntryUri(string relativePosixPath) =>
        BuildVirtualEntryUri(relativePosixPath, VirtualHostName);

    /// <summary>Builds the virtual-host HTTPS URI for a validated relative POSIX path using a specific isolated virtual host.</summary>
    public static Uri BuildVirtualEntryUri(string relativePosixPath, string virtualHostName)
    {
        var validated = WebArtifactPackage.ValidateRelativePath(relativePosixPath);
        var encodedSegments = validated.Split('/').Select(Uri.EscapeDataString);
        return new Uri($"https://{virtualHostName}/{string.Join('/', encodedSegments)}", UriKind.Absolute);
    }

    /// <summary>Whether a requested URI stays within the isolated preview virtual host or inline data/blob schemes.</summary>
    public static bool IsAllowedPreviewUri(string? rawUri) =>
        IsAllowedPreviewUri(rawUri, VirtualHostName);

    /// <summary>Whether a requested URI stays within a specific isolated virtual host or inline data/blob schemes.</summary>
    public static bool IsAllowedPreviewUri(string? rawUri, string virtualHostName)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return false;
        if (rawUri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (rawUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || rawUri.StartsWith("blob:https://" + virtualHostName + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals(virtualHostName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether an intercepted external URI is safe to offer opening in the system default browser.</summary>
    public static bool IsSafeExternalHttpUri(string? rawUri, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUri) || !Uri.TryCreate(rawUri, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }

        return false;
    }
}
