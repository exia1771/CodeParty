[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $NoBuild
)

# Standalone smoke test for Start-DevServer.ps1. It uses a temporary data directory and a
# dynamically selected loopback port, never port 5617 or the current user's Hub state.
$ErrorActionPreference = 'Stop'
$scriptsRoot = Split-Path -Parent $PSScriptRoot
$startScript = Join-Path $scriptsRoot 'Start-DevServer.ps1'
$executable = Join-Path (Split-Path -Parent $scriptsRoot) "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('harnesshub-devserver-' + [Guid]::NewGuid().ToString('N'))
$process = $null
$previousTokenEnvironment = $env:HARNESSHUB_DESKTOP_TOKEN_FILE

function Quote-Argument([string] $Value) {
    if ($Value.Contains('"') -or $Value.Contains("`r") -or $Value.Contains("`n")) {
        throw 'A test argument contains an unsupported quote or newline.'
    }
    return '"' + $Value + '"'
}

function Read-Text([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return '' }
    return (Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue)
}

function Wait-Until([scriptblock] $Condition, [int] $Seconds, [string] $Message) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 250
    }
    throw $Message
}

function Test-PortOpen([int] $Port) {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $client.Connect('127.0.0.1', $Port)
        return $true
    }
    catch {
        return $false
    }
    finally {
        $client.Dispose()
    }
}

function Start-DevServerProcess([string] $Url, [string] $Data, [string] $Suffix, [switch] $Wait) {
    $argumentLine = '-NoProfile -ExecutionPolicy Bypass -File ' + (Quote-Argument $startScript) +
        ' -Configuration ' + $Configuration +
        ' -ServerUrl ' + (Quote-Argument $Url) +
        ' -DataDirectory ' + (Quote-Argument $Data) +
        ' -TokenFile ' + (Quote-Argument (Join-Path $Data 'desktop-access-token'))
    if ($NoBuild) { $argumentLine += ' -NoBuild' }
    $parameters = @{
        FilePath = 'powershell.exe'
        ArgumentList = $argumentLine
        PassThru = $true
        WindowStyle = 'Hidden'
        RedirectStandardOutput = (Join-Path $tempRoot "stdout-$Suffix.log")
        RedirectStandardError = (Join-Path $tempRoot "stderr-$Suffix.log")
    }
    if ($Wait) { $parameters.Wait = $true }
    return Start-Process @parameters
}

try {
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    if (-not (Test-Path -LiteralPath $startScript -PathType Leaf)) { throw "Missing script: $startScript" }

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    $url = "http://127.0.0.1:$port"
    $data = Join-Path $tempRoot 'data'
    $otherData = Join-Path $tempRoot 'other-data'
    $sentinelToken = Join-Path $tempRoot 'environment-token-must-not-be-used'
    $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $sentinelToken
    $stdout = Join-Path $tempRoot 'stdout-first.log'
    $stderr = Join-Path $tempRoot 'stderr-first.log'

    Write-Host "Starting foreground server at $url with temporary data..." -ForegroundColor Cyan
    $process = Start-DevServerProcess $url $data 'first'
    Wait-Until {
        if ($process.HasExited) {
            throw "Server process exited early (code $($process.ExitCode)).`n$(Read-Text $stdout)`n$(Read-Text $stderr)"
        }
        try {
            $ready = Invoke-RestMethod -Uri "$url/health/ready" -TimeoutSec 2
            return $ready.status -eq 'ready'
        }
        catch { return $false }
    } 90 "The foreground server did not become ready.`n$(Read-Text $stdout)`n$(Read-Text $stderr)"
    Write-Host '  readiness endpoint: ready' -ForegroundColor Green

    $tokenPath = Join-Path $data 'desktop-access-token'
    Wait-Until { Test-Path -LiteralPath $tokenPath -PathType Leaf } 10 "The desktop token was not created: $tokenPath"
    if (Test-Path -LiteralPath $sentinelToken) {
        throw 'HARNESSHUB_DESKTOP_TOKEN_FILE overrode the explicit -TokenFile.'
    }
    $token = (Get-Content -LiteralPath $tokenPath -Raw).Trim()
    if ($token.Length -lt 32) { throw 'The desktop token is unexpectedly short.' }
    $connection = Invoke-RestMethod -Uri "$url/desktop/v1/tenants/bootstrap" -TimeoutSec 5 -Headers @{
        Authorization = "Bearer $token"
        'X-HarnessHub-Desktop-Version' = '1'
    }
    if (-not $connection.valid -or $connection.mode -ne 'tenant_gateway') {
        throw 'The bootstrap endpoint did not report a valid tenant gateway.'
    }
    Write-Host '  desktop bootstrap: valid tenant gateway' -ForegroundColor Green

    $second = Start-DevServerProcess $url $otherData 'second' -Wait
    if ($second.ExitCode -ne 1) { throw "A second start exited with code $($second.ExitCode), expected 1." }
    $secondOutput = (Read-Text (Join-Path $tempRoot 'stdout-second.log')) + (Read-Text (Join-Path $tempRoot 'stderr-second.log'))
    if ($secondOutput -notmatch 'already ready') {
        throw "A second start did not explain the existing listener.`n$secondOutput"
    }
    Write-Host '  duplicate URL: rejected with a clear message' -ForegroundColor Green

    & $executable --stop --data-dir $data
    if ($LASTEXITCODE -ne 0) { throw "Graceful stop failed with exit code $LASTEXITCODE." }
    if (-not $process.WaitForExit(30000)) { throw 'The foreground process did not exit after the graceful stop signal.' }
    Start-Sleep -Milliseconds 300
    if ((Read-Text $stdout) -notmatch 'HarnessHub server stopped') {
        throw "The foreground process did not report a clean shutdown.`n$(Read-Text $stdout)`n$(Read-Text $stderr)"
    }
    Wait-Until { -not (Test-PortOpen $port) } 10 "The listener remained open on port $port after shutdown."
    Write-Host '  graceful stop: process exited and the port was released' -ForegroundColor Green

    Write-Host "PASS: Start-DevServer.ps1 foreground start, bootstrap, duplicate rejection and stop ($Configuration)." -ForegroundColor Green
}
finally {
    $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $previousTokenEnvironment
    if ($process -and -not $process.HasExited) {
        & $executable --stop --data-dir (Join-Path $tempRoot 'data') 2>$null | Out-Null
        Start-Sleep -Milliseconds 500
        if (-not $process.HasExited) { & taskkill.exe /PID $process.Id /T /F 2>$null | Out-Null }
    }
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
