#Requires -Version 7
<#
.SYNOPSIS
Changes the version in the VERSION file, the only place that holds it.

.DESCRIPTION
    pwsh scripts/bump-version.ps1 [patch | minor | major | X.Y.Z] [-DryRun]

The Windows projects (apps\windows\Directory.Build.props), both package scripts and the release workflow read it from
there, so nothing else has to change.

.PARAMETER Bump
Increment kind (patch, minor, major) or an explicit X.Y.Z version. Defaults to patch.

.PARAMETER DryRun
Prints the new version without changing the file.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Bump = 'patch',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

$VersionFile = Join-Path (Split-Path -Parent $PSScriptRoot) 'VERSION'
$Current = (Get-Content -LiteralPath $VersionFile -Raw).Trim()
if ($Current -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "Invalid version in ${VersionFile}: '$Current' (expected X.Y.Z)." }
[int]$Major, [int]$Minor, [int]$Patch = $Matches[1], $Matches[2], $Matches[3]

$Next = switch -Regex ($Bump.Trim()) {
    '^patch$' { "$Major.$Minor.$($Patch + 1)" }
    '^minor$' { "$Major.$($Minor + 1).0" }
    '^major$' { "$($Major + 1).0.0" }
    '^\d+\.\d+\.\d+$' { $_ }
    default { throw "Invalid argument '$Bump'. Use patch, minor, major or X.Y.Z." }
}

if ($DryRun) {
    Write-Host "[dry-run] VERSION: $Current -> $Next"
    exit 0
}
# LF and no BOM: the bash scripts read the file too.
[System.IO.File]::WriteAllText($VersionFile, "$Next`n")
Write-Host "VERSION: $Current -> $Next"
