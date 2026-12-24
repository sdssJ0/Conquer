param(
    [string]$Engine = $env:GODOT_MONO,
    [switch]$Visual,
    [switch]$Wide,
    [switch]$AiAudit
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$Engine) {
    $Engine = Join-Path $root '.godot/terrain-navigation-check/engine/Godot_v4.7.2-stable_mono_win64.exe'
}
$Engine = (Resolve-Path -LiteralPath $Engine).Path
$dir = Join-Path $root ('.godot/game-review/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
New-Item -ItemType Directory -Path $dir -Force | Out-Null
Write-Output "Audit output $dir"
dotnet build (Join-Path $root 'Conquerer.csproj') --no-restore -v:q
if ($LASTEXITCODE) { throw 'Build failed' }

function Invoke-GameAudit([string]$name, [string]$script, [string]$marker, [string]$flags='--headless') {
    $log = Join-Path $dir "$name.log"
    $argsList = '{0} --path "{1}" --script "res://tests/{2}.cs" --log-file "{3}"' -f $flags,$root,$script,$log
    $process = Start-Process -FilePath $Engine -WindowStyle Hidden -PassThru -WorkingDirectory $root -ArgumentList $argsList
    if (!$process.WaitForExit(240000)) {
        Stop-Process -InputObject $process
        throw "Timeout $name"
    }
    $result = Get-Content -LiteralPath $log
    if ($process.ExitCode -ne 0 -or ($result -match 'ERROR:|Unhandled exception|\[FAIL\]') -or !($result -match $marker)) {
        throw "Audit failed, see $log"
    }
    $result | Where-Object { $_ -match '^(VIEW |MINIMAP |GENERAL |ARROW |AI=|WITHDRAW |\[S1 |ALL |GAMEPLAY |VISUAL )' }
}
$variables = @('APPDATA','CONQUERER_AI_AUDIT','CONQUERER_SCALE_TEST','CONQUERER_AUDIT_PATH')
$previous = @{}
foreach ($key in $variables) { $previous[$key] = [Environment]::GetEnvironmentVariable($key) }
try {
    $env:APPDATA = Join-Path $dir 'cache'
    $env:CONQUERER_AUDIT_PATH = $dir
    $env:CONQUERER_AI_AUDIT = ''
    $env:CONQUERER_SCALE_TEST = ''
    foreach ($case in (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*Regression.cs' -File | Sort-Object Name)) {
        Invoke-GameAudit $case.BaseName $case.BaseName 'REGRESSION PASSED|^PASS CoreRegression'
        Write-Output "PASS $($case.BaseName)"
    }
    Invoke-GameAudit 'baseline' 'CsRegressionRunner' 'ALL C# REGRESSION CHECKS PASSED'
    Invoke-GameAudit 'balance' 'GameplayAudit' '^GAMEPLAY AUDIT COMPLETE'
    $rows = @(Get-Content (Join-Path $dir 'balance.log') | Where-Object { $_ -match '^MATCH ' } | ForEach-Object { $_.Substring(6) })
    if ($rows.Count -ne 73) { throw 'Expected header and 72 match samples' }
    $rows | Set-Content (Join-Path $dir 'balance.csv') -Encoding utf8
    if ($Wide) {
        $env:CONQUERER_SCALE_TEST = 'wide'
        Invoke-GameAudit 'wide' 'CsRegressionRunner' 'Battle=10000 '
        $env:CONQUERER_SCALE_TEST = ''
    }
    if ($AiAudit) {
        $env:CONQUERER_AI_AUDIT = '1'
        Invoke-GameAudit 'aiA' 'CsRegressionRunner' 'END AI AUDIT'
        Invoke-GameAudit 'aiB' 'CsRegressionRunner' 'END AI AUDIT'
        $first = @(Get-Content (Join-Path $dir 'aiA.log') | Where-Object { $_ -match '^\[S\d+ ' })
        $second = @(Get-Content (Join-Path $dir 'aiB.log') | Where-Object { $_ -match '^\[S\d+ ' })
        if ($first.Count -ne 6 -or (($first -join '|') -cne ($second -join '|'))) { throw 'AI scenario outcomes diverged' }
        Write-Output 'PASS matching AI outcomes in six scenarios'
        $env:CONQUERER_AI_AUDIT = ''
    }
    if ($Visual) {
        Invoke-GameAudit 'visual' 'VisualAudit' '^VISUAL AUDIT COMPLETE' '--resolution 1280x720'
    }
} finally {
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key,$previous[$key]) }
}
