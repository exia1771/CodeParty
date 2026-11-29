using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// The update manifest and package are public so a desktop can check before connecting.
/// These tests use synthetic bytes only; no real release package is committed.
/// </summary>
public sealed class UpdateHostingTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private static readonly byte[] Package = Encoding.UTF8.GetBytes("synthetic-harnesshub-update-package-0123456789");
    private const string PackageName = "HarnessHub-Setup-1.0.1.exe";
    private const string PortablePackageName = "HarnessHub-Portable-1.0.2-win-x64.zip";

    [Fact]
    public async Task Meta_omits_updates_without_opt_in_header()
    {
        using var plain = await fixture.Client.GetAsync("/api/v1/meta");
        plain.EnsureSuccessStatusCode();
        using var plainJson = JsonDocument.Parse(await plain.Content.ReadAsStringAsync());
        Assert.False(plainJson.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("updates", out _));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        request.Headers.Add(DesktopProtocol.UpdatesHeader, DesktopProtocol.UpdatesVersion);
        using var opted = await fixture.Client.SendAsync(request);
        opted.EnsureSuccessStatusCode();
        using var optedJson = JsonDocument.Parse(await opted.Content.ReadAsStringAsync());
        Assert.True(optedJson.RootElement.GetProperty("data").GetProperty("entries").GetProperty("updates").GetBoolean());
    }

    [Fact]
    public async Task Manifest_and_package_are_served_with_range_and_etag()
    {
        await WriteReleaseAsync(Package);

        using var manifestResponse = await fixture.Client.GetAsync("/updates/latest.json");
        manifestResponse.EnsureSuccessStatusCode();
        Assert.Contains("no-cache", manifestResponse.Headers.CacheControl?.ToString() ?? string.Empty);
        using var manifest = JsonDocument.Parse(await manifestResponse.Content.ReadAsStringAsync());
        Assert.Equal("1.0.1", manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal($"/updates/packages/{PackageName}",
            manifest.RootElement.GetProperty("package").GetProperty("download_path").GetString());

        using var packageRequest = new HttpRequestMessage(HttpMethod.Get, $"/updates/packages/{PackageName}");
        packageRequest.Headers.Range = new RangeHeaderValue(0, 3);
        using var packageResponse = await fixture.Client.SendAsync(packageRequest);
        Assert.Equal(HttpStatusCode.PartialContent, packageResponse.StatusCode);
        Assert.Equal(Package[..4], await packageResponse.Content.ReadAsByteArrayAsync());
        var etag = packageResponse.Headers.ETag;
        Assert.NotNull(etag);

        using var cachedRequest = new HttpRequestMessage(HttpMethod.Get, $"/updates/packages/{PackageName}");
        cachedRequest.Headers.IfNoneMatch.Add(etag!);
        using var cachedResponse = await fixture.Client.SendAsync(cachedRequest);
        Assert.Equal(HttpStatusCode.NotModified, cachedResponse.StatusCode);
    }

    [Fact]
    public async Task Missing_or_invalid_manifest_returns_404()
    {
        var updates = Path.Combine(fixture.DataDirectory, "updates");
        Directory.CreateDirectory(updates);
        File.Delete(Path.Combine(updates, "latest.json"));
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync("/updates/latest.json")).StatusCode);

        await WriteManifestAsync(ManifestJson(silentArguments: "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG"));
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync("/updates/latest.json")).StatusCode);

        await WriteManifestAsync(ManifestJson().Replace(PackageName, "HarnessHub-Setup-missing.exe", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync("/updates/latest.json")).StatusCode);
    }

    [Theory]
    [InlineData(ContractInfo.ProductName, true)]
    [InlineData(ContractInfo.LegacyProductName, true)]
    [InlineData("Unrelated product", false)]
    public async Task Current_and_legacy_release_metadata_remain_readable(string product, bool accepted)
    {
        await WriteReleaseAsync(Package);
        await WriteManifestAsync(ManifestJson(product: product));
        using var installed = await fixture.Client.GetAsync(UpdateManifest.InstallerPath);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.NotFound, installed.StatusCode);

        await WritePortableReleaseAsync(PortableManifest() with { Product = product });
        using var portable = await fixture.Client.GetAsync(UpdateManifest.PortablePath);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.NotFound, portable.StatusCode);
        if (accepted)
        {
            using var installedJson = JsonDocument.Parse(await installed.Content.ReadAsStringAsync());
            using var portableJson = JsonDocument.Parse(await portable.Content.ReadAsStringAsync());
            Assert.Equal(product, installedJson.RootElement.GetProperty("product").GetString());
            Assert.Equal(product, portableJson.RootElement.GetProperty("product").GetString());
        }
    }

    [Fact]
    public async Task Traversal_and_non_package_names_are_rejected()
    {
        await WriteReleaseAsync(Package);
        Assert.Equal(HttpStatusCode.NotFound,
            (await fixture.Client.GetAsync("/updates/packages/..%2F..%2Fdesktop-access-token")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await fixture.Client.GetAsync("/updates/packages/latest.json")).StatusCode);
    }

    [Fact]
    public async Task Desktop_update_channels_serve_separate_manifests_and_share_range_downloads()
    {
        await WriteReleaseAsync(Package);
        await WritePortableReleaseAsync(PortableManifest());

        using var installed = await fixture.Client.GetAsync("/updates/latest.json");
        installed.EnsureSuccessStatusCode();
        using var installedJson = JsonDocument.Parse(await installed.Content.ReadAsStringAsync());
        Assert.Equal("1.0.1", installedJson.RootElement.GetProperty("version").GetString());

        using var portable = await fixture.Client.GetAsync(UpdateManifest.PortablePath);
        portable.EnsureSuccessStatusCode();
        Assert.True(portable.Headers.CacheControl?.NoStore);
        using var portableJson = JsonDocument.Parse(await portable.Content.ReadAsStringAsync());
        Assert.Equal("1.0.2", portableJson.RootElement.GetProperty("version").GetString());
        var install = portableJson.RootElement.GetProperty("package").GetProperty("install");
        Assert.Equal(UpdateInstall.PortableKind, install.GetProperty("kind").GetString());
        Assert.False(install.GetProperty("requires_elevation").GetBoolean());

        using var request = new HttpRequestMessage(HttpMethod.Get, UpdatePackage.RoutePrefix + PortablePackageName);
        request.Headers.Range = new RangeHeaderValue(0, 3);
        using var download = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, download.StatusCode);
        Assert.Equal("application/zip", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Package[..4], await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Portable_manifest_cannot_serve_an_elevated_or_mislabeled_package()
    {
        var valid = PortableManifest();
        var invalid = new[]
        {
            valid with { Version = "1.0.3" },
            valid with { Package = valid.Package! with { ContentType = "application/octet-stream" } },
            valid with { Package = valid.Package! with { Install = valid.Package!.Install! with { RequiresElevation = true } } },
            valid with { Package = valid.Package! with { Install = valid.Package!.Install! with { SilentArguments = "/quiet" } } },
            valid with { Package = valid.Package! with { Install = valid.Package!.Install! with { RestartApplication = false } } }
        };
        foreach (var manifest in invalid)
        {
            await WritePortableReleaseAsync(manifest);
            using var response = await fixture.Client.GetAsync(UpdateManifest.PortablePath);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        await File.WriteAllBytesAsync(Path.Combine(fixture.DataDirectory, "updates", "packages", "arbitrary.zip"), Package);
        using var arbitrary = await fixture.Client.GetAsync(UpdatePackage.RoutePrefix + "arbitrary.zip");
        Assert.Equal(HttpStatusCode.NotFound, arbitrary.StatusCode);
    }

    [Fact]
    public void Official_release_source_pins_repository_and_rejects_untrusted_urls()
    {
        Assert.Equal(
            "https://github.com/exia1771/CodeParty/releases/latest/download/latest.json",
            OfficialUpdateSource.GetLatestManifestUri(portable: false).AbsoluteUri);
        Assert.Equal(
            "https://github.com/exia1771/CodeParty/releases/latest/download/portable-latest.json",
            OfficialUpdateSource.GetLatestManifestUri(portable: true).AbsoluteUri);
        Assert.True(OfficialUpdateSource.TryGetVersionAssetUri("1.0.3", "HarnessHub-Portable-1.0.3-win-x64.zip", out var assetUri));
        Assert.Equal(
            "https://github.com/exia1771/CodeParty/releases/download/v1.0.3/HarnessHub-Portable-1.0.3-win-x64.zip",
            assetUri.AbsoluteUri);
        Assert.False(OfficialUpdateSource.TryGetVersionAssetUri("1.0.3", "../HarnessHub-Setup-1.0.3.exe", out _));
        Assert.False(OfficialUpdateSource.IsAllowedDownloadUri(new Uri("https://github.com/other/CodeParty/releases/latest/download/latest.json")));
        Assert.False(OfficialUpdateSource.IsAllowedDownloadUri(new Uri("http://objects.githubusercontent.com/asset")));
        Assert.True(OfficialUpdateSource.IsOfficialReleasePageUri(OfficialUpdateSource.GetReleasePageUri("1.0.3")));
    }

    private async Task WritePortableReleaseAsync(UpdateManifest manifest)
    {
        var updates = Path.Combine(fixture.DataDirectory, "updates");
        var packages = Path.Combine(updates, "packages");
        var portable = Path.Combine(updates, "portable");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(portable);
        await File.WriteAllBytesAsync(Path.Combine(packages, PortablePackageName), Package);
        await File.WriteAllTextAsync(Path.Combine(portable, "latest.json"), JsonSerializer.Serialize(manifest, HarnessJson.Options));
    }

    private static UpdateManifest PortableManifest() => new()
    {
        Product = ContractInfo.ProductName,
        Channel = "stable",
        Version = "1.0.2",
        ReleasedAt = new DateTimeOffset(2026, 11, 21, 16, 0, 0, TimeSpan.Zero),
        Package = new UpdatePackage
        {
            FileName = PortablePackageName,
            DownloadPath = UpdatePackage.RoutePrefix + PortablePackageName,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(Package)),
            SizeBytes = Package.Length,
            ContentType = "application/zip",
            Install = new UpdateInstall { Kind = UpdateInstall.PortableKind, RestartApplication = true }
        }
    };

    private async Task WriteReleaseAsync(byte[] bytes)
    {
        var updates = Path.Combine(fixture.DataDirectory, "updates");
        var packages = Path.Combine(updates, "packages");
        Directory.CreateDirectory(packages);
        await File.WriteAllBytesAsync(Path.Combine(packages, PackageName), bytes);
        await WriteManifestAsync(ManifestJson());
    }

    private async Task WriteManifestAsync(string json)
    {
        var updates = Path.Combine(fixture.DataDirectory, "updates");
        Directory.CreateDirectory(updates);
        await File.WriteAllTextAsync(Path.Combine(updates, "latest.json"), json);
    }

    private static string ManifestJson(string? silentArguments = null, string product = ContractInfo.ProductName)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Package));
        var manifest = new
        {
            schema_version = 1,
            product,
            channel = "stable",
            version = "1.0.1",
            released_at = "2026-11-21T16:00:00.000Z",
            release_notes = "Synthetic update manifest for transport tests.",
            minimum_supported_version = "1.0.0",
            package = new
            {
                file_name = PackageName,
                download_path = $"/updates/packages/{PackageName}",
                sha256 = hash,
                size_bytes = Package.Length,
                content_type = "application/vnd.microsoft.portable-executable",
                install = new
                {
                    kind = "inno-setup",
                    silent_arguments = silentArguments ?? UpdateInstall.DefaultSilentArguments,
                    requires_elevation = true,
                    restart_application = true
                }
            }
        };
        return JsonSerializer.Serialize(manifest);
    }
}
