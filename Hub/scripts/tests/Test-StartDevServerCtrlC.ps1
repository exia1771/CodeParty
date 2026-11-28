[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [switch] $NoBuild
)

# Standalone Ctrl+C test for Start-DevServer.ps1. It runs the script in its own console,
# waits for readiness, then delivers a real CTRL_C_EVENT to that console group. The data
# directory and port are temporary and the desktop token is always explicit.
$ErrorActionPreference = 'Stop'
$scriptsRoot = Split-Path -Parent $PSScriptRoot
$startScript = Join-Path $scriptsRoot 'Start-DevServer.ps1'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('harnesshub-devserver-ctrlc-' + [Guid]::NewGuid().ToString('N'))
$serverProcess = $null
$previousTokenEnvironment = $env:HARNESSHUB_DESKTOP_TOKEN_FILE

function Quote-Argument([string] $Value) {
    if ($Value.Contains('"') -or $Value.Contains("`r") -or $Value.Contains("`n")) {
        throw 'A test argument contains an unsupported quote or newline.'
    }
    return '"' + $Value + '"'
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

try {
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    $url = "http://127.0.0.1:$port"
    $data = Join-Path $tempRoot 'data'
    $tokenPath = Join-Path $data 'desktop-access-token'
    $helperPath = Join-Path $tempRoot 'send-ctrl-c.ps1'
    $helperResult = Join-Path $tempRoot 'ctrl-c-result.txt'

    # The helper attaches to the target console and sends CTRL_C_EVENT (0) to its group.
    # It ignores the event itself so it can record the result before exiting.
    @'
param([int] $TargetPid, [string] $ResultFile)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class CtrlCHelper {
  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool FreeConsole();
  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool AttachConsole(uint pid);
  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool GenerateConsoleCtrlEvent(uint evt, uint group);
  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
}
"@
$null = [CtrlCHelper]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)
$free = [CtrlCHelper]::FreeConsole()
$attach = [CtrlCHelper]::AttachConsole([uint32] $TargetPid)
Start-Sleep -Milliseconds 300
$send = [CtrlCHelper]::GenerateConsoleCtrlEvent(0, 0)
Start-Sleep -Milliseconds 300
"free=$free attach=$attach send=$send" | Set-Content -LiteralPath $ResultFile -Encoding ASCII
'@ | Set-Content -LiteralPath $helperPath -Encoding ASCII

    $env:HARNESSHUB_DESKTOP_TOKEN_FILE = Join-Path $tempRoot 'environment-token-must-not-be-used'
    $argumentLine = '-NoProfile -ExecutionPolicy Bypass -File ' + (Quote-Argument $startScript) +
        ' -Configuration ' + $Configuration +
        ' -ServerUrl ' + (Quote-Argument $url) +
        ' -DataDirectory ' + (Quote-Argument $data) +
        ' -TokenFile ' + (Quote-Argument $tokenPath)
    if ($NoBuild) { $argumentLine += ' -NoBuild' }

    Write-Host "Starting foreground server in its own console at $url..." -ForegroundColor Cyan
    $serverProcess = Start-Process -FilePath 'powershell.exe' -ArgumentList $argumentLine -PassThru -WindowStyle Normal
    Wait-Until {
        if ($serverProcess.HasExited) { throw "Server process exited before Ctrl+C (code $($serverProcess.ExitCode))." }
        try {
            $ready = Invoke-RestMethod -Uri "$url/health/ready" -TimeoutSec 2
            return $ready.status -eq 'ready'
        }
        catch { return $false }
    } 90 'The foreground server did not become ready before the Ctrl+C test.'
    Wait-Until { Test-Path -LiteralPath $tokenPath -PathType Leaf } 10 "The desktop token was not created: $tokenPath"
    Write-Host '  readiness endpoint: ready' -ForegroundColor Green

    $helper = Start-Process -FilePath 'powershell.exe' -PassThru -WindowStyle Hidden -ArgumentList (
        '-NoProfile -ExecutionPolicy Bypass -File ' + (Quote-Argument $helperPath) +
        ' -TargetPid ' + $serverProcess.Id +
        ' -ResultFile ' + (Quote-Argument $helperResult))
    $helper.WaitForExit(15000) | Out-Null
    if (-not $helper.HasExited) { throw 'The Ctrl+C helper did not finish.' }
    if (-not (Test-Path -LiteralPath $helperResult -PathType Leaf)) { throw 'The Ctrl+C helper did not write its result.' }
    $result = Get-Content -LiteralPath $helperResult -Raw
    if ($result -notmatch 'attach=True' -or $result -notmatch 'send=True') {
        throw "The Ctrl+C helper could not deliver the event: $result"
    }
    Write-Host '  CTRL_C_EVENT delivered to the target console group' -ForegroundColor Green

    Wait-Until { $serverProcess.HasExited } 30 'The foreground server did not exit after Ctrl+C.'
    Wait-Until { -not (Test-PortOpen $port) } 10 "The listener remained open on port $port after Ctrl+C."
    Write-Host '  Ctrl+C: process exited and the port was released' -ForegroundColor Green
    Write-Host "PASS: Start-DevServer.ps1 exits on a real Ctrl+C ($Configuration)." -ForegroundColor Green
}
finally {
    $env:HARNESSHUB_DESKTOP_TOKEN_FILE = $previousTokenEnvironment
    if ($serverProcess -and -not $serverProcess.HasExited) {
        & taskkill.exe /PID $serverProcess.Id /T /F 2>$null | Out-Null
    }
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
