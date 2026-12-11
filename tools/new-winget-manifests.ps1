<#
.SYNOPSIS
    Generates the four winget manifests (version, installer, defaultLocale) plus a pt-BR locale of one Doorman release.

.DESCRIPTION
    Writes <PackageIdentifier>.yaml, .installer.yaml, .locale.en-US.yaml (default) and .locale.pt-BR.yaml
    to -OutputDirectory (the flat folder layout `winget validate --manifest` and `wingetcreate submit` expect).
    The package identifier is defined once, as the default of -PackageIdentifier. Nothing is submitted anywhere.
    -InstallerUrl defaults to the GitHub release asset of -Repository for -Version. The SHA-256 comes from
    -Sha256 or, when omitted, from the first token of the release's Doorman-<version>.msi.sha256 file (-Sha256File).

.EXAMPLE
    powershell -File tools\new-winget-manifests.ps1 -Version 0.2.1 -Sha256 <64 hex> -OutputDirectory C:\Temp\winget
    powershell -File tools\new-winget-manifests.ps1 -Version 0.2.1 -Sha256File artifacts\installer\Doorman-0.2.1.msi.sha256 -ProductCode '{GUID}'
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $InstallerUrl,
    [string] $Sha256,
    [string] $Sha256File,
    [string] $OutputDirectory,
    [string] $ProductCode,
    [string] $ReleaseDate = ([DateTime]::UtcNow.ToString('yyyy-MM-dd')),
    [string] $Repository = 'mrcsmcl/doorman',
    # The only place that defines the winget identifier (Publisher.Package).
    [string] $PackageIdentifier = 'mrcsmcl.Doorman',
    [string] $License = 'Proprietary'
)

# Failures are reported with throw/exit codes below; the Actions pwsh wrapper sets 'Stop'.
$ErrorActionPreference = 'Continue'
$PSNativeCommandUseErrorActionPreference = $false

function Fail([string] $Message) {
    [Console]::Error.WriteLine($Message)
    exit 1
}

$Version = $Version.Trim().TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') { Fail "Version '$Version' must have 3 numbers (e.g. 0.2.1)." }
if ($Repository -notmatch '^[\w.-]+/[\w.-]+$') { Fail "Repository '$Repository' must be owner/repo." }
if ($PackageIdentifier -notmatch '^[^\.\s\\/:*?"<>|\x01-\x1f]{1,32}(\.[^\.\s\\/:*?"<>|\x01-\x1f]{1,32}){1,7}$') {
    Fail "PackageIdentifier '$PackageIdentifier' must look like Publisher.Package."
}
if ($ReleaseDate -notmatch '^\d{4}-\d{2}-\d{2}$') { Fail "ReleaseDate '$ReleaseDate' must be yyyy-MM-dd." }
if (-not $InstallerUrl) { $InstallerUrl = "https://github.com/$Repository/releases/download/v$Version/Doorman-$Version.msi" }
if ($InstallerUrl -notmatch '^https://\S+$') { Fail "InstallerUrl '$InstallerUrl' must be an https URL." }

if (-not $Sha256 -and $Sha256File) {
    if (-not (Test-Path -LiteralPath $Sha256File)) { Fail "Sha256File '$Sha256File' not found." }
    $first = (Get-Content -LiteralPath $Sha256File -TotalCount 1)
    if ($first) { $Sha256 = ($first.Trim() -split '\s+')[0] }
}
if (-not $Sha256 -or $Sha256.Trim() -notmatch '^[0-9a-fA-F]{64}$') { Fail 'Sha256 must be 64 hex characters (use -Sha256 or -Sha256File).' }
$Sha256 = $Sha256.Trim().ToUpperInvariant()

if ($ProductCode) {
    $ProductCode = $ProductCode.Trim().ToUpperInvariant()
    if ($ProductCode -notmatch '^\{[0-9A-F]{8}-([0-9A-F]{4}-){3}[0-9A-F]{12}\}$') { Fail "ProductCode '$ProductCode' must be a GUID in braces." }
}

