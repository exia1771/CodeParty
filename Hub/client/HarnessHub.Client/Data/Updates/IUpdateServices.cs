using System.Net;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Updates;
using HarnessHub.Remote;

namespace HarnessHub.Client.Data.Updates;

public sealed record UpdateManifestFetchResult(
    HttpStatusCode StatusCode,
    string? JsonBody);

public interface IUpdateHttpTransport
{
    Task<UpdateManifestFetchResult> FetchManifestAsync(
        ServerEndpoint endpoint,
        string relativePath,
        CancellationToken cancellationToken);

    Task DownloadPackageAsync(
        ServerEndpoint endpoint,
        string relativePath,
        string partFilePath,
        long expectedSizeBytes,
        IProgress<DesktopDownloadProgress>? progress,
        CancellationToken cancellationToken);

    Task<UpdateManifestFetchResult> FetchGitHubManifestAsync(
        bool portable,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    Task DownloadGitHubPackageAsync(
        ValidatedUpdateManifest manifest,
        string partFilePath,
        IProgress<DesktopDownloadProgress>? progress,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

public interface IUpdateInstallerLauncher
{
    Task LaunchAndExitAsync(
        ValidatedUpdateManifest manifest,
        string verifiedPackagePath,
        string clientDirectory,
        SemVer currentVersion,
        Action requestAppExit,
        CancellationToken cancellationToken);
}

public sealed class RemoteUpdateHttpTransport : IUpdateHttpTransport
{
    private const int MaxManifestBytes = 256 * 1024;

    public async Task<UpdateManifestFetchResult> FetchManifestAsync(
        ServerEndpoint endpoint,
        string relativePath,
        CancellationToken cancellationToken)
    {
        using var client = new DesktopPublicHttpClient(
            endpoint.ServerUrl,
            endpoint.Proxy,
            AppLocalization.Current.EffectiveLanguage,
            static () => AppLocalization.Current.EffectiveLanguage);
        var (status, body) = await client.GetTextAsync(relativePath, MaxManifestBytes, noCache: true, cancellationToken);
        return new UpdateManifestFetchResult(status, body);
    }

    public async Task DownloadPackageAsync(
        ServerEndpoint endpoint,
        string relativePath,
        string partFilePath,
        long expectedSizeBytes,
        IProgress<DesktopDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var client = new DesktopPublicHttpClient(
            endpoint.ServerUrl,
            endpoint.Proxy,
            AppLocalization.Current.EffectiveLanguage,
            static () => AppLocalization.Current.EffectiveLanguage);
        await client.DownloadToFileAsync(relativePath, partFilePath, expectedSizeBytes, progress, cancellationToken);
    }

    public async Task<UpdateManifestFetchResult> FetchGitHubManifestAsync(
        bool portable,
        CancellationToken cancellationToken)
    {
        var manifestUri = OfficialUpdateSource.GetLatestManifestUri(portable);
        using var client = new GitHubReleaseHttpClient(
            AppLocalization.Current.EffectiveLanguage,
            static () => AppLocalization.Current.EffectiveLanguage);
        var (status, body) = await client.GetTextAsync(manifestUri, MaxManifestBytes, noCache: true, cancellationToken);
        return new UpdateManifestFetchResult(status, body);
    }

    public async Task DownloadGitHubPackageAsync(
        ValidatedUpdateManifest manifest,
        string partFilePath,
        IProgress<DesktopDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!OfficialUpdateSource.TryGetVersionAssetUri(manifest.Version.CoreAndPreRelease, manifest.FileName, out var assetUri))
        {
            throw new InvalidOperationException(Loc.T("Update.0098"));
        }

        using var client = new GitHubReleaseHttpClient(
            AppLocalization.Current.EffectiveLanguage,
            static () => AppLocalization.Current.EffectiveLanguage);
        await client.DownloadToFileAsync(assetUri, partFilePath, manifest.SizeBytes, progress, cancellationToken);
    }
}
