using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Updates;

namespace HarnessHub.Client.Data.Updates;

public sealed class WindowsUpdateInstallerLauncher : IUpdateInstallerLauncher
{
    private const string ScriptFileName = "run-update.ps1";
    private const string ArgsFileName = "run-update-args.json";

    internal sealed record UpdateLaunchPayload(
        [property: JsonPropertyName("parent_pid")] int ParentPid,
        [property: JsonPropertyName("installer_path")] string InstallerPath,
        [property: JsonPropertyName("arguments")] IReadOnlyList<string> Arguments,
        [property: JsonPropertyName("requires_elevation")] bool RequiresElevation,
        [property: JsonPropertyName("restart_application")] bool RestartApplication,
        [property: JsonPropertyName("fallback_exe_path")] string FallbackExePath,
        [property: JsonPropertyName("pending_file_path")] string PendingFilePath,
        [property: JsonPropertyName("ready_file_path")] string ReadyFilePath,
        [property: JsonPropertyName("parent_wait_seconds")] int ParentWaitSeconds,
        [property: JsonPropertyName("target_version")] string TargetVersion,
        [property: JsonPropertyName("previous_version")] string PreviousVersion,
        [property: JsonPropertyName("expected_sha256")] string ExpectedSha256,
        [property: JsonPropertyName("expected_size_bytes")] long ExpectedSizeBytes,
        [property: JsonPropertyName("started_at_utc")] DateTimeOffset StartedAtUtc,
        [property: JsonPropertyName("portable_directory"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PortableDirectory = null,
        [property: JsonPropertyName("portable_files"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<PortableUpdateFile>? PortableFiles = null);

    public async Task LaunchAndExitAsync(
        ValidatedUpdateManifest manifest,
        string verifiedPackagePath,
        string clientDirectory,
        SemVer currentVersion,
        Action requestAppExit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedPackagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientDirectory);
        ArgumentNullException.ThrowIfNull(requestAppExit);

        var fullPackagePath = Path.GetFullPath(verifiedPackagePath);
        var updatesDir = UpdateStorage.UpdatesDirectory(clientDirectory);
        var expectedDir = Path.GetFullPath(updatesDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPackagePath.StartsWith(expectedDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Loc.T("Update.Launcher.UntrustedPath"));
        }

        var portable = string.Equals(manifest.InstallKind, UpdateInstall.PortableKind, StringComparison.Ordinal);
        if (portable && manifest.RequiresElevation)
        {
            throw new InvalidOperationException(Loc.T("Update.Launcher.PortableNoElevation"));
        }
        if (!portable && !await UpdateStorage.IsPackageVerifiedAsync(fullPackagePath, manifest.SizeBytes, manifest.Sha256Hex, cancellationToken))
        {
            throw new InvalidOperationException(Loc.T("Update.Launcher.PackageInvalid"));
        }

        var fallbackExe = portable ? Path.Combine(AppContext.BaseDirectory, PortableUpdateStage.ExecutableName) : ResolveCurrentExecutablePath();
        var portableStage = portable ? await Task.Run(
            () => PortableUpdateStage.PrepareAsync(fallbackExe, fullPackagePath, manifest, cancellationToken), cancellationToken) : null;
        var startedAt = DateTimeOffset.UtcNow;
        var pending = new PendingUpdateInstall
        {
            TargetVersion = manifest.Version.CoreAndPreRelease,
            PreviousVersion = currentVersion.CoreAndPreRelease,
            PackagePath = fullPackagePath,
            ExpectedSha256 = manifest.Sha256Hex,
            ExpectedSizeBytes = manifest.SizeBytes,
            Status = "pending",
            StartedAtUtc = startedAt
        };
        var scriptPath = Path.Combine(updatesDir, ScriptFileName);
        var argsPath = Path.Combine(updatesDir, ArgsFileName);
        var readyFilePath = Path.Combine(updatesDir, $"ready-{Guid.NewGuid():N}.flag");
        try { if (File.Exists(readyFilePath)) File.Delete(readyFilePath); } catch (IOException) { }

        var payload = new UpdateLaunchPayload(
            Environment.ProcessId,
            fullPackagePath,
            portable ? [] : UpdateManifestValidator.DefaultSilentArguments,
            manifest.RequiresElevation,
            manifest.RestartApplication,
            fallbackExe,
            UpdateStorage.PendingInstallPath(clientDirectory),
            readyFilePath,
            20,
            manifest.Version.CoreAndPreRelease,
            currentVersion.CoreAndPreRelease,
            manifest.Sha256Hex,
            manifest.SizeBytes,
            startedAt,
            portableStage?.DirectoryPath,
            portableStage?.Files);

        try
        {
            UpdateStorage.SavePendingInstall(clientDirectory, pending);
            File.WriteAllText(scriptPath, BuildUpdaterScript(portable), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(argsPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            var startInfo = new ProcessStartInfo
            {
                FileName = ResolvePowerShellPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = updatesDir
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-InputFormat");
            startInfo.ArgumentList.Add("None");
            startInfo.ArgumentList.Add("-WindowStyle");
            startInfo.ArgumentList.Add("Hidden");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.ArgumentList.Add(argsPath);

            await LaunchAndAwaitReadyAsync(startInfo, readyFilePath, TimeSpan.FromSeconds(8), cancellationToken);
        }
        catch
        {
            if (portableStage is not null) PortableUpdateStage.Discard(portableStage.DirectoryPath);
            UpdateStorage.ClearPendingInstall(clientDirectory);
            try { if (File.Exists(readyFilePath)) File.Delete(readyFilePath); } catch (IOException) { }
            throw;
        }

        try { if (File.Exists(readyFilePath)) File.Delete(readyFilePath); } catch (IOException) { }
        requestAppExit();
    }

    internal static async Task LaunchAndAwaitReadyAsync(
        ProcessStartInfo startInfo,
        string readyFilePath,
        TimeSpan readyTimeout,
        CancellationToken cancellationToken)
    {
        using var helper = Process.Start(startInfo)
            ?? throw new InvalidOperationException(Loc.T("Update.Launcher.StartHelperFailed"));

        var deadline = DateTime.UtcNow + readyTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(readyFilePath))
            {
                return;
            }

            if (helper.HasExited)
            {
                if (File.Exists(readyFilePath))
                {
                    return;
                }

                throw new InvalidOperationException(Loc.F("Update.Launcher.HelperNotReady", helper.ExitCode));
            }

            await Task.Delay(50, cancellationToken);
        }

        try
        {
            if (!helper.HasExited)
            {
                helper.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup if the stalled helper cannot be terminated.
        }

        throw new InvalidOperationException(Loc.T("Update.Launcher.HelperTimeout"));
    }

    internal static string ResolveCurrentExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            !string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath))
        {
            return processPath;
        }

        var apphost = Path.Combine(AppContext.BaseDirectory, "HarnessHub.Host.exe");
        return File.Exists(apphost) ? apphost : (processPath ?? apphost);
    }

    private static string ResolvePowerShellPath()
    {
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(system) ? system : "powershell.exe";
    }

    private static string PsEscape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    internal static string BuildUpdaterScript(bool portable = false) => """
param(
    [Parameter(Mandatory = $true)]
    [string] $ConfigPath
)

$ErrorActionPreference = 'Stop'
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
""" + (portable ? "\n" + PortableUpdateScript.Functions + "\n" : "\n") + $$"""
if ($cfg.portable_directory) {
    $null = @(Get-PortableOperations (Get-PortableRoots))
}
if ($cfg.ready_file_path) {
    $readyPath = [string]$cfg.ready_file_path
    $readyDir = Split-Path -Parent $readyPath
    if (-not [string]::IsNullOrWhiteSpace($readyDir) -and -not (Test-Path -LiteralPath $readyDir)) {
        [System.IO.Directory]::CreateDirectory($readyDir) | Out-Null
    }
    [System.IO.File]::WriteAllText($readyPath, 'ready', [System.Text.UTF8Encoding]::new($false))
}

function Write-PendingState {
    param(
        [string] $Status,
        [Nullable[int]] $ExitCode,
        [string] $ErrorMessage
    )
    $state = [ordered]@{
        target_version = $cfg.target_version
        previous_version = $cfg.previous_version
        package_path = [string]$cfg.installer_path
        expected_sha256 = $cfg.expected_sha256
        expected_size_bytes = [long]$cfg.expected_size_bytes
        status = $Status
        exit_code = $ExitCode
        error_message = $ErrorMessage
        started_at_utc = $cfg.started_at_utc
        finished_at_utc = (Get-Date).ToUniversalTime().ToString('o')
    }
    $json = $state | ConvertTo-Json -Depth 4
    $pendingPath = [string]$cfg.pending_file_path
    $tmp = $pendingPath + '.tmp'
    [System.IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
    if (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
        [System.IO.File]::Replace($tmp, $pendingPath, [NullString]::Value)
    } else {
        [System.IO.File]::Move($tmp, $pendingPath)
    }
}

function Test-InstallerPackage {
    param(
        [string] $Path,
        [long] $ExpectedSize,
        [string] $ExpectedSha256
    )
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $false
    }
    $fileInfo = Get-Item -LiteralPath $Path
    if ($fileInfo.Length -ne $ExpectedSize) {
        return $false
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [System.IO.File]::OpenRead($Path)
        try {
            $hashBytes = $sha.ComputeHash($fs)
        } finally {
            $fs.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
    $actualHex = ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
    return $actualHex -eq $ExpectedSha256.Trim().ToLowerInvariant()
}

function Resolve-TargetExecutable {
    $subKeys = @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}_is1',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}_is1',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}_is1'
    )
    foreach ($subKey in $subKeys) {
        try {
            $props = Get-ItemProperty -LiteralPath $subKey -ErrorAction Stop
            foreach ($dir in @($props.InstallLocation, $props.'Inno Setup: App Path')) {
                if (-not [string]::IsNullOrWhiteSpace($dir)) {
                    $candidate = Join-Path $dir.Trim() 'HarnessHub.Host.exe'
                    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                        return $candidate
                    }
                }
            }
        } catch { }
    }
    foreach ($defaultDir in @(
        (Join-Path $env:ProgramFiles 'HarnessHub'),
        (Join-Path (Join-Path $env:LOCALAPPDATA 'Programs') 'HarnessHub')
    )) {
        if (-not [string]::IsNullOrWhiteSpace($defaultDir)) {
            $candidate = Join-Path $defaultDir 'HarnessHub.Host.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                return $candidate
            }
        }
    }
    return [string]$cfg.fallback_exe_path
}

function Start-Client {
    param(
        [string] $ExePath,
        [string[]] $Args
    )
    if ([string]::IsNullOrWhiteSpace($ExePath) -or -not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        return
    }
    if ($Args -and $Args.Count -gt 0) {
        Start-Process -FilePath $ExePath -ArgumentList $Args -WorkingDirectory (Split-Path -Parent $ExePath) | Out-Null
    } else {
        Start-Process -FilePath $ExePath -WorkingDirectory (Split-Path -Parent $ExePath) | Out-Null
    }
}

$parentExited = $false
$waitSeconds = if ($cfg.parent_wait_seconds -and [int]$cfg.parent_wait_seconds -gt 0) { [int]$cfg.parent_wait_seconds } else { 20 }
$deadline = [DateTime]::UtcNow.AddSeconds($waitSeconds)
while ([DateTime]::UtcNow -lt $deadline) {
    $proc = Get-Process -Id ([int]$cfg.parent_pid) -ErrorAction SilentlyContinue
    if ($null -eq $proc) {
        $parentExited = $true
        break
    }
    Start-Sleep -Milliseconds 200
}
if (-not $parentExited) {
    if ($cfg.portable_directory) { Remove-PortableStage }
    Write-PendingState -Status 'failed' -ExitCode $null -ErrorMessage '{{PsEscape(Loc.T("Update.Script.ParentTimeout"))}}'
    exit 1
}
Start-Sleep -Milliseconds 300

$installerPath = [string]$cfg.installer_path
if (-not (Test-InstallerPackage -Path $installerPath -ExpectedSize ([long]$cfg.expected_size_bytes) -ExpectedSha256 ([string]$cfg.expected_sha256))) {
    if ($cfg.portable_directory) { Remove-PortableStage }
    Write-PendingState -Status 'failed' -ExitCode $null -ErrorMessage '{{PsEscape(Loc.T("Update.Script.ReverifyFailed"))}}'
    Start-Client -ExePath ([string]$cfg.fallback_exe_path) -Args @('--open-updates')
    exit 1
}

if ($cfg.portable_directory) { exit (Invoke-PortableUpdate) }

try {
    $argList = @()
    if ($cfg.arguments) {
        $argList = @($cfg.arguments | ForEach-Object { [string]$_ } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }

    $params = @{
        FilePath = $installerPath
        Wait = $true
        PassThru = $true
    }
    if ($argList.Count -gt 0) {
        $params['ArgumentList'] = $argList
    }
    if ([bool]$cfg.requires_elevation) {
        $params['Verb'] = 'RunAs'
    }

    $installer = Start-Process @params
    $exitCode = [int]$installer.ExitCode
    if ($exitCode -eq 0) {
        Write-PendingState -Status 'succeeded' -ExitCode 0 -ErrorMessage $null
        if ([bool]$cfg.restart_application) {
            $targetExe = Resolve-TargetExecutable
            Start-Client -ExePath $targetExe -Args @()
        }
    } else {
        Write-PendingState -Status 'failed' -ExitCode $exitCode -ErrorMessage ('{{PsEscape(Loc.T("Update.Script.ExitCodePrefix"))}}' + $exitCode)
        Start-Client -ExePath ([string]$cfg.fallback_exe_path) -Args @('--open-updates')
    }
} catch {
    $win32 = if ($_.Exception -is [System.ComponentModel.Win32Exception]) {
        $_.Exception
    } elseif ($_.Exception.InnerException -is [System.ComponentModel.Win32Exception]) {
        $_.Exception.InnerException
    } else {
        $null
    }
    if ($null -ne $win32 -and $win32.NativeErrorCode -eq 1223) {
        Write-PendingState -Status 'cancelled' -ExitCode $null -ErrorMessage '{{PsEscape(Loc.T("Update.Script.ElevationCancelled"))}}'
    } else {
        Write-PendingState -Status 'failed' -ExitCode $null -ErrorMessage $_.Exception.Message
    }
    Start-Client -ExePath ([string]$cfg.fallback_exe_path) -Args @('--open-updates')
}
""";
}
