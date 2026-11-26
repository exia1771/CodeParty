namespace HarnessHub.Client.Data.Updates;

/// <summary>Windows PowerShell runs the staged transaction after the owner's executable is unlocked.</summary>
internal static class PortableUpdateScript
{
    internal const string Functions = """
function Test-PortableItem {
    param([string] $Path, [bool] $Directory, [bool] $Required = $false)
    try {
        $attributes = [System.IO.File]::GetAttributes($Path)
    } catch {
        if (-not $Required -and ($_.Exception.InnerException -is [System.IO.FileNotFoundException] -or
            $_.Exception.InnerException -is [System.IO.DirectoryNotFoundException])) {
            return $false
        }
        throw
    }
    if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or
        ((($attributes -band [System.IO.FileAttributes]::Directory) -ne 0) -ne $Directory)) {
        throw '便携安装目录中存在路径冲突或链接，无法安全更换文件。'
    }
    if (-not $Directory -and ($attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0) {
        throw '便携安装目录中有只读的客户端文件，无法更换。'
    }
    return $true
}

function Get-PortableRoots {
    $exe = [System.IO.Path]::GetFullPath([string]$cfg.fallback_exe_path)
    $install = [System.IO.Path]::GetDirectoryName($exe)
    $stage = [System.IO.Path]::GetFullPath([string]$cfg.portable_directory)
    if ([System.IO.Path]::GetFileName($exe) -ne 'HarnessHub.Host.exe' -or
        [System.IO.Path]::GetDirectoryName($stage) -ne $install -or
        [System.IO.Path]::GetFileName($stage) -notmatch '^\.harnesshub-update-[0-9a-f]{32}$') {
        throw '便携更新暂存目录与当前客户端目录不匹配。'
    }
    for ($path = $install; $path; $path = [System.IO.Path]::GetDirectoryName($path)) {
        $null = Test-PortableItem $path $true $true
    }
    $null = Test-PortableItem $stage $true $true
    $source = Join-Path $stage 'new'
    $backup = Join-Path $stage 'backup'
    $null = Test-PortableItem $source $true $true
    $null = Test-PortableItem $backup $true $true
    return @{ Install = $install; Stage = $stage; Source = $source; Backup = $backup }
}

function Get-PortableOperations {
    param($Roots)
    $null = Test-PortableItem ([string]$cfg.fallback_exe_path) $false $true
    foreach ($file in $cfg.portable_files) {
        $relative = [string]$file.relative_path
        if ($relative -notmatch '^(?:[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*$') {
            throw '便携更新的暂存文件路径无效。'
        }
        $source = Join-Path $Roots.Source $relative
        $target = Join-Path $Roots.Install $relative
        $backup = Join-Path $Roots.Backup $relative
        $sourceFolder = Split-Path -Parent $source
        $targetFolder = Split-Path -Parent $target
        $backupFolder = Split-Path -Parent $backup
        $null = Test-PortableItem $sourceFolder $true $true
        $null = Test-PortableItem $source $false $true
        $null = Test-PortableItem $targetFolder $true
        $null = Test-PortableItem $target $false
        $null = Test-PortableItem $backupFolder $true
        if (Test-PortableItem $backup $false) { throw '便携更新的备份路径已存在。' }
        [PSCustomObject]@{
            Source = $source; SourceFolder = $sourceFolder
            Target = $target; TargetFolder = $targetFolder
            Backup = $backup; BackupFolder = $backupFolder
            Hash = [string]$file.sha256; Size = [long]$file.size_bytes
            CreatedFile = $false
        }
    }
}

function Remove-PortableStage {
    # Only the transaction's unique direct child of the installation may be removed.
    try {
        $roots = Get-PortableRoots
        [System.IO.Directory]::Delete($roots.Stage, $true)
    } catch { }
}

function Invoke-PortableUpdate {
    $attempted = [System.Collections.Generic.List[object]]::new()
    $createdFolders = [System.Collections.Generic.List[string]]::new()
    try {
        $roots = Get-PortableRoots
        $operations = @(Get-PortableOperations $roots)
        if ($operations.Count -eq 0) { throw '便携更新包没有可安装的文件。' }
        foreach ($operation in $operations) {
            if (-not (Test-InstallerPackage $operation.Source $operation.Size $operation.Hash)) {
                throw '便携更新暂存文件校验失败。'
            }
        }

        foreach ($operation in $operations) {
            $null = Test-PortableItem $operation.SourceFolder $true $true
            $null = Test-PortableItem $operation.Source $false $true
            if (-not (Test-PortableItem $operation.TargetFolder $true)) {
                [System.IO.Directory]::CreateDirectory($operation.TargetFolder) | Out-Null
                $createdFolders.Add($operation.TargetFolder)
            }
            if (-not (Test-PortableItem $operation.BackupFolder $true)) {
                [System.IO.Directory]::CreateDirectory($operation.BackupFolder) | Out-Null
            }
            if (Test-PortableItem $operation.Backup $false) { throw '便携更新的备份路径已存在。' }
            $replacesFile = Test-PortableItem $operation.Target $false
            $attempted.Add($operation)
            if ($replacesFile) {
                [System.IO.File]::Replace($operation.Source, $operation.Target, $operation.Backup, $true)
            } else {
                [System.IO.File]::Move($operation.Source, $operation.Target)
                $operation.CreatedFile = $true
            }
        }
    } catch {
        $failure = $_.Exception.Message
        $rollbackFailed = $false
        for ($index = $attempted.Count - 1; $index -ge 0; $index--) {
            $operation = $attempted[$index]
            try {
                $null = Test-PortableItem $operation.TargetFolder $true $true
                $null = Test-PortableItem $operation.BackupFolder $true $true
                if (Test-PortableItem $operation.Backup $false) {
                    if (Test-PortableItem $operation.Target $false) {
                        [System.IO.File]::Replace($operation.Backup, $operation.Target, [NullString]::Value, $true)
                    } else {
                        [System.IO.File]::Move($operation.Backup, $operation.Target)
                    }
                } elseif ($operation.CreatedFile -and (Test-PortableItem $operation.Target $false)) {
                    [System.IO.File]::Delete($operation.Target)
                }
            } catch {
                $rollbackFailed = $true
            }
        }
        for ($index = $createdFolders.Count - 1; $index -ge 0; $index--) {
            try {
                if (Test-PortableItem $createdFolders[$index] $true) {
                    [System.IO.Directory]::Delete($createdFolders[$index], $false)
                }
            } catch { }
        }
        if ($rollbackFailed) {
            Write-PendingState -Status 'failed' -ExitCode 1 -ErrorMessage "便携更新失败，部分旧文件未能恢复。备份位于 $($roots.Backup)。$failure"
            return 1
        }
        Remove-PortableStage
        try {
            Write-PendingState -Status 'failed' -ExitCode 1 -ErrorMessage "便携更新失败，已保留原版本。$failure"
        } finally {
            if ([bool]$cfg.restart_application) {
                Start-Client -ExePath ([string]$cfg.fallback_exe_path) -Args @('--open-updates')
            }
        }
        return 1
    }

    Remove-PortableStage
    try {
        Write-PendingState -Status 'succeeded' -ExitCode 0 -ErrorMessage $null
    } finally {
        if ([bool]$cfg.restart_application) {
            Start-Client -ExePath ([string]$cfg.fallback_exe_path) -Args @()
        }
    }
    return 0
}
""";
}
