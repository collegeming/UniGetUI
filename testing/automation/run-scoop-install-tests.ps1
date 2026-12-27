# Offline contract tests. The mock installer stops before any shim or package can be run.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '..\..\src\SharedAssets\Assets\Utilities\install_scoop.ps1'
$root = 'C:\Apps & O''Brien ; $(throw 42) [x]'
$custom = @{ ScoopDir = "$root\Scoop"; ScoopGlobalDir = "$root\ScoopGlobal"; SetUserExecutionPolicy = $true }

function Test-Bootstrap($case, $parameters, $expected) {
    $observed = @{ Policy = $false; Download = $false }
    function Get-Command($Name) { if ($case -eq 'shim') { 'scoop' } }
    function Test-Path($LiteralPath) {
        if ($LiteralPath -like 'HK*') { return $true }
        if ($LiteralPath.EndsWith('config.json')) { return $case -like 'config-*' }
        if ($case -eq 'default-user') { return $LiteralPath -eq (Join-Path $env:USERPROFILE 'scoop') }
        if ($case -eq 'default-global') { return $LiteralPath -eq (Join-Path $env:ProgramData 'scoop') }
        return ($case -eq 'target-user' -and $LiteralPath -eq $custom.ScoopDir) -or
            ($case -eq 'target-global' -and $LiteralPath -eq $custom.ScoopGlobalDir)
    }
    function Get-ItemProperty($LiteralPath) {
        if ($case -eq 'user' -and $LiteralPath -like 'HKCU:*') { return @{ SCOOP = 'C:\Old' } }
        if ($case -eq 'machine' -and $LiteralPath -like 'HKLM:*') { return @{ SCOOP_GLOBAL = 'C:\Old' } }
        return @{}
    }
    function Get-ChildItem($LiteralPath, [switch]$Force) { 'apps' }
    function Get-Content($LiteralPath, [switch]$Raw, $Encoding) {
        if ($case -eq 'config-user') { return '{"root_path":"C:/Old"}' }
        if ($case -eq 'config-global') { return '{"global_path":"C:/Old"}' }
        throw 'Cannot read Scoop config'
    }
    function Set-ExecutionPolicy($ExecutionPolicy, $Scope, [switch]$Force) {
        if ($ExecutionPolicy -ne 'RemoteSigned' -or $Scope -ne 'CurrentUser' -or !$Force) { throw 'Unexpected policy change' }
        $observed.Policy = $true
    }
    function Invoke-RestMethod($Uri) {
        $observed.Download = $true
        if ($Uri -cne 'https://get.scoop.sh') { throw 'Unexpected download source' }
        return @'
param([switch]$RunAsAdmin, [string]$ScoopDir, [string]$ScoopGlobalDir)
$observed.Arguments = $PSBoundParameters
throw 'Mock installer reached'
'@
    }

    $env:SCOOP = if ($case -eq 'env-user') { 'C:\Old' }
    $env:SCOOP_GLOBAL = if ($case -eq 'env-global') { 'C:\Old' }
    $message = ''
    try { & $scriptPath @parameters | Out-Null } catch { $message = $_.Exception.Message }
    if (!$message.StartsWith($expected)) { throw "${case}: unexpected result: $message" }
    if ($expected -eq 'Mock installer reached') {
        $bound = $observed.Arguments
        if (!$bound.RunAsAdmin -or $observed.Policy -ne [bool]$parameters.SetUserExecutionPolicy -or
            $bound.ScoopDir -cne $parameters.ScoopDir -or $bound.ScoopGlobalDir -cne $parameters.ScoopGlobalDir) {
            throw "${case}: installer arguments or policy differ"
        }
    } elseif ($observed.Download -or $observed.Policy) {
        throw "${case}: refusal happened after a side effect"
    }
    Write-Host "PASS $case"
}

$userRoot, $globalRoot = $env:SCOOP, $env:SCOOP_GLOBAL
try {
    Test-Bootstrap 'default' @{} 'Mock installer reached'
    Test-Bootstrap 'default-terminal' @{ SetUserExecutionPolicy = $true } 'Mock installer reached'
    Test-Bootstrap 'custom' $custom 'Mock installer reached'
    Test-Bootstrap 'custom-desktop' @{ ScoopDir = $custom.ScoopDir; ScoopGlobalDir = $custom.ScoopGlobalDir } 'Mock installer reached'
    Test-Bootstrap 'missing-global' @{ ScoopDir = $custom.ScoopDir } 'Supply both'
    Test-Bootstrap 'missing-user' @{ ScoopGlobalDir = $custom.ScoopGlobalDir } 'Supply both'
    Test-Bootstrap 'shim' $custom 'Scoop is already installed'
    foreach ($case in 'user', 'machine', 'env-user', 'env-global') {
        Test-Bootstrap $case $custom 'SCOOP or SCOOP_GLOBAL'
    }
    foreach ($case in 'config-user', 'config-global') {
        Test-Bootstrap $case $custom 'Scoop already has a configured'
    }
    Test-Bootstrap 'config-unreadable' $custom 'Cannot read Scoop config'
    foreach ($case in 'default-user', 'default-global', 'target-user', 'target-global') {
        Test-Bootstrap $case $custom 'Scoop directory is not empty'
    }
} finally {
    $env:SCOOP = $userRoot
    $env:SCOOP_GLOBAL = $globalRoot
}
