using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Updates;

internal static class PortableUpdateChecks
{
    internal static async Task RunAsync(string testDirectory)
    {
        var root = Path.Combine(testDirectory, "portable-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CheckArchiveValidationAsync(root);
            await CheckProductCompatibilityAsync(root);
            await CheckTransactionAsync(root, "success");
            await CheckTransactionAsync(root, "rollback");
            await CheckTransactionAsync(root, "hash");
            Console.WriteLine("PASS: portable update ZIP validation, managed file replacement, retained user files and rollback");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckArchiveValidationAsync(string root)
    {
        var install = CreateInstall(root, "validation");
        foreach (var (name, unixAttributes) in new[]
        {
            ("../escaped.dll", 0),
            ("harnesshub.host.dll", 0),
            ("en\\escaped.resources.dll", 0),
            ("value.dll:stream", 0),
            ("NUL.dll", 0),
            ("settings.json", 0),
            ("service/Host.resources.dll", 0),
            ("HarnessHub.Service.dll", 0),
            ("shortcut.dll", unchecked((int)0xa1ff0000))
        })
        {
            var (zip, manifest) = CreatePackage(root, name, unixAttributes);
            try
            {
                _ = await PortableUpdateStage.PrepareAsync(install, zip, manifest, CancellationToken.None);
                throw new InvalidOperationException("Unsafe ZIP entry was accepted: " + name);
            }
            catch (InvalidDataException) { }
            AssertOldFiles(install);
            Check(!Directory.EnumerateDirectories(Path.GetDirectoryName(install)!, ".harnesshub-update-*").Any(),
                "rejected ZIP left a staging directory");
        }
    }

    private static async Task CheckTransactionAsync(string root, string scenario)
    {
        var install = CreateInstall(root, scenario);
        var (zip, manifest) = CreatePackage(root);
        var stage = await PortableUpdateStage.PrepareAsync(install, zip, manifest, CancellationToken.None);
        AssertOldFiles(install);
        var directory = Path.GetDirectoryName(install)!;
        if (scenario == "hash")
            File.WriteAllText(Path.Combine(stage.DirectoryPath, "new", "HarnessHub.Client.dll"), "tampered");
        using var heldFile = scenario == "rollback"
            ? new FileStream(Path.Combine(directory, "HarnessHub.Client.dll"), FileMode.Open, FileAccess.Read, FileShare.None)
            : null;

        var processExit = await RunHelperAsync(root, install, stage, zip, manifest, scenario);
        heldFile?.Dispose();
        if (scenario == "success")
        {
            Check(processExit == 0 && File.ReadAllText(install) == "new executable", "launcher was not replaced");
            Check(File.ReadAllText(Path.Combine(directory, "HarnessHub.Host.dll")) == "new host"
                && File.ReadAllText(Path.Combine(directory, "HarnessHub.Client.dll")) == "new client", "managed assemblies were not replaced");
            Check(File.ReadAllText(Path.Combine(directory, "fr", "Desktop.resources.dll")) == "satellite", "locale directory was not installed");
        }
        else
        {
            Check(processExit == 1, "portable updater did not report the failed transaction");
            AssertOldFiles(install);
            Check(!Directory.Exists(Path.Combine(directory, "fr")), "rollback retained an added locale directory");
        }
        Check(File.ReadAllText(Path.Combine(directory, "settings.json")) == "user preferences", "portable update changed user data");
        Check(File.ReadAllText(Path.Combine(directory, "notes", "share.txt")) == "user text", "portable update deleted unrelated files");
        Check(!Directory.Exists(stage.DirectoryPath), "completed operation left staging data");
    }

    private static async Task CheckProductCompatibilityAsync(string root)
    {
        var validInstall = CreateInstall(root, "legacy-product");
        var (legacyZip, legacyManifest) = CreatePackage(root, productName: ContractInfo.LegacyProductName);
        var stage = await PortableUpdateStage.PrepareAsync(validInstall, legacyZip, legacyManifest, CancellationToken.None);
        Check(File.Exists(Path.Combine(stage.DirectoryPath, "new", "build-info.json")), "legacy product metadata should be staged");
        AssertOldFiles(validInstall);

        var (foreignZip, foreignManifest) = CreatePackage(root, productName: "Unrelated product");
        var foreignInstall = CreateInstall(root, "foreign-product");
        try
        {
            _ = await PortableUpdateStage.PrepareAsync(foreignInstall, foreignZip, foreignManifest, CancellationToken.None);
            throw new InvalidOperationException("Unrelated product metadata was accepted");
        }
        catch (InvalidDataException) { }
        AssertOldFiles(foreignInstall);
    }

    private static string CreateInstall(string root, string scenario)
    {
        var directory = Path.Combine(root, scenario);
        Directory.CreateDirectory(Path.Combine(directory, "notes"));
        var executable = Path.Combine(directory, PortableUpdateStage.ExecutableName);
        File.WriteAllText(executable, "old executable");
        File.WriteAllText(Path.Combine(directory, "HarnessHub.Host.dll"), "old host");
        File.WriteAllText(Path.Combine(directory, "HarnessHub.Client.dll"), "old client");
        File.WriteAllText(Path.Combine(directory, "settings.json"), "user preferences");
        File.WriteAllText(Path.Combine(directory, "notes", "share.txt"), "user text");
        return executable;
    }

    private static void AssertOldFiles(string executable)
    {
        var directory = Path.GetDirectoryName(executable)!;
        Check(File.ReadAllText(executable) == "old executable"
            && File.ReadAllText(Path.Combine(directory, "HarnessHub.Host.dll")) == "old host"
            && File.ReadAllText(Path.Combine(directory, "HarnessHub.Client.dll")) == "old client", "original installation files changed");
    }

    private static (string Path, ValidatedUpdateManifest Manifest) CreatePackage(
        string root, string? unsafeEntry = null, int attributes = 0, string? productName = null)
    {
        const string versionText = "1.0.3";
        Check(SemVer.TryParse(versionText, out var version), "fixture version");
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write("fr/Desktop.resources.dll", "satellite");
            Write("HarnessHub.Host.dll", "new host");
            Write("HarnessHub.Client.dll", "new client");
            Write(PortableUpdateStage.ExecutableName, "new executable");
            Write("HarnessHub.Host.deps.json", "{}");
            Write("HarnessHub.Host.runtimeconfig.json", "{}");
            Write("coreclr.dll", "runtime");
            Write("build-info.json", "\ufeff" + JsonSerializer.Serialize(new
            {
                product = productName ?? ContractInfo.ProductName, version = versionText, update_mode = "portable",
                runtime = "win-x64", self_contained = true
            }));
            if (unsafeEntry is not null) Write(unsafeEntry, "bad", attributes);

            void Write(string name, string body, int externalAttributes = 0)
            {
                var entry = archive.CreateEntry(name);
                entry.ExternalAttributes = externalAttributes;
                using var output = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                output.Write(body);
            }
        }
        var bytes = File.ReadAllBytes(path);
        var manifest = new ValidatedUpdateManifest(1, ContractInfo.ProductName, "stable", version, null,
            string.Empty, null, "portable.zip", "/updates/packages/portable.zip", Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes.LongLength, UpdateInstall.PortableKind, [], false, false);
        return (path, manifest);
    }

    private static async Task<int> RunHelperAsync(
        string root, string executable, PortableUpdateStage stage, string zip, ValidatedUpdateManifest manifest, string scenario)
    {
        var scriptPath = Path.Combine(root, scenario + "-update.ps1");
        var configPath = Path.Combine(root, scenario + "-update.json");
        var pendingPath = Path.Combine(root, scenario + "-pending.json");
        var readyPath = Path.Combine(root, scenario + "-ready.flag");
        File.WriteAllText(scriptPath, WindowsUpdateInstallerLauncher.BuildUpdaterScript(portable: true), new UTF8Encoding(true));
        File.WriteAllText(configPath, JsonSerializer.Serialize(new WindowsUpdateInstallerLauncher.UpdateLaunchPayload(
            int.MaxValue, zip, [], false, false, executable, pendingPath, readyPath, 1,
            "1.0.3", "1.0.2", manifest.Sha256Hex, manifest.SizeBytes, DateTimeOffset.UtcNow,
            stage.DirectoryPath, stage.Files)));
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, WorkingDirectory = root
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, configPath })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("portable updater fixture could not start");
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        Check(File.Exists(readyPath) && File.Exists(pendingPath), "portable helper failed before reporting state: " + await stderr);
        using var state = JsonDocument.Parse(File.ReadAllText(pendingPath));
        var result = state.RootElement.GetProperty("status").GetString();
        Check(result == (scenario == "success" ? "succeeded" : "failed"),
            "portable helper recorded the wrong result: " + File.ReadAllText(pendingPath));
        return process.ExitCode;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
