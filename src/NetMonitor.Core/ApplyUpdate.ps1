# Replaces NetMonitor files directly. Written and started by NetMonitor itself.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$stage = $PSScriptRoot
$config = [IO.File]::ReadAllText((Join-Path $stage 'config.json')) | ConvertFrom-Json
$install = [string]$config.Install
$version = [string]$config.Version
$useService = [bool]$config.Service
$source = Join-Path $stage 'new'
$backup = Join-Path $stage 'backup'
$statusPath = Join-Path $stage 'status.txt'

function Set-Status([string]$state, [string]$message) {
    $temp = Join-Path $stage 'status.tmp'
    [IO.File]::WriteAllText($temp, $state + "`n" + $message, (New-Object System.Text.UTF8Encoding($false)))
    for ($i = 0; $i -lt 20; $i++) {
        try {
            if ([IO.File]::Exists($statusPath)) {
                [IO.File]::Replace($temp, $statusPath, [NullString]::Value)
            } else {
                [IO.File]::Move($temp, $statusPath)
            }
            return
        } catch {
            Start-Sleep -Milliseconds 100
        }
    }
    [IO.File]::WriteAllText($statusPath, $state + "`n" + $message, (New-Object System.Text.UTF8Encoding($false)))
}

function Stop-NetMonitor {
    Add-Type -AssemblyName System.ServiceProcess
    $service = New-Object System.ServiceProcess.ServiceController('NetMonitor')
    try {
        $service.Refresh()
        if ($service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            if ($service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::StopPending) {
                $service.Stop()
            }
            $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(45))
        }
    } finally {
        $service.Dispose()
    }
    # The service reports stopped just before its process exits.
    foreach ($p in [Diagnostics.Process]::GetProcessesByName('NetMonitor.Service')) {
        try {
            $path = $p.MainModule.FileName
            if ([string]::Equals($path, (Join-Path $install 'NetMonitor.Service.exe'), [StringComparison]::OrdinalIgnoreCase)) {
                [void]$p.WaitForExit(10000)
            }
        } catch {
        } finally {
            $p.Dispose()
        }
    }
}

function Start-NetMonitor {
    Add-Type -AssemblyName System.ServiceProcess
    $service = New-Object System.ServiceProcess.ServiceController('NetMonitor')
    try {
        $service.Refresh()
        if ($service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Running) {
            if ($service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::StartPending) {
                $service.Start()
            }
            $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(45))
        }
        Start-Sleep -Seconds 2
        $service.Refresh()
        if ($service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Running) {
            throw 'The NetMonitor service stopped after starting.'
        }
    } finally {
        $service.Dispose()
    }
}

function Get-Hash([string]$path) {
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return [BitConverter]::ToString($sha.ComputeHash($stream)) }
        finally { $sha.Dispose() }
    } finally {
        $stream.Dispose()
    }
}

function Move-WithRetry([string]$from, [string]$to) {
    for ($i = 0; ; $i++) {
        try {
            [IO.File]::Move($from, $to)
            return
        } catch {
            if ($i -ge 10) { throw }
            Start-Sleep -Milliseconds 300
        }
    }
}

$changes = New-Object System.Collections.ArrayList
$serviceTouched = $false
$success = $false
$failure = ''

try {
    Start-Sleep -Milliseconds 800
    [void][IO.Directory]::CreateDirectory($backup)

    $files = @([IO.Directory]::GetFiles($source, '*', [IO.SearchOption]::AllDirectories))
    foreach ($file in $files) {
        $relative = $file.Substring($source.TrimEnd('\').Length + 1)
        $target = Join-Path $install $relative
        $parent = [IO.Path]::GetDirectoryName($target)
        while ($parent -and $parent.Length -ge $install.TrimEnd('\').Length) {
            if ([IO.Directory]::Exists($parent) -and (([IO.File]::GetAttributes($parent) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
                throw "The installation folder contains a link: $parent"
            }
            if ([string]::Equals($parent.TrimEnd('\'), $install.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) { break }
            $parent = [IO.Path]::GetDirectoryName($parent)
        }
        if ([IO.File]::Exists($target) -and (([IO.File]::GetAttributes($target) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "The installation contains a linked file: $target"
        }
    }

    if ($useService) {
        $serviceTouched = $true
        Stop-NetMonitor
    }

    foreach ($file in $files) {
        $relative = $file.Substring($source.TrimEnd('\').Length + 1)
        $target = Join-Path $install $relative
        $saved = Join-Path $backup $relative
        $exists = [IO.File]::Exists($target)

        if ($exists -and (Get-Hash $file) -eq (Get-Hash $target)) {
            continue
        }

        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved))
        $change = @{ Target = $target; Saved = $saved; Moved = $false; Installed = $false }
        [void]$changes.Add($change)
        if ($exists) {
            # Windows allows a running executable or loaded library to be renamed.
            Move-WithRetry $target $saved
            $change.Moved = $true
        }
        # Copy so the new file inherits the installation folder's permissions.
        $change.Installed = $true
        [IO.File]::Copy($file, $target, $false)
    }

    if ($useService) {
        Start-NetMonitor
    }
    $success = $true
} catch {
    $failure = $_.Exception.Message
    $rollbackErrors = New-Object System.Collections.ArrayList
    if ($serviceTouched) {
        try { Stop-NetMonitor } catch { [void]$rollbackErrors.Add($_.Exception.Message) }
    }
    for ($i = $changes.Count - 1; $i -ge 0; $i--) {
        $change = $changes[$i]
        try {
            if ($change.Installed -and [IO.File]::Exists($change.Target)) {
                # Move aside in case the failed new version is still loaded.
                $discard = Join-Path $stage ('discard-' + $i)
                Move-WithRetry $change.Target $discard
            }
            if ($change.Moved) {
                Move-WithRetry $change.Saved $change.Target
            }
        } catch {
            [void]$rollbackErrors.Add($_.Exception.Message)
        }
    }
    if ($serviceTouched) {
        try { Start-NetMonitor } catch { [void]$rollbackErrors.Add($_.Exception.Message) }
    }
    if ($rollbackErrors.Count -gt 0) {
        $failure += ' Restoring the previous version also failed: ' + ($rollbackErrors -join '; ')
        [IO.File]::WriteAllText((Join-Path $stage 'keep'), 'rollback incomplete')
    }
}

if ($success) {
    if ($useService) {
        try {
            $keyPath = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{6C1F3B9E-4D2A-4E8B-9F0A-7B5D2C8E1A43}_is1'
            $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
            $key = $base.OpenSubKey($keyPath, $true)
            if ($null -ne $key) {
                try {
                    $location = [string]$key.GetValue('InstallLocation')
                    if ($location -and [string]::Equals($location.TrimEnd('\'), $install.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
                        $key.SetValue('DisplayVersion', $version)
                    }
                } finally { $key.Dispose() }
            }
            $base.Dispose()
        } catch {
        }
    }
    Set-Status 'success' "NetMonitor was updated to $version."
} else {
    Set-Status 'failed' $failure
}
