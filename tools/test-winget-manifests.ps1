<#
.SYNOPSIS
    Generates winget manifests for a sample version and checks structure, required fields and values.

.DESCRIPTION
    Runs tools\new-winget-manifests.ps1 into a temporary folder (with and without a ProductCode), checks the three
    files line by line (no YAML module needed, so it works in Windows PowerShell 5.1 and pwsh) and, when winget
    is installed, runs `winget validate --manifest` on them (reads local files only). Exits 1 on any failure.

.EXAMPLE
    powershell -File tools\test-winget-manifests.ps1
#>
$ErrorActionPreference = 'Continue'
$PSNativeCommandUseErrorActionPreference = $false

$version = '9.8.7'
$sha = ('0123456789abcdef' * 4)
$product = '{7B1E4C0A-3D52-4F8E-9A61-0C2D5E7F8A90}'
$failures = New-Object System.Collections.Generic.List[string]
function Check([bool] $Condition, [string] $Message) { if (-not $Condition) { $failures.Add($Message) } }

$work = Join-Path ([System.IO.Path]::GetTempPath()) ('doorman-winget-' + [guid]::NewGuid().ToString('N'))
try {
    foreach ($withProduct in @($false, $true)) {
        $dir = Join-Path $work "p$([int]$withProduct)"
        $extra = @{}
        if ($withProduct) { $extra.ProductCode = $product.ToLowerInvariant() }
        & (Join-Path $PSScriptRoot 'new-winget-manifests.ps1') -Version "v$version" -Sha256 $sha -ReleaseDate 2026-01-02 -OutputDirectory $dir @extra | Out-Null
        Check ($LASTEXITCODE -eq 0) 'the generator failed'

        $id = 'mrcsmcl.Doorman'
        $names = @("$id.yaml", "$id.installer.yaml", "$id.locale.en-US.yaml", "$id.locale.pt-BR.yaml")
        $text = @{}
        foreach ($n in $names) {
            $path = Join-Path $dir $n
            Check (Test-Path $path) "$n was not generated"
            if (-not (Test-Path $path)) { continue }
            $bytes = [System.IO.File]::ReadAllBytes($path)
            Check (-not ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB)) "$n must be UTF-8 without BOM"
            $text[$n] = [System.Text.Encoding]::UTF8.GetString($bytes)
            Check ($text[$n] -notmatch "[^\r]\n") "$n must use CRLF"
            Check ($text[$n] -notmatch "`t") "$n must not contain tabs"
        }
        if ($failures.Count -gt 0) { continue }

        function Has([string] $File, [string] $Pattern, [string] $What) {
            Check ([regex]::IsMatch($text[$File], $Pattern, 'Multiline')) "$File : missing or wrong $What"
        }
        $v = $text["$id.yaml"]
        Has "$id.yaml" "^PackageIdentifier: $([regex]::Escape($id))\r?$" 'PackageIdentifier'
        Has "$id.yaml" "^PackageVersion: $version\r?$" 'PackageVersion'
        Has "$id.yaml" '^DefaultLocale: en-US\r?$' 'DefaultLocale'
        Has "$id.yaml" '^ManifestType: version\r?$' 'ManifestType'
        Has "$id.yaml" '^ManifestVersion: \d+\.\d+\.\d+\r?$' 'ManifestVersion'

        $i = "$id.installer.yaml"
        Has $i "^PackageIdentifier: $([regex]::Escape($id))\r?$" 'PackageIdentifier'
        Has $i "^PackageVersion: $version\r?$" 'PackageVersion'
        Has $i '^InstallerType: msi\r?$' 'InstallerType'
        Has $i '^Scope: user\r?$' 'Scope'
        Has $i '^Installers:\r?$' 'Installers'
        Has $i '^- Architecture: x64\r?$' 'Architecture'
        Has $i "^  InstallerUrl: https://github\.com/mrcsmcl/doorman/releases/download/v$([regex]::Escape($version))/Doorman-$([regex]::Escape($version))\.msi\r?$" 'InstallerUrl'
        Has $i "^  InstallerSha256: $($sha.ToUpperInvariant())\r?$" 'InstallerSha256 (64 upper-case hex)'
        Has $i '^ReleaseDate: 2026-01-02\r?$' 'ReleaseDate'
        Has $i '^ManifestType: installer\r?$' 'ManifestType'
        Has $i '^ManifestVersion: \d+\.\d+\.\d+\r?$' 'ManifestVersion'
        if ($withProduct) { Has $i "^  ProductCode: '$([regex]::Escape($product))'\r?$" 'ProductCode (upper-case, braces)' }
        else { Check ($text[$i] -notmatch 'ProductCode') "$i : ProductCode must be absent when not given" }

        $l = "$id.locale.en-US.yaml"
        foreach ($key in 'PackageIdentifier', 'PackageVersion', 'PackageLocale', 'Publisher', 'PackageName', 'License', 'ShortDescription') {
            Has $l "^${key}: \S.*$" $key
        }
        Has $l '^PackageLocale: en-US\r?$' 'PackageLocale'
        Has $l '^Tags:\r?\n(- [a-z0-9-]+\r?\n)+' 'Tags'
        Has $l '^ManifestType: defaultLocale\r?$' 'ManifestType'
        Has $l '^ManifestVersion: \d+\.\d+\.\d+\r?$' 'ManifestVersion'

        $p = "$id.locale.pt-BR.yaml"
        foreach ($key in 'PackageIdentifier', 'PackageVersion', 'Publisher', 'PackageName', 'License', 'ShortDescription', 'Description') {
            Has $p "^${key}: \S.*$" $key
        }
        Has $p '^PackageLocale: pt-BR\r?$' 'PackageLocale'
        Has $p '^Tags:\r?\n(- [a-z0-9-]+\r?\n)+' 'Tags'
        Has $p '^ManifestType: locale\r?$' 'ManifestType'
        Has $p '^ManifestVersion: \d+\.\d+\.\d+\r?$' 'ManifestVersion'

        $versions = $names | ForEach-Object { [regex]::Match($text[$_], '(?m)^ManifestVersion: (\S+)').Groups[1].Value } | Select-Object -Unique
        Check (@($versions).Count -eq 1) 'the four manifests must share one ManifestVersion'

        $winget = Get-Command winget -ErrorAction SilentlyContinue
        if ($winget) {
            $out = & winget validate --manifest $dir 2>&1 | Out-String
            Check ($LASTEXITCODE -eq 0) "winget validate failed: $out"
        } else {
            Write-Host 'winget not found: skipping winget validate'
        }
    }
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { [Console]::Error.WriteLine("FAIL: $_") }
    exit 1
}
Write-Host 'winget manifests OK'
exit 0
