#requires -Version 7.2
<#
.SYNOPSIS
  Replays a local generation set, or with -Live uses a configured DeskBox provider (billable).
  Run from an interactive Windows desktop with matching x64 Debug app and tests built.
#>
[CmdletBinding(DefaultParameterSetName='Replay')]
param(
    [Parameter(Mandatory,ParameterSetName='Live')][switch]$Live,
    [Parameter(ParameterSetName='Live')][ValidateSet('deepseek','glm','kimi','openai')][string]$Provider='deepseek',
    [Parameter(ParameterSetName='Live')][ValidateRange(1,3)][int]$Repeats=1,
    [Parameter(ParameterSetName='Live')][ValidateRange(1,48)][int]$RequestLimit=12,
    [Parameter(ParameterSetName='Live')][switch]$IncludeDesign,
    [Parameter(ParameterSetName='Live')][switch]$Complex,
    [Parameter(ParameterSetName='Live')][switch]$Natural,
    [Parameter(ParameterSetName='Live')][switch]$WorkshopExamples,
    [Parameter(ParameterSetName='Live')][switch]$Interaction,
    [Parameter(ParameterSetName='Live')][switch]$McpOnly,
    [Parameter(ParameterSetName='Live')][string]$ResumeComplex,
    [Parameter(ParameterSetName='Live')][ValidatePattern('^(read|timer|responsive|repair|style|edit|reading|focus|expenses|counter|revise)-(studio|mcp)$')][string]$Single,
    [Parameter(Mandatory,ParameterSetName='Replay')][string]$Replay,
    [switch]$CompareRefinement,
    [string]$Executable = (Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe')
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$benchDir = Join-Path $projectRoot ('.artifacts/widget-benchmark-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($benchDir)
if ($Live) {
    $candidates = $benchDir
    if ($WorkshopExamples -and ($Single -or $Interaction -or $McpOnly -or $Natural -or $IncludeDesign -or $Complex -or $ResumeComplex -or $CompareRefinement -or $Repeats -ne 1 -or $RequestLimit -lt 5)) {
        throw 'Run WorkshopExamples separately with at least five requests.'
    }
    if ($Complex -and ($Single -or $Repeats -ne 1 -or $CompareRefinement)) { throw 'Use one complex run without Single or refinement.' }
    if ($Single -and ($Natural.IsPresent -ne ($Single -cmatch '^(reading|focus|expenses|counter|revise)-(studio|mcp)$'))) {
        throw 'The requested task does not belong to this suite.'
    }
    if ($Natural -and ($Complex -or $ResumeComplex -or $Repeats -ne 1 -or $CompareRefinement -or $IncludeDesign)) { throw 'Run Natural separately.' }
    if ($Interaction -and ($Natural -or $Complex -or $Single -or $ResumeComplex -or $Repeats -ne 1 -or $CompareRefinement -or $IncludeDesign -or (!$McpOnly -and $RequestLimit -lt 3) -or $RequestLimit -gt 8 -or ($McpOnly -and $RequestLimit -gt 3))) {throw 'Use Interaction alone with 3–8 requests or McpOnly with 1–3.'}
    if ($McpOnly -and !$Interaction){throw 'McpOnly is for Interaction.'}
    @{workshopExamples=$WorkshopExamples.IsPresent;mcpOnly=$McpOnly.IsPresent;interaction=$Interaction.IsPresent;natural=$Natural.IsPresent; complex=$Complex.IsPresent; provider=$Provider; repeats=$Repeats; limit=$RequestLimit; single=$Single; includeDesign=($IncludeDesign.IsPresent -or $Single -match "^(style|edit)-")} | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $candidates 'run.json') -Encoding utf8
    $previousMode = $env:DESKBOX_RUN_MODEL_BENCHMARK
    $previousOutput = $env:DESKBOX_BENCH_OUTPUT
    $previousRoot = $env:DESKBOX_DEV_DATA_ROOT
    try {
        $env:DESKBOX_RUN_MODEL_BENCHMARK='live'
        $env:DESKBOX_BENCH_OUTPUT=$candidates
        $env:DESKBOX_DEV_DATA_ROOT=Join-Path $candidates 'generator'
        Write-Output "Live benchmark with $Provider. Provider request ceiling $RequestLimit. Evidence in $candidates"
        if ($Complex -or $Natural -or $Interaction) {
            if ($ResumeComplex) {
                $prior = (Resolve-Path -LiteralPath $ResumeComplex).Path
                $old = Get-Content (Join-Path $prior 'complex.json') -Raw | ConvertFrom-Json
                foreach ($turn in $old.turns) {
                    if ($turn.route -notin 'studio','mcp' -or $turn.step -notin 1,2,3 -or
                        (!$turn.passed -and $turn.failure -ne 'native_check_failed')) { continue }
                    $base="$($turn.route)-$($turn.step)"
                    Copy-Item -LiteralPath (Join-Path $prior "$base-candidate.json") -Destination (Join-Path $benchDir "$base-reuse.json")
                }
            }
            & "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $benchDir -Check {
                dotnet test (Join-Path $projectRoot 'tests/DeskBox.Tests/DeskBox.Tests.csproj') --no-build --no-restore -p:Platform=x64 --filter 'FullyQualifiedName~WidgetAgentLiveBenchmark'
                if ($LASTEXITCODE -ne 0) { throw 'Live evaluation did not finish.' }
            }
            $suite = if ($Interaction) { 'interaction' } elseif ($Natural) { 'natural' } else { 'complex' }
            $report=Get-Content (Join-Path $benchDir "$suite.json") -Raw | ConvertFrom-Json
            $report.turns | Format-Table route,step,passed,requests,elapsedMs,failure
            Write-Output "$suite benchmark evidence in $benchDir"
            return
        }
        dotnet test (Join-Path $projectRoot 'tests/DeskBox.Tests/DeskBox.Tests.csproj') --no-build --no-restore -p:Platform=x64 --filter 'FullyQualifiedName~WidgetAgentLiveBenchmark'
        if ($LASTEXITCODE -ne 0) { throw 'Live generation did not finish.' }
        if ($WorkshopExamples) {
            $examples = Get-Content -LiteralPath (Join-Path $benchDir 'examples.json') -Raw -Encoding utf8 | ConvertFrom-Json
            $examples | Format-Table sample,model,kind,ok,compiled,repaired,requests,failure
            Write-Output "Generation and compiler results only. Interaction and visual review are separate. Evidence in $benchDir"
            return
        }
    } finally {
        $env:DESKBOX_RUN_MODEL_BENCHMARK=$previousMode
        $env:DESKBOX_BENCH_OUTPUT=$previousOutput
        $env:DESKBOX_DEV_DATA_ROOT=$previousRoot
    }
} else {
    $candidates = (Resolve-Path -LiteralPath $Replay).Path
}
$cases = @(Get-Content -LiteralPath (Join-Path $candidates 'generation.json') -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable)
if (!$cases.Count) { throw 'No generation attempts recorded.' }
$output = [Collections.Generic.List[object]]::new()
$run = Get-Content -LiteralPath (Join-Path $candidates 'run.json') -Raw | ConvertFrom-Json -AsHashtable
$planned = [int]$run.repeats * $(if ($run.single) {1} elseif ($run.includeDesign) {12} else {8})
if ($cases.Count -lt $planned) { Write-Warning "Only $($cases.Count) of $planned attempts completed. Check the request ceiling and provider status." }
& "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $benchDir -Check {
    foreach ($case in $cases) {
        $name = "$($case.round)-$($case.task)-$($case.route)"
        if ($name -notmatch '^[1-3]-(read|timer|responsive|repair|style|edit)-(mcp|studio)$') { throw 'Unknown task or route.' }
        $views = [Collections.Generic.List[object]]::new()
        $outcome = [ordered]@{
            task=$case.task; route=$case.route; round=$case.round; model=$case.model; compiled=$case.compiled
            designMatches=($case.designMatches -ne $false); repaired=$case.autoRepaired
            requests=$case.requests; generationMs=$case.elapsedMs; input=$case.input; completion=$case.completion
            failure=$case.failure; views=$views; passed=$false; visuallyClean=$false
        }
        $output.Add($outcome)
        if (!$case.compiled -or !$case.resultName) { continue }
        try {
            $bundle = Get-Content -LiteralPath (Join-Path $candidates "$name.json") -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
            $proposal = @{manifestJson=$bundle.manifestJson}
            if ($bundle.locales) { $proposal.locales = ($bundle.locales | ConvertFrom-Json -AsHashtable) }
            $stage = (Invoke-WidgetPreviewTool deskbox_upsert_widget $proposal) | ConvertFrom-Json -AsHashtable
            if (!$stage.stageId -or $stage.committed) { throw 'Not a pending stage.' }
            if ($CompareRefinement) {
                $originalViews = [Collections.Generic.List[object]]::new()
                $outcome.originalViews = $originalViews
                foreach ($width in @(280,480)) {
                    foreach ($theme in @('light','dark')) {
                        $before = Invoke-WidgetPreviewCase "$name-before-$width-$theme" @{
                            stageId=$stage.stageId;width=$width;height=300;theme=$theme;steps=$bundle.steps
                        }
                        $originalViews.Add([ordered]@{
                            width=$width;theme=$theme;status=$before.status;complete=$before.complete;assertions=$before.assertions
                            visualIssues=@($before.visualReview.issues | ForEach-Object code)
                        })
                    }
                }
                $comparison = Invoke-WidgetPreviewCase "$name-candidates" @{
                    stageId=$stage.stageId;width=280;height=300;theme='light';steps=$bundle.steps;refine=$true
                }
                $outcome.selection = $comparison.refinement.selection
                if ($comparison.refinement.edit) {
                    $next = @{baseStageId=$stage.stageId;upsertElements=$comparison.refinement.edit.upsertElements}
                    if ($comparison.refinement.edit.patchRoot) { $next.patchRoot=$comparison.refinement.edit.patchRoot }
                    $stage=(Invoke-WidgetPreviewTool deskbox_upsert_widget $next) | ConvertFrom-Json -AsHashtable
                    if (!$stage.stageId -or $stage.committed) { throw 'Not a pending revision.' }
                }
            }
            foreach ($width in @(280,480)) {
                foreach ($theme in @('light','dark')) {
                    $params = @{stageId=$stage.stageId;width=$width;height=300;theme=$theme;steps=$bundle.steps;repair=$true}
                    $view = Invoke-WidgetPreviewCase "$name-$width-$theme" $params
                    $actionsOk = $view.measured -and $view.complete -and $view.assertions -gt 0 -and
                        $view.status -in @('review','passed') -and !$view.failure -and $view.steps.Count -eq $bundle.steps.Count
                    $layoutOk = $view.measured -and $view.complete -and !$view.issueCount
                    if ($case.task -in 'repair','responsive') {
                        $ids = if ($case.task -eq 'repair') { @('title','add') } else { @('doneCard','pendingCard') }
                        $a = $view.nodes | Where-Object id -EQ $ids[0]
                        $b = $view.nodes | Where-Object id -EQ $ids[1]
                        $layoutOk = $layoutOk -and $a.visible -and $b.visible -and $(if ($width -eq 280) {
                            $b.y -ge ($a.y + $a.height - 1)
                        } else {
                            $b.x -ge ($a.x + $a.width - 1) -and $b.y -lt ($a.y + $a.height)
                        })
                    }
                    $views.Add([ordered]@{
                        width=$width;theme=$theme;actions=[bool]$actionsOk;layout=[bool]$layoutOk
                        failure=$view.failure;layoutIssues=@($view.issues | ForEach-Object code)
                        visualStatus=$view.visualReview.status; repairTried=($null -ne $view.repairCheck)
                        repairVerified=($null -ne $view.suggestedEdit)
                        visualIssues=@($view.visualReview.issues | ForEach-Object code)
                    })
                }
            }
            $outcome.passed = $outcome.designMatches -and $views.Count -eq 4 -and !($views | Where-Object { !$_.actions -or !$_.layout })
            $outcome.visuallyClean = $outcome.passed -and !($views | Where-Object { $_.visualStatus -ne 'checked' })
        } catch {
            $outcome.failure = 'native_evaluation_failed'
            Write-Warning "Could not evaluate $name. Check the staged manifest and the host log."
        }
    }
}
$output | ConvertTo-Json -Depth 18 -AsArray | Set-Content -LiteralPath (Join-Path $benchDir 'report.json') -Encoding utf8
$rows = @($output | ForEach-Object { [pscustomobject]$_ })
$views = @($rows | ForEach-Object { $_.views } | ForEach-Object { [pscustomobject]$_ })
$totals = [ordered]@{
    planned=$planned; evaluated=$rows.Count
    passed=@($rows | Where-Object passed).Count
    clean=@($rows | Where-Object visuallyClean).Count
    passedWithoutExtraCall=@($rows | Where-Object { $_.passed -and $_.requests -eq 1 -and !$_.repaired }).Count
    originalRequests=($rows | Measure-Object requests -Sum).Sum
    requestsThisRun=$(if ($Live) { ($rows | Measure-Object requests -Sum).Sum } else {0})
    inputTokens=($rows | Measure-Object input -Sum).Sum
    completionTokens=($rows | Measure-Object completion -Sum).Sum
    views=$views.Count
    nativeRepairTrials=@($views | Where-Object repairTried).Count
    nativeRepairImprovements=@($views | Where-Object repairVerified).Count
}
if ($CompareRefinement) {
    $paired=@($rows | Where-Object { $_.views.Count -eq 4 -and $_.originalViews.Count -eq 4 })
    $totals.pairedCandidates=$paired.Count
    $totals.refined=@($paired | Where-Object { $_.selection -and $_.selection -ne 'original' }).Count
    $totals.beforeFindings=@($paired.originalViews.visualIssues | Where-Object { $_ }).Count
    $totals.afterFindings=@($paired.views.visualIssues | Where-Object { $_ }).Count
    $totals.unresolved=@($paired | Where-Object { !$_.passed }).Count
}
$totals | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $benchDir 'summary.json') -Encoding utf8
$rows | Format-Table task,route,round,compiled,passed,visuallyClean,requests,generationMs,failure
Write-Output "Benchmark results in $benchDir"
