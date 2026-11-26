[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [ValidateSet('linux-x64')] [string] $Runtime = 'linux-x64',
    [switch] $FrameworkDependent,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repositoryRoot 'app\HarnessHub.Service\HarnessHub.Service.csproj'
$flavor = if ($FrameworkDependent) { 'framework-dependent' } else { 'self-contained' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repositoryRoot "artifacts\publish\$Runtime-service-$flavor" }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$resolvedRepository = [IO.Path]::GetFullPath($repositoryRoot).TrimEnd('\')
$resolvedOutput = $OutputDirectory.TrimEnd('\')
if ([IO.Path]::GetPathRoot($OutputDirectory).TrimEnd('\') -eq $resolvedOutput -or
    $resolvedRepository -eq $resolvedOutput -or
    $resolvedRepository.StartsWith($resolvedOutput + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Select a dedicated publish directory, not a drive root or repository ancestor.'
}
if (Test-Path -LiteralPath $OutputDirectory) {
    $marker = Join-Path $OutputDirectory 'build-info.json'
    if (@(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0) {
        if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) { throw 'The output directory contains unrelated files; choose a dedicated directory.' }
        $previous = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
        if ($previous.product -notin @('Code Party', 'HarnessHub') -or $previous.component -ne 'linux-server') {
            throw 'The existing directory is not a Linux server publish output.'
        }
    }
    Remove-Item -LiteralPath $OutputDirectory -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
@{ product = 'Code Party'; component = 'linux-server'; status = 'publishing' } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'build-info.json') -Encoding UTF8

# Publish only the platform-neutral server. Building HarnessHub.slnx for Linux would include WPF.
# Keep runtime-specific restore locks under each project's ignored obj directory.
# Publishing must not rewrite the normal source-controlled packages.lock.json files.
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
& dotnet.exe publish $project -c $Configuration -r $Runtime --self-contained $selfContained -o $OutputDirectory `
    -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false `
    "-p:NuGetLockFilePath=obj/packages.$Runtime.lock.json"
if ($LASTEXITCODE -ne 0) { throw "Linux server publish failed with exit code $LASTEXITCODE." }
if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory 'HarnessHub.Service') -PathType Leaf)) {
    throw 'The Linux service apphost was not published.'
}
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'packaging\linux\harnesshub-server.service'), (Join-Path $repositoryRoot 'packaging\linux\README.md') -Destination $OutputDirectory
$apphostMagic = @(Get-Content -LiteralPath (Join-Path $OutputDirectory 'HarnessHub.Service') -Encoding Byte -TotalCount 4)
if ($apphostMagic.Count -ne 4 -or $apphostMagic[0] -ne 127 -or $apphostMagic[1] -ne 69 -or $apphostMagic[2] -ne 76 -or $apphostMagic[3] -ne 70) {
    throw 'The published Linux apphost is not an ELF executable. Check for output filename collisions.'
}
@{
    product = 'Code Party'
    component = 'linux-server'
    runtime = $Runtime
    self_contained = -not $FrameworkDependent.IsPresent
    configuration = $Configuration
    published_at_utc = (Get-Date).ToUniversalTime().ToString('o')
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'build-info.json') -Encoding UTF8
Write-Host "Linux server published to $OutputDirectory. After copying to Linux, chmod 0755 HarnessHub.Service." -ForegroundColor Green
Write-Output $OutputDirectory
