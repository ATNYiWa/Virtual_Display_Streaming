param(
    [string]$Configuration = 'Release'
)

# Builds a self-contained single-file Windows x64 release into .\dist.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$proj = Join-Path $root 'src\VDStream\VDStream.csproj'
$dist = Join-Path $root 'dist'

$dotnet = $null
$cmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmd) { $dotnet = $cmd.Source }
if (-not $dotnet) {
    $local = Join-Path $env:USERPROFILE '.dotnet-sdk\dotnet.exe'
    if (Test-Path $local) { $dotnet = $local }
}
if (-not $dotnet) {
    throw 'The .NET SDK was not found. Install the .NET 8 SDK from https://dotnet.microsoft.com/download and try again.'
}

Write-Host "Using dotnet: $dotnet"
& $dotnet publish $proj -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:DebugSymbols=false -o $dist
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $dist -Force -ErrorAction SilentlyContinue
Copy-Item -LiteralPath (Join-Path $root 'start.bat') -Destination $dist -Force -ErrorAction SilentlyContinue
Write-Host "Published to $dist"
