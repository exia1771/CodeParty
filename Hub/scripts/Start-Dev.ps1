[CmdletBinding()]
param(
    [switch] $NoBuild,
    [switch] $NoBootstrap,
    [switch] $BootstrapDemo,
    [switch] $Pause
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$clientExecutable = Join-Path $repositoryRoot 'app\HarnessHub.Host\bin\Release\net10.0-windows\HarnessHub.Host.exe'
try {
    if (-not $NoBuild) {
        Write-Host 'Building the independent server and desktop client (Release)...' -ForegroundColor Cyan
        & dotnet.exe build (Join-Path $repositoryRoot 'HarnessHub.slnx') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    }
    if (-not (Test-Path -LiteralPath $clientExecutable -PathType Leaf)) { throw "Client executable was not found: $clientExecutable" }
    $server = & (Join-Path $PSScriptRoot 'Start-Server.ps1') -NoBuild -BootstrapDemo:($BootstrapDemo -and -not $NoBootstrap)
    # The child receives a credential-file path, never a secret in its command line. Its
    # settings UI owns subsequent configuration and stores credentials for the current user.
    $oldUrl = $env:HARNESSHUB_SERVER_URL
    $oldTokenFile = $env:HARNESSHUB_DESKTOP_TOKEN_FILE
    try {
        $env:HARNESSHUB_SERVER_URL = $server.ServerUrl
        $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $server.TokenFile
        $client = Start-Process -FilePath $clientExecutable -WorkingDirectory $repositoryRoot -PassThru
    }
    finally {
        $env:HARNESSHUB_SERVER_URL = $oldUrl
        $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $oldTokenFile
    }
    Write-Host "Client launched (PID $($client.Id)). Server: $($server.ServerUrl)" -ForegroundColor Green
    Write-Host "Enrollment credential file: $($server.TokenFile)" -ForegroundColor DarkGray
    Write-Host 'Closing the client or this console leaves the server running. Stop it explicitly with scripts\Stop-Server.ps1.'
    if ($Pause) { Read-Host 'Press Enter to close this console' | Out-Null }
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    if ($Pause) { Read-Host 'Press Enter to close this console' | Out-Null }
    exit 1
}
