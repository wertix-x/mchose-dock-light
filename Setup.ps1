param([switch]$Uninstall, [switch]$ConsoleOnly, [switch]$Disable)

$ErrorActionPreference = 'Stop'
trap {
    if (-not $ConsoleOnly) {
        Add-Type -AssemblyName System.Windows.Forms
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message, 'MCHOSE Dock Light', 'OK', 'Error')
    }
    break
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Right-click Install.cmd or Uninstall.cmd and choose Run as administrator.'
}

$name = 'MchoseDockLight'
$folder = Join-Path $env:ProgramFiles 'MCHOSE Dock Light'
$exe = Join-Path $folder 'MchoseDockLight.exe'
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"

function Remove-DockService {
    $result = & sc.exe delete $name | Out-String
    $code = $LASTEXITCODE
    if ($code -notin 0, 1060, 1072) { throw $result.Trim() }

    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $entry = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (-not $entry) { return }
        $entry.Dispose()
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)

    throw 'Windows has not released the old service registration. Restart Windows, then run the installer again.'
}

$existing = Get-Service -Name $name -ErrorAction SilentlyContinue
$serviceExists = $null -ne $existing
if ($serviceExists) { $existing.Dispose() }

if ($Uninstall) {
    if ($serviceExists) {
        if (Test-Path -LiteralPath $serviceKey) { Stop-Service -Name $name }
        Remove-DockService
    }
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
    if ([Diagnostics.EventLog]::SourceExists($name)) { [Diagnostics.EventLog]::DeleteEventSource($name) }
    Write-Host 'MCHOSE Dock Light was uninstalled.'
    return
}

if ($Disable) {
    if ($serviceExists -and (Test-Path -LiteralPath $serviceKey)) {
        Set-Service -Name $name -StartupType Disabled
        $stopping = Get-Service -Name $name
        try {
            if ($stopping.Status -notin 'Stopped', 'StopPending') { $stopping.Stop() }
            $stopping.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(10))
        } finally {
            $stopping.Dispose()
        }
    }
    Write-Host 'MCHOSE Dock Light automation is disabled.'
    return
}

$source = Join-Path $PSScriptRoot 'MchoseDockLight.exe'
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "File not found: $source" }
if ($serviceExists -and -not (Test-Path -LiteralPath $serviceKey)) {
    # SCM can still list a service whose configuration has been removed from the registry.
    Remove-DockService
    $serviceExists = $false
}
if ($serviceExists) { Stop-Service -Name $name }
New-Item -ItemType Directory -Path $folder -Force | Out-Null
Copy-Item -LiteralPath $source -Destination $exe -Force

$shared = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey("Software\$name")
try {
    $permissions = $shared.GetAccessControl()
    $rights = [Security.AccessControl.RegistryRights]'ReadKey, SetValue'
    $sidTypes = @([Security.Principal.WellKnownSidType]::BuiltinUsersSid,
                  [Security.Principal.WellKnownSidType]::LocalServiceSid)
    foreach ($type in $sidTypes) {
        $sid = [Security.Principal.SecurityIdentifier]::new($type, $null)
        $permissions.AddAccessRule([Security.AccessControl.RegistryAccessRule]::new($sid, $rights,
            [Security.AccessControl.AccessControlType]::Allow))
    }
    $shared.SetAccessControl($permissions)
    $saved = Get-ItemPropertyValue "HKCU:\Software\$name" -Name Lighting -ErrorAction SilentlyContinue
    if ($null -ne $saved -or $null -eq $shared.GetValue('Lighting')) {
        if ($null -eq $saved) { $saved = 0xFFFFFF }
        $shared.SetValue('Lighting', $saved, 'DWord')
    }
    $shared.SetValue('Paused', 0, 'DWord')
} finally {
    $shared.Dispose()
}

if (-not $serviceExists) {
    $created = New-Service -Name $name -BinaryPathName ('"{0}" service' -f $exe) `
        -DisplayName 'MCHOSE Dock Light' -StartupType Manual
    $created.Dispose()
}
$result = & sc.exe config $name obj= 'NT AUTHORITY\LocalService' start= auto | Out-String
if ($LASTEXITCODE -ne 0) { throw $result.Trim() }
if (-not [Diagnostics.EventLog]::SourceExists($name)) {
    [Diagnostics.EventLog]::CreateEventSource($name, 'Application')
}
$result = & sc.exe start $name | Out-String
if ($LASTEXITCODE -ne 0) { throw $result.Trim() }
$installed = Get-Service -Name $name
try {
    $installed.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(10))
} finally {
    $installed.Dispose()
}
Write-Host 'MCHOSE Dock Light is installed and running.'
