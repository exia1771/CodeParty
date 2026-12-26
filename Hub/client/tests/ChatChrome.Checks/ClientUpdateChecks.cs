using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Updates;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;

internal static class ClientUpdateChecks
{
    public static void Run(string? screenshots)
    {
        CheckSemVer();
        CheckVersionResolution();
        CheckManifestValidation();
        RunAsync(CheckLoopbackHttpAndProtocolAsync);
        RunAsync(CheckPortableChannelAsync);
        RunAsync(CheckGitHubReleasesSecurityAndProtocolAsync);
        RunAsync(CheckStartupRecoveryAndPowerShellHelperAsync);
        var portableTestDirectory = CreateTempDirectory("portable-install");
        try
        {
            RunAsync(() => PortableUpdateChecks.RunAsync(portableTestDirectory));
        }
        finally
        {
            TryDeleteDirectory(portableTestDirectory);
        }
        CheckWpfUiAndThemes(screenshots);
        CheckAboveTheFoldAndUpdateStates(screenshots);
        Console.WriteLine("PASS: client update channels, GitHub Releases isolation/redirects, manifest security, Range download, PowerShell helper and WPF bindings");
    }

    public static void RunLiveOfficialManifest(string? expectedVersion = null)
    {
        var root = CreateTempDirectory("live-official-manifest");
        try
        {
            // Isolated update state; never downloads or launches an installer.
            var snapshot = new ClientVersionSnapshot(new SemVer(0, 0, 0), false, "开发构建", null,
                IsInstalledBuild: false, IsDevelopmentBuild: true);
            var service = new ClientUpdateService(root, snapshot, defaultSource: UpdateSourceMode.GitHubReleases);
            var outcome = RunAsync<UpdateCheckOutcome>(() => service.CheckAsync(null));
            var manifest = outcome.Manifest;
            Assert(outcome.Kind == UpdateCheckKind.Available &&
                   manifest is { IsPortable: true } &&
                   manifest.Version.CoreAndPreRelease != "0.0.0",
                $"live official portable manifest mismatch: {outcome.Kind} {outcome.Manifest?.Version}");
            if (!string.IsNullOrWhiteSpace(expectedVersion))
            {
                Assert(manifest!.Version.CoreAndPreRelease == expectedVersion,
                    $"live official portable version {manifest.Version.CoreAndPreRelease} != expected {expectedVersion}");
            }
            Console.WriteLine($"PASS: live official portable manifest {manifest!.Version.CoreAndPreRelease} (no download)");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void CheckSemVer()
    {
        Assert(SemVer.TryParse("1.0.0", out var v100), "failed to parse 1.0.0");
        Assert(SemVer.TryParse("1.0.1", out var v101), "failed to parse 1.0.1");
        Assert(SemVer.TryParse("1.1.0-alpha.1", out var alpha1), "failed to parse prerelease");
        Assert(SemVer.TryParse("1.1.0-beta", out var beta), "failed to parse beta");
        Assert(SemVer.TryParse("1.1.0+20261121.abc", out var v110a), "failed to parse build metadata");
        Assert(SemVer.TryParse("1.1.0+99999999.def", out var v110b), "failed to parse second build metadata");

        Assert(v100 < v101 && v101 < alpha1 && alpha1 < beta && beta < v110a, "SemVer precedence mismatch");
        Assert(v110a.CompareTo(v110b) == 0 && v110a == v110b, "build metadata should not affect precedence");
        Assert(SemVer.TryParse("1.1.0-alpha.1", out var alpha1Copy) && alpha1 == alpha1Copy,
            "identical pre-release versions must be equal");
        Assert(SemVer.TryParse("v1.0.1", out var vPrefixed) && vPrefixed == v101,
            "optional leading v prefix should normalize to SemVer");

        foreach (var bad in new[] { "", " ", "v", "01.0.0", "1.0", "1.0.0.1", "abc1234", "1.0.0-", "1.0.0+" })
        {
            Assert(!SemVer.TryParse(bad, out _), $"unexpectedly parsed invalid SemVer '{bad}'");
        }
    }

    private static void CheckVersionResolution()
    {
        var root = CreateTempDirectory("version-res");
        try
        {
            var portableDir = Path.Combine(root, "portable");
            var installedDir = Path.Combine(root, "installed");
            Directory.CreateDirectory(portableDir);
            Directory.CreateDirectory(installedDir);
            var installedExe = Path.Combine(installedDir, "HarnessHub.Host.exe");
            File.WriteAllText(installedExe, "stub");

            // 1.0.0 in build-info must stay 1.0.0 (never downgraded to 0.2.0), and portable detects non-installed dir.
            File.WriteAllText(Path.Combine(portableDir, "build-info.json"), """
                {
                  "product": "Code Party",
                  "version": "1.0.0",
                  "self_contained": false
                }
                """);
            var portableSnap = ClientVersionInfo.ResolveForTest(portableDir, typeof(ClientVersionInfo).Assembly, installedExe);
            Assert(portableSnap.Version.CoreAndPreRelease == "1.0.0", $"expected 1.0.0, got {portableSnap.Version}");
            Assert(!portableSnap.IsInstalledBuild && portableSnap.IsPackagedBuild, "portable build-info mismatch");

            // The first Code Party client must still recognize a pre-rebrand portable installation.
            File.WriteAllText(Path.Combine(portableDir, "build-info.json"), JsonSerializer.Serialize(new
            {
                product = ContractInfo.LegacyProductName,
                version = "1.0.0",
                self_contained = true
            }));
            var legacySnap = ClientVersionInfo.ResolveForTest(portableDir, typeof(ClientVersionInfo).Assembly, installedExe);
            Assert(legacySnap.Version.CoreAndPreRelease == "1.0.0" && legacySnap.IsPackagedBuild,
                "pre-rebrand build-info lost package and version detection");

            // Same build-info inside installed directory -> IsInstalledBuild = true.
            File.WriteAllText(Path.Combine(installedDir, "build-info.json"), """
                {
                  "product": "Code Party",
                  "version": "1.0.1",
                  "self_contained": true
                }
                """);
            var installedSnap = ClientVersionInfo.ResolveForTest(installedDir, typeof(ClientVersionInfo).Assembly, installedExe);
            Assert(installedSnap.Version.CoreAndPreRelease == "1.0.1" && installedSnap.IsInstalledBuild && installedSnap.IsPackagedBuild,
                "installed build-info mismatch");

            // A source or green build without build-info falls back to the SDK's
            // default 1.0.0. It is a development build, not a published 1.0.0,
            // so it must use the portable channel and see 0.1.1 as newer.
            var devDir = Path.Combine(root, "dev-no-build-info");
            Directory.CreateDirectory(devDir);
            var devExe = Path.Combine(devDir, "HarnessHub.Host.exe");
            File.WriteAllText(devExe, "stub");
            File.WriteAllText(Path.Combine(devDir, "coreclr.dll"), "stub");
            var devSnap = ClientVersionInfo.ResolveForTest(devDir, typeof(ClientVersionInfo).Assembly, installedExe, "1.0.0");
            Assert(devSnap.IsDevelopmentBuild && !devSnap.IsPackagedBuild && devSnap.HasUnversionedCommit &&
                   devSnap.Version.CoreAndPreRelease == "0.0.0" && devSnap.UsesPortableUpdates,
                "unversioned source build must be treated as a portable development build");
            var devCommitSnap = ClientVersionInfo.ResolveForTest(devDir, typeof(ClientVersionInfo).Assembly, installedExe,
                "1.0.0+a1b2c3d4e5f67890");
            Assert(devCommitSnap.IsDevelopmentBuild && devCommitSnap.CommitSha == "a1b2c3d4e5f67890",
                "development build commit was not retained");
            var installedDevDir = Path.Combine(root, "installed-dev-no-build-info");
            Directory.CreateDirectory(installedDevDir);
            var installedDevExe = Path.Combine(installedDevDir, "HarnessHub.Host.exe");
            File.WriteAllText(installedDevExe, "stub");
            var installedDevSnap = ClientVersionInfo.ResolveForTest(installedDevDir, typeof(ClientVersionInfo).Assembly,
                installedDevExe, "1.0.0");
            Assert(!installedDevSnap.IsDevelopmentBuild && installedDevSnap.IsInstalledBuild &&
                   !installedDevSnap.UsesPortableUpdates && installedDevSnap.Version.CoreAndPreRelease == "1.0.0",
                "installed build must keep its assembly version and installer channel");

            // Existing but damaged build-info must not be treated as a missing
            // metadata development build; keep the conservative 1.0.0 so the
            // published 0.1.1 cannot silently downgrade a real build.
            var corruptDir = Path.Combine(root, "corrupt-build-info");
            Directory.CreateDirectory(corruptDir);
            File.WriteAllText(Path.Combine(corruptDir, "HarnessHub.Host.exe"), "stub");
            File.WriteAllText(Path.Combine(corruptDir, "coreclr.dll"), "stub");
            File.WriteAllText(Path.Combine(corruptDir, "build-info.json"), "{ not valid json");
            var corruptSnap = ClientVersionInfo.ResolveForTest(corruptDir, typeof(ClientVersionInfo).Assembly,
                installedExe, "1.0.0");
            Assert(!corruptSnap.IsDevelopmentBuild && corruptSnap.Version.CoreAndPreRelease == "1.0.0" &&
                   corruptSnap.IsPackagedBuild && corruptSnap.UsesPortableUpdates,
                "damaged build-info must keep the conservative packaged version");
            var installedCorruptDir = Path.Combine(root, "installed-corrupt-build-info");
            Directory.CreateDirectory(installedCorruptDir);
            var installedCorruptExe = Path.Combine(installedCorruptDir, "HarnessHub.Host.exe");
            File.WriteAllText(installedCorruptExe, "stub");
            File.WriteAllText(Path.Combine(installedCorruptDir, "coreclr.dll"), "stub");
            File.WriteAllText(Path.Combine(installedCorruptDir, "build-info.json"), "{ not valid json");
            var installedCorruptSnap = ClientVersionInfo.ResolveForTest(installedCorruptDir,
                typeof(ClientVersionInfo).Assembly, installedCorruptExe, "1.0.0");
            Assert(!installedCorruptSnap.IsDevelopmentBuild && installedCorruptSnap.IsInstalledBuild &&
                   !installedCorruptSnap.UsesPortableUpdates && installedCorruptSnap.Version.CoreAndPreRelease == "1.0.0",
                "damaged installed build-info must keep the installer channel and real version");

            // Commit-only portable ZIP (no SemVer version) resolves below 1.0.0/1.0.1 and flags HasUnversionedCommit.
            var commitZipDir = Path.Combine(root, "commit-zip");
            Directory.CreateDirectory(commitZipDir);
            File.WriteAllText(Path.Combine(commitZipDir, "HarnessHub.Host.exe"), "stub");
            File.WriteAllText(Path.Combine(commitZipDir, "build-info.json"), """
                {
                  "product": "Code Party",
                  "commit": "a1b2c3d4e5f67890"
                }
                """);
            var commitSnap = ClientVersionInfo.ResolveForTest(commitZipDir, typeof(ClientVersionInfo).Assembly, installedExe);
            Assert(commitSnap.HasUnversionedCommit && commitSnap.CommitSha == "a1b2c3d4e5f67890" && !commitSnap.IsInstalledBuild,
                "commit-only portable build should be unversioned below 1.0.x");
            Assert(SemVer.TryParse("1.0.1", out var v101) && commitSnap.Version < v101, "commit-only build must be < 1.0.1");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void CheckManifestValidation()
    {
        var serverBase = "https://hub.example.test";
        var validSha = new string('a', 64);

        var valid = CreateManifest("1.0.1", "HarnessHub-Setup-1.0.1.exe", "/updates/packages/HarnessHub-Setup-1.0.1.exe", validSha, 1024);
        Assert(UpdateManifestValidator.TryValidate(valid, serverBase, out var parsed, out var err) && parsed is not null,
            $"valid manifest rejected: {err}");
        Assert(parsed!.SilentArguments.SequenceEqual(UpdateManifestValidator.DefaultSilentArguments),
            "default silent arguments mismatch");
        Assert(parsed.Product == ContractInfo.ProductName, "current product name expected");
        Assert(UpdateManifestValidator.TryValidate(valid with { Product = ContractInfo.LegacyProductName },
                serverBase, out var legacy, out _) && legacy?.Product == ContractInfo.ProductName,
            "pre-rebrand manifest should remain readable and display the current product name");

        // Reject tampered schema, product, filenames, paths, hashes, and value/extra installer flags.
        Assert(!UpdateManifestValidator.TryValidate(valid with { SchemaVersion = 2 }, serverBase, out _, out _), "rejected schema 2");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Product = "Other" }, serverBase, out _, out _), "rejected wrong product");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Version = "bad" }, serverBase, out _, out _), "rejected bad version");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { FileName = "..\\evil.exe" } }, serverBase, out _, out _), "rejected traversal filename");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { FileName = "evil.msi" } }, serverBase, out _, out _), "rejected non-exe");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { DownloadPath = "https://other.test/updates/packages/x.exe" } }, serverBase, out _, out _), "rejected absolute URL");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { DownloadPath = "/updates/packages/../secret" } }, serverBase, out _, out _), "rejected path traversal");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { DownloadPath = "/updates/packages/a.exe?foo=1" } }, serverBase, out _, out _), "rejected query");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { Sha256 = "1234" } }, serverBase, out _, out _), "rejected short sha256");
        Assert(!UpdateManifestValidator.TryValidate(valid with { Package = valid.Package! with { SizeBytes = 0 } }, serverBase, out _, out _), "rejected 0 bytes");

        foreach (var badArgs in new[]
        {
            "/VERYSILENT /DIR=C:\\Temp",
            "/LOADINF=\\\\evil\\cfg.inf",
            "/SAVEINF=C:\\out.inf",
            "/VERYSILENT & calc.exe",
            "/SILENT",
            "/VERYSILENT /VERYSILENT"
        })
        {
            var tampered = valid with
            {
                Package = valid.Package! with
                {
                    Install = valid.Package.Install! with { SilentArguments = badArgs }
                }
            };
            Assert(!UpdateManifestValidator.TryValidate(tampered, serverBase, out _, out _),
                $"unexpectedly accepted silent_arguments '{badArgs}'");
        }
    }

    private static async Task CheckLoopbackHttpAndProtocolAsync()
    {
        var root = CreateTempDirectory("loopback");
        try
        {
            var payload = new byte[192 * 1024];
            new Random(42).NextBytes(payload);
            var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));

            var manifestMode = "404";
            var sendCorruptByte = false;
            var sawUpdateHeaderOnConnection = false;
            var sawUpdateHeaderOnRpc = false;
            var returnUpdatesPropertyInMeta = true;
            var latestHits = 0;
            var packageHits = 0;
            var sawAuthOnPublic = false;
            var cancelAfterFirstChunk = false;
            var firstChunkDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tenantId = Guid.NewGuid();
            await using var server = await LoopbackServer.StartAsync(async ctx =>
            {
                if (ctx.Path == "/desktop/v1/connection")
                {
                    sawUpdateHeaderOnConnection = ctx.Headers.TryGetValue(DesktopProtocol.UpdatesHeader, out var hv) && hv == DesktopProtocol.UpdatesVersion;
                    var probe = BuildProbeResult(ContractInfo.Version, returnUpdatesPropertyInMeta, tenantId);
                    await ctx.WriteJsonAsync(200, probe);
                    return;
                }

                if (ctx.Path.StartsWith("/desktop/v1/rpc/", StringComparison.Ordinal))
                {
                    sawUpdateHeaderOnRpc = ctx.Headers.TryGetValue(DesktopProtocol.UpdatesHeader, out var hv) && hv == DesktopProtocol.UpdatesVersion;
                    await ctx.WriteJsonAsync(200, new ProjectsResult { Projects = [] });
                    return;
                }

                if (ctx.Path.StartsWith("/updates/", StringComparison.Ordinal))
                {
                    if (ctx.Headers.ContainsKey("authorization") || ctx.Headers.ContainsKey("x-harnesshub-desktop-session"))
                    {
                        sawAuthOnPublic = true;
                    }
                }

                if (ctx.Path == "/updates/latest.json")
                {
                    latestHits++;
                    switch (manifestMode)
                    {
                        case "404":
                            await ctx.WriteBytesAsync(404, "text/plain", Encoding.UTF8.GetBytes("not configured"));
                            return;
                        case "302":
                            await ctx.WriteRedirectAsync(302, "/elsewhere");
                            return;
                        case "oversized-chunked":
                            await ctx.WriteChunkedOverflowAsync(512 * 1024);
                            return;
                        case "invalid-json":
                            await ctx.WriteBytesAsync(200, "application/json", Encoding.UTF8.GetBytes("{bad json"));
                            return;
                        case "v1.0.2-min-1.0.1":
                            await ctx.WriteJsonAsync(200, CreateManifest("1.0.2", "HarnessHub-Setup-1.0.2.exe", "/updates/packages/HarnessHub-Setup-1.0.2.exe", payloadSha, payload.Length, minSupported: "1.0.1"));
                            return;
                        case "v1.0.1":
                        default:
                            await ctx.WriteJsonAsync(200, CreateManifest("1.0.1", "HarnessHub-Setup-1.0.1.exe", "/updates/packages/HarnessHub-Setup-1.0.1.exe", payloadSha, payload.Length, minSupported: "1.0.0"));
                            return;
                    }
                }

                if (ctx.Path == "/updates/packages/HarnessHub-Setup-1.0.1.exe")
                {
                    packageHits++;
                    var start = 0;
                    if (ctx.Headers.TryGetValue("range", out var rangeHeader) &&
                        rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var dash = rangeHeader.IndexOf('-', 6);
                        if (dash > 6 && int.TryParse(rangeHeader[6..dash], out var parsedStart) && parsedStart >= 0 && parsedStart < payload.Length)
                        {
                            start = parsedStart;
                        }
                    }

                    var dataToSend = (byte[])payload.Clone();
                    if (sendCorruptByte)
                    {
                        dataToSend[^1] ^= 0xFF;
                    }

                    if (start > 0)
                    {
                        await ctx.WriteRangeAsync(dataToSend, start);
                        return;
                    }

                    if (cancelAfterFirstChunk)
                    {
                        await ctx.WritePartialThenHoldAsync(dataToSend, 32 * 1024, firstChunkDelivered);
                        return;
                    }

                    await ctx.WriteBytesAsync(200, "application/vnd.microsoft.portable-executable", dataToSend);
                    return;
                }

                await ctx.WriteBytesAsync(404, "text/plain", []);
            });

            // 1. Desktop connection + RPC sends X-HarnessHub-Updates: 1 and strictly parses updates bool with and without field.
            var desktopOpts = new DesktopConnectionOptions
            {
                ServerUrl = server.BaseUrl,
                AccessToken = "hht." + tenantId.ToString("N") + ".abcdefghijklmnopqrstuvwxyz01234567",
                ClientId = Guid.NewGuid()
            };
            await using (var remote = new RemoteServiceFactory(desktopOpts))
            {
                var probeWithFlag = await remote.ProbeAsync();
                Assert(sawUpdateHeaderOnConnection, "ProbeAsync did not send X-HarnessHub-Updates: 1");
                Assert(probeWithFlag.Meta.Entries.Updates, "Meta.Entries.Updates did not deserialize true");

                var metaRpc = remote.Create<IMetaQuery>().GetMeta();
                Assert(metaRpc.Entries.Updates, "Cached Meta.Entries.Updates did not match");

                _ = await remote.Create<IQueryService>().GetProjectsAsync();
                Assert(sawUpdateHeaderOnRpc, "RPC did not send X-HarnessHub-Updates: 1");

                returnUpdatesPropertyInMeta = false;
                var probeWithoutFlag = await remote.ProbeAsync();
                Assert(!probeWithoutFlag.Meta.Entries.Updates, "missing updates field must deserialize false");
            }

            // 2. Public HTTP client enforces ResponseHeadersRead stream byte cap & rejects redirects.
            using (var http = new DesktopPublicHttpClient(server.BaseUrl))
            {
                manifestMode = "oversized-chunked";
                var overflowThrew = false;
                try { await http.GetTextAsync("/updates/latest.json", maxBytes: 4096); }
                catch (InvalidDataException) { overflowThrew = true; }
                Assert(overflowThrew, "ResponseHeadersRead failed to reject oversized chunked stream");

                manifestMode = "302";
                var redirectThrew = false;
                try { await http.GetTextAsync("/updates/latest.json", maxBytes: 4096); }
                catch (InvalidOperationException) { redirectThrew = true; }
                Assert(redirectThrew, "client followed or accepted 302 redirect");
            }

            // 3. ClientUpdateService check/download/resume/hash-fail/reuse flows (explicit HubServer channel).
            var endpoint = new ServerEndpoint(server.BaseUrl, "token");
            var clientDir100 = Path.Combine(root, "client-100");
            var snap100 = new ClientVersionSnapshot(new SemVer(1, 0, 0), true, "安装版", null, IsInstalledBuild: true);
            var service = new ClientUpdateService(clientDir100, snap100, defaultSource: UpdateSourceMode.HubServer);

            Assert((await service.CheckAsync(null)).Kind == UpdateCheckKind.NotConfigured, "null endpoint not NotConfigured");

            manifestMode = "404";
            Assert((await service.CheckAsync(endpoint)).Kind == UpdateCheckKind.UnsupportedByServer, "404 not UnsupportedByServer");

            manifestMode = "v1.0.2-min-1.0.1";
            var belowMinCheck = await service.CheckAsync(endpoint);
            Assert(belowMinCheck.Kind == UpdateCheckKind.Available && belowMinCheck.IsBelowMinimumSupported,
                "1.0.0 should see IsBelowMinimumSupported against min 1.0.1");

            manifestMode = "v1.0.1";
            var available = await service.CheckAsync(endpoint);
            Assert(available.Kind == UpdateCheckKind.Available && available.Manifest is not null && !available.IsBelowMinimumSupported,
                "expected Available 1.0.1");
            Assert(!sawAuthOnPublic, "public update request unexpectedly carried desktop credentials");

            // Interrupted download leaves .part; resumed download finishes via Range 206 and verifies SHA-256.
            var partPath = UpdateStorage.PartPackagePath(clientDir100, available.Manifest!);
            cancelAfterFirstChunk = true;
            var clientChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var cts = new CancellationTokenSource())
            {
                var progress = new InlineProgress<DesktopDownloadProgress>(p =>
                {
                    if (p.BytesReceived >= 32 * 1024)
                    {
                        clientChunkWritten.TrySetResult();
                    }
                });
                var dlTask = service.DownloadAsync(endpoint, available.Manifest!, progress, forceRedownload: false, cts.Token);
                await clientChunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cts.Cancel();
                var canceled = false;
                try { await dlTask; }
                catch (OperationCanceledException) { canceled = true; }
                Assert(canceled, "partial download cancellation did not throw OperationCanceledException");
            }
            cancelAfterFirstChunk = false;
            Assert(File.Exists(partPath) && new FileInfo(partPath).Length == 32 * 1024,
                $"partial download .part missing or unexpected length (exists={File.Exists(partPath)}, len={(File.Exists(partPath) ? new FileInfo(partPath).Length : -1)})");

            // Corrupted tail during resume deletes .part and fails hash verification.
            sendCorruptByte = true;
            var hashFailed = false;
            try { await service.DownloadAsync(endpoint, available.Manifest!, null, forceRedownload: false, CancellationToken.None); }
            catch (InvalidDataException) { hashFailed = true; }
            Assert(hashFailed && !File.Exists(partPath), "SHA-256 mismatch did not remove corrupted .part");
            sendCorruptByte = false;

            // Fresh full download succeeds and reuses verified file on subsequent calls without HTTP hit.
            var hitsBeforeDownload = packageHits;
            var finalPath = await service.DownloadAsync(endpoint, available.Manifest!, null, forceRedownload: false, CancellationToken.None);
            Assert(File.Exists(finalPath) && new FileInfo(finalPath).Length == payload.Length, "final installer missing");
            Assert(packageHits == hitsBeforeDownload + 1, "expected exactly 1 package download");

            var reusedPath = await service.DownloadAsync(endpoint, available.Manifest!, null, forceRedownload: false, CancellationToken.None);
            Assert(reusedPath == finalPath && packageHits == hitsBeforeDownload + 1, "verified package was re-downloaded unnecessarily");

            var checkAfterReady = await service.CheckAsync(endpoint);
            Assert(checkAfterReady.IsAlreadyDownloaded && checkAfterReady.VerifiedPackagePath == finalPath,
                "CheckAsync did not recognize verified local package");

            // When current version == 1.0.1 -> UpToDate.
            var service101 = new ClientUpdateService(Path.Combine(root, "client-101"),
                new ClientVersionSnapshot(new SemVer(1, 0, 1, null, null), true, "已安装版本", null, IsInstalledBuild: true),
                defaultSource: UpdateSourceMode.HubServer);
            Assert((await service101.CheckAsync(endpoint)).Kind == UpdateCheckKind.UpToDate, "1.0.1 should be UpToDate");
            Assert(latestHits > 0, "no manifest requests observed");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task CheckStartupRecoveryAndPowerShellHelperAsync()
    {
        var root = CreateTempDirectory("recovery-ps");
        try
        {
            var clientDir = Path.Combine(root, "client");
            var v100Snap = new ClientVersionSnapshot(new SemVer(1, 0, 0, null, null), true, "便携版", null, IsInstalledBuild: false);
            var v101Snap = new ClientVersionSnapshot(new SemVer(1, 0, 1, null, null), true, "已安装版本", null, IsInstalledBuild: true);

            var oldDir = Path.Combine(UpdateStorage.UpdatesDirectory(clientDir), "1.0.1");
            Directory.CreateDirectory(oldDir);
            var pkg = Path.Combine(oldDir, "HarnessHub-Setup-1.0.1.exe");
            var pkgBytes = Encoding.UTF8.GetBytes("synthetic-inno-installer");
            File.WriteAllBytes(pkg, pkgBytes);
            var pkgSha = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));

            // 1. Recovery succeeded at 1.0.1 cleans up pending-install and cached installer.
            UpdateStorage.SavePendingInstall(clientDir, new PendingUpdateInstall
            {
                TargetVersion = "1.0.1",
                PreviousVersion = "1.0.0",
                PackagePath = pkg,
                ExpectedSha256 = pkgSha,
                ExpectedSizeBytes = pkgBytes.Length,
                Status = "succeeded",
                ExitCode = 0,
                StartedAtUtc = DateTimeOffset.UtcNow
            });
            var recoveredOk = new ClientUpdateService(clientDir, v101Snap).ConsumeStartupRecovery();
            Assert(recoveredOk is { Succeeded: true, ShouldOpenUpdateSettings: false }, "expected success recovery");
            Assert(!File.Exists(UpdateStorage.PendingInstallPath(clientDir)) && !Directory.Exists(oldDir), "expected pending & old cache cleanup");

            // 2. Recovery succeeded while still launched from old 1.0.0 portable copy warns to open installed copy.
            UpdateStorage.SavePendingInstall(clientDir, new PendingUpdateInstall
            {
                TargetVersion = "1.0.1",
                PreviousVersion = "1.0.0",
                PackagePath = pkg,
                ExpectedSha256 = pkgSha,
                ExpectedSizeBytes = pkgBytes.Length,
                Status = "succeeded",
                ExitCode = 0,
                StartedAtUtc = DateTimeOffset.UtcNow
            });
            var staleLaunchRecovery = new ClientUpdateService(clientDir, v100Snap).ConsumeStartupRecovery();
            Assert(staleLaunchRecovery is { Succeeded: false, ShouldOpenUpdateSettings: true }, "stale 1.0.0 launch should prompt");

            // 3. Real Windows PowerShell 5.1 (.NET Framework) verification:
            //    - Ready handshake file created cleanly
            //    - UTF-8 BOM preserves Chinese error text
            //    - Parent PID wait timeout aborts without launching installer & writes pending state via File.Move AND File.Replace
            var updatesDir = UpdateStorage.UpdatesDirectory(clientDir);
            Directory.CreateDirectory(updatesDir);
            Directory.CreateDirectory(oldDir);
            File.WriteAllBytes(pkg, pkgBytes);
            var scriptPath = Path.Combine(updatesDir, "run-update.ps1");
            File.WriteAllText(scriptPath, WindowsUpdateInstallerLauncher.BuildUpdaterScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var rawScriptBytes = File.ReadAllBytes(scriptPath);
            Assert(rawScriptBytes.Length >= 3 && rawScriptBytes[0] == 0xEF && rawScriptBytes[1] == 0xBB && rawScriptBytes[2] == 0xBF,
                "run-update.ps1 must have UTF-8 BOM");

            var pendingPath = UpdateStorage.PendingInstallPath(clientDir);
            var readyPath = Path.Combine(updatesDir, "ready-test.flag");
            var argsPath = Path.Combine(updatesDir, "run-update-args.json");

            // First write: target pending-install.json does not exist -> exercises File.Move, using current PID so wait times out in 1s.
            if (File.Exists(pendingPath)) File.Delete(pendingPath);
            var payloadObj = new WindowsUpdateInstallerLauncher.UpdateLaunchPayload(
                Environment.ProcessId,
                pkg,
                UpdateManifestValidator.DefaultSilentArguments,
                RequiresElevation: false,
                RestartApplication: false,
                FallbackExePath: Path.Combine(root, "nonexistent-fallback.exe"),
                PendingFilePath: pendingPath,
                ReadyFilePath: readyPath,
                ParentWaitSeconds: 1,
                TargetVersion: "1.0.1",
                PreviousVersion: "1.0.0",
                ExpectedSha256: pkgSha,
                ExpectedSizeBytes: pkgBytes.Length,
                StartedAtUtc: DateTimeOffset.UtcNow);
            File.WriteAllText(argsPath, JsonSerializer.Serialize(payloadObj), new UTF8Encoding(false));

            var psPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var psi1 = CreatePowerShellStartInfo(psPath, scriptPath, argsPath, updatesDir);
            await WindowsUpdateInstallerLauncher.LaunchAndAwaitReadyAsync(psi1, readyPath, TimeSpan.FromSeconds(8), CancellationToken.None);
            Assert(File.Exists(readyPath), "ready receipt file was not written before LaunchAndAwaitReadyAsync returned");
            File.Delete(readyPath);

            // Wait for PowerShell 1s parent timeout & File.Move completion.
            await WaitForFileConditionAsync(() =>
            {
                var p = UpdateStorage.LoadPendingInstall(clientDir);
                return p is not null && p.Status == "failed" && p.PackagePath == pkg;
            }, TimeSpan.FromSeconds(8), "PS 5.1 timeout write failed (File.Move)");

            // Second write over existing pending-install.json -> exercises .NET Framework File.Replace AND pre-launch SHA-256 tamper abort!
            var deadPid = 999999; // non-existent PID exits wait loop immediately.
            var tamperedBytes = (byte[])pkgBytes.Clone();
            tamperedBytes[0] ^= 0x55;
            File.WriteAllBytes(pkg, tamperedBytes);
            var payloadTampered = payloadObj with { ParentPid = deadPid };
            File.WriteAllText(argsPath, JsonSerializer.Serialize(payloadTampered), new UTF8Encoding(false));

            var psi2 = CreatePowerShellStartInfo(psPath, scriptPath, argsPath, updatesDir);
            await WindowsUpdateInstallerLauncher.LaunchAndAwaitReadyAsync(psi2, readyPath, TimeSpan.FromSeconds(8), CancellationToken.None);
            await WaitForFileConditionAsync(() =>
            {
                var p = UpdateStorage.LoadPendingInstall(clientDir);
                return p is not null &&
                       p.Status == "failed" &&
                       p.PackagePath == pkg &&
                       p.ErrorMessage is not null &&
                       p.ErrorMessage.Contains("SHA-256", StringComparison.Ordinal);
            }, TimeSpan.FromSeconds(8), "PS 5.1 File.Replace + SHA-256 tamper check failed");

            // Verify ready handshake aborts cleanly and keeps host alive when helper script fails before writing ready file.
            var badScriptPath = Path.Combine(updatesDir, "bad-helper.ps1");
            File.WriteAllText(badScriptPath, "exit 42", new UTF8Encoding(true));
            if (File.Exists(readyPath)) File.Delete(readyPath);
            var failedReady = false;
            try
            {
                var badPsi = CreatePowerShellStartInfo(psPath, badScriptPath, argsPath, updatesDir);
                await WindowsUpdateInstallerLauncher.LaunchAndAwaitReadyAsync(badPsi, readyPath, TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                failedReady = true;
            }
            Assert(failedReady, "failed helper did not reject LaunchAndAwaitReadyAsync before app exit");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task CheckPortableChannelAsync()
    {
        var root = CreateTempDirectory("portable-channel");
        try
        {
            const string version = "1.0.2";
            const string zipName = "HarnessHub-Portable-1.0.2-win-x64.zip";
            var bytes = Encoding.UTF8.GetBytes("fixed portable update transport fixture");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var installer = CreateManifest(version, "HarnessHub-Setup-1.0.2.exe",
                UpdatePackage.RoutePrefix + "HarnessHub-Setup-1.0.2.exe", sha, bytes.Length);
            var portable = installer with
            {
                Package = installer.Package! with
                {
                    FileName = zipName,
                    DownloadPath = UpdatePackage.RoutePrefix + zipName,
                    ContentType = "application/zip",
                    Install = new UpdateInstall { Kind = UpdateInstall.PortableKind, RestartApplication = true }
                }
            };
            UpdateManifest? portableResponse = null;
            var installerChecks = 0;
            await using var server = await LoopbackServer.StartAsync(async context =>
            {
                switch (context.Path)
                {
                    case UpdateManifest.PortablePath when portableResponse is not null:
                        await context.WriteJsonAsync(200, portableResponse);
                        break;
                    case UpdateManifest.InstallerPath:
                        Interlocked.Increment(ref installerChecks);
                        await context.WriteJsonAsync(200, installer);
                        break;
                    case UpdatePackage.RoutePrefix + zipName:
                        await context.WriteBytesAsync(200, "application/zip", bytes);
                        break;
                    default:
                        await context.WriteBytesAsync(404, "text/plain", []);
                        break;
                }
            });
            var snapshot = new ClientVersionSnapshot(new SemVer(1, 0, 1), true, "绿色版", null);
            var launcher = new FakeLauncher();
            var endpoint = new ServerEndpoint(server.BaseUrl, "fixed");
            var green = new ClientUpdateService(root, snapshot, installerLauncher: launcher, defaultSource: UpdateSourceMode.HubServer);
            Assert((await green.CheckAsync(endpoint)).Kind == UpdateCheckKind.UnsupportedByServer,
                "missing portable feed must not fall back to an elevated installer");
            portableResponse = installer;
            try
            {
                await green.CheckAsync(endpoint);
                throw new InvalidOperationException("portable feed accepted an elevated installer");
            }
            catch (InvalidDataException) { }
            Assert(installerChecks == 0, "a portable client queried the installer feed");
            portableResponse = portable;
            var update = await green.CheckAsync(endpoint);
            Assert(update.Kind == UpdateCheckKind.Available && update.Manifest is { IsPortable: true, RequiresElevation: false },
                "portable feed did not offer its ZIP");
            var package = await green.DownloadAsync(endpoint, update.Manifest!, null, false, CancellationToken.None);
            await green.InstallAsync(update.Manifest!, package, () => launcher.ExitRequested = true, CancellationToken.None);
            Assert(launcher.Called && launcher.ExitRequested, "the portable ZIP did not reach the update helper");

            var dev = new ClientUpdateService(Path.Combine(root, "client-dev"), new ClientVersionSnapshot(
                new SemVer(0, 0, 0), false, "开发构建", null, IsInstalledBuild: false, IsDevelopmentBuild: true),
                defaultSource: UpdateSourceMode.HubServer);
            var devUpdate = await dev.CheckAsync(endpoint);
            Assert(devUpdate.Kind == UpdateCheckKind.Available && devUpdate.Manifest is { IsPortable: true },
                "unversioned development build did not use the portable channel");

            portableResponse = portable with
            {
                Version = "0.1.1",
                Package = portable.Package! with
                {
                    FileName = "HarnessHub-Portable-0.1.1-win-x64.zip",
                    DownloadPath = UpdatePackage.RoutePrefix + "HarnessHub-Portable-0.1.1-win-x64.zip"
                }
            };
            var packaged100 = new ClientUpdateService(Path.Combine(root, "client-packaged-100"),
                new ClientVersionSnapshot(new SemVer(1, 0, 0), true, "绿色版", null), defaultSource: UpdateSourceMode.HubServer);
            Assert((await packaged100.CheckAsync(endpoint)).Kind == UpdateCheckKind.UpToDate,
                "a real build-info-backed 1.0.0 must not be downgraded to 0.1.1");
            Assert(installerChecks == 0, "portable checks queried the installer feed");

            var installed = new ClientUpdateService(root, snapshot with { IsInstalledBuild = true }, defaultSource: UpdateSourceMode.HubServer);
            Assert((await installed.CheckAsync(endpoint)).Manifest is { IsPortable: false, RequiresElevation: true }
                && installerChecks == 1, "installed desktop did not retain the installer feed");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task CheckGitHubReleasesSecurityAndProtocolAsync()
    {
        var root = CreateTempDirectory("github-releases");
        try
        {
            // 1. Pinned official release URL rules and allowlist boundaries.
            Assert(OfficialUpdateSource.GetLatestManifestUri(portable: false).AbsoluteUri ==
                "https://github.com/exia1771/CodeParty/releases/latest/download/latest.json",
                "unexpected installer manifest URL");
            Assert(OfficialUpdateSource.GetLatestManifestUri(portable: true).AbsoluteUri ==
                "https://github.com/exia1771/CodeParty/releases/latest/download/portable-latest.json",
                "unexpected portable manifest URL");
            Assert(OfficialUpdateSource.GetReleasePageUri("1.0.3").AbsoluteUri ==
                "https://github.com/exia1771/CodeParty/releases/tag/v1.0.3",
                "unexpected tagged release page URL");
            Assert(OfficialUpdateSource.GetReleasePageUri("../evil").AbsoluteUri ==
                "https://github.com/exia1771/CodeParty/releases/latest",
                "unsafe tag segment did not fall back to latest release page");
            Assert(OfficialUpdateSource.TryGetVersionAssetUri("1.0.3", "HarnessHub-Setup-1.0.3.exe", out var assetUri) &&
                assetUri.AbsoluteUri == "https://github.com/exia1771/CodeParty/releases/download/v1.0.3/HarnessHub-Setup-1.0.3.exe",
                "unexpected versioned release asset URL");
            Assert(!OfficialUpdateSource.TryGetVersionAssetUri("1.0.3", "../evil.exe", out _),
                "path traversal asset filename accepted");

            foreach (var allowed in new[]
            {
                "https://github.com/exia1771/CodeParty/releases/latest/download/latest.json",
                "https://github.com/exia1771/CodeParty/releases/download/v1.0.3/HarnessHub-Setup-1.0.3.exe",
                "https://objects.githubusercontent.com/github-production-release-asset/12345",
                "https://release-assets.githubusercontent.com/assets/12345",
                "https://github-releases.githubusercontent.com/12345"
            })
            {
                Assert(OfficialUpdateSource.IsAllowedDownloadUri(new Uri(allowed)), $"expected allowed GitHub URL: {allowed}");
            }

            foreach (var rejected in new[]
            {
                "http://github.com/exia1771/CodeParty/releases/latest/download/latest.json",
                "https://github.com/other-owner/CodeParty/releases/latest/download/latest.json",
                "https://github.com/exia1771/OtherRepo/releases/latest/download/latest.json",
                "https://github.com/exia1771/CodeParty/releases/../raw/main/secret",
                "https://evil.example/HarnessHub-Setup-1.0.3.exe",
                "https://user:pass@objects.githubusercontent.com/asset",
                "https://objects.githubusercontent.com:8443/asset"
            })
            {
                Assert(!OfficialUpdateSource.IsAllowedDownloadUri(new Uri(rejected)), $"unexpectedly allowed untrusted URL: {rejected}");
            }

            // 2. Preference backward compatibility (missing source defaults to GitHubReleases).
            var prefsDir = Path.Combine(root, "prefs");
            Directory.CreateDirectory(prefsDir);
            Assert(UpdateStorage.LoadPreferences(prefsDir).Source == UpdateSourceMode.GitHubReleases,
                "fresh install should default to GitHubReleases");
            File.WriteAllText(Path.Combine(prefsDir, "update-preferences.json"), "{\"auto_check\":false}");
            var legacyPrefs = UpdateStorage.LoadPreferences(prefsDir);
            Assert(!legacyPrefs.AutoCheck && legacyPrefs.Source == UpdateSourceMode.GitHubReleases,
                "legacy preferences without source field did not preserve AutoCheck and default to GitHubReleases");

            // 3. Real HTTP redirect validation & credential isolation against LoopbackServer.
            var payload = new byte[96 * 1024];
            new Random(77).NextBytes(payload);
            var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            var sawCredentialHeader = false;
            var allowHostLoopback = true;

            await using var server = await LoopbackServer.StartAsync(async ctx =>
            {
                if (ctx.Headers.ContainsKey("authorization") ||
                    ctx.Headers.ContainsKey("cookie") ||
                    ctx.Headers.Keys.Any(k => k.StartsWith("x-harnesshub", StringComparison.OrdinalIgnoreCase)))
                {
                    sawCredentialHeader = true;
                }

                switch (ctx.Path)
                {
                    case "/latest/download/latest.json":
                        await ctx.WriteRedirectAsync(302, "/cdn/latest.json");
                        break;
                    case "/cdn/latest.json":
                        await ctx.WriteJsonAsync(200, CreateManifest("1.0.3", "HarnessHub-Setup-1.0.3.exe",
                            "/updates/packages/HarnessHub-Setup-1.0.3.exe", payloadSha, payload.Length));
                        break;
                    case "/redirect-evil":
                        await ctx.WriteRedirectAsync(302, "https://evil.example/payload.exe");
                        break;
                    case "/redirect-http":
                        await ctx.WriteRedirectAsync(302, "http://objects.githubusercontent.com/payload.exe");
                        break;
                    case "/redirect-loop":
                        await ctx.WriteRedirectAsync(302, "/redirect-loop");
                        break;
                    case "/download/v1.0.3/HarnessHub-Setup-1.0.3.exe":
                        await ctx.WriteRedirectAsync(302, "/cdn/HarnessHub-Setup-1.0.3.exe");
                        break;
                    case "/cdn/HarnessHub-Setup-1.0.3.exe":
                        await ctx.WriteBytesAsync(200, "application/octet-stream", payload);
                        break;
                    default:
                        await ctx.WriteBytesAsync(404, "text/plain", []);
                        break;
                }
            });

            using (var ghClient = new GitHubReleaseHttpClient(uri =>
                allowHostLoopback &&
                uri.IsLoopback &&
                (uri.AbsolutePath.StartsWith("/latest/", StringComparison.Ordinal) ||
                 uri.AbsolutePath.StartsWith("/cdn/", StringComparison.Ordinal) ||
                 uri.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal) ||
                 uri.AbsolutePath.StartsWith("/redirect-", StringComparison.Ordinal))))
            {
                var (status, manifestBody) = await ghClient.GetTextAsync(new Uri(server.BaseUrl + "/latest/download/latest.json"), 256 * 1024);
                Assert(status == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(manifestBody), "GitHub client failed allowed redirect");
                Assert(!sawCredentialHeader, "GitHub client leaked Hub headers or cookies");

                foreach (var badRedirect in new[] { "/redirect-evil", "/redirect-http", "/redirect-loop" })
                {
                    var blocked = false;
                    try { await ghClient.GetTextAsync(new Uri(server.BaseUrl + badRedirect), 256 * 1024); }
                    catch (InvalidOperationException) { blocked = true; }
                    Assert(blocked, $"GitHub client did not block redirect {badRedirect}");
                }

                var downloadedPart = Path.Combine(root, "gh-direct.part");
                await ghClient.DownloadToFileAsync(new Uri(server.BaseUrl + "/download/v1.0.3/HarnessHub-Setup-1.0.3.exe"), downloadedPart, payload.Length);
                Assert(File.ReadAllBytes(downloadedPart).SequenceEqual(payload), "GitHub redirect download bytes mismatch");
            }

            // 4. ClientUpdateService GitHubReleases channel works with null endpoint and enforces portable/installer isolation.
            var installerJson = JsonSerializer.Serialize(CreateManifest("1.0.3", "HarnessHub-Setup-1.0.3.exe",
                "/updates/packages/HarnessHub-Setup-1.0.3.exe", payloadSha, payload.Length), HarnessJson.Options);
            var portableJson = JsonSerializer.Serialize(new UpdateManifest
            {
                SchemaVersion = 1,
                Product = ContractInfo.ProductName,
                Channel = "stable",
                Version = "1.0.4",
                ReleasedAt = DateTimeOffset.Parse("2026-11-29T00:00:00Z"),
                ReleaseNotes = "Portable release",
                Package = new UpdatePackage
                {
                    FileName = "HarnessHub-Portable-1.0.4-win-x64.zip",
                    DownloadPath = "/updates/packages/HarnessHub-Portable-1.0.4-win-x64.zip",
                    Sha256 = payloadSha,
                    SizeBytes = payload.Length,
                    ContentType = "application/zip",
                    Install = new UpdateInstall { Kind = UpdateInstall.PortableKind, RestartApplication = true }
                }
            }, HarnessJson.Options);

            var fakeTransport = new FakeGitHubUpdateTransport(payload)
            {
                InstallerResult = new UpdateManifestFetchResult(HttpStatusCode.NotFound, null),
                PortableResult = new UpdateManifestFetchResult(HttpStatusCode.NotFound, null)
            };

            var ghDir = Path.Combine(root, "gh-client");
            var ghInstalled = new ClientUpdateService(ghDir,
                new ClientVersionSnapshot(new SemVer(1, 0, 0), true, "已安装版本（独立运行时）", null, IsInstalledBuild: true),
                transport: fakeTransport);
            Assert((await ghInstalled.CheckAsync(null)).Kind == UpdateCheckKind.NoReleasePublished,
                "GitHub 404 should return NoReleasePublished");

            var ghPortable = new ClientUpdateService(Path.Combine(root, "gh-portable"),
                new ClientVersionSnapshot(new SemVer(1, 0, 1), true, "绿色版（独立运行时）", null, IsInstalledBuild: false),
                transport: fakeTransport);
            fakeTransport.InstallerResult = new UpdateManifestFetchResult(HttpStatusCode.OK, installerJson);
            Assert((await ghPortable.CheckAsync(null)).Kind == UpdateCheckKind.NoReleasePublished,
                "portable GitHub check must not fall back to installer manifest");

            fakeTransport.PortableResult = new UpdateManifestFetchResult(HttpStatusCode.OK, portableJson);
            var portableOutcome = await ghPortable.CheckAsync(null);
            Assert(portableOutcome.Kind == UpdateCheckKind.Available && portableOutcome.Source == UpdateSourceMode.GitHubReleases &&
                   portableOutcome.Manifest is { IsPortable: true, RequiresElevation: false },
                "GitHub portable channel check failed");

            var installerOutcome = await ghInstalled.CheckAsync(null);
            Assert(installerOutcome.Kind == UpdateCheckKind.Available && installerOutcome.Manifest is { IsPortable: false, RequiresElevation: true },
                "GitHub installer channel check failed");

            var downloaded = await ghInstalled.DownloadAsync(null, installerOutcome.Manifest!, null, false, CancellationToken.None);
            Assert(File.ReadAllBytes(downloaded).SequenceEqual(payload) && fakeTransport.HubCalls == 0,
                "GitHub update download touched Hub transport or mismatched payload");
            Assert(ghInstalled.GetReleasePageUri(installerOutcome.Manifest).AbsoluteUri ==
                "https://github.com/exia1771/CodeParty/releases/tag/v1.0.3",
                "Release page URI did not match validated manifest tag");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void CheckWpfUiAndThemes(string? screenshots)
    {
        var root = CreateTempDirectory("wpf-ui");
        var originalLanguage = AppLocalization.Current.Choice;
        var originalSystemCulture = AppLocalization.Current.SystemCulture;
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("en-US"));
            var payload = Encoding.UTF8.GetBytes("wpf-check-portable-binary");
            var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            var uiTenantId = Guid.NewGuid();
            const string releaseNotes = """
                ## 更新内容

                - 新增 **应用内更新** 与 `SHA-256` 校验
                - 修复 [发布说明](https://github.com/exia1771/CodeParty/releases) 入口

                > 安装前会再次校验更新包，危险链接 [不应成为链接](javascript:alert(1))。
                """;
            var installer = CreateManifest("1.0.1", "HarnessHub-Setup-1.0.1.exe",
                "/updates/packages/HarnessHub-Setup-1.0.1.exe", payloadSha, payload.Length, minSupported: "1.0.0", releaseNotes: releaseNotes);
            var portable = installer with
            {
                Package = installer.Package! with
                {
                    FileName = "HarnessHub-Portable-1.0.1-win-x64.zip",
                    DownloadPath = UpdatePackage.RoutePrefix + "HarnessHub-Portable-1.0.1-win-x64.zip",
                    ContentType = "application/zip",
                    Install = new UpdateInstall { Kind = UpdateInstall.PortableKind, RestartApplication = true }
                }
            };
            var server = LoopbackServer.StartAsync(async ctx =>
            {
                if (ctx.Path == "/desktop/v1/connection")
                {
                    // Return incompatible contract_version to verify ChatView & 连接服务 "检查更新" buttons.
                    await ctx.WriteJsonAsync(200, BuildProbeResult("0.0-incompatible", includeUpdates: true, uiTenantId));
                    return;
                }

                if (ctx.Path == UpdateManifest.PortablePath)
                {
                    await ctx.WriteJsonAsync(200, portable);
                    return;
                }

                if (ctx.Path == "/updates/latest.json")
                {
                    await ctx.WriteJsonAsync(200, installer);
                    return;
                }

                if (ctx.Path == UpdatePackage.RoutePrefix + "HarnessHub-Portable-1.0.1-win-x64.zip")
                {
                    await ctx.WriteBytesAsync(200, "application/zip", payload);
                    return;
                }

                if (ctx.Path == "/updates/packages/HarnessHub-Setup-1.0.1.exe")
                {
                    await ctx.WriteBytesAsync(200, "application/vnd.microsoft.portable-executable", payload);
                    return;
                }

                await ctx.WriteBytesAsync(404, "text/plain", []);
            }).GetAwaiter().GetResult();

            try
            {
                var clientDir = Path.Combine(root, "client");
                // This fixture asserts Chinese captions and automation names. Do not
                // inherit the runner's OS language from an empty client directory.
                RunAsync(() => new LanguagePreferencesStore(clientDir).SaveAsync(LanguageChoice.ZhCn));
                UpdateStorage.SavePreferences(clientDir, new UpdatePreferences { AutoCheck = true, Source = UpdateSourceMode.HubServer });
                var store = new ServerConnectionStore(clientDir);
                RunAsync(() => store.SaveAsync(new ServerEndpoint(server.BaseUrl, "hht." + uiTenantId.ToString("N") + ".abcdefghijklmnopqrstuvwxyz01234567", uiTenantId, "LocalTest")));

                var launcher = new FakeLauncher();
                var connection = new ServerConnection(store, Dispatcher.CurrentDispatcher);
                var model = new MainWindowViewModel(connection, new AvatarStore(clientDir), updateLauncher: launcher);
                Assert(AppLocalization.Current.EffectiveLanguage == "zh-CN", "isolated WPF fixture did not apply its Chinese language preference");
                model.Settings.IsReducedMotion = true;
                model.Settings.Theme = ThemeChoice.Light;
                model.Update.SetExitHandler(() => launcher.ExitRequested = true);

                var mainWindow = Show(new ChatView { DataContext = model }, 920, 620);
                try
                {
                    WaitTask(connection.ReconnectAsync());
                    Drain();
                    Assert(connection.IsIncompatible, "expected incompatible connection state for button visibility test");

                    var updateButtonsOnChat = Descendants<Button>(mainWindow)
                        .Where(b => Equals(b.Content, "检查更新") && b.IsVisible)
                        .ToArray();
                    Assert(updateButtonsOnChat.Length >= 1, "ChatView incompatible state did not reveal '检查更新' button");
                }
                finally
                {
                    mainWindow.Close();
                }

                // Render GroupRail + SettingsView + AllSettingsWindow under Light and Dark themes.
                var rail = new GroupRail { DataContext = model };
                var quickSettings = new SettingsView { DataContext = model };
                model.IsSettingsOpen = true;
                var shellHost = new StackPanel { Orientation = Orientation.Horizontal };
                shellHost.Children.Add(rail);
                shellHost.Children.Add(quickSettings);
                var shellWindow = Show(shellHost, 420, 560);

                var allSettings = new AllSettingsWindow(model, _ => { });
                var appearance = new AppearanceManager(allSettings);
                appearance.Apply(ThemeChoice.Light, false, false);
                model.OpenUpdateSettings();
                allSettings.ShowActivated = false;
                allSettings.ShowInTaskbar = false;
                allSettings.Show();
                Drain();

                try
                {
                    Assert(model.AllSettings.IsUpdateCategory, "OpenUpdateSettings did not select Update category");
                    var checkBtn = (Button)allSettings.FindName("CheckUpdatesButton");
                    Assert(checkBtn is not null && checkBtn.IsVisible, "CheckUpdatesButton not visible");

                    // Trigger check on WPF dispatcher -> discovers 1.0.1 -> Available state & badges appear across AllSettings/GroupRail/SettingsView.
                    WaitTask(model.Update.CheckAsync());
                    Drain();
                    Assert(model.Update.HasAvailableUpdate && model.Update.ShowUpdateCard, "available update card did not render");
                    Assert(model.Update.IsPortableBuild, "test process should resolve as non-installed portable/dev build");
                    var portableBanner = (TextBlock)allSettings.FindName("PortableMigrationBanner");
                    Assert(portableBanner.IsVisible && portableBanner.Text.Contains("当前目录", StringComparison.Ordinal),
                        "portable in-place update banner missing");
                    var quickUpdateButton = Descendants<Button>(quickSettings)
                        .FirstOrDefault(b => string.Equals(b.GetValue(System.Windows.Automation.AutomationProperties.NameProperty) as string, "发现新版本，打开应用更新", StringComparison.Ordinal));
                    Assert(quickUpdateButton is not null && quickUpdateButton.IsVisible, "SettingsView update shortcut button not visible");
                    var railBadge = Descendants<System.Windows.Shapes.Ellipse>((DependencyObject)rail.FindName("SettingsAction"))
                        .FirstOrDefault(e => e.IsVisible);
                    Assert(railBadge is not null, "GroupRail SettingsAction update badge dot not visible");

                    var notes = allSettings.FindName("ReleaseNotesText") as SelectableMessage;
                    Assert(notes is not null && notes.IsVisible, "update card does not expose its selectable release notes");
                    for (var attempt = 0; attempt < 5 && RichText.GetIsPreparing(notes!); attempt++) Drain();
                    Assert(!RichText.GetIsPreparing(notes!), "release notes stayed in their native render placeholder");
                    Assert(RichText.GetText(notes!) == releaseNotes,
                        "rendering the release notes changed the authoritative manifest text");
                    var notesText = new TextRange(notes!.Document.ContentStart, notes.Document.ContentEnd).Text;
                    Assert(notesText.Contains("更新内容", StringComparison.Ordinal)
                        && notesText.Contains("应用内更新", StringComparison.Ordinal)
                        && notesText.Contains("SHA-256", StringComparison.Ordinal),
                        "Markdown heading, list, bold and code did not render in the update card");
                    Assert(!notesText.Contains("##", StringComparison.Ordinal)
                        && !notesText.Contains("**", StringComparison.Ordinal)
                        && !notesText.Contains("`SHA-256`", StringComparison.Ordinal),
                        "the update card still displayed raw Markdown");
                    var noteParagraphs = Paragraphs(notes.Document.Blocks).ToArray();
                    var noteInlines = noteParagraphs.SelectMany(paragraph => Inlines(paragraph.Inlines)).ToArray();
                    Assert(noteInlines.OfType<Hyperlink>().Any(link =>
                        AutomationProperties.GetName(link).Contains("https://github.com/exia1771/CodeParty/releases", StringComparison.Ordinal)),
                        "the safe Markdown release link was not rendered");
                    Assert(!noteInlines.OfType<Hyperlink>().Any(link =>
                        AutomationProperties.GetName(link).Contains("javascript", StringComparison.OrdinalIgnoreCase)),
                        "an unsafe Markdown link became clickable");
                    Assert(notes.Document.Blocks.OfType<List>().Any(list => list.ListItems.Count >= 2),
                        "the Markdown list did not render as a native list");
                    Assert(noteInlines.OfType<Run>().Any(run => run.FontWeight.ToOpenTypeWeight() >= 600),
                        "the Markdown bold span lost its emphasis");
                    Assert(notes.ActualWidth > 0 && notes.ActualWidth < allSettings.ActualWidth,
                        "release notes escaped the settings card width");
                    notes.SelectAll();
                    Assert(ApplicationCommands.Copy.CanExecute(null, notes), "release notes cannot be selected and copied");
                    notes.Selection.Select(notes.Document.ContentStart, notes.Document.ContentStart);
                    Save(allSettings, screenshots, "client-update-available-light.png");

                    // The same document at a narrow settings width must wrap rather than clip.
                    allSettings.Width = 640;
                    allSettings.UpdateLayout();
                    Drain();
                    Save(allSettings, screenshots, "client-update-notes-narrow.png");
                    Assert(notes.Document.Blocks.Count >= 3 && notes.ActualWidth > 0 && notes.ActualWidth <= allSettings.ActualWidth,
                        $"release notes were clipped at a narrow settings width (notes={notes.ActualWidth:0.#}, window={allSettings.ActualWidth:0.#}, blocks={notes.Document.Blocks.Count})");
                    allSettings.Width = 920;
                    allSettings.UpdateLayout();
                    Drain();

                    // Trigger download on WPF dispatcher -> verified ReadyToInstall -> UI shows Install button & Dark theme screenshot.
                    WaitTask(model.Update.DownloadAsync());
                    Drain();
                    Assert(model.Update.IsReadyToInstall && model.Update.CanInstall, "downloaded package did not enter ReadyToInstall");
                    var installBtn = (Button)allSettings.FindName("InstallUpdateButton");
                    Assert(installBtn.IsVisible && Equals(installBtn.Content, "更新并重启"), "portable install button caption mismatch");

                    model.Settings.Theme = ThemeChoice.Dark;
                    appearance.Apply(ThemeChoice.Dark, false, false);
                    Drain();
                    Save(allSettings, screenshots, "client-update-ready-dark.png");

                    // Tamper package on disk before pressing Install -> launcher stays open & shows error!
                    File.WriteAllBytes(model.Update.VerifiedPackagePath!, Encoding.UTF8.GetBytes("corrupt"));
                    WaitTask(model.Update.InstallAsync());
                    Drain();
                    Assert(!launcher.ExitRequested && model.Update.HasError, "TOCTOU check did not abort install before exit");

                    // Re-download & test clean launch exit request.
                    WaitTask(model.Update.DownloadAsync(forceRedownload: true));
                    Drain();
                    WaitTask(model.Update.InstallAsync());
                    Drain();
                    Assert(launcher.Called && launcher.ExitRequested, "valid install did not invoke launcher and exit handler");

                    // Switching update source in UI resets stale Hub manifest, persists preference, and opens official Releases page safely.
                    var sourceGitHubRadio = (RadioButton)allSettings.FindName("UpdateSourceGitHub");
                    var sourceHubRadio = (RadioButton)allSettings.FindName("UpdateSourceHub");
                    var openReleasesBtn = (Button)allSettings.FindName("OpenReleasePageButton");
                    Assert(sourceGitHubRadio is not null && sourceHubRadio is not null && openReleasesBtn is not null,
                        "update source controls or OpenReleasePageButton missing from AllSettingsWindow");
                    sourceGitHubRadio!.IsChecked = true;
                    Drain();
                    Assert(model.Update.IsGitHubReleasesSource && !model.Update.HasAvailableUpdate && model.Update.Manifest is null,
                        "switching to GitHubReleases did not reset Hub manifest");
                    Assert(UpdateStorage.LoadPreferences(clientDir).Source == UpdateSourceMode.GitHubReleases,
                        "switching update source did not persist preference");

                    Uri? openedReleaseUri = null;
                    var standaloneVm = new ClientUpdateViewModel(
                        new ClientUpdateService(clientDir),
                        () => null,
                        releasePageLauncher: uri => openedReleaseUri = uri);
                    standaloneVm.OpenReleasePageCommand.Execute(null);
                    Assert(openedReleaseUri is not null && OfficialUpdateSource.IsOfficialReleasePageUri(openedReleaseUri),
                        "OpenReleasePageCommand did not open a pinned official release URI");
                }
                finally
                {
                    appearance.Apply(ThemeChoice.Light, false, false);
                    allSettings.Close();
                    shellWindow.Close();
                    RunAsync(() => connection.DisposeAsync().AsTask());
                }
            }
            finally
            {
                RunAsync(() => server.DisposeAsync().AsTask());
            }
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystemCulture);
            AppLocalization.Current.Apply(originalLanguage);
            TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// Verifies that when an update is available with long multi-section release notes, the primary action buttons
    /// (Download / Cancel / Resume / Redownload / Install) and download progress stay above the release notes in the
    /// initial viewport (no scrolling required) across wide and narrow windows, and validates no-update, downloading,
    /// cancel/resume, failure-retry and restart-install states.
    /// </summary>
    private static void CheckAboveTheFoldAndUpdateStates(string? screenshots)
    {
        var root = CreateTempDirectory("wpf-above-fold");
        var originalLanguage = AppLocalization.Current.Choice;
        var originalSystemCulture = AppLocalization.Current.SystemCulture;
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            var payload = new byte[192 * 1024];
            new Random(99).NextBytes(payload);
            var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            var uiTenantId = Guid.NewGuid();
            var longNotesBuilder = new StringBuilder();
            longNotesBuilder.AppendLine("# Code Party 1.0.2");
            longNotesBuilder.AppendLine();
            longNotesBuilder.AppendLine("本版本包含大量更新条目，用于验证超长更新说明下下载更新入口始终位于首屏。");
            longNotesBuilder.AppendLine();
            longNotesBuilder.AppendLine("## 更新内容");
            for (var i = 1; i <= 36; i++)
            {
                longNotesBuilder.AppendLine($"- 第 {i:00} 项改进：优化全部设置交互、连接初始化流程与应用更新首屏可见性，支持中英文、浅深色和窄窗布局。");
            }
            var longNotes = longNotesBuilder.ToString();

            var manifestMode = "up-to-date";
            var downloadMode = "hold";
            var firstChunkDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var portableLatest = CreateManifest("1.0.2", "HarnessHub-Portable-1.0.2-win-x64.zip",
                UpdatePackage.RoutePrefix + "HarnessHub-Portable-1.0.2-win-x64.zip", payloadSha, payload.Length, releaseNotes: longNotes) with
            {
                Package = new UpdatePackage
                {
                    FileName = "HarnessHub-Portable-1.0.2-win-x64.zip",
                    DownloadPath = UpdatePackage.RoutePrefix + "HarnessHub-Portable-1.0.2-win-x64.zip",
                    Sha256 = payloadSha,
                    SizeBytes = payload.Length,
                    ContentType = "application/zip",
                    Install = new UpdateInstall { Kind = UpdateInstall.PortableKind, RestartApplication = true }
                }
            };
            var portableUpToDate = portableLatest with
            {
                Version = "0.0.0",
                Package = portableLatest.Package! with
                {
                    FileName = "HarnessHub-Portable-0.0.0-win-x64.zip",
                    DownloadPath = UpdatePackage.RoutePrefix + "HarnessHub-Portable-0.0.0-win-x64.zip"
                }
            };

            var server = LoopbackServer.StartAsync(async ctx =>
            {
                if (ctx.Path == "/desktop/v1/connection")
                {
                    await ctx.WriteJsonAsync(200, BuildProbeResult(ContractInfo.Version, includeUpdates: true, uiTenantId));
                    return;
                }

                if (ctx.Path == UpdateManifest.PortablePath)
                {
                    await ctx.WriteJsonAsync(200, manifestMode == "up-to-date" ? portableUpToDate : portableLatest);
                    return;
                }

                if (ctx.Path == UpdatePackage.RoutePrefix + "HarnessHub-Portable-1.0.2-win-x64.zip")
                {
                    if (downloadMode == "fail")
                    {
                        await ctx.WriteBytesAsync(500, "text/plain", Encoding.UTF8.GetBytes("synthetic failure"));
                        return;
                    }

                    if (downloadMode == "hold")
                    {
                        await ctx.WritePartialThenHoldAsync(payload, 32 * 1024, firstChunkDelivered);
                        return;
                    }

                    var start = 0;
                    if (ctx.Headers.TryGetValue("range", out var rangeHeader)
                        && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var dash = rangeHeader.IndexOf('-', 6);
                        if (dash > 6 && int.TryParse(rangeHeader[6..dash], out var parsedStart) && parsedStart > 0 && parsedStart < payload.Length)
                        {
                            start = parsedStart;
                        }
                    }

                    if (start > 0)
                    {
                        await ctx.WriteRangeAsync(payload, start);
                        return;
                    }

                    await ctx.WriteBytesAsync(200, "application/zip", payload);
                    return;
                }

                await ctx.WriteBytesAsync(404, "text/plain", []);
            }).GetAwaiter().GetResult();

            try
            {
                var clientDir = Path.Combine(root, "client");
                RunAsync(() => new LanguagePreferencesStore(clientDir).SaveAsync(LanguageChoice.ZhCn));
                UpdateStorage.SavePreferences(clientDir, new UpdatePreferences { AutoCheck = false, Source = UpdateSourceMode.HubServer });
                var store = new ServerConnectionStore(clientDir);
                RunAsync(() => store.SaveAsync(new ServerEndpoint(server.BaseUrl, "hht." + uiTenantId.ToString("N") + ".abcdefghijklmnopqrstuvwxyz01234567", uiTenantId, "LocalTest")));

                var launcher = new FakeLauncher();
                var connection = new ServerConnection(store, Dispatcher.CurrentDispatcher);
                var model = new MainWindowViewModel(connection, new AvatarStore(clientDir), updateLauncher: launcher);
                model.Settings.IsReducedMotion = true;
                model.Settings.Theme = ThemeChoice.Light;
                model.Update.SetExitHandler(() => launcher.ExitRequested = true);

                var allSettings = new AllSettingsWindow(model, _ => { })
                {
                    Width = 920,
                    Height = 660,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                var appearance = new AppearanceManager(allSettings);
                appearance.Apply(ThemeChoice.Light, false, false);
                model.OpenUpdateSettings();
                allSettings.Show();
                Drain();

                try
                {
                    var scroll = (ScrollViewer)allSettings.FindName("ContentScroll");
                    var card = (Border)allSettings.FindName("AvailableUpdateCard");
                    var downloadBtn = (Button)allSettings.FindName("DownloadUpdateButton");
                    var cancelBtn = (Button)allSettings.FindName("CancelDownloadButton");
                    var installBtn = (Button)allSettings.FindName("InstallUpdateButton");
                    var redownloadBtn = (Button)allSettings.FindName("RedownloadUpdateButton");
                    var progressPanel = (FrameworkElement)allSettings.FindName("UpdateDownloadProgress");
                    var notesContainer = (Border)allSettings.FindName("ReleaseNotesContainer");
                    var notes = (SelectableMessage)allSettings.FindName("ReleaseNotesText");

                    void AssertAboveNotesAndInViewport(FrameworkElement target, string label)
                    {
                        scroll.ScrollToTop();
                        allSettings.UpdateLayout();
                        Drain();
                        Assert(target.IsVisible && notesContainer.IsVisible, $"{label}: control or release notes not visible");
                        var targetBounds = target.TransformToAncestor(scroll).TransformBounds(new Rect(target.RenderSize));
                        var notesBounds = notesContainer.TransformToAncestor(scroll).TransformBounds(new Rect(notesContainer.RenderSize));
                        Assert(targetBounds.Bottom <= notesBounds.Top + 1.0,
                            $"{label}: expected above release notes (target.Bottom={targetBounds.Bottom:F1}, notes.Top={notesBounds.Top:F1})");
                        Assert(targetBounds.Top >= 0 && targetBounds.Bottom <= scroll.ViewportHeight + 1.0,
                            $"{label}: not visible in initial viewport without scrolling (top={targetBounds.Top:F1}, bottom={targetBounds.Bottom:F1}, viewport={scroll.ViewportHeight:F1})");
                    }

                    // 1. No update (UpToDate): AvailableUpdateCard and DownloadUpdateButton stay hidden.
                    WaitTask(model.Update.CheckAsync());
                    Drain();
                    Assert(model.Update.IsUpToDate && !card.IsVisible && !downloadBtn.IsVisible,
                        "up-to-date state should hide AvailableUpdateCard and DownloadUpdateButton");

                    // 2. Available update with long release notes: DownloadUpdateButton is above release notes in first screen!
                    manifestMode = "available";
                    WaitTask(model.Update.CheckAsync());
                    Drain();
                    for (var attempt = 0; attempt < 5 && RichText.GetIsPreparing(notes); attempt++) Drain();
                    allSettings.UpdateLayout();
                    Drain();
                    Assert(notesContainer.ActualHeight > 500, $"expected tall long release notes (got {notesContainer.ActualHeight:F1})");
                    AssertAboveNotesAndInViewport(downloadBtn, "long-notes-wide-920x660");
                    Save(allSettings, screenshots, "client-update-long-notes-light.png");

                    // Narrow & minimum height window (560x480): DownloadUpdateButton still visible above notes without scrolling!
                    allSettings.Width = 560;
                    allSettings.Height = 480;
                    allSettings.UpdateLayout();
                    Drain();
                    AssertAboveNotesAndInViewport(downloadBtn, "long-notes-narrow-560x480");
                    Save(allSettings, screenshots, "client-update-long-notes-narrow560.png");
                    SettingsHeaderChecks.Check(allSettings, allSettings, screenshots, "updates", "UpdateSummaryCard", "UpdateHeader",
                        "UpdateSourceRow", ["OpenReleasePageButton", "CheckUpdatesButton"], () =>
                        {
                            var update = model.Update;
                            Assert(!((TextBlock)allSettings.FindName("UpdateStatusText")).IsVisible
                                && ((TextBlock)allSettings.FindName("LatestVersionHeader")).IsVisible && update.HasLastChecked,
                                "a release should be announced once with a last-checked time");
                            Assert(update.LastCheckedText!.StartsWith(Loc.F("Update.0094", string.Empty), StringComparison.Ordinal),
                                "last-checked label did not follow the settings language");
                        }, leadingControl: "CurrentVersionText");

                    allSettings.Width = 920;
                    allSettings.Height = 660;
                    allSettings.UpdateLayout();
                    Drain();

                    // 3. Downloading state: CancelDownloadButton + progress bar visible above release notes in first screen!
                    var downloadTask = model.Update.DownloadAsync();
                    WaitTask(firstChunkDelivered.Task);
                    Drain();
                    Assert(model.Update.IsDownloading && !downloadBtn.IsVisible, "download did not enter Downloading state");
                    AssertAboveNotesAndInViewport(cancelBtn, "downloading-cancel-button");
                    AssertAboveNotesAndInViewport(progressPanel, "downloading-progress-bar");
                    Save(allSettings, screenshots, "client-update-downloading-light.png");

                    // 4. Cancel mid-download -> partial resume ("继续下载") + "重新下载" visible above release notes!
                    model.Update.CancelDownloadCommand.Execute(null);
                    WaitTask(downloadTask);
                    Drain();
                    Assert(!model.Update.IsDownloading && model.Update.HasPartialDownload && model.Update.CanDownload && model.Update.CanRedownload,
                        "cancelling mid-download did not preserve partial resume state");
                    Assert(Equals(downloadBtn.Content, "继续下载") && redownloadBtn.IsVisible,
                        $"expected 继续下载 + 重新下载 after cancel (got '{downloadBtn.Content}')");
                    AssertAboveNotesAndInViewport(downloadBtn, "cancelled-resume-button");
                    AssertAboveNotesAndInViewport(redownloadBtn, "cancelled-redownload-button");

                    // 5. Download failure -> error callout shown, DownloadUpdateButton stays above release notes for retry!
                    downloadMode = "fail";
                    WaitTask(model.Update.DownloadAsync());
                    Drain();
                    Assert(model.Update.HasError && model.Update.CanDownload && card.IsVisible,
                        "download failure did not keep AvailableUpdateCard and retry button accessible");
                    AssertAboveNotesAndInViewport(downloadBtn, "failed-retry-button");

                    // 6. Retry succeeds (resuming or completing) -> ReadyToInstall -> InstallUpdateButton above release notes -> install!
                    downloadMode = "ok";
                    WaitTask(model.Update.DownloadAsync());
                    Drain();
                    Assert(model.Update.IsReadyToInstall && installBtn.IsVisible, "retry download did not reach ReadyToInstall");
                    AssertAboveNotesAndInViewport(installBtn, "ready-install-button");
                    WaitTask(model.Update.InstallAsync());
                    Drain();
                    Assert(launcher.Called && launcher.ExitRequested, "restart-install flow did not invoke launcher and exit");
                }
                finally
                {
                    appearance.Apply(ThemeChoice.Light, false, false);
                    allSettings.Close();
                    RunAsync(() => connection.DisposeAsync().AsTask());
                }
            }
            finally
            {
                RunAsync(() => server.DisposeAsync().AsTask());
            }
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystemCulture);
            AppLocalization.Current.Apply(originalLanguage);
            TryDeleteDirectory(root);
        }
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string psPath, string scriptPath, string argsPath, string workingDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = psPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-InputFormat");
        psi.ArgumentList.Add("None");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(argsPath);
        return psi;
    }

    private static async Task WaitForFileConditionAsync(Func<bool> predicate, TimeSpan timeout, string errorMessage)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(50);
        }

        Assert(predicate(), errorMessage);
    }

    private static UpdateManifest CreateManifest(
        string version,
        string fileName,
        string downloadPath,
        string sha256,
        long sizeBytes,
        string? minSupported = null,
        string? releaseNotes = null) => new()
        {
            SchemaVersion = 1,
            Product = ContractInfo.ProductName,
            Channel = "stable",
            Version = version,
            ReleasedAt = DateTimeOffset.Parse("2026-11-21T16:00:00Z"),
            ReleaseNotes = releaseNotes ?? "1. 新增应用内更新检查与安装恢复\n2. 桌面版统一采用 1.0.x 序列",
            MinimumSupportedVersion = minSupported,
            Package = new UpdatePackage
            {
                FileName = fileName,
                DownloadPath = downloadPath,
                Sha256 = sha256,
                SizeBytes = sizeBytes,
                ContentType = "application/vnd.microsoft.portable-executable",
                Install = new UpdateInstall
                {
                    Kind = "inno-setup",
                    SilentArguments = UpdateInstall.DefaultSilentArguments,
                    RequiresElevation = true,
                    RestartApplication = true
                }
            }
        };

    private static DesktopProbeResult BuildProbeResult(string contractVersion, bool includeUpdates, Guid? tenantId = null) => new(
        new MetaView
        {
            ProductName = ContractInfo.ProductName,
            ApplicationVersion = "1.0.1",
            ContractVersion = contractVersion,
            HubInstanceId = Guid.NewGuid(),
            ServerTime = DateTimeOffset.UtcNow,
            Entries = new MetaEntriesView
            {
                Http = true,
                Mcp = true,
                A2a = false,
                EventStream = true,
                Updates = includeUpdates
            },
            Limits = new MetaLimits
            {
                PageDefault = 50,
                PageMax = 200,
                TeamMembers = 32,
                ActiveRunsPerProject = 8,
                RootTaskDescendants = 64,
                SpanDepth = 16,
                SpansPerRun = 200,
                CommandBodyBytes = 65536
            },
            UiCapabilities = [],
            ProtocolSupport = []
        },
        new ApplicationInfo(ContractInfo.ProductName, contractVersion))
    {
        TenantId = tenantId
    };

    private static T RunAsync<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();
    private static void RunAsync(Func<Task> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void WaitTask(Task task)
    {
        if (!task.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
    }

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = "HarnessHub client update check" };
        window.Show();
        Drain();
        window.UpdateLayout();
        Drain();
        return window;
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Max(1, Math.Ceiling(content.ActualWidth)), (int)Math.Max(1, Math.Ceiling(content.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<Paragraph> Paragraphs(BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Paragraph paragraph:
                    yield return paragraph;
                    break;
                case List list:
                    foreach (var item in list.ListItems)
                        foreach (var nested in Paragraphs(item.Blocks))
                            yield return nested;
                    break;
                case Section section:
                    foreach (var nested in Paragraphs(section.Blocks))
                        yield return nested;
                    break;
            }
        }
    }

    private static IEnumerable<Inline> Inlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            yield return inline;
            if (inline is Span span)
                foreach (var nested in Inlines(span.Inlines))
                    yield return nested;
        }
    }

    private static string CreateTempDirectory(string label)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"HarnessHub-update-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class FakeGitHubUpdateTransport(byte[] packageBytes) : IUpdateHttpTransport
    {
        public int HubCalls { get; private set; }
        public UpdateManifestFetchResult InstallerResult { get; set; } = new(HttpStatusCode.NotFound, null);
        public UpdateManifestFetchResult PortableResult { get; set; } = new(HttpStatusCode.NotFound, null);

        public Task<UpdateManifestFetchResult> FetchManifestAsync(ServerEndpoint endpoint, string relativePath, CancellationToken cancellationToken)
        {
            HubCalls++;
            return Task.FromResult(new UpdateManifestFetchResult(HttpStatusCode.NotFound, null));
        }

        public Task DownloadPackageAsync(ServerEndpoint endpoint, string relativePath, string partFilePath, long expectedSizeBytes, IProgress<DesktopDownloadProgress>? progress, CancellationToken cancellationToken)
        {
            HubCalls++;
            throw new InvalidOperationException("Hub download should not be called for GitHub source.");
        }

        public Task<UpdateManifestFetchResult> FetchGitHubManifestAsync(bool portable, CancellationToken cancellationToken) =>
            Task.FromResult(portable ? PortableResult : InstallerResult);

        public async Task DownloadGitHubPackageAsync(ValidatedUpdateManifest manifest, string partFilePath, IProgress<DesktopDownloadProgress>? progress, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(partFilePath)!);
            await File.WriteAllBytesAsync(partFilePath, packageBytes, cancellationToken);
            progress?.Report(new DesktopDownloadProgress(packageBytes.Length, packageBytes.Length));
        }
    }

    private sealed class FakeLauncher : IUpdateInstallerLauncher
    {
        public bool Called { get; private set; }
        public bool ExitRequested { get; set; }

        public async Task LaunchAndExitAsync(
            ValidatedUpdateManifest manifest,
            string verifiedPackagePath,
            string clientDirectory,
            SemVer currentVersion,
            Action requestAppExit,
            CancellationToken cancellationToken)
        {
            if (!await UpdateStorage.IsPackageVerifiedAsync(verifiedPackagePath, manifest.SizeBytes, manifest.Sha256Hex, cancellationToken))
            {
                throw new InvalidOperationException("安装包校验未通过，已保持当前客户端运行。");
            }

            Called = true;
            requestAppExit();
        }
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<HttpCtx, Task> handler;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;

        private LoopbackServer(TcpListener listener, Func<HttpCtx, Task> handler)
        {
            this.listener = listener;
            this.handler = handler;
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public static Task<LoopbackServer> StartAsync(Func<HttpCtx, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LoopbackServer(listener, handler));
        }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    // ASCII maps each request byte to one character. Keep the same reader so bytes
                    // buffered while reading the headers also count toward the request body.
                    using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(cts.Token);
                    if (requestLine is null) return;
                    var requestParts = requestLine.Split(' ', 3);
                    var rawTarget = requestParts.Length > 1 ? requestParts[1] : "/";
                    var qIndex = rawTarget.IndexOf('?');
                    var path = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var headerLength = requestLine.Length + 2;
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(cts.Token);
                        if (line is null) return;
                        headerLength += line.Length + 2;
                        if (headerLength > 32 * 1024) return;
                        if (line.Length == 0) break;
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }

                    // JsonContent sends desktop RPC requests as chunked HTTP/1.1. Read through
                    // the terminator before closing the socket so the response isn't reset.
                    if (string.Equals(headers.GetValueOrDefault("Transfer-Encoding"), "chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        while (true)
                        {
                            var size = (await reader.ReadLineAsync(cts.Token))?.Split(';', 2)[0];
                            if (!int.TryParse(size, System.Globalization.NumberStyles.AllowHexSpecifier,
                                    System.Globalization.CultureInfo.InvariantCulture, out var chunkLength) || chunkLength < 0) return;
                            if (chunkLength == 0)
                            {
                                while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                                break;
                            }
                            if (!await DrainBodyAsync(reader, chunkLength, cts.Token)
                                || await reader.ReadLineAsync(cts.Token) != string.Empty) return;
                        }
                    }
                    else if (int.TryParse(headers.GetValueOrDefault("Content-Length"), out var contentLength)
                        && !await DrainBodyAsync(reader, contentLength, cts.Token)) return;

                    await handler(new HttpCtx(stream, path, headers));
                }
                catch
                {
                }
            }
        }

        private static async Task<bool> DrainBodyAsync(StreamReader reader, int length, CancellationToken cancellationToken)
        {
            var buffer = new char[Math.Min(Math.Max(length, 0), 4096)];
            while (length > 0)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, length)), cancellationToken);
                if (read == 0) return false;
                length -= read;
            }
            return length == 0;
        }

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await acceptLoop; } catch { }
            cts.Dispose();
        }
    }

    private sealed class HttpCtx(NetworkStream stream, string path, IReadOnlyDictionary<string, string> headers)
    {
        public string Path { get; } = path;
        public IReadOnlyDictionary<string, string> Headers { get; } = headers;

        public Task WriteJsonAsync<T>(int statusCode, T value)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(value, HarnessJson.Options);
            return WriteBytesAsync(statusCode, "application/json; charset=utf-8", json);
        }

        public async Task WriteBytesAsync(int statusCode, string contentType, byte[] body)
        {
            var reason = statusCode == 200 ? "OK" : statusCode == 404 ? "Not Found" : "Error";
            var head = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            var headBytes = Encoding.ASCII.GetBytes(head);
            await stream.WriteAsync(headBytes);
            if (body.Length > 0) await stream.WriteAsync(body);
            await stream.FlushAsync();
        }

        public async Task WriteRedirectAsync(int statusCode, string location)
        {
            var head = $"HTTP/1.1 {statusCode} Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.FlushAsync();
        }

        public async Task WriteRangeAsync(byte[] fullData, int start)
        {
            var len = fullData.Length - start;
            var head = $"HTTP/1.1 206 Partial Content\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {start}-{fullData.Length - 1}/{fullData.Length}\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(fullData.AsMemory(start, len));
            await stream.FlushAsync();
        }

        public async Task WritePartialThenHoldAsync(byte[] fullData, int initialBytes, TaskCompletionSource chunkSignaled)
        {
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {fullData.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(fullData.AsMemory(0, initialBytes));
            await stream.FlushAsync();
            chunkSignaled.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        public async Task WriteChunkedOverflowAsync(int bytesToSend)
        {
            var head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            var chunk = new byte[4096];
            Array.Fill(chunk, (byte)'x');
            var sent = 0;
            while (sent < bytesToSend)
            {
                var sizeHex = Encoding.ASCII.GetBytes($"{chunk.Length:x}\r\n");
                await stream.WriteAsync(sizeHex);
                await stream.WriteAsync(chunk);
                await stream.WriteAsync("\r\n"u8.ToArray());
                await stream.FlushAsync();
                sent += chunk.Length;
            }
            await stream.WriteAsync("0\r\n\r\n"u8.ToArray());
        }
    }
}
