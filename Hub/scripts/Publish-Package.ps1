[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $Runtime = 'win-x64',
    [switch] $SelfContained,
    [switch] $DesktopOnly,
    [string] $Version = '1.0.0',
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $flavor = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
    if ($DesktopOnly) { $flavor += '-desktop' }
    $OutputDirectory = Join-Path $repositoryRoot "artifacts\publish\$Runtime-$flavor"
}

$project = Join-Path $repositoryRoot 'app\HarnessHub.Host\HarnessHub.Host.csproj'
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Host project was not found: $project"
}

$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$resolvedRepository = [IO.Path]::GetFullPath($repositoryRoot).TrimEnd('\')
$resolvedOutput = $OutputDirectory.TrimEnd('\')
if ([IO.Path]::GetPathRoot($OutputDirectory).TrimEnd('\') -eq $resolvedOutput -or
    $resolvedRepository -eq $resolvedOutput -or
    $resolvedRepository.StartsWith($resolvedOutput + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The publish output must be a dedicated directory, not a drive root or repository ancestor.'
}
if (Test-Path -LiteralPath $OutputDirectory) {
    if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory 'build-info.json') -PathType Leaf) -and
        @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0) {
        throw 'The output directory is not empty and has no HarnessHub build-info marker. Choose a dedicated publish directory.'
    }
    Remove-Item -LiteralPath $OutputDirectory -Recurse -Force
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
@{ product = 'Code Party'; status = 'publishing' } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'build-info.json') -Encoding UTF8
$selfContainedValue = if ($SelfContained) { 'true' } else { 'false' }
$versionOptions = @(
    "-p:Version=$Version"
    "-p:InformationalVersion=$Version"
    '-p:IncludeSourceRevisionInInformationalVersion=false'
    "-p:NuGetLockFilePath=obj/packages.$Runtime.lock.json"
)

Write-Host "Publishing $project ($Configuration, $Runtime, self-contained=$selfContainedValue)..." -ForegroundColor Cyan
& dotnet.exe publish $project `
    --configuration $Configuration `
    --runtime $Runtime `
    --self-contained $selfContainedValue `
    --output $OutputDirectory `
    @versionOptions `
    -p:PublishSingleFile=false `
    -p:PublishTrimmed=false `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$executable = Join-Path $OutputDirectory 'HarnessHub.Host.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Published host executable was not found: $executable"
}

$components = @('desktop-client')
if (-not $DesktopOnly) {
    $serviceProject = Join-Path $repositoryRoot 'app\HarnessHub.Service\HarnessHub.Service.csproj'
    $serviceDirectory = Join-Path $OutputDirectory 'service'
    & dotnet.exe publish $serviceProject `
        --configuration $Configuration `
        --runtime $Runtime `
        --self-contained $selfContainedValue `
        --output $serviceDirectory `
        @versionOptions `
        -p:PublishSingleFile=false `
        -p:PublishTrimmed=false `
        -p:DebugType=None `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "Server publish failed with exit code $LASTEXITCODE." }
    if (-not (Test-Path -LiteralPath (Join-Path $serviceDirectory 'HarnessHub.Service.exe') -PathType Leaf)) {
        throw 'Published server executable was not found.'
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-ServerService.ps1'), (Join-Path $PSScriptRoot 'Uninstall-ServerService.ps1') -Destination $serviceDirectory
    $components += 'independent-server'
}

$buildInfo = [ordered]@{
    product = 'Code Party'
    version = $Version
    configuration = $Configuration
    runtime = $Runtime
    self_contained = $SelfContained.IsPresent
    components = $components
    published_at_utc = (Get-Date).ToUniversalTime().ToString('o')
}
if ($DesktopOnly -and $Runtime -eq 'win-x64' -and $SelfContained) { $buildInfo.update_mode = 'portable' }
$buildInfo | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'build-info.json') -Encoding UTF8

$size = (Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("Published {0:N1} MiB to {1}" -f ($size / 1MB), $OutputDirectory) -ForegroundColor Green
Write-Output $OutputDirectory
