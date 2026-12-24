param(
    [string]$Engine = $env:GODOT_MONO,
    [string[]]$Names = @(),
    [int]$TimeoutSeconds = 240,
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$Engine) {
    $Engine = Join-Path $root '.godot/terrain-navigation-check/engine/Godot_v4.7.2-stable_mono_win64.exe'
}
$Engine = (Resolve-Path -LiteralPath $Engine).Path
$logs = Join-Path $root ('.godot/regression/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
New-Item -ItemType Directory -Path $logs -Force | Out-Null
# The game now runs exclusively in C#. Legacy test_*.gd is opt-in by name.
$native = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*Regression.cs' -File | Sort-Object Name)
$native += Get-Item -LiteralPath (Join-Path $PSScriptRoot 'CsRegressionRunner.cs')
$tests = $native
if ($Names.Count) {
    $legacy = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'test_*.gd' -File)
    $tests = @(foreach ($name in $Names) {
        $match = $native | Where-Object { $_.BaseName -eq $name }
        if (!$match) { $match = $legacy | Where-Object { $_.BaseName -eq "test_$name" } }
        if (!$match) { throw "Unknown test $name" }
        $match
    })
}
if (!$tests.Count) { throw 'No regression tests found' }
if (!$SkipBuild) {
    dotnet build (Join-Path $root 'Conquerer.csproj') --no-restore -v:q
    if ($LASTEXITCODE) { throw 'Build failed' }
}
$oldAppData = $env:APPDATA
$oldVerify = $env:CONQUERER_VERIFY_BATTLE
$oldScale = $env:CONQUERER_SCALE_TEST
$oldAudit = $env:CONQUERER_AI_AUDIT
$failed = @()
try {
    $env:APPDATA = Join-Path $logs 'cache'
    $env:CONQUERER_VERIFY_BATTLE = '1'
    $env:CONQUERER_SCALE_TEST = ''
    $env:CONQUERER_AI_AUDIT = ''
    Write-Output "Logs $logs"
    foreach ($test in $tests) {
        $log = Join-Path $logs ($test.BaseName + '.log')
        $arguments = '--headless --path "{0}" --script "res://tests/{1}" --log-file "{2}"' -f $root,$test.Name,$log
        $run = Start-Process -FilePath $Engine -WindowStyle Hidden -WorkingDirectory $root -PassThru -ArgumentList $arguments
        $finished = $run.WaitForExit($TimeoutSeconds * 1000)
        if (!$finished) { Stop-Process -InputObject $run }
        $exists = (Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt 0
        $errors = if ($exists) { Select-String -LiteralPath $log -Pattern 'ERROR:|^FAIL\b|\[ASSERT FAILED\]|\[FAIL\]|Unhandled exception' }
        $missing = $test.Extension -eq '.cs' -and $exists -and !(Select-String -LiteralPath $log -Pattern 'REGRESSION (CHECKS )?PASSED|^PASS CoreRegression')
        if ($missing -or !$finished -or !$exists -or $run.ExitCode -ne 0 -or $errors) {
            $failed += $test.Name
            Write-Output "FAIL $($test.Name) finished=$finished exit=$($run.ExitCode)"
            $errors | Select-Object -First 4 -ExpandProperty Line
        } else { Write-Output "PASS $($test.Name)" }
    }
} finally {
    $env:APPDATA = $oldAppData
    $env:CONQUERER_VERIFY_BATTLE = $oldVerify
    $env:CONQUERER_SCALE_TEST = $oldScale
    $env:CONQUERER_AI_AUDIT = $oldAudit
}
Write-Output "$($tests.Count - $failed.Count)/$($tests.Count) passed"
if ($failed.Count) { throw "Failed $failed" }
