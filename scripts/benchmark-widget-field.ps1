#requires -Version 7.2
<#
.SYNOPSIS
  Run the fixed 50-scenario Studio / MCP corpus on an isolated Windows desktop host.
  Paid requests require -Live. Default mode lists the plan and does not call a provider.
#>
[CmdletBinding()]
param(
    [switch]$Live,
    [switch]$Transfer,
    [ValidateRange(1,270)][int]$RequestLimit=270,
    [string]$FailedFrom,
    [ValidatePattern('^[ABCD][0-9]{2}-(studio|mcp)$')][string[]]$Only,
    [string]$Executable=(Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe')
)
$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$suite=if($Transfer){'widget-transfer-12'}else{'widget-field-50'}
$bankPath=Join-Path $projectRoot "tests/DeskBox.Tests/Benchmarks/$suite.json"
$bank=Get-Content -LiteralPath $bankPath -Raw -Encoding utf8 | ConvertFrom-Json
$hash=(Get-FileHash -LiteralPath $bankPath -Algorithm SHA256).Hash
$expectedCases=if($Transfer){12}else{50}
$expectedPrompts=if($Transfer){20}else{90}
if($bank.Count -ne $expectedCases -or ($bank.turns.prompt|Sort-Object -Unique).Count -ne $expectedPrompts){throw 'Corpus size or number of unique prompts changed.'}
if($FailedFrom){
    if ($Only) {throw 'Use either FailedFrom or Only'}
    $parent=(Resolve-Path -LiteralPath $FailedFrom).Path
    if((Get-FileHash -LiteralPath (Join-Path $parent 'cases.json')).Hash -ne $hash){throw 'The corpus changed since the baseline'}
    $baseline=Get-Content -LiteralPath (Join-Path $parent 'field.json') -Raw|ConvertFrom-Json
    if ($baseline.checkerVersion -ne 2) {throw 'Different acceptance version. Run a new full baseline or use the original checker.'}
    if ($baseline.jobs.Count -ne $baseline.jobCount -or @($baseline.jobs|Where-Object {!$_.done}).Count) {throw 'Incomplete baseline'}
    $Only=@($baseline.jobs|Where-Object {!$_.passed}|ForEach-Object {$_.key})
    if(!$Only.Count){Write-Output 'No failed jobs.';return}
}
$cost=0
$jobs=@(foreach($row in $bank){
    foreach($route in 'studio','mcp'){
        $key="$($row.id)-$route"
        if($Only -and $key -notin $Only){continue}
        $cost+=$row.turns.Count * $(if($route -eq 'studio'){2}else{1})
        $key
    }
})
if($Only -and $jobs.Count -ne $Only.Count){throw 'Unknown or duplicate job.'}
Write-Output "DeepSeek. $($jobs.Count) scenarios across both routes. At most $cost requests. Corpus SHA256 $hash."
if(!$Live){return}
if(!$jobs.Count -or $cost -gt $RequestLimit){throw 'Increase the request ceiling or select fewer jobs.'}
$dir=Join-Path $projectRoot ('.artifacts/field50-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
Copy-Item -LiteralPath $bankPath -Destination (Join-Path $dir 'cases.json')
@{provider='deepseek';field50=$true;transfer=$Transfer.IsPresent;limit=$cost;repeats=1;hash=$hash;jobs=$jobs} | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath (Join-Path $dir 'run.json') -Encoding utf8
$old=@($env:DESKBOX_RUN_MODEL_BENCHMARK,$env:DESKBOX_BENCH_OUTPUT,$env:DESKBOX_DEV_DATA_ROOT)
try {
    $env:DESKBOX_RUN_MODEL_BENCHMARK='live'
    $env:DESKBOX_BENCH_OUTPUT=$dir
    $env:DESKBOX_DEV_DATA_ROOT=Join-Path $dir 'generator'
    Write-Output "Evidence in $dir"
    & "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $dir -Check {
        dotnet test (Join-Path $projectRoot 'tests/DeskBox.Tests/DeskBox.Tests.csproj') --no-build --no-restore -p:Platform=x64 --filter 'FullyQualifiedName~WidgetAgentLiveBenchmark.EvaluateFixedTasks'
        if ($LASTEXITCODE -ne 0) {throw 'Live benchmark did not finish.'}
    }
    $summary=Get-Content -LiteralPath (Join-Path $dir 'field.json') -Raw|ConvertFrom-Json
    if(@($summary.jobs|Where-Object done).Count -ne $jobs.Count){ throw 'Some scenarios did not finish' }
    $summary.jobs|Group-Object route|ForEach-Object{
        "$($_.Name) passed $(@($_.Group|Where-Object passed).Count)/$($_.Count)"
    }
    Write-Output "Total requests $($summary.requests). Evidence in $dir"
}finally{
    $env:DESKBOX_RUN_MODEL_BENCHMARK,$env:DESKBOX_BENCH_OUTPUT,$env:DESKBOX_DEV_DATA_ROOT=$old
}
