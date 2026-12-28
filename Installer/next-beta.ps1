param([string] $Version = (Get-Content -Raw (Join-Path $PSScriptRoot '../VERSION')).Trim())

$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid VERSION' }
$prefix = "v$Version-beta"
$pattern = '^' + [regex]::Escape($prefix) + '([1-9][0-9]*)$'

# An existing release for HEAD makes a workflow retry a no-op.
$released = git tag --points-at HEAD --list "$prefix*"
if ($LASTEXITCODE) { throw 'Cannot read tags at HEAD' }
foreach ($tag in $released) {
    if ($tag -match $pattern) { return [int]$Matches[1] }
}

$tags = git tag --list "$prefix*"
if ($LASTEXITCODE) { throw 'Cannot read beta tags' }
$latest = 0
foreach ($tag in $tags) {
    if ($tag -match $pattern) { $latest = [Math]::Max($latest, [int]$Matches[1]) }
}
return ($latest + 1)
