<#
.SYNOPSIS
    Checks that a commit on main can be released and prints its version.

.DESCRIPTION
    main only receives the merge of development. The commit must be a merge whose second parent is in
    development and whose content is exactly development's; the version comes from Directory.Build.props and
    must not have been released yet (no tag vX.Y.Z). In GitHub Actions the version also goes to GITHUB_OUTPUT.
    Exits with 1 and a message on stderr when the commit cannot be released.

.EXAMPLE
    powershell -File tools\check-release.ps1 -Commit HEAD -Development origin/development
#>
param(
    [string] $Commit = 'HEAD',
    [string] $Development = 'origin/development'
)

# Every failure is handled below through exit codes. The Actions pwsh wrapper sets 'Stop', and a missing tag
# (the normal case) must not end the script early.
$ErrorActionPreference = 'Continue'
$PSNativeCommandUseErrorActionPreference = $false

function Stop-Release([string] $Message) {
    [Console]::Error.WriteLine($Message)
    exit 1
}

$parents = @((git rev-list --parents -n 1 $Commit) -split ' ' | Where-Object { $_ })
if ($LASTEXITCODE -ne 0 -or $parents.Count -eq 0) {
    Stop-Release "Commit '$Commit' not found."
}
if ($parents.Count -ne 3) {
    Stop-Release "main only receives the merge of development: $($parents[0]) is not a merge commit."
}

$merged = $parents[2]
git merge-base --is-ancestor $merged $Development
if ($LASTEXITCODE -ne 0) {
    Stop-Release "main only receives the merge of development: $merged is not in $Development."
}

git diff --quiet $merged $Commit
if ($LASTEXITCODE -ne 0) {
    Stop-Release "main only receives the merge of development: the merge differs from $merged (main had other changes)."
}

$props = (git show "${Commit}:Directory.Build.props") -join "`n"
$hasVersion = $LASTEXITCODE -eq 0 -and $props -match '<Version>(\d+\.\d+\.\d+)</Version>'
if (-not $hasVersion) {
    Stop-Release 'Directory.Build.props has no <Version> with 3 numbers.'
}
$version = $Matches[1]
$tag = "v$version"

git rev-parse -q --verify "refs/tags/$tag" *> $null
$localTag = $LASTEXITCODE -eq 0
$remoteTag = $false
if (@(git remote) -contains 'origin') {
    $remoteTag = [bool](git ls-remote --tags origin "refs/tags/$tag")
}
if ($localTag -or $remoteTag) {
    Stop-Release "$tag was already released: raise <Version> in Directory.Build.props on development."
}

if ($env:GITHUB_OUTPUT) {
    "version=$version" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
$version
# The tag lookups above leave a non-zero exit code when the tag does not exist.
exit 0
