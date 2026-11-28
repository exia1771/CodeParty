[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [string] $ServerUrl = $(if ($env:HARNESSHUB_SERVER_URL) { $env:HARNESSHUB_SERVER_URL } else { 'http://127.0.0.1:5617' }),
    [string] $DataDirectory = $(if ($env:HARNESSHUB_DATA_DIR) { $env:HARNESSHUB_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'HarnessHub' }),
    [string] $TokenFile = $env:HARNESSHUB_DESKTOP_TOKEN_FILE,
    [switch] $NoBuild
)

# Foreground development server: runs as the current user in this console, never as a
# Windows service. Ctrl+C stops it. Existing Start-Dev/Start-Server behavior is unchanged.
$ErrorActionPreference = 'Stop'
$hubRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $hubRoot 'app\HarnessHub.Service\HarnessHub.Service.csproj'
$executable = Join-Path $hubRoot "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"

function Test-ServerReady([string] $Url) {
    try {
        $ready = Invoke-RestMethod -Uri "$Url/health/ready" -TimeoutSec 2
        return $ready.status -eq 'ready'
    }
    catch {
        return $false
    }
}

try {
    $DataDirectory = [IO.Path]::GetFullPath($DataDirectory)
    if (-not $TokenFile) { $TokenFile = Join-Path $DataDirectory 'desktop-access-token' }
    $TokenFile = [IO.Path]::GetFullPath($TokenFile)
    $ServerUrl = $ServerUrl.TrimEnd('/')

    $uri = $null
    if (-not [Uri]::TryCreate($ServerUrl, [UriKind]::Absolute, [ref] $uri) -or $uri.Scheme -notin @('http', 'https')) {
        throw "ServerUrl must be an absolute HTTP or HTTPS URL: $ServerUrl"
    }
    if (-not $uri.IsLoopback -and $uri.Scheme -ne 'https') {
        throw 'A non-loopback listener requires HTTPS and an explicitly configured certificate.'
    }
    if (Test-ServerReady $ServerUrl) {
        throw "A server is already ready at $ServerUrl. Use another port or stop that server first; this script never stops an existing server."
    }

    if (-not $NoBuild) {
        $dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
        if (-not $dotnet) { throw 'dotnet.exe was not found. Install the .NET 10 SDK or pass -NoBuild to run an existing build.' }
        Write-Host "Building HarnessHub.Service ($Configuration)..." -ForegroundColor Cyan
        & $dotnet.Source build $project -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw 'Server build failed.' }
    }
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "Server executable was not found: $executable. Run once without -NoBuild."
    }

    New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null
    $tokenDirectory = Split-Path -Parent $TokenFile
    if ($tokenDirectory) { New-Item -ItemType Directory -Path $tokenDirectory -Force | Out-Null }

    $arguments = @(
        '--urls', $ServerUrl,
        '--data-dir', $DataDirectory,
        '--desktop-token-file', $TokenFile
    )

    Write-Host "HarnessHub foreground server ($Configuration)" -ForegroundColor Green
    Write-Host "  URL:   $ServerUrl"
    Write-Host "  Data:  $DataDirectory"
    Write-Host "  Token: $TokenFile"
    Write-Host '  Runs as the current user; no Windows service is registered, started, or stopped.'
    Write-Host '  Press Ctrl+C to stop. Logs are written to this console.'
    $previousLocation = Get-Location
    try {
        Set-Location -LiteralPath $hubRoot
        & $executable @arguments
        $exitCode = $LASTEXITCODE
    }
    finally {
        Set-Location $previousLocation
    }
    if ($exitCode -ne 0) {
        Write-Host "HarnessHub server exited with code $exitCode." -ForegroundColor Red
        exit $exitCode
    }
    Write-Host 'HarnessHub server stopped.' -ForegroundColor Green
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
