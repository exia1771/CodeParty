[CmdletBinding()]
param(
    [string] $Version = '1.0.0',
    [switch] $SelfContained,
    [switch] $SkipPublish,
    [string] $PublishDirectory,
    [string] $OutputDirectory,
    [string] $UpdateChannel = 'stable',
    [string] $UpdateSourceDirectory,
    [string] $MinimumSupportedVersion,
    [string] $ReleaseNotesFile,
    [switch] $SkipUpdateManifest
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $flavor = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
    $PublishDirectory = Join-Path $repositoryRoot "artifacts\publish\win-x64-$flavor"
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot 'artifacts\installer'
}

if ([string]::IsNullOrWhiteSpace($UpdateSourceDirectory)) {
    $UpdateSourceDirectory = Join-Path $repositoryRoot "artifacts\updates\$UpdateChannel"
}

if (-not [IO.Path]::IsPathRooted($PublishDirectory)) {
    $PublishDirectory = Join-Path $repositoryRoot $PublishDirectory
}
$PublishDirectory = [IO.Path]::GetFullPath($PublishDirectory)

if (-not [IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot $OutputDirectory
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)

if (-not [IO.Path]::IsPathRooted($UpdateSourceDirectory)) {
    $UpdateSourceDirectory = Join-Path $repositoryRoot $UpdateSourceDirectory
}
$UpdateSourceDirectory = [IO.Path]::GetFullPath($UpdateSourceDirectory)
if ($UpdateSourceDirectory.TrimEnd('\') -eq $PublishDirectory.TrimEnd('\') -or
    $UpdateSourceDirectory.StartsWith($PublishDirectory.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Place the update source outside the publish directory.'
}

if (-not $SkipPublish) {
    & (Join-Path $PSScriptRoot 'Publish-Package.ps1') `
        -Version $Version `
        -SelfContained:$SelfContained `
        -OutputDirectory $PublishDirectory | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed with exit code $LASTEXITCODE."
    }
}

$hostExecutable = Join-Path $PublishDirectory 'HarnessHub.Host.exe'
if (-not (Test-Path -LiteralPath $hostExecutable -PathType Leaf)) {
    throw "Published host executable was not found: $hostExecutable"
}
$serviceExecutable = Join-Path $PublishDirectory 'service\HarnessHub.Service.exe'
if (-not (Test-Path -LiteralPath $serviceExecutable -PathType Leaf)) {
    throw 'The publish directory must include the independent service. Publish this version before building its installer.'
}

# -SkipPublish is useful for rebuilding an installer, but it must never pair new metadata
# with an older binary. Check the publish marker and both assemblies before compiling.
$buildInfoPath = Join-Path $PublishDirectory 'build-info.json'
if (-not (Test-Path -LiteralPath $buildInfoPath -PathType Leaf)) {
    throw "The publish directory has no build-info.json: $PublishDirectory"
}
$buildInfo = Get-Content -LiteralPath $buildInfoPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($buildInfo.version -ne $Version) {
    throw "Publish version mismatch: build-info.json says '$($buildInfo.version)', requested '$Version'."
}
if ($buildInfo.product -cne 'Code Party') {
    throw 'Rebuild the Code Party publish before creating a new installer.'
}
foreach ($executable in @($hostExecutable, $serviceExecutable)) {
    $productVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion
    if ($productVersion -ne $Version) {
        throw "Assembly version mismatch: '$executable' reports '$productVersion', requested '$Version'."
    }
}

$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }

$iscc = $isccCandidates | Select-Object -First 1
if (-not $iscc) {
    $isccCommand = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($isccCommand) {
        $iscc = $isccCommand.Source
    }
}
if (-not $iscc) {
    throw 'Inno Setup 6 was not found. Install it with: winget install --id JRSoftware.InnoSetup -e'
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$installerScript = Join-Path $repositoryRoot 'packaging\HarnessHub.iss'
$selfContainedValue = if ($SelfContained) { '1' } else { '0' }

Write-Host "Compiling installer with $iscc..." -ForegroundColor Cyan
& $iscc `
    /Qp `
    "/DAppVersion=$Version" `
    "/DSourceDir=$PublishDirectory" `
    "/DOutputDir=$OutputDirectory" `
    "/DSelfContained=$selfContainedValue" `
    $installerScript
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup failed with exit code $LASTEXITCODE."
}

$installer = Join-Path $OutputDirectory "HarnessHub-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
    throw "Installer output was not found: $installer"
}

if (-not $SkipUpdateManifest) {
    if ($UpdateChannel -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
        throw "UpdateChannel is invalid: $UpdateChannel"
    }

    $updatesDirectory = $UpdateSourceDirectory
    $packagesDirectory = Join-Path $updatesDirectory 'packages'
    New-Item -ItemType Directory -Path $packagesDirectory -Force | Out-Null
    $fileName = Split-Path -Leaf $installer
    $packagePath = Join-Path $packagesDirectory $fileName
    $sha256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    $packageSize = (Get-Item -LiteralPath $installer).Length
    if ($packageSize -gt 512MB) { throw 'The installer exceeds the supported update size of 512 MiB.' }

    # A versioned package is immutable. Reusing the same version with different bytes would
    # break resumable downloads that already hold a partial file, so fail instead of overwriting.
    if (Test-Path -LiteralPath $packagePath -PathType Leaf) {
        $existingHash = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $existingSize = (Get-Item -LiteralPath $packagePath).Length
        if ($existingHash -ne $sha256 -or $existingSize -ne $packageSize) {
            throw "Update package '$packagePath' already exists with different bytes (size $existingSize, sha256 $existingHash); refusing to overwrite an immutable version."
        }
    }
    else {
        $temporaryPackage = Join-Path $packagesDirectory ($fileName + '.' + [Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Copy-Item -LiteralPath $installer -Destination $temporaryPackage
            [IO.File]::Move($temporaryPackage, $packagePath)
        }
        finally {
            if (Test-Path -LiteralPath $temporaryPackage) {
                Remove-Item -LiteralPath $temporaryPackage -Force -ErrorAction SilentlyContinue
            }
        }
    }

    if ($ReleaseNotesFile) {
        if (-not [IO.Path]::IsPathRooted($ReleaseNotesFile)) {
            $ReleaseNotesFile = Join-Path $repositoryRoot $ReleaseNotesFile
        }
        if (-not (Test-Path -LiteralPath $ReleaseNotesFile -PathType Leaf)) {
            throw "Release notes file was not found: $ReleaseNotesFile"
        }
        $releaseNotes = [string](Get-Content -LiteralPath $ReleaseNotesFile -Raw -Encoding UTF8)
    }
    else {
        $releaseNotes = "HarnessHub $Version"
    }

    $manifest = [ordered]@{
        schema_version = 1
        product = 'Code Party'
        channel = $UpdateChannel
        version = $Version
        released_at = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
        release_notes = $releaseNotes
        package = [ordered]@{
            file_name = $fileName
            download_path = "/updates/packages/$fileName"
            sha256 = $sha256
            size_bytes = $packageSize
            content_type = 'application/vnd.microsoft.portable-executable'
            install = [ordered]@{
                kind = 'inno-setup'
                silent_arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS'
                requires_elevation = $true
                restart_application = $true
            }
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($MinimumSupportedVersion)) {
        $manifest.minimum_supported_version = $MinimumSupportedVersion
    }

    # Write the manifest beside the final name and swap it last, so a reader never sees a
    # manifest that points at a package which has not been written yet.
    $manifestPath = Join-Path $updatesDirectory 'latest.json'
    $temporaryManifest = Join-Path $updatesDirectory ("latest.json." + [Guid]::NewGuid().ToString('N') + '.tmp')
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    try {
        [IO.File]::WriteAllText($temporaryManifest, (ConvertTo-Json -InputObject $manifest -Depth 6), $utf8)
        if ([IO.File]::Exists($manifestPath)) {
            [IO.File]::Replace($temporaryManifest, $manifestPath, [NullString]::Value)
        }
        else {
            [IO.File]::Move($temporaryManifest, $manifestPath)
        }
    }
    finally {
        if (Test-Path -LiteralPath $temporaryManifest) {
            Remove-Item -LiteralPath $temporaryManifest -Force -ErrorAction SilentlyContinue
        }
    }
    Write-Host ("Update manifest: {0} (package {1:N1} MiB, sha256 {2})" -f $manifestPath, ($packageSize / 1MB), $sha256) -ForegroundColor Green
}

$size = (Get-Item -LiteralPath $installer).Length
Write-Host ("Installer: {0} ({1:N1} MiB)" -f $installer, ($size / 1MB)) -ForegroundColor Green
Write-Output $installer
