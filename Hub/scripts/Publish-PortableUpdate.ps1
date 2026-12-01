[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Version,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z')]
    [string] $Channel = 'stable',
    [string] $ReleaseNotesFile,
    [switch] $SkipPublish,
    [switch] $PackageOnly,
    [string] $PublishDirectory,
    [string] $UpdateSourceDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$product = 'Code Party'

if ($Version -cnotmatch '\A(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?\z' -or
    @(($Version -split '-', 2)[0].Split('.') | Where-Object { [int]$_ -gt 65534 }).Count -gt 0 -or
    ($Version.Contains('-') -and -not $PackageOnly)) {
    throw 'Version must be a numeric MAJOR.MINOR.PATCH (prerelease suffix is supported for -PackageOnly), with components from 0 through 65534.'
}

function Resolve-ReleasePath([string] $Path) {
    if (-not [IO.Path]::IsPathRooted($Path)) { $Path = Join-Path $repositoryRoot $Path }
    return [IO.Path]::GetFullPath($Path)
}

if (-not $PublishDirectory) { $PublishDirectory = 'artifacts\publish\win-x64-self-contained-desktop' }
if (-not $UpdateSourceDirectory) { $UpdateSourceDirectory = "artifacts\updates\$Channel" }
$PublishDirectory = (Resolve-ReleasePath $PublishDirectory).TrimEnd([char[]]@('\', '/'))
$UpdateSourceDirectory = (Resolve-ReleasePath $UpdateSourceDirectory).TrimEnd([char[]]@('\', '/'))
$directoryComparison = [StringComparison]::OrdinalIgnoreCase
if ($UpdateSourceDirectory.Equals($PublishDirectory, $directoryComparison) -or
    $UpdateSourceDirectory.StartsWith($PublishDirectory + '\', $directoryComparison) -or
    $PublishDirectory.StartsWith($UpdateSourceDirectory + '\', $directoryComparison)) {
    throw 'Use separate directories for the desktop publish and update source.'
}

if (-not $SkipPublish) {
    & (Join-Path $PSScriptRoot 'Publish-Package.ps1') -Version $Version -SelfContained -DesktopOnly -OutputDirectory $PublishDirectory | Out-Null
}

$sourceDirectory = Get-Item -LiteralPath $PublishDirectory
if (-not $sourceDirectory.PSIsContainer -or ($sourceDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The desktop publish must be an ordinary directory.'
}
$requiredFiles = @(
    'HarnessHub.Host.exe', 'HarnessHub.Host.dll', 'HarnessHub.Client.dll',
    'HarnessHub.Host.deps.json', 'HarnessHub.Host.runtimeconfig.json', 'build-info.json'
)
foreach ($name in $requiredFiles) {
    $path = Join-Path $PublishDirectory $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or
        ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Required desktop publish file is missing: $name"
    }
}

$buildInfo = Get-Content -LiteralPath (Join-Path $PublishDirectory 'build-info.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($buildInfo.product -cne $product -or $buildInfo.version -cne $Version -or
    $buildInfo.runtime -cne 'win-x64' -or $buildInfo.self_contained -isnot [bool] -or -not $buildInfo.self_contained -or
    $buildInfo.components -cnotcontains 'desktop-client') {
    throw "The publish directory must contain a matching self-contained win-x64 desktop build of version $Version."
}
$executable = Join-Path $PublishDirectory 'HarnessHub.Host.exe'
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion -cne $Version) {
    throw "HarnessHub.Host.exe does not report version '$Version'."
}

$archiveBuildInfo = [ordered]@{
    product = $product
    version = $Version
    update_mode = 'portable'
    configuration = $buildInfo.configuration
    runtime = 'win-x64'
    self_contained = $true
    components = @('desktop-client')
    published_at_utc = $buildInfo.published_at_utc
}
if ($buildInfo.commit) { $archiveBuildInfo.commit = $buildInfo.commit }
$releaseNotes = if ($ReleaseNotesFile) {
    [string](Get-Content -LiteralPath (Resolve-ReleasePath $ReleaseNotesFile) -Raw -Encoding UTF8)
}
else {
    "HarnessHub $Version"
}
if ($releaseNotes.Length -gt 64KB) { throw 'Release notes exceed 64 Ki characters.' }

Add-Type -AssemblyName System.IO.Compression
$utf8 = New-Object System.Text.UTF8Encoding($false)
$entryTimestamp = [DateTimeOffset]'2000-01-01T00:00:00Z'

function Copy-PublishFileToZip($Archive, $File, [string] $EntryName) {
    if ($File.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "The desktop publish contains a linked file: $EntryName"
    }

    $entry = $Archive.CreateEntry($EntryName, [IO.Compression.CompressionLevel]::Optimal)
    $entry.LastWriteTime = $entryTimestamp
    $destination = $entry.Open()
    try {
        $source = [IO.File]::OpenRead($File.FullName)
        try { $source.CopyTo($destination) }
        finally { $source.Dispose() }
    }
    finally { $destination.Dispose() }
}

$packageName = "HarnessHub-Portable-$Version-win-x64.zip"
$packagesDirectory = Join-Path $UpdateSourceDirectory 'packages'
$manifestDirectory = Join-Path $UpdateSourceDirectory 'portable'
New-Item -ItemType Directory -Path $packagesDirectory, $manifestDirectory -Force | Out-Null
$packagePath = Join-Path $packagesDirectory $packageName
$temporaryPackage = Join-Path $packagesDirectory ($packageName + '.' + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    $zipFile = [IO.File]::Open($temporaryPackage, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $zip = New-Object System.IO.Compression.ZipArchive($zipFile, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            # Match the updater's allowlist. Service binaries, arbitrary directories and user data stay out.
            $rootFiles = Get-ChildItem -LiteralPath $PublishDirectory -File | Where-Object {
                ($_.Name -cne 'build-info.json' -and $requiredFiles -ccontains $_.Name) -or
                ($_.Extension -ieq '.dll' -and $_.Name -inotlike 'HarnessHub.Service*') -or
                $_.Name -ceq 'ThirdPartyNotices.txt'
            } | Sort-Object Name
            foreach ($file in $rootFiles) { Copy-PublishFileToZip $zip $file $file.Name }

            $cultureFolders = Get-ChildItem -LiteralPath $PublishDirectory -Directory | Where-Object {
                $_.Name -match '\A[a-z]{2,3}(?:-[a-z0-9]{2,8})*\z' -and
                -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
            } | Sort-Object Name
            foreach ($culture in $cultureFolders) {
                foreach ($file in (Get-ChildItem -LiteralPath $culture.FullName -File -Filter '*.resources.dll' | Sort-Object Name)) {
                    Copy-PublishFileToZip $zip $file "$($culture.Name)/$($file.Name)"
                }
            }

            $entry = $zip.CreateEntry('build-info.json')
            $entry.LastWriteTime = $entryTimestamp
            $metadata = $utf8.GetBytes((ConvertTo-Json -InputObject $archiveBuildInfo -Depth 4))
            $destination = $entry.Open()
            try { $destination.Write($metadata, 0, $metadata.Length) }
            finally { $destination.Dispose() }
        }
        finally { $zip.Dispose() }
    }
    finally { $zipFile.Dispose() }

    $packageSize = (Get-Item -LiteralPath $temporaryPackage).Length
    if ($packageSize -le 0 -or $packageSize -gt 512MB) { throw 'The portable update exceeds the supported package size of 512 MiB.' }
    $sha256 = (Get-FileHash -LiteralPath $temporaryPackage -Algorithm SHA256).Hash.ToLowerInvariant()
    if (-not [IO.File]::Exists($packagePath)) {
        try { [IO.File]::Move($temporaryPackage, $packagePath) }
        catch [IO.IOException] {
            if (-not [IO.File]::Exists($packagePath)) { throw }
        }
    }
    if (((Get-Item -LiteralPath $packagePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-Item -LiteralPath $packagePath).Length -ne $packageSize -or
        (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash -ine $sha256) {
        throw "A different update package already exists for version '$Version'. Publish with a new version."
    }
}
finally {
    if ([IO.File]::Exists($temporaryPackage)) { [IO.File]::Delete($temporaryPackage) }
}

if ($PackageOnly) {
    Write-Host "Portable ZIP (no stable update manifest): $packagePath"
    Write-Output $UpdateSourceDirectory
    return
}

$manifest = [ordered]@{
    schema_version = 1
    product = $product
    channel = $Channel
    version = $Version
    released_at = (Get-Date).ToUniversalTime().ToString('o')
    release_notes = $releaseNotes
    package = [ordered]@{
        file_name = $packageName
        download_path = "/updates/packages/$packageName"
        sha256 = $sha256
        size_bytes = $packageSize
        content_type = 'application/zip'
        install = [ordered]@{
            kind = 'portable-zip'
            requires_elevation = $false
            restart_application = $true
        }
    }
}
$manifestJson = ConvertTo-Json -InputObject $manifest -Depth 6
if ($utf8.GetByteCount($manifestJson) -gt 128KB) { throw 'The portable update manifest exceeds the size limit of 128 KiB.' }
$manifestPath = Join-Path $manifestDirectory 'latest.json'
$temporaryManifest = Join-Path $manifestDirectory ("latest.json." + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    # The package already exists so either manifest is valid throughout the replacement.
    [IO.File]::WriteAllText($temporaryManifest, $manifestJson, $utf8)
    if ([IO.File]::Exists($manifestPath)) { [IO.File]::Replace($temporaryManifest, $manifestPath, [NullString]::Value) }
    else { [IO.File]::Move($temporaryManifest, $manifestPath) }
}
finally {
    if ([IO.File]::Exists($temporaryManifest)) { [IO.File]::Delete($temporaryManifest) }
}

Write-Host ("Portable update manifest: {0} (package {1:N1} MiB, sha256 {2})" -f $manifestPath, ($packageSize / 1MB), $sha256) -ForegroundColor Green
Write-Output $UpdateSourceDirectory
