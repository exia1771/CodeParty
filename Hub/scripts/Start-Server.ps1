[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [string] $ServerUrl = $(if ($env:HARNESSHUB_SERVER_URL) { $env:HARNESSHUB_SERVER_URL } else { 'http://127.0.0.1:5617' }),
    [string] $DataDirectory = $(if ($env:HARNESSHUB_DATA_DIR) { $env:HARNESSHUB_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'HarnessHub' }),
    [string] $TokenFile = $env:HARNESSHUB_DESKTOP_TOKEN_FILE,
    [switch] $NoBuild,
    [switch] $BootstrapDemo
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$executable = Join-Path $repositoryRoot "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"
$DataDirectory = [IO.Path]::GetFullPath($DataDirectory)
if (-not $TokenFile) { $TokenFile = Join-Path $DataDirectory 'desktop-access-token' }
$TokenFile = [IO.Path]::GetFullPath($TokenFile)
$ServerUrl = $ServerUrl.TrimEnd('/')
if ($BootstrapDemo) { throw 'The tenant gateway never creates demo data in its root. Enroll a test client and create demo data within that tenant explicitly.' }
# Detect first start before the server creates the credential. The startup
# message names this file only; it never reads or prints the token itself.
$tokenExisted = Test-Path -LiteralPath $TokenFile -PathType Leaf

function Quote-NativeArgument([string] $Value) {
    if ($Value.Contains('"') -or $Value.Contains("`r") -or $Value.Contains("`n")) {
        throw 'A command argument contains an unsupported quote or newline.'
    }
    return '"' + ($Value -replace '(\\+)$', '$1$1') + '"'
}

if (-not $NoBuild) {
    & dotnet.exe build (Join-Path $repositoryRoot 'app\HarnessHub.Service\HarnessHub.Service.csproj') -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'Server build failed.' }
}
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Server executable was not found: $executable" }

$alreadyRunning = $false
try {
    $ready = Invoke-RestMethod -Uri "$ServerUrl/health/ready" -TimeoutSec 2
    $alreadyRunning = $ready.status -eq 'ready'
} catch { }
if ($alreadyRunning) {
    if ($BootstrapDemo) { throw 'Stop the existing server before explicitly initializing demo data.' }
    if (-not (Test-Path -LiteralPath $TokenFile -PathType Leaf)) {
        throw 'A server already uses this address, but its desktop credential is not available. Configure the client with that server explicitly.'
    }
    try {
        $desktopToken = (Get-Content -LiteralPath $TokenFile -Raw).Trim()
        $connection = Invoke-RestMethod -Uri "$ServerUrl/desktop/v1/tenants/bootstrap" -TimeoutSec 5 -Headers @{
            Authorization = "Bearer $desktopToken"
            'X-HarnessHub-Desktop-Version' = '1'
        }
        if (-not $connection.valid -or $connection.mode -ne 'tenant_gateway') { throw 'Unexpected gateway response.' }
    }
    catch { throw 'The existing listener is not a compatible independent server, or the selected desktop credential belongs to another server.' }
    finally { $desktopToken = $null }
    return [pscustomobject]@{ Started = $false; ProcessId = $null; ServerUrl = $ServerUrl; DataDirectory = $DataDirectory; TokenFile = $TokenFile }
}

$arguments = '--urls ' + (Quote-NativeArgument $ServerUrl) +
    ' --data-dir ' + (Quote-NativeArgument $DataDirectory) +
    ' --desktop-token-file ' + (Quote-NativeArgument $TokenFile)
New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null
$logDirectory = Join-Path $DataDirectory 'logs'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runId = [Guid]::NewGuid().ToString('N')
$serverProcess = Start-Process -FilePath $executable -ArgumentList $arguments -WorkingDirectory $repositoryRoot -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput (Join-Path $logDirectory "server-$runId.out.log") `
    -RedirectStandardError (Join-Path $logDirectory "server-$runId.err.log")
$null = $serverProcess.Handle
$deadline = [DateTime]::UtcNow.AddSeconds(30)
while ([DateTime]::UtcNow -lt $deadline) {
    $serverProcess.Refresh()
    if ($serverProcess.HasExited) { throw "Server exited during startup (code $($serverProcess.ExitCode)); check $logDirectory." }
    try {
        $ready = Invoke-RestMethod -Uri "$ServerUrl/health/ready" -TimeoutSec 2
        if ($ready.status -eq 'ready') {
            $desktopToken = (Get-Content -LiteralPath $TokenFile -Raw).Trim()
            try {
                $connection = Invoke-RestMethod -Uri "$ServerUrl/desktop/v1/tenants/bootstrap" -TimeoutSec 5 -Headers @{
                    Authorization = "Bearer $desktopToken"
                    'X-HarnessHub-Desktop-Version' = '1'
                }
                if (-not $connection.valid -or $connection.mode -ne 'tenant_gateway') { throw 'Unexpected gateway response.' }
            }
            finally { $desktopToken = $null }
            Write-Host "Server ready at $ServerUrl (PID $($serverProcess.Id)). It continues running when the client closes." -ForegroundColor Green
            if (-not $tokenExisted) {
                Write-Host 'First start: the enrollment credential was created in this file:' -ForegroundColor Yellow
                Write-Host "  $TokenFile"
                Write-Host 'Give its contents to an authorized desktop client; this message intentionally shows only the path.'
            }
            return [pscustomobject]@{ Started = $true; ProcessId = $serverProcess.Id; ServerUrl = $ServerUrl; DataDirectory = $DataDirectory; TokenFile = $TokenFile }
        }
    } catch { }
    Start-Sleep -Milliseconds 250
}
# A slow migration may still be running. Never terminate a persistent service because a UI
# startup timeout elapsed; report its PID so the operator can inspect or stop it explicitly.
throw "Server startup is still pending (PID $($serverProcess.Id)); inspect $logDirectory and stop it with Stop-Server.ps1 if needed."
