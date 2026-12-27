[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$ScoopDir,
    [ValidateNotNullOrEmpty()][string]$ScoopGlobalDir,
    [switch]$SetUserExecutionPolicy
)

$ErrorActionPreference = 'Stop'
if ($PSBoundParameters.ContainsKey('ScoopDir') -ne $PSBoundParameters.ContainsKey('ScoopGlobalDir')) {
    throw 'Supply both ScoopDir and ScoopGlobalDir, or neither.'
}
if (Get-Command scoop -ErrorAction SilentlyContinue) {
    throw 'Scoop is already installed.'
}

# A missing shim on PATH does not mean either scope is safe to reconfigure.
if ($env:SCOOP -or $env:SCOOP_GLOBAL) {
    throw 'SCOOP or SCOOP_GLOBAL is already set. Existing Scoop roots will not be changed.'
}
foreach ($key in 'HKCU:\Environment', 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment') {
    if (Test-Path -LiteralPath $key) {
        $saved = Get-ItemProperty -LiteralPath $key
        if ($saved.SCOOP -or $saved.SCOOP_GLOBAL) {
            throw 'SCOOP or SCOOP_GLOBAL is already set. Existing Scoop roots will not be changed.'
        }
    }
}
$configHome = if ($env:XDG_CONFIG_HOME) { $env:XDG_CONFIG_HOME } else { Join-Path $env:USERPROFILE '.config' }
$configFile = Join-Path $configHome 'scoop\config.json'
if (Test-Path -LiteralPath $configFile) {
    $config = Get-Content -LiteralPath $configFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($config.root_path -or $config.global_path) {
        throw 'Scoop already has a configured user or global root. Existing Scoop roots will not be changed.'
    }
}

$defaultUser = Join-Path $env:USERPROFILE 'scoop'
$defaultGlobal = Join-Path $env:ProgramData 'scoop'
foreach ($root in $defaultUser, $defaultGlobal, $ScoopDir, $ScoopGlobalDir) {
    if ($root -and (Test-Path -LiteralPath $root) -and (Get-ChildItem -LiteralPath $root -Force | Select-Object -First 1)) {
        throw "Scoop directory is not empty: $root. Existing Scoop roots will not be changed."
    }
}

# Only the terminal UI has already obtained consent for this non-interactive change.
if ($SetUserExecutionPolicy) {
    Set-ExecutionPolicy RemoteSigned -Scope CurrentUser -Force -ErrorAction Continue
}

Write-Output 'Installing scoop...'
$installArgs = @{}
if ($ScoopDir) {
    $installArgs.ScoopDir = $ScoopDir
    $installArgs.ScoopGlobalDir = $ScoopGlobalDir
}
$installer = [scriptblock]::Create((Invoke-RestMethod -Uri 'https://get.scoop.sh'))
& $installer -RunAsAdmin @installArgs

$shimRoot = if ($ScoopDir) { $ScoopDir } else { $defaultUser }
$shim = Join-Path $shimRoot 'shims\scoop.ps1'
if (-not (Test-Path -LiteralPath $shim -PathType Leaf)) {
    throw "Scoop was not installed at the expected location: $shim"
}
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    Write-Output 'Installing git...'
    & $shim install git
    if (-not $?) { throw 'Failed to install git.' }
}
& $shim install scoop-search
if (-not $?) { throw 'Failed to install scoop-search.' }
Write-Output 'Done!'
