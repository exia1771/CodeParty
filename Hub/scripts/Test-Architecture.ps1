[CmdletBinding()]
param(
    [string] $Root = $(if ($PSScriptRoot) { Split-Path -Parent $PSScriptRoot } else { (Get-Location).Path })
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 runs on .NET Framework, which lacks Path.GetRelativePath.
function Get-RepositoryRelativePath {
    param(
        [Parameter(Mandatory = $true)] [string] $BasePath,
        [Parameter(Mandatory = $true)] [string] $TargetPath
    )

    $base = [IO.Path]::GetFullPath($BasePath).TrimEnd([char[]]@('\', '/'))
    $target = [IO.Path]::GetFullPath($TargetPath)
    $separator = [IO.Path]::DirectorySeparatorChar
    $baseWithSeparator = $base + $separator
    $comparison = if ($env:OS -eq 'Windows_NT') {
        [StringComparison]::OrdinalIgnoreCase
    }
    else {
        [StringComparison]::Ordinal
    }

    if (-not $target.StartsWith($baseWithSeparator, $comparison)) {
        throw "Path is outside the repository: $TargetPath"
    }

    return $target.Substring($baseWithSeparator.Length).Replace('\', '/')
}

$repositoryRoot = (Resolve-Path -LiteralPath $Root).Path
$scopeRules = @{
    client = @('client', 'shared')
    server = @('server', 'shared')
    shared = @('shared')
    app = @('app', 'client', 'server', 'shared')
    # Optional external receivers (docs/contracts/acp-participation.md C0-1/C0-2): Contracts only,
    # and nothing in the product may reference them.
    connectors = @('connectors', 'shared')
}
$layerRules = @{
    'HarnessHub.Domain' = @()
    'HarnessHub.Application' = @('HarnessHub.Domain', 'HarnessHub.Contracts')
    'HarnessHub.Infrastructure' = @('HarnessHub.Application', 'HarnessHub.Domain', 'HarnessHub.Contracts')
    'HarnessHub.Transports' = @('HarnessHub.Application', 'HarnessHub.Infrastructure', 'HarnessHub.Contracts')
    'HarnessHub.Host' = @('HarnessHub.Client', 'HarnessHub.Remote', 'HarnessHub.Contracts')
    'HarnessHub.Service' = @('HarnessHub.Transports', 'HarnessHub.Contracts')
}
# Prune generated/private directories before descending into them. Filtering files after
# -Recurse still opens ignored directories, including isolated integration-test data.
$projectFiles = @()
$directories = New-Object 'System.Collections.Generic.Stack[string]'
$directories.Push($repositoryRoot)
while ($directories.Count -gt 0) {
    $directory = $directories.Pop()
    $projectFiles += @(Get-ChildItem -LiteralPath $directory -Filter '*.csproj' -File)
    foreach ($child in Get-ChildItem -LiteralPath $directory -Directory -Force) {
        if ($child.Name -notin @('bin', 'obj', 'artifacts', '.git', '.worktrees', '.build-temp')) {
            $directories.Push($child.FullName)
        }
    }
}

if ($projectFiles.Count -eq 0) {
    throw 'No projects found.'
}

$projectCount = 0
$referenceCount = 0
foreach ($projectFile in $projectFiles) {
    $relativePath = Get-RepositoryRelativePath -BasePath $repositoryRoot -TargetPath $projectFile.FullName
    if ($relativePath -match '(^|/)\.worktrees/') {
        continue
    }

    $projectCount++
    $scope = $relativePath.Split('/')[0]
    if (-not $scopeRules.ContainsKey($scope)) {
        throw "Project outside an owned directory: $relativePath"
    }

    [xml] $projectXml = Get-Content -LiteralPath $projectFile.FullName -Raw
    if ($projectFile.BaseName -eq 'HarnessHub.Host' -and
        $projectXml.SelectSingleNode('//FrameworkReference[@Include="Microsoft.AspNetCore.App"]')) {
        throw "Desktop client must not host ASP.NET Core: $relativePath"
    }
    if ($projectFile.BaseName -eq 'HarnessHub.Service' -and
        ($projectXml.SelectSingleNode('//UseWPF[text()="true"]') -or
         $projectXml.SelectSingleNode('//UseWindowsForms[text()="true"]'))) {
        throw "Independent server must not load a desktop UI framework: $relativePath"
    }
    if ($scope -in @('server', 'shared', 'connectors')) {
        if ($projectXml.SelectSingleNode('//UseWPF[text()="true"]') -or
            $projectXml.SelectSingleNode('//TargetFramework[contains(text(), "windows")]')) {
            throw "Platform UI dependency in ${scope}: $relativePath"
        }
    }

    if ($scope -eq 'shared' -and $projectXml.SelectSingleNode('//FrameworkReference')) {
        throw "Shared contracts cannot reference platform frameworks: $relativePath"
    }

    # connectors/ may ship a standalone receiver tool; it is outside the Hub product and package.
    if ($scope -notin @('app', 'connectors') -and $relativePath -notmatch '/tests/' -and
        $projectXml.SelectSingleNode('//OutputType[text()="Exe" or text()="WinExe"]')) {
        throw "Product executable outside app/: $relativePath"
    }

    foreach ($reference in $projectXml.SelectNodes('//ProjectReference')) {
        $targetPath = [IO.Path]::GetFullPath((Join-Path $projectFile.DirectoryName $reference.Include))
        if (-not (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
            throw "Missing project reference in ${relativePath}: $($reference.Include)"
        }

        $targetRelativePath = Get-RepositoryRelativePath -BasePath $repositoryRoot -TargetPath $targetPath
        $targetScope = $targetRelativePath.Split('/')[0]
        if ($targetScope -notin $scopeRules[$scope]) {
            throw "Forbidden dependency: $relativePath -> $targetRelativePath"
        }

        if ($layerRules.ContainsKey($projectFile.BaseName)) {
            $targetName = [IO.Path]::GetFileNameWithoutExtension($targetPath)
            if ($targetName -notin $layerRules[$projectFile.BaseName]) {
                throw "Forbidden project layer dependency: $relativePath -> $targetRelativePath"
            }
        }

        $referenceCount++
    }
}

Write-Output "PASS: $projectCount projects, $referenceCount references; ownership and dependency boundaries are valid."