if (-not $OutputDirectory) { $OutputDirectory = Join-Path (Join-Path $PSScriptRoot '..\artifacts\winget') $Version }
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null

$schema = '1.10.0'
$schemaBase = "https://aka.ms/winget-manifest.{0}.$schema.schema.json"
$publisherUrl = 'https://github.com/' + $Repository.Split('/')[0]
$repoUrl = "https://github.com/$Repository"

$versionYaml = @"
# yaml-language-server: `$schema=$($schemaBase -f 'version')

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $schema
"@

$productLine = if ($ProductCode) { "  ProductCode: '$ProductCode'`n" } else { '' }
$installer = @"
# yaml-language-server: `$schema=$($schemaBase -f 'installer')

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
Platform:
- Windows.Desktop
MinimumOSVersion: 10.0.19041.0
InstallerType: msi
Scope: user
InstallModes:
- interactive
- silent
- silentWithProgress
UpgradeBehavior: install
ReleaseDate: $ReleaseDate
Installers:
- Architecture: x64
  InstallerUrl: $InstallerUrl
  InstallerSha256: $Sha256
$($productLine)ManifestType: installer
ManifestVersion: $schema
"@

$locale = @"
# yaml-language-server: `$schema=$($schemaBase -f 'defaultLocale')

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
PackageLocale: en-US
Publisher: $($Repository.Split('/')[0])
PublisherUrl: $publisherUrl
PublisherSupportUrl: $repoUrl/issues
PackageName: Doorman
PackageUrl: $repoUrl
License: $License
ShortDescription: Lets AI assistants query your databases over MCP without ever seeing the passwords.
Description: Doorman keeps the credentials of Oracle and SQL Server databases and lets any MCP-compatible AI assistant query them without receiving the password. The AI only sees tools; Doorman opens the connection, applies per-connection rules, asks for approval when configured and records every request.
Moniker: doorman
Tags:
- ai
- credentials
- database
- mcp
- oracle
- sql-server
ReleaseNotesUrl: $repoUrl/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: $schema
"@

$localePt = @"
# yaml-language-server: `$schema=$($schemaBase -f 'locale')

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
PackageLocale: pt-BR
Publisher: $($Repository.Split('/')[0])
PublisherUrl: $publisherUrl
PublisherSupportUrl: $repoUrl/issues
PackageName: Doorman
PackageUrl: $repoUrl
License: $License
ShortDescription: Deixa assistentes de IA consultarem seus bancos de dados via MCP sem nunca ver as senhas.
Description: O Doorman guarda as credenciais de bancos Oracle e SQL Server e deixa qualquer assistente de IA compatível com MCP consultá-los sem receber a senha. A IA só enxerga ferramentas; o Doorman abre a conexão, aplica as regras de cada conexão, pede aprovação quando configurado e registra cada pedido.
Tags:
- banco-de-dados
- credenciais
- ia
- mcp
- oracle
- sql-server
ReleaseNotesUrl: $repoUrl/releases/tag/v$Version
ManifestType: locale
ManifestVersion: $schema
"@

$utf8 = New-Object System.Text.UTF8Encoding($false)
$files = [ordered]@{
    "$PackageIdentifier.yaml"                = $versionYaml
    "$PackageIdentifier.installer.yaml"      = $installer
    "$PackageIdentifier.locale.en-US.yaml"   = $locale
    "$PackageIdentifier.locale.pt-BR.yaml"   = $localePt
}
foreach ($name in $files.Keys) {
    $text = ($files[$name] -replace "`r`n", "`n").TrimEnd() -replace "`n", "`r`n"
    [System.IO.File]::WriteAllText((Join-Path $OutputDirectory $name), $text + "`r`n", $utf8)
}
Write-Host "winget manifests for $PackageIdentifier $Version written to $OutputDirectory"
exit 0
