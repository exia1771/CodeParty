[CmdletBinding(DefaultParameterSetName = 'Development')]
param(
    [Parameter(ParameterSetName = 'SystemService', Mandatory = $true)] [switch] $SystemService,
    [Parameter(ParameterSetName = 'Development')] [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [Parameter(ParameterSetName = 'Development')] [string] $DataDirectory,
    [Parameter(ParameterSetName = 'Development')] [string] $ServerUrl,
    [Parameter(ParameterSetName = 'Development')] [string] $TokenFile
)

$ErrorActionPreference = 'Stop'
$hubRoot = Split-Path -Parent $PSScriptRoot
$serviceProject = Join-Path $hubRoot 'app\HarnessHub.Service\HarnessHub.Service.csproj'

function Update-InstalledServer {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script with -SystemService from an administrator PowerShell.'
    }
    $service = Get-CimInstance Win32_Service -Filter "Name='HarnessHub'"
    if (!$service -or $service.PathName -notmatch '^"([^"]+\\HarnessHub\.Service\.exe)"(?:\s|$)') {
        throw 'The installed HarnessHub service must point to a quoted HarnessHub.Service.exe path.'
    }
    $serviceDirectory = Split-Path -Parent (Resolve-Path -LiteralPath $Matches[1]).Path
    $workDirectory = Join-Path $hubRoot "artifacts\update\win-x64-$([guid]::NewGuid())"
    $publishDirectory = Join-Path $workDirectory 'publish'
    $backupDirectory = Join-Path $workDirectory 'previous'

    & dotnet.exe publish $serviceProject -c Release -r win-x64 --self-contained true `
        -o $publishDirectory -p:NuGetLockFilePath=obj/packages.win-x64.lock.json
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $publishDirectory 'HarnessHub.Service.exe') -PathType Leaf)) {
        throw 'Hub server publication failed.'
    }

    # Preserve local configuration and capture only the program files we replace.
    $files = foreach ($published in Get-ChildItem -LiteralPath $publishDirectory -File -Recurse -Force) {
        $relative = $published.FullName.Substring($publishDirectory.Length + 1)
        $destination = Join-Path $serviceDirectory $relative
        $existing = Test-Path -LiteralPath $destination -PathType Leaf
        if ($existing -and $published.Name -like 'appsettings*.json') { continue }
        if (!$existing -and (Test-Path -LiteralPath $destination)) { throw "Unexpected deployment path: $destination" }
        $backup = $null
        if ($existing) {
            $backup = Join-Path $backupDirectory $relative
            [IO.Directory]::CreateDirectory((Split-Path -Parent $backup)) | Out-Null
            Copy-Item -LiteralPath $destination -Destination $backup
        }
        [pscustomobject] @{ Source = $published.FullName; Destination = $destination; Backup = $backup }
    }
    if ((Get-CimInstance Win32_Service -Filter "Name='HarnessHub'").PathName -ne $service.PathName) {
        throw 'HarnessHub service registration changed during publication. Run the update again.'
    }
    $wasRunning = (Get-Service -Name HarnessHub).Status -eq 'Running'
    Stop-Service -Name HarnessHub
    $deployed = [Collections.Generic.List[object]]::new()
    try {
        foreach ($file in $files) {
            [IO.Directory]::CreateDirectory((Split-Path -Parent $file.Destination)) | Out-Null
            $deployed.Add($file)
            Copy-Item -LiteralPath $file.Source -Destination $file.Destination -Force
        }
        Start-Service -Name HarnessHub
    }
    catch {
        $failure = $_
        try {
            Stop-Service -Name HarnessHub
            foreach ($file in $deployed) {
                if ($file.Backup) { Copy-Item -LiteralPath $file.Backup -Destination $file.Destination -Force }
                elseif (Test-Path -LiteralPath $file.Destination) { Remove-Item -LiteralPath $file.Destination -Force }
            }
            if ($wasRunning) { Start-Service -Name HarnessHub }
        }
        catch { throw "Hub update failed and recovery needs attention. Previous program files: $backupDirectory. $failure $_" }
        throw $failure
    }
    Get-Service -Name HarnessHub
}

$updateRoot = Join-Path $hubRoot 'artifacts\update'
[IO.Directory]::CreateDirectory($updateRoot) | Out-Null
$updateLock = [IO.File]::Open((Join-Path $updateRoot 'windows.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
Push-Location -LiteralPath $hubRoot
try {
    if ($SystemService) {
        Update-InstalledServer
        return
    }

    $start = @{ Configuration = $Configuration }
    $stop = @{ Configuration = $Configuration }
    foreach ($parameter in 'DataDirectory', 'ServerUrl', 'TokenFile') {
        if ($PSBoundParameters.ContainsKey($parameter)) { $start[$parameter] = $PSBoundParameters[$parameter] }
    }
    if ($start.ContainsKey('DataDirectory')) { $stop.DataDirectory = $start.DataDirectory }
    $executable = Join-Path $hubRoot "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"
    $running = @(Get-Process -Name HarnessHub.Service -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $executable -and $_.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId })
    if ($running.Count -gt 0) {
        & (Join-Path $PSScriptRoot 'Stop-Server.ps1') @stop
        Wait-Process -InputObject $running -Timeout 30
    }
    & (Join-Path $PSScriptRoot 'Start-Server.ps1') @start
}
finally {
    Pop-Location
    $updateLock.Dispose()
}
