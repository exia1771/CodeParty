[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [switch] $WithClient,
    [string] $OutputDirectory,
    [string] $ServerExecutable,
    [string] $ClientExecutable
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
if (-not $ServerExecutable) {
    $ServerExecutable = Join-Path $repositoryRoot "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"
}
$serverExecutable = [IO.Path]::GetFullPath($ServerExecutable)
if (-not $ClientExecutable) {
    $ClientExecutable = Join-Path $repositoryRoot "app\HarnessHub.Host\bin\$Configuration\net10.0-windows\HarnessHub.Host.exe"
}
$clientExecutable = [IO.Path]::GetFullPath($ClientExecutable)
if (-not (Test-Path -LiteralPath $serverExecutable -PathType Leaf)) { throw 'Build the independent server before running the smoke check.' }
if ($WithClient -and -not (Test-Path -LiteralPath $clientExecutable -PathType Leaf)) { throw 'Build the desktop client before checking its window.' }
# The explicit isolated client directory gets its own mutex/activation names, so this
# check can run while the user's normal client is open without activating or closing it.
if (-not $OutputDirectory) { $OutputDirectory = Join-Path ([IO.Path]::GetTempPath()) ('harnesshub-split-smoke-' + [Guid]::NewGuid().ToString('N')) }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$dataDirectory = Join-Path $OutputDirectory 'server-data'
$clientDataDirectory = Join-Path $OutputDirectory 'client-data'
$tokenFile = Join-Path $dataDirectory 'desktop-access-token'
$portProbe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$portProbe.Start()
$port = $portProbe.LocalEndpoint.Port
$portProbe.Stop()
$baseUrl = "http://127.0.0.1:$port"
$server = $null
$client = $null
$oldUrl = $env:HARNESSHUB_SERVER_URL
$oldTokenFile = $env:HARNESSHUB_DESKTOP_TOKEN_FILE
$oldClientDir = $env:HARNESSHUB_CLIENT_DIR
$desktopToken = $null

function Assert-Unauthorized([string] $Uri) {
    try { Invoke-WebRequest -Uri $Uri -UseBasicParsing -TimeoutSec 5 | Out-Null }
    catch {
        if ($null -ne $_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 401) { return }
        throw
    }
    throw 'An unauthenticated business endpoint accepted the request.'
}

try {
    $arguments = '--urls "' + $baseUrl + '" --data-dir "' + $dataDirectory + '"'
    $server = Start-Process -FilePath $serverExecutable -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $OutputDirectory 'server.out.log') `
        -RedirectStandardError (Join-Path $OutputDirectory 'server.err.log')
    # Windows PowerShell 5.1 can lose ExitCode on a Start-Process object that never opened
    # its process handle before termination. Retain the handle for reliable exit validation.
    $null = $server.Handle
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    $ready = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        $server.Refresh()
        if ($server.HasExited) { throw "Server startup failed (code $($server.ExitCode)); see $OutputDirectory." }
        try {
            $ready = Invoke-RestMethod -Uri "$baseUrl/health/ready" -TimeoutSec 2
            if ($ready.status -eq 'ready') { break }
        } catch { }
        Start-Sleep -Milliseconds 200
    }
    if ($null -eq $ready -or $ready.status -ne 'ready' -or $ready.database -ne 'not_applicable' -or $ready.mode -ne 'tenant_gateway') { throw 'The independent tenant gateway did not become ready.' }
    $live = Invoke-RestMethod -Uri "$baseUrl/health/live" -TimeoutSec 5
    if ($live.status -ne 'alive') { throw 'Unexpected liveness response.' }
    $meta = Invoke-RestMethod -Uri "$baseUrl/api/v1/meta" -TimeoutSec 5
    if (-not $meta.data.entries.http -or -not $meta.data.entries.mcp -or -not $meta.data.entries.event_stream) { throw 'The server does not report its implemented transports.' }
    Assert-Unauthorized "$baseUrl/mcp"
    Assert-Unauthorized "$baseUrl/desktop/v1/connection"
    $desktopToken = (Get-Content -LiteralPath $tokenFile -Raw).Trim()
    $headers = @{ Authorization = "Bearer $desktopToken"; 'X-HarnessHub-Desktop-Version' = '1' }
    $bootstrap = Invoke-RestMethod -Uri "$baseUrl/desktop/v1/tenants/bootstrap" -Headers $headers -TimeoutSec 5
    if (-not $bootstrap.valid) { throw 'The root enrollment credential was not accepted.' }
    $clientId = [Guid]::NewGuid().ToString('D')
    $enrollmentKey = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $headers['X-HarnessHub-Client-Id'] = $clientId
    $enrollmentBody = @{ client_id = $clientId; client_name = 'Isolated smoke client'; enrollment_key = $enrollmentKey } | ConvertTo-Json
    $enrollment = Invoke-RestMethod -Method Post -Uri "$baseUrl/desktop/v1/tenants/enroll" -Headers $headers -ContentType 'application/json' -Body $enrollmentBody -TimeoutSec 10
    $headers.Authorization = "Bearer $($enrollment.access_token)"
    $enrollmentKey = $null
    $enrollmentBody = $null
    $connection = Invoke-RestMethod -Uri "$baseUrl/desktop/v1/connection" -Headers $headers -TimeoutSec 45
    if (-not $connection.meta -or -not $connection.application_info -or $connection.tenant_id -ne $enrollment.tenant_id) { throw 'The enrolled tenant handshake failed.' }

    if ($WithClient) {
        $env:HARNESSHUB_SERVER_URL = $baseUrl
        $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $tokenFile
        $env:HARNESSHUB_CLIENT_DIR = $clientDataDirectory
        $client = Start-Process -FilePath $clientExecutable -ArgumentList '--exit-on-close' -WindowStyle Hidden -PassThru
        $null = $client.Handle
        $windowReady = $false
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $deadline) {
            $client.Refresh()
            if ($client.HasExited) { throw 'The desktop client exited before its window initialized.' }
            if ($client.MainWindowTitle -eq 'Code Party') { $windowReady = $true; break }
            Start-Sleep -Milliseconds 200
        }
        if (-not $windowReady) { throw 'The WPF main window did not initialize.' }
        if (-not $client.CloseMainWindow() -or -not $client.WaitForExit(10000)) { throw 'The client did not close gracefully.' }
        $server.Refresh()
        if ($server.HasExited) { throw 'Closing the client also terminated the independent server.' }
        $live = Invoke-RestMethod -Uri "$baseUrl/health/live" -TimeoutSec 5
        if ($live.status -ne 'alive') { throw 'The service stopped responding after the client closed.' }
    }

    & $serverExecutable --stop --data-dir $dataDirectory
    $stopExitCode = $LASTEXITCODE
    if ($stopExitCode -ne 0) { throw "The server stop request failed (code $stopExitCode)." }
    if (-not $server.WaitForExit(10000)) { throw 'The independent server did not stop within ten seconds.' }
    $server.Refresh()
    if ($server.ExitCode -ne 0) { throw "The independent server exited with code $($server.ExitCode)." }
    $releaseProbe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
    try { $releaseProbe.Start() } finally { $releaseProbe.Stop() }
    $scope = if ($WithClient) { 'including client close / service continuity' } else { 'server only; desktop window not exercised' }
    Write-Output "PASS: isolated tenant enrollment/storage, independent gateway, health/meta, authenticated desktop and MCP, graceful stop and port release ($scope). Artifacts: $OutputDirectory"
}
finally {
    $env:HARNESSHUB_SERVER_URL = $oldUrl
    $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $oldTokenFile
    $env:HARNESSHUB_CLIENT_DIR = $oldClientDir
    $desktopToken = $null
    $enrollmentKey = $null
    $enrollment = $null
    $enrollmentBody = $null
    $headers = $null
    if ($null -ne $client) {
        if (-not $client.HasExited) { $client.Kill(); $client.WaitForExit() }
        $client.Dispose()
    }
    if ($null -ne $server) {
        if (-not $server.HasExited) {
            & $serverExecutable --stop --data-dir $dataDirectory
            if (-not $server.WaitForExit(10000)) { $server.Kill(); $server.WaitForExit() }
        }
        $server.Dispose()
    }
}
