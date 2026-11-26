[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Version,
    [string] $Channel = 'stable',
    [string] $MinimumSupportedVersion,
    [string] $ReleaseNotesFile,
    [switch] $SelfContained,
    [switch] $SkipPublish,
    [string] $PublishDirectory,
    [string] $InstallerOutputDirectory,
    [string] $UpdateSourceDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($Version) -or $Version -notmatch '^[0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z.-]+)?$') {
    throw "Version must be a semantic version such as 1.0.1: '$Version'"
}

if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $flavor = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
    $PublishDirectory = Join-Path $repositoryRoot "artifacts\publish\win-x64-$flavor"
}
if ([string]::IsNullOrWhiteSpace($InstallerOutputDirectory)) {
    $InstallerOutputDirectory = Join-Path $repositoryRoot 'artifacts\installer'
}
if ([string]::IsNullOrWhiteSpace($UpdateSourceDirectory)) {
    $UpdateSourceDirectory = Join-Path $repositoryRoot "artifacts\updates\$Channel"
}

$installer = & (Join-Path $PSScriptRoot 'Build-Installer.ps1') `
    -Version $Version `
    -SelfContained:$SelfContained `
    -SkipPublish:$SkipPublish `
    -PublishDirectory $PublishDirectory `
    -OutputDirectory $InstallerOutputDirectory `
    -UpdateChannel $Channel `
    -UpdateSourceDirectory $UpdateSourceDirectory `
    -MinimumSupportedVersion $MinimumSupportedVersion `
    -ReleaseNotesFile $ReleaseNotesFile
$installer = @($installer) | Select-Object -Last 1
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
    throw "Installer output was not found: $installer"
}

$manifestPath = Join-Path $UpdateSourceDirectory 'latest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Update manifest was not generated: $manifestPath"
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.version -ne $Version) {
    throw "Manifest version mismatch: '$($manifest.version)', requested '$Version'."
}
if ($manifest.package.download_path -ne "/updates/packages/$($manifest.package.file_name)") {
    throw 'Manifest download_path is not the expected relative package route.'
}

$packagePath = Join-Path (Join-Path $UpdateSourceDirectory 'packages') $manifest.package.file_name
if (-not (Test-Path -LiteralPath $packagePath -PathType Leaf)) {
    throw "Update package was not found: $packagePath"
}
$actualSize = (Get-Item -LiteralPath $packagePath).Length
$actualSha256 = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualSize -ne [long]$manifest.package.size_bytes) {
    throw "Manifest size_bytes mismatch: '$($manifest.package.size_bytes)' vs '$actualSize'."
}
if ($actualSha256 -ne $manifest.package.sha256) {
    throw "Manifest sha256 mismatch: '$($manifest.package.sha256)' vs '$actualSha256'."
}

# The update source is already a self-contained upload folder: versioned packages plus the
# atomically replaced latest.json. Deploy it by copying this whole directory to <service>\updates.
Write-Host ("Update source: {0}" -f $UpdateSourceDirectory) -ForegroundColor Green
Write-Host ("Version: {0}; package: {1}; size: {2:N1} MiB; sha256: {3}" -f `
    $Version, $manifest.package.file_name, ($actualSize / 1MB), $actualSha256) -ForegroundColor Green
Write-Output $UpdateSourceDirectory
