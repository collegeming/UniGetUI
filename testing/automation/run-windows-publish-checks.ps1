# Test only the publish file-name gate, without creating or executing any binaries.
$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot '../../scripts/check-windows-publish.ps1'
$root = [IO.Directory]::CreateTempSubdirectory('unigetui-name-check-')
try {
    $nested = $root.CreateSubdirectory('Assets').CreateSubdirectory('en-US')
    $null = New-Item -ItemType File -Path (Join-Path $root.FullName 'UniGetUI.deps.json')
    & $check -Path $root.FullName

    foreach ($name in 'Demo.TeSTs.deps.json', 'testhost.runtimeconfig.json', 'Microsoft.TestPlatform.Core.pdb',
        'Microsoft.VisualStudio.TestPlatform.Common.pdb', 'xunit.runner.json', 'coverlet.collector.pdb') {
        $file = New-Item -ItemType File -Path (Join-Path $nested.FullName $name)
        $rejected = $false
        try { & $check -Path $root.FullName }
        catch {
            if (-not $_.Exception.Message.Contains($name)) { throw }
            $rejected = $true
        }
        if (-not $rejected -or -not (Test-Path -LiteralPath $file.FullName)) {
            throw "Expected the publish check to reject and preserve $name"
        }
        $file.Delete()
    }
    Write-Host 'Windows publish file-name checks passed.'
}
finally {
    $root.Delete($true)
}
