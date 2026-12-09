<#
.SYNOPSIS
    Builds Doorman-<version>.msi (per-user installer) and Doorman-<version>.msi.sha256.

.DESCRIPTION
    Publishes the app into a fresh temporary folder (tools\publish.ps1), builds installer\Doorman.Installer.wixproj
    and writes the MSI plus its checksum (sha256sum format) to -Output. The file names are a contract with
    src\Doorman.Updates\UpdateAssets.cs.

.EXAMPLE
    powershell -File tools\build-installer.ps1
    powershell -File tools\build-installer.ps1 -Version 0.2.0 -Repository owner/repo
#>
param(
    [string] $Version,
    [string] $Repository,
    [string] $Output = (Join-Path $PSScriptRoot '..\artifacts\installer')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$Output = [System.IO.Path]::GetFullPath($Output)

if (-not $Version) {
    $props = [xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)
    $Version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
}
$Version = $Version.Trim().TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version '$Version' must have 3 numbers (e.g. 0.2.0)."
}
if ($Repository -and $Repository -notmatch '^[\w.-]+/[\w.-]+$') {
    throw "Repository '$Repository' must be owner/repo."
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$publish = Join-Path ([System.IO.Path]::GetTempPath()) ("doorman-publish-" + [guid]::NewGuid().ToString('N'))
try {
    $publishArgs = @{ Output = $publish; Version = $Version }
    if ($Repository) { $publishArgs.Repository = $Repository }
    & (Join-Path $PSScriptRoot 'publish.ps1') @publishArgs
    if (-not (Test-Path (Join-Path $publish 'Doorman.exe'))) { throw 'Publish did not produce Doorman.exe.' }

    Write-Host "Building MSI $Version"
    $wixOut = Join-Path ([System.IO.Path]::GetTempPath()) ("doorman-wix-" + [guid]::NewGuid().ToString('N'))
    try {
        dotnet build (Join-Path $root 'installer\Doorman.Installer.wixproj') -c Release -nologo -v q `
            "-p:ProductVersion=$Version" "-p:PublishFolder=$publish" "-p:OutDir=$wixOut\" "-p:BaseIntermediateOutputPath=$wixOut\obj\"
        if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed for the installer' }

        $msiName = "Doorman-$Version.msi"
        $built = Get-ChildItem $wixOut -Recurse -Filter $msiName | Select-Object -First 1
        if (-not $built) { throw "$msiName was not produced." }

        New-Item -ItemType Directory -Force $Output | Out-Null
        $msi = Join-Path $Output $msiName
        Copy-Item $built.FullName $msi -Force

        $hash = (Get-FileHash $msi -Algorithm SHA256).Hash.ToLowerInvariant()
        $line = "$hash  $msiName"
        [System.IO.File]::WriteAllText("$msi.sha256", $line + "`n", (New-Object System.Text.UTF8Encoding($false)))
    }
    finally {
        Remove-Item -Recurse -Force $wixOut -ErrorAction SilentlyContinue
    }
}
finally {
    Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
}

Write-Host "MSI:      $msi"
Write-Host "Checksum: $msi.sha256"
