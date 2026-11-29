[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Version,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z')]
    [string] $Channel = 'stable',
    [string] $MinimumSupportedVersion,
    [string] $ReleaseNotesFile,
    [string] $OutputDirectory,
    [string] $StageDirectory,
    [switch] $SkipPortable,
    [switch] $KeepStaging
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$product = 'Code Party'

if ([string]::IsNullOrWhiteSpace($Version) -or
    $Version -cnotmatch '\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?\z') {
    throw "Version must be a semantic version such as 1.0.3 or 1.0.3-rc.1: '$Version'"
}

$coreVersion = ($Version -split '-', 2)[0]
foreach ($part in $coreVersion.Split('.')) {
    if ([int]$part -gt 65534) {
        throw "Version numeric component '$part' exceeds 65534."
    }
}

$isPrerelease = $Version.Contains('-')
if ($isPrerelease -and -not $SkipPortable) {
    Write-Host "Pre-release '$Version': skipping portable ZIP (portable channel supports stable MAJOR.MINOR.PATCH only)." -ForegroundColor Yellow
    $SkipPortable = $true
}

function Resolve-HubPath([string] $Path) {
    if (-not [IO.Path]::IsPathRooted($Path)) {
        $Path = Join-Path $repositoryRoot $Path
    }
    return [IO.Path]::GetFullPath($Path)
}

function Assert-DedicatedDirectory([string] $Path, [string] $Label) {
    $resolvedRepo = [IO.Path]::GetFullPath($repositoryRoot).TrimEnd('\', '/')
    $resolved = $Path.TrimEnd('\', '/')
    if ([IO.Path]::GetPathRoot($Path).TrimEnd('\', '/') -eq $resolved -or
        $resolvedRepo.Equals($resolved, [StringComparison]::OrdinalIgnoreCase) -or
        $resolvedRepo.StartsWith($resolved + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "$Label must be a dedicated directory, not a drive root or repository ancestor: $Path"
    }
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot "artifacts\release\$Version"
}
$OutputDirectory = Resolve-HubPath $OutputDirectory
Assert-DedicatedDirectory $OutputDirectory 'OutputDirectory'

if ([string]::IsNullOrWhiteSpace($StageDirectory)) {
    $StageDirectory = Join-Path $repositoryRoot ("artifacts\release-stage\" + [Guid]::NewGuid().ToString('N'))
}
$StageDirectory = Resolve-HubPath $StageDirectory
Assert-DedicatedDirectory $StageDirectory 'StageDirectory'

if ($ReleaseNotesFile) {
    $ReleaseNotesFile = Resolve-HubPath $ReleaseNotesFile
    if (-not (Test-Path -LiteralPath $ReleaseNotesFile -PathType Leaf)) {
        throw "Release notes file was not found: $ReleaseNotesFile"
    }
}
else {
    $defaultNotes = Join-Path $repositoryRoot "docs\releases\$Version.md"
    if (Test-Path -LiteralPath $defaultNotes -PathType Leaf) {
        $ReleaseNotesFile = $defaultNotes
    }
}

$forbiddenFileNames = @(
    'desktop-access-token',
    'tenants.json',
    'server-instance.lock',
    'harnesshub.db',
    'update-preferences.json',
    'pending-install.json'
)
$forbiddenExtensions = @('.db', '.db-shm', '.db-wal', '.sqlite', '.sqlite-shm', '.sqlite-wal', '.key', '.pem', '.pfx', '.p12', '.env')

function Assert-CleanDirectoryTree([string] $RootPath, [string] $Label) {
    foreach ($dir in Get-ChildItem -LiteralPath $RootPath -Directory -Recurse -Force) {
        if ($dir.Name -ieq 'updates' -or $dir.Name -ieq 'tenants') {
            throw "$Label contains forbidden state directory: $($dir.FullName)"
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath $RootPath -File -Recurse -Force) {
        if ($forbiddenFileNames -icontains $file.Name -or $forbiddenExtensions -icontains $file.Extension) {
            throw "$Label contains forbidden credential or state file: $($file.FullName)"
        }
    }
}

$createdStage = $false
if (Test-Path -LiteralPath $OutputDirectory) {
    $marker = Join-Path $OutputDirectory 'SHA256SUMS.txt'
    if (@(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0 -and -not (Test-Path -LiteralPath $marker -PathType Leaf)) {
        throw "OutputDirectory '$OutputDirectory' is not empty and does not look like a release asset folder."
    }
    Remove-Item -LiteralPath $OutputDirectory -Recurse -Force
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $StageDirectory -Force | Out-Null
$createdStage = $true

try {
    $installerPublishDir = Join-Path $StageDirectory 'publish-installer'
    $installerBuildDir = Join-Path $StageDirectory 'installer'
    $updatesDir = Join-Path $StageDirectory 'updates'

    $updateArgs = @{
        Version = $Version
        Channel = $Channel
        SelfContained = $true
        PublishDirectory = $installerPublishDir
        InstallerOutputDirectory = $installerBuildDir
        UpdateSourceDirectory = $updatesDir
    }
    if ($MinimumSupportedVersion) { $updateArgs.MinimumSupportedVersion = $MinimumSupportedVersion }
    if ($ReleaseNotesFile) { $updateArgs.ReleaseNotesFile = $ReleaseNotesFile }

    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'Publish-Update.ps1') @updateArgs | Out-Null
    if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "Publish-Update.ps1 failed with exit code $LASTEXITCODE."
    }

    Assert-CleanDirectoryTree $installerPublishDir 'Installer publish output'

    $installerFileName = "HarnessHub-Setup-$Version.exe"
    $installerPackage = Join-Path (Join-Path $updatesDir 'packages') $installerFileName
    $installerManifestPath = Join-Path $updatesDir 'latest.json'
    if (-not (Test-Path -LiteralPath $installerPackage -PathType Leaf) -or
        -not (Test-Path -LiteralPath $installerManifestPath -PathType Leaf)) {
        throw 'Expected installer package or latest.json manifest was not produced.'
    }

    $installerManifest = Get-Content -LiteralPath $installerManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($installerManifest.product -cne $product -or
        $installerManifest.version -cne $Version -or
        $installerManifest.package.file_name -cne $installerFileName -or
        $installerManifest.package.install.kind -cne 'inno-setup' -or
        -not $installerManifest.package.install.requires_elevation) {
        throw 'Generated installer manifest failed release contract verification.'
    }

    Copy-Item -LiteralPath $installerPackage -Destination (Join-Path $OutputDirectory $installerFileName)
    Copy-Item -LiteralPath $installerManifestPath -Destination (Join-Path $OutputDirectory 'latest.json')

    if (-not $SkipPortable) {
        $portablePublishDir = Join-Path $StageDirectory 'publish-portable'
        $portableArgs = @{
            Version = $Version
            Channel = $Channel
            PublishDirectory = $portablePublishDir
            UpdateSourceDirectory = $updatesDir
        }
        if ($ReleaseNotesFile) { $portableArgs.ReleaseNotesFile = $ReleaseNotesFile }

        $global:LASTEXITCODE = 0
        & (Join-Path $PSScriptRoot 'Publish-PortableUpdate.ps1') @portableArgs | Out-Null
        if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) {
            throw "Publish-PortableUpdate.ps1 failed with exit code $LASTEXITCODE."
        }

        Assert-CleanDirectoryTree $portablePublishDir 'Portable publish output'

        $portableFileName = "HarnessHub-Portable-$Version-win-x64.zip"
        $portablePackage = Join-Path (Join-Path $updatesDir 'packages') $portableFileName
        $portableManifestPath = Join-Path (Join-Path $updatesDir 'portable') 'latest.json'
        if (-not (Test-Path -LiteralPath $portablePackage -PathType Leaf) -or
            -not (Test-Path -LiteralPath $portableManifestPath -PathType Leaf)) {
            throw 'Expected portable ZIP or portable/latest.json manifest was not produced.'
        }

        $portableManifest = Get-Content -LiteralPath $portableManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($portableManifest.product -cne $product -or
            $portableManifest.version -cne $Version -or
            $portableManifest.package.file_name -cne $portableFileName -or
            $portableManifest.package.install.kind -cne 'portable-zip' -or
            $portableManifest.package.install.requires_elevation) {
            throw 'Generated portable manifest failed release contract verification.'
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($portablePackage)
        try {
            $hasHost = $false
            $hasBuildInfo = $false
            foreach ($entry in $archive.Entries) {
                $entryName = $entry.FullName
                $leaf = Split-Path -Leaf $entryName
                if ($entryName -match '^updates/' -or $entryName -match '^service/' -or
                    $leaf -ilike 'HarnessHub.Service*' -or
                    ($forbiddenFileNames -icontains $leaf) -or
                    ($forbiddenExtensions -icontains ([IO.Path]::GetExtension($leaf)))) {
                    throw "Portable archive contains disallowed entry: $entryName"
                }
                if ($entryName -ceq 'HarnessHub.Host.exe') { $hasHost = $true }
                if ($entryName -ceq 'build-info.json') {
                    $hasBuildInfo = $true
                    $reader = New-Object IO.StreamReader($entry.Open(), [Text.Encoding]::UTF8)
                    try {
                        $zipBuildInfo = $reader.ReadToEnd() | ConvertFrom-Json
                    }
                    finally {
                        $reader.Dispose()
                    }
                    if ($zipBuildInfo.product -cne $product -or
                        $zipBuildInfo.version -cne $Version -or
                        $zipBuildInfo.update_mode -cne 'portable') {
                        throw 'Portable archive build-info.json failed verification.'
                    }
                }
            }
            if (-not $hasHost -or -not $hasBuildInfo) {
                throw 'Portable archive is missing HarnessHub.Host.exe or build-info.json.'
            }
        }
        finally {
            $archive.Dispose()
        }

        Copy-Item -LiteralPath $portablePackage -Destination (Join-Path $OutputDirectory $portableFileName)
        Copy-Item -LiteralPath $portableManifestPath -Destination (Join-Path $OutputDirectory 'portable-latest.json')
    }

    $checksumLines = Get-ChildItem -LiteralPath $OutputDirectory -File |
        Where-Object { $_.Name -cne 'SHA256SUMS.txt' } |
        Sort-Object Name |
        ForEach-Object {
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            "$hash  $($_.Name)"
        }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'SHA256SUMS.txt'), ($checksumLines -join "`n") + "`n", $utf8NoBom)

    Write-Host "Release assets ready in ${OutputDirectory}:" -ForegroundColor Green
    foreach ($line in $checksumLines) {
        Write-Host "  $line" -ForegroundColor Gray
    }
    Write-Output $OutputDirectory
}
finally {
    if ($createdStage -and -not $KeepStaging -and (Test-Path -LiteralPath $StageDirectory)) {
        Remove-Item -LiteralPath $StageDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}
