param(
    [int]$Port = 8787
)

# Opens the VDStream viewer port for:
#   1) Private/Domain networks (home WiFi / office LAN)
#   2) Public networks ONLY from the Windows Mobile Hotspot subnet (192.168.137.0/24)
# Run elevated (the .bat wrapper or the VDStream control panel handles elevation).
$ErrorActionPreference = 'Continue'

& netsh.exe advfirewall firewall delete rule "name=VDStream TCP $Port" | Out-Null
& netsh.exe advfirewall firewall delete rule "name=VDStream Hotspot TCP $Port" | Out-Null

& netsh.exe advfirewall firewall add rule "name=VDStream TCP $Port" dir=in action=allow protocol=TCP "localport=$Port" profile=private,domain | Out-Null
$privateExit = $LASTEXITCODE

& netsh.exe advfirewall firewall add rule "name=VDStream Hotspot TCP $Port" dir=in action=allow protocol=TCP "localport=$Port" remoteip=192.168.137.0/24 profile=public | Out-Null
$hotspotExit = $LASTEXITCODE

Write-Host "VDStream firewall rules updated for TCP ${Port}:"
Write-Host "  Private/Domain networks           : exit $privateExit"
Write-Host "  Public hotspot subnet 192.168.137.0/24 : exit $hotspotExit"
Start-Sleep -Seconds 2
