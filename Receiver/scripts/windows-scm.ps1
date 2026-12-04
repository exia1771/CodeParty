param(
  [ValidateSet('install','start','stop','restart','status','remove','auto','manual')] [string]$Action,
  [ValidatePattern('^[a-z0-9-]+$')] [string]$Name,
  [string]$Node, [string]$Manager, [string]$Root, [string]$Target
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$service = Get-CimInstance Win32_Service -Filter "Name='$Name'"
# Paths are supplied as separate arguments. Windows paths cannot contain double quotes.
$instanceArgs = ' "' + $Root.TrimEnd('\') + ('\' * (2 * ($Root.Length - $Root.TrimEnd('\').Length))) + '" "' + $Target + '"'
$suffix = ' "' + $Manager + '"' + $instanceArgs
$previousManager = Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\windows-service.mjs'
$previousSuffix = ' "' + $previousManager + '"' + $instanceArgs
$usesPreviousPath = $service -and $service.PathName.EndsWith($previousSuffix, [StringComparison]::OrdinalIgnoreCase)
$account = 'NT SERVICE\' + $Name
if ($service -and ($service.StartName -ne $account -or (!$usesPreviousPath -and !$service.PathName.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)))) {
  throw "Another installation owns the system service $Name."
}
if ($Action -eq 'status') {
  if (!$service) { '{"active":"inactive","sub":"not-installed","autostart":false}'; return }
  $active = switch ($service.State) {
    'Running' { 'active' } 'Start Pending' { 'activating' } 'Stop Pending' { 'deactivating' } 'Stopped' { 'inactive' } default { 'unknown' }
  }
  $startedAt = $null
  if ($service.ProcessId) {
    try { $startedAt = (Get-Process -Id $service.ProcessId -ErrorAction Stop).StartTime.ToUniversalTime().ToString('o') } catch { $startedAt = $null }
  }
  @{ active=$active; sub=$service.State; autostart=($service.StartMode -eq 'Auto'); pid=$service.ProcessId; startedAt=$startedAt } | ConvertTo-Json -Compress
  return
}
if ($Action -in 'remove','stop' -and !$service) { return }
if ($Action -eq 'start' -and $service.State -eq 'Running') { return }
if ($Action -eq 'stop' -and $service.State -eq 'Stopped') { return }
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  # Keep the web UI and the account's Harness login at their original privilege.
  # Only this SCM operation runs elevated. Escape each literal separately.
  $items = @($PSCommandPath, $Action, $Name, $Node, $Manager, $Root, $Target)
  $quoted = ($items | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }) -join ' '
  $payload = "try { & $quoted; exit 0 } catch { exit 1 }"
  $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($payload))
  $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -WindowStyle Hidden -PassThru -Wait -ArgumentList @(
    '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-EncodedCommand',$encoded)
  if ($process.ExitCode -ne 0) { throw "Elevated service operation failed for $Name ($Action)." }
  return
}
function Check-Result($result) {
  if ($result.ReturnValue -ne 0) { throw "Windows Service Control Manager returned $($result.ReturnValue) for $Name ($Action)." }
}
if ($Action -eq 'install') {
  $source = Join-Path $PSScriptRoot 'ReceiverService.cs'
  $version = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.Substring(0,16)
  $directory = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'HarnessHub\Receiver'
  $hostFile = Join-Path $directory "ReceiverService-$version.exe"
  if (!(Test-Path -LiteralPath $hostFile)) {
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    $scratch = Join-Path $directory ([Guid]::NewGuid().ToString() + '.exe')
    try {
      $compiler = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'
      & $compiler /nologo /target:exe /reference:System.ServiceProcess.dll "/out:$scratch" $source
      if ($LASTEXITCODE -ne 0) { throw 'Failed to compile the Windows service host.' }
      if (!(Test-Path -LiteralPath $hostFile)) { Move-Item -LiteralPath $scratch -Destination $hostFile }
    } finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch } }
  }
  $image = '"' + $hostFile + '" "' + $Name + '" "' + $Node + '"' + $suffix
  if (!$service) {
    Check-Result (Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
      Name=$Name; DisplayName=$Name; PathName=$image; ServiceType=[byte]16; ErrorControl=[byte]1
      StartMode='Manual'; DesktopInteract=$false; StartName=$account
    })
  } elseif ($image -ne $service.PathName) {
    Stop-Service -Name $Name
    Check-Result (Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{PathName=$image})
  }
  return
}
if (!$service) {
  if ($Action -in 'remove','stop') { return }
  throw "System service $Name is missing. Install the receiver first."
}
if ($Action -in 'start','restart') {
  if ($usesPreviousPath) {
    if (!(Test-Path -LiteralPath $Manager -PathType Leaf)) { throw "Receiver manager is missing: $Manager" }
    $image = $service.PathName.Substring(0, $service.PathName.Length - $previousSuffix.Length) + $suffix
    Check-Result (Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{PathName=$image})
  }
  if ($Action -eq 'restart' -and $service.State -ne 'Stopped') { Stop-Service -Name $Name }
  Start-Service -Name $Name
  return
}
switch ($Action) {
  'stop'   { Stop-Service -Name $Name }
  'remove' { Stop-Service -Name $Name; Check-Result (Invoke-CimMethod -InputObject $service -MethodName Delete) }
  'auto'   { Set-Service -Name $Name -StartupType Automatic }
  'manual' { Set-Service -Name $Name -StartupType Manual }
}
