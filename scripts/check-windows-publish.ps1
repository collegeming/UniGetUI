# Reject test artifacts before signing or packaging. Do not remove files from the staging tree.
param([Parameter(Mandatory)][string] $Path)

$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $Path -Force
if (-not $root.PSIsContainer) { throw "Not a publish directory: $Path" }

$unexpected = @(Get-ChildItem -LiteralPath $root.FullName -Recurse -Force -File | Where-Object {
    $_.Name -match '\.Tests\.(dll|exe|pdb|deps\.json|runtimeconfig\.json|resources\.dll)$' -or
    $_.Name -match '^(testhost|Microsoft\.(VisualStudio\.)?TestPlatform|xunit|coverlet)(\.|$)'
} | ForEach-Object { [IO.Path]::GetRelativePath($root.FullName, $_.FullName) })

if ($unexpected.Count -gt 0) {
    throw "Test artifacts in Windows publish directory: $($unexpected -join ', ')"
}
