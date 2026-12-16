#requires -Version 7.2
<#
.SYNOPSIS
  Compare open-ended Studio tasks. The default is a dry run. -Live uses a locally configured
  DeepSeek account. -Replay takes an existing output directory and never calls a model.
#>
[CmdletBinding(DefaultParameterSetName='Generate')]
param(
    [Parameter(ParameterSetName='Generate')][switch]$Live,
    [Parameter(ParameterSetName='Generate')][switch]$Quality,
    [Parameter(ParameterSetName='Generate')][ValidateRange(1,512)][int]$RequestLimit=64,
    [Parameter(ParameterSetName='Replay',Mandatory)][string]$Replay,
    [string]$BuildFolder='x64/Debug/net10.0-windows10.0.22621.0',
    [string]$Corpus=(Join-Path $PSScriptRoot '../tests/DeskBox.Tests/Benchmarks/widget-open-8.json')
)
$ErrorActionPreference='Stop'
$project=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$exe=Join-Path $project "src/DeskBox/bin/$BuildFolder/DeskBox.exe"
$tests=Join-Path $project "tests/DeskBox.Tests/bin/$BuildFolder/DeskBox.Tests.dll"
if (!$Replay) {
    $perTurn=if ($Quality) {8} else {4}
    $bank=Get-Content -LiteralPath $Corpus -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    $turns=($bank.Values | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum
    if ($turns -lt 1 -or $turns -gt 64) { throw 'Expected 1 to 64 turns.' }
    $parts = [Collections.Generic.List[object]]::new()
    $batch = [ordered]@{}
    $used = 0
    foreach ($id in $bank.Keys) {
        $prompts = $bank[$id]
        if ($id -cnotmatch '^[A-Z][0-9]{2}$' -or $prompts -isnot [array] -or $prompts.Count -notin 1..16) {
            throw "Invalid task ID or number of turns for $id"
        }
        if ($batch.Count -ge 10 -or $used + $prompts.Count -gt 16) {
            $parts.Add($batch)
            $batch = [ordered]@{}
            $used = 0
        }
        $batch[$id]=$prompts
        $used+=$prompts.Count
    }
    $parts.Add($batch)
    Write-Output "Corpus SHA256 $((Get-FileHash -Algorithm SHA256 -LiteralPath $Corpus).Hash), $($parts.Count) batches."
    Write-Output "$($bank.Count) tasks, $turns turns, at most $($turns * $perTurn) DeepSeek requests."
    if (!$Live) { return }
    if ($turns * $perTurn -gt $RequestLimit) { throw "Request budget too small. The selected corpus requires a ceiling of $($turns * $perTurn)." }
    if (!(Test-Path -LiteralPath $tests) -or !(Test-Path -LiteralPath $exe)) {throw 'Build the app and tests first.'}
    $dir=Join-Path $project ('.artifacts/studio-open-'+[guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($dir)
    Write-Output "Evidence in $dir"
    Copy-Item -LiteralPath $Corpus -Destination (Join-Path $dir 'open.json')
    $old=@($env:DESKBOX_RUN_MODEL_BENCHMARK,$env:DESKBOX_BENCH_OUTPUT,$env:DESKBOX_DEV_DATA_ROOT,$env:DESKBOX_BENCH_OPEN_QUALITY)
    try {
        $env:DESKBOX_RUN_MODEL_BENCHMARK='live'
        $env:DESKBOX_BENCH_OPEN_QUALITY=if ($Quality) {'1'} else {'0'}
        for ($index=0; $index -lt $parts.Count; $index++) {
            $work=Join-Path $dir "part$($index+1)"
            [void][IO.Directory]::CreateDirectory($work)
            $parts[$index] | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$work/open.json" -Encoding utf8
            $env:DESKBOX_DEV_DATA_ROOT=Join-Path $work 'generator'
            $env:DESKBOX_BENCH_OUTPUT=$work
            dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~WidgetAgentLiveBenchmark.EvaluateOpenStudio'
            if ($LASTEXITCODE -ne 0) { throw "Generation did not finish in $work" }
            foreach ($pattern in '*.result.json','*.bundle.json','*.rejected.json','*.checks.json') {
                Get-ChildItem -LiteralPath $work -Filter $pattern | Copy-Item -Destination $dir
            }
        }
        if (@(Get-ChildItem -LiteralPath $dir -Filter '*.result.json').Count -ne $turns) {
            throw 'Incomplete generation. Keep the partial report for inspection.'
        }
    } finally {
        $env:DESKBOX_RUN_MODEL_BENCHMARK,$env:DESKBOX_BENCH_OUTPUT,$env:DESKBOX_DEV_DATA_ROOT,$env:DESKBOX_BENCH_OPEN_QUALITY=$old
    }
} else {
    $dir=(Resolve-Path -LiteralPath $Replay).Path
}
$render=Join-Path $dir ('preview-'+[guid]::NewGuid().ToString('N').Substring(0,8))
Write-Output "Previews in $render"
& "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $exe -OutputDirectory $render -Check {
    foreach ($file in (Get-ChildItem -LiteralPath $dir -Filter '*.bundle.json' | Sort-Object Name)) {
        if ($file.Name -notmatch '^([A-Z]\d{2}-\d+)\.bundle\.json$') {continue}
        $stem=$Matches[1]
        try {
            $bundle=Get-Content -LiteralPath $file.FullName -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -Depth 96
            $stage=@{manifestJson=$bundle.manifestJson}
            foreach($key in 'logicJs','locales') { if ($bundle[$key]) {$stage[$key]=$bundle[$key]} }
            $receipt=Invoke-WidgetPreviewTool deskbox_upsert_widget $stage | ConvertFrom-Json
            if(!$receipt.stageId -or $receipt.committed -ne $false) {throw 'Expected an isolated staged draft.'}
            $probe=Invoke-WidgetPreviewCase "$stem-report" @{stageId=$receipt.stageId;theme='light';autoTest=$true;reviewMatrix=$true}
            foreach($theme in 'light','dark') {
                $png=Invoke-WidgetPreviewTool deskbox_capture_widget_preview @{stageId=$receipt.stageId;theme=$theme} -Image
                [IO.File]::WriteAllBytes((Join-Path $render "$stem-$theme.png"),[Convert]::FromBase64String($png))
            }
            Write-Output "$stem $($probe.status) assertions=$($probe.assertions)"
            $proposed = Join-Path $dir "$stem.checks.json"
            if (Test-Path -LiteralPath $proposed) {
                $steps = Get-Content -LiteralPath $proposed -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -NoEnumerate
                $proof = Invoke-WidgetPreviewCase "$stem-proposed" @{stageId=$receipt.stageId;steps=$steps;theme='light'}
                Write-Output "$stem proposed=$($proof.status) assertions=$($proof.assertions)"
            }
        } catch {
            $_.Exception.Message | Set-Content -LiteralPath (Join-Path $render "$stem-error.txt") -Encoding utf8
            Write-Warning "$stem failed to render."
        }
    }
}
