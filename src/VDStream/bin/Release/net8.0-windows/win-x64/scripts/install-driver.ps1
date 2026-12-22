param(
    [int]$Port = 8787
)

# VDStream - install the signed Parsec Virtual Display Driver (VDD) and allow the viewer port.
# The script asks for administrator rights by re-launching itself with UAC when needed.

$ErrorActionPreference = 'Stop'
$scriptPath = $MyInvocation.MyCommand.Path
$scriptDir = Split-Path -Parent $scriptPath

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-Administrator)) {
    Write-Host 'Requesting administrator rights (UAC)...'
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $scriptPath + '"'), '-Port', $Port)
    Start-Process -FilePath 'powershell.exe' -ArgumentList $argsList -Verb RunAs
    exit 0
}

Write-Host '============================================================'
Write-Host ' VDStream - virtual display driver setup'
Write-Host '============================================================'

try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch { }

$driverUrl = 'https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe'
$tempDir = Join-Path $env:TEMP 'VDStream'
if (-not (Test-Path $tempDir)) { New-Item -ItemType Directory -Path $tempDir -Force | Out-Null }
$installer = Join-Path $tempDir 'parsec-vdd-0.45.0.0.exe'

# Prefer a bundled copy next to the program (dist\driver\parsec-vdd-0.45.0.0.exe), then the script folder.
$candidates = @(
    (Join-Path (Split-Path -Parent $scriptDir) 'driver\parsec-vdd-0.45.0.0.exe'),
    (Join-Path $scriptDir 'parsec-vdd-0.45.0.0.exe')
)
$localCopy = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($localCopy) {
    Write-Host "Using bundled installer: $localCopy"
    Copy-Item -LiteralPath $localCopy -Destination $installer -Force
} else {
    Write-Host "Downloading official Parsec VDD 0.45 installer from $driverUrl ..."
    Invoke-WebRequest -Uri $driverUrl -OutFile $installer -UseBasicParsing
}

if (-not (Test-Path $installer) -or ((Get-Item $installer).Length -lt 100000)) {
    throw "The VDD installer is missing or incomplete: $installer"
}
Write-Host ("Installer size: {0:N0} bytes" -f (Get-Item $installer).Length)

Write-Host 'Running the silent installer (parsec-vdd-0.45.0.0.exe /S) ...'
$proc = Start-Process -FilePath $installer -ArgumentList '/S' -Wait -PassThru
Write-Host "Installer exit code: $($proc.ExitCode)"

# Wait for the "Parsec Virtual Display Adapter" device node to appear.
$device = $null
for ($i = 0; $i -lt 25; $i++) {
    try {
        $device = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.FriendlyName -like '*Parsec*' -or $_.InstanceId -like '*Parsec*' } |
            Select-Object -First 1
    } catch { }
    if ($device) { break }
    Start-Sleep -Milliseconds 800
}

if ($device) {
    Write-Host "Detected display device: $($device.FriendlyName) [$($device.Status)]"
    if ($device.Status -ne 'OK') {
        Write-Host 'NOTE: The driver is installed but not in OK state yet. A reboot may be required.'
    } else {
        Write-Host 'Virtual display driver is ready.'
    }
} else {
    Write-Warning 'The Parsec virtual display adapter was not detected after installation. Reboot Windows and try again.'
}

# Allow VDStream's viewing port on Private/Domain networks and on the PC hotspot subnet.
try {
    $fwScript = Join-Path $scriptDir 'allow-firewall.ps1'
    if (Test-Path $fwScript) {
        & $fwScript -Port $Port
    } else {
        Write-Warning 'allow-firewall.ps1 was not found next to this script; skipping firewall rules.'
    }
} catch {
    Write-Warning "Could not add the firewall rules: $($_.Exception.Message)"
}

Write-Host ''
Write-Host 'Done. You can close this window and return to the VDStream control panel.'
Start-Sleep -Seconds 2
