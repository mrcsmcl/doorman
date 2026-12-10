<#
.SYNOPSIS
    Publishes Doorman (app + stdio bridge) into one folder ready to copy, e.g. C:\Ferramentas\Doorman.

.DESCRIPTION
    - Doorman.exe: WinUI 3 app, self-contained (no .NET or Windows App SDK install needed).
    - Doorman.Bridge.exe: single-file, self-contained bridge for AI tools that only speak stdio.
    Publishing again into the same folder updates the binaries and never touches doorman.db or logs\.

.EXAMPLE
    powershell -File tools\publish.ps1
    powershell -File tools\publish.ps1 -Output C:\Ferramentas\Doorman
#>
param(
    [string] $Output = (Join-Path $PSScriptRoot '..\publish\Doorman'),
    [ValidateSet('Release', 'Debug')] [string] $Configuration = 'Release',
    [string] $Version,
    [string] $Repository
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$Output = [System.IO.Path]::GetFullPath($Output)

$running = Get-Process Doorman -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($Output, [System.StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw "Doorman is running from $Output. Close it (tray icon > Sair) and run again."
}

New-Item -ItemType Directory -Force $Output | Out-Null
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# Optional MSBuild pass-through (used by tools\build-installer.ps1).
$extra = @()
if ($Version) { $extra += "-p:Version=$Version" }
if ($Repository) { $extra += "-p:DoormanRepository=$Repository" }

Write-Host "Publishing Doorman.exe ($Configuration) to $Output"
dotnet publish (Join-Path $root 'src\Doorman.App\Doorman.App.csproj') `
    -c $Configuration -r win-x64 --self-contained true -o $Output -v q -nologo @extra
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed for Doorman.App' }

Write-Host 'Publishing Doorman.Bridge.exe (single file)'
$bridgeTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("doorman-bridge-" + [guid]::NewGuid().ToString('N'))
try {
    dotnet publish (Join-Path $root 'src\Doorman.Bridge\Doorman.Bridge.csproj') `
        -c $Configuration -r win-x64 --self-contained true -o $bridgeTemp -v q -nologo `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true @extra
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed for Doorman.Bridge' }
    Copy-Item (Join-Path $bridgeTemp 'Doorman.Bridge.exe') $Output -Force
}
finally {
    Remove-Item -Recurse -Force $bridgeTemp -ErrorAction SilentlyContinue
}

$size = (Get-ChildItem $Output -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Done: {0} ({1:N0} MB)" -f $Output, $size)
Write-Host 'Data (doorman.db) and logs are created next to Doorman.exe on first run.'
