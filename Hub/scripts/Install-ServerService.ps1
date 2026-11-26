#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ExecutablePath,
    [string] $DataDirectory = (Join-Path $env:ProgramData 'HarnessHub'),
    [string] $ServerUrl = 'http://127.0.0.1:5617',
    [switch] $Start
)

$ErrorActionPreference = 'Stop'
$ExecutablePath = (Resolve-Path -LiteralPath $ExecutablePath).Path
$DataDirectory = [IO.Path]::GetFullPath($DataDirectory)
if ([IO.Path]::GetFileName($ExecutablePath) -ne 'HarnessHub.Service.exe') { throw 'Specify the published HarnessHub.Service.exe.' }
if (Get-Service -Name HarnessHub -ErrorAction SilentlyContinue) { throw 'HarnessHub service already exists. Stop and uninstall it explicitly before changing its installation.' }
if ($ExecutablePath.Contains('"') -or $DataDirectory.Contains('"') -or $ServerUrl.Contains('"')) { throw 'Paths and URL may not contain double quotes.' }
if ([IO.Path]::GetPathRoot($DataDirectory).TrimEnd('\') -eq $DataDirectory.TrimEnd('\')) { throw 'The data directory must not be a drive root.' }

$directoryExisted = Test-Path -LiteralPath $DataDirectory
New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null
if (-not $directoryExisted) {
    # Service data and credentials are not readable by ordinary users. The desktop gets
    # its administrator credential from an administrator through its settings UI.
    & icacls.exe $DataDirectory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-19:(OI)(CI)M' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not secure the service data directory.' }
}
else {
    # Do not convert a broadly readable directory into a server store or silently rewrite
    # its ACL. Operators must select an already private directory for existing data.
    $directoryAcl = Get-Acl -LiteralPath $DataDirectory
    foreach ($rule in $directoryAcl.Access) {
        $sid = $rule.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value
        if ($rule.AccessControlType -eq 'Allow' -and $sid -in @('S-1-1-0', 'S-1-5-11', 'S-1-5-32-545') -and
            ($rule.FileSystemRights -band ([System.Security.AccessControl.FileSystemRights]::ReadData -bor [System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::ChangePermissions))) {
            throw 'The existing service data directory is accessible by ordinary users. Choose or explicitly secure a private data directory first.'
        }
    }
    & icacls.exe $DataDirectory /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant the service identity access to the existing data directory.' }
}
$existingToken = Join-Path $DataDirectory 'desktop-access-token'
if (Test-Path -LiteralPath $existingToken -PathType Leaf) {
    & icacls.exe $existingToken /grant '*S-1-5-19:R' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant the service identity access to the desktop credential.' }
}

$quotedDataDirectory = $DataDirectory -replace '(\\+)$', '$1$1'
$binaryPath = '"' + $ExecutablePath + '" --data-dir "' + $quotedDataDirectory + '" --urls "' + $ServerUrl + '"'
New-Service -Name HarnessHub -BinaryPathName $binaryPath -StartupType Manual -DisplayName 'HarnessHub Server' `
    -Description 'Persistent HarnessHub collaboration server. Desktop clients connect independently.' | Out-Null
# Use the structured New-Service parameter for the quoted binary path. Windows PowerShell
# 5.1's native argument binder would otherwise strip its embedded executable/path quotes.
& sc.exe config HarnessHub start= delayed-auto obj= 'NT AUTHORITY\LocalService' | Out-Null
if ($LASTEXITCODE -ne 0) {
    & sc.exe delete HarnessHub | Out-Null
    throw 'Could not configure the service identity; the stopped registration was removed.'
}
& sc.exe failure HarnessHub reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Write-Host "Registered HarnessHub service. Data: $DataDirectory"
Write-Host 'The client may be configured after the service starts. This script does not migrate existing data.'
if ($Start) { Start-Service -Name HarnessHub }
