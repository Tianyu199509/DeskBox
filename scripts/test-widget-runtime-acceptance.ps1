#requires -Version 7.2
<#
.SYNOPSIS
  Offline widget runtime acceptance. Requires a built x64 Debug app, built x64 tests and a Windows desktop.
  No model calls, production credentials, real feed requests, or desktop commits.
#>
[CmdletBinding()]
param(
    [string]$Executable=(Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe'),
    [ValidateSet('Debug','Release')][string]$TestConfiguration='Debug'
)
$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output=Join-Path $projectRoot ('.artifacts/widget-runtime-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($output)
Write-Output "Evidence in $output"
$originalFixture=$env:DESKBOX_WIDGET_SOURCE_EVIDENCE
$originalRoot=$env:DESKBOX_DEV_DATA_ROOT
try{
    $env:DESKBOX_WIDGET_SOURCE_EVIDENCE=$output
    $env:DESKBOX_DEV_DATA_ROOT=Join-Path $output 'fixture-root'
    dotnet test (Join-Path $projectRoot 'tests/DeskBox.Tests/DeskBox.Tests.csproj') -c $TestConfiguration --no-build --no-restore -p:Platform=x64 --filter 'FullyQualifiedName~WidgetCapabilityAcceptanceTests'
    if($LASTEXITCODE -ne 0){throw 'The offline source and continuity fixtures must pass.'}
}finally{
    $env:DESKBOX_WIDGET_SOURCE_EVIDENCE=$originalFixture
    $env:DESKBOX_DEV_DATA_ROOT=$originalRoot
}
& "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $output -Check {
    function New-LabDraft([hashtable]$graph,[string]$scriptBody){
        $argsLab=@{manifestJson=($graph|ConvertTo-Json -Depth 24 -Compress)}
        if($scriptBody){$argsLab.logicJs=$scriptBody}
        $stage=Invoke-WidgetPreviewTool deskbox_upsert_widget $argsLab|ConvertFrom-Json
        if(!$stage.stageId -or $stage.committed){throw 'Expected a pending, isolated draft'}
        return $stage.stageId
    }
    function Assert-LabResult($case,$assertions,$label){
        if(!$case.measured -or !$case.complete -or $case.failure -or $case.assertions -ne $assertions -or
           ($case.issues|Where-Object blocking)){ throw "$label failed. See $evidence" }
    }
    # Trigger a real script handler, recompute derived state, then verify the bound label across reload.
    $scriptDraft=@{
        schemaVersion=1; id='custom.lab-script'; name='Session';script=@{entry='logic.js'};state=@{n=0};root='body'
        elements=@{body=@{type='Stack';children=@('total','plus')};total=@{type='Text';text='${computed.total}'}
            plus=@{type='Button';text='Add';onClick=@{type='script.run';fn='add';arg='3'}}}
    }
    $logic=@'
function update(ctx){ctx.computed.total=Number(ctx.state.n)*2;}
export function onInit(ctx){update(ctx);}
export function add(ctx){ctx.state.n=Number(ctx.state.n)+Number(ctx.event.arg);update(ctx);}
'@
    $stage=New-LabDraft $scriptDraft $logic
    $actions=Invoke-WidgetPreviewCase 'script-handler' @{stageId=$stage;steps=@(
        @{op='click';id='plus'},@{op='assert';state='n';value=3},@{op='assert';id='total';text='6'},
        @{op='reload'},@{op='assert';state='n';value=3},@{op='click';id='plus'},@{op='assert';id='total';text='12'}
    )}
    Assert-LabResult $actions 4 'Script actions'
    $timer=@{
        schemaVersion=1;id='custom.lab-time';name='Timer';script=@{entry='logic.js';tickIntervalMs=1000}
        state=@{running=$false;n=0};root='body'
        elements=@{body=@{type='Stack';children=@('elapsed','pause','reset')}
            elapsed=@{type='Text';text='${state.n}'}
            pause=@{type='Button';text='Play';onClick=@{type='state.toggle';key='running'}}
            reset=@{type='Button';text='Reset';onClick=@{type='state.set';key='n';value=0}}}
    }
    $stage=New-LabDraft $timer "export function onTick(ctx) { if(String(ctx.state.running)==='true') ctx.state.n=Number(ctx.state.n)+1; }"
    $time=Invoke-WidgetPreviewCase 'time-resume' @{stageId=$stage;steps=@(
        @{op='click';id='pause'},@{op='advance_time';ms=450},@{op='assert';state='n';value=0},
        @{op='advance_time';ms=2550},@{op='assert';id='elapsed';text='3'},
        @{op='click';id='pause'},@{op='advance_time';ms=2000},@{op='assert';state='n';value=3},
        @{op='click';id='pause'},@{op='advance_time';ms=1000},@{op='assert';id='elapsed';text='4'},
        @{op='click';id='reset'},@{op='assert';id='elapsed';text='0'}
    )}
    Assert-LabResult $time 5 'Clock cadence'
    if($time.clock.advancedMs -ne 6000 -or $time.clock.scriptTicks -ne 6){throw 'Incorrect timer cadence'}
    $tooLong=Invoke-WidgetPreviewCase 'time-limit' @{stageId=$stage;steps=@(@{op='advance_time';ms=61000})}
    if($tooLong.failure -ne 'blocked:script_tick_budget'){throw 'Long tick bursts must not hang the preview'}
    $fixtures=Get-Content (Join-Path $evidence 'source-fixtures.json') -Raw|ConvertFrom-Json -AsHashtable
    $view=@{schemaVersion=1;id='custom.lab-snapshot';name='Inbox';state=@{total=0};collections=@{items=@{maxItems=4}}
        root='output';elements=@{output=@{type='Text';text='${state.total}'}}}
    $stage=New-LabDraft $view
    $expected=@(13,13,13,29)
    for($i=0;$i -lt $expected.Count;$i++){
        $snapshot=Invoke-WidgetPreviewCase "source-$i" @{stageId=$stage
            sampleData=@{state=$fixtures[$i].state;collections=$fixtures[$i].collections}
            steps=@(@{op='assert';state='total';value=$expected[$i]},@{op='assert';collection='items';index=0;field='qty';value=$expected[$i]},
              @{op='assert';id='output';visibleNumber=$expected[$i]})
        }
        Assert-LabResult $snapshot 3 'Source snapshot'
    }
    $draft=@{schemaVersion=1;id='custom.lab-regression';name='Points';state=@{n=7};root='body'
        elements=@{body=@{type='Stack';children=@('readout','plus')};readout=@{type='Text';text='${state.n}'}
            plus=@{type='Button';text='More';onClick=@{type='state.increment';key='n';value=2}}}}
    $stage=New-LabDraft $draft
    $bad=@{baseStageId=$stage;request='再加一个标题';upsertElements=@{
        plus=@{type='Button';text='More';onClick=@{type='state.increment';key='n';value=9}}}}
    function Assert-RegressionBlocked([hashtable]$change,[string]$pattern){
        try{[void](Invoke-WidgetPreviewTool deskbox_upsert_widget $change)}
        catch{if($_.Exception.Message -match $pattern){return};throw}
        throw "An accidental interaction change replaced the previous draft. Expected rejection matching $pattern"
    }
    Assert-RegressionBlocked $bad 'Previous interaction'
    $bad.upsertElements.plus=@{type='Button';text='More';enabled=$false;onClick=@{type='state.increment';key='n';value=2}}
    Assert-RegressionBlocked $bad 'previously working interaction'
    $bad.upsertElements.plus=@{type='Button';text='More';onClick=@{type='state.increment';key='n';value=2;guard='false'}}
    Assert-RegressionBlocked $bad 'previously working interaction'
    # A generic request is normalized to the host title. It must not claim that
    # an unchanged draft replayed any assertions. Check the original button.
    $titleEdit=@{heading=@{type='Text';text='Points'};body=@{type='Stack';children=@('heading','readout','plus')}}
    $normalized=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$stage;request='再加一个标题';upsertElements=$titleEdit
    }|ConvertFrom-Json
    if($normalized.committed -or !$normalized.stageId -or $normalized.priorBehavior -ne 'unchanged' -or $normalized.priorAssertions -ne 0){
        throw 'Duplicate host title was retained or reported a spurious replay'
    }
    $originalButton=Invoke-WidgetPreviewCase 'normalized-title' @{stageId=$normalized.stageId;steps=@(
        @{op='assert';state='n';value=7},@{op='click';id='plus'},@{op='assert';state='n';value=9}
    )}
    Assert-LabResult $originalButton 2 'Normalized title preserves action'
    # Exercise a real edit as well. An explicitly requested inner title must
    # survive the next edit only when that request also keeps the title.
    $good=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$normalized.stageId;request='在内容区顶部再加一个标题';upsertElements=$titleEdit
    }|ConvertFrom-Json
    if($good.committed -or !$good.stageId -or $good.priorBehavior -ne 'passed' -or $good.priorAssertions -lt 1){
        throw 'Missing positive regression evidence'
    }
    $context=Invoke-WidgetPreviewTool deskbox_get_studio_context @{stageId=$good.stageId;includeManifest=$true}|ConvertFrom-Json
    if($context.priorInteractions -notmatch 'state.increment'){throw 'Missing prior behavior summary'}
    $withTitle=Invoke-WidgetPreviewCase 'inner-title' @{stageId=$good.stageId;steps=@(
        @{op='assert';id='heading';text='Points'},@{op='click';id='plus'},@{op='assert';state='n';value=9}
    )}
    Assert-LabResult $withTitle 2 'Explicit inner title preserves action'
    $changed=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$good.stageId;request='把加分改成每次加九分，保留内容区顶部的标题';upsertElements=@{plus=@{onClick=@{type='state.increment';key='n';value=9}}}
    }|ConvertFrom-Json
    if($changed.committed -or !$changed.stageId){throw 'Expected a new revision'}
    $accepted=Invoke-WidgetPreviewCase 'deliberate-change' @{stageId=$changed.stageId;steps=@(
        @{op='assert';id='heading';text='Points'},@{op='click';id='plus'},@{op='assert';state='n';value=16}
    )}
    Assert-LabResult $accepted 2 'Explicit functional change'
    $draft.elements.plus.enabled='${state.n < 8}'
    $draft.elements.body.children+=@('reset')
    $draft.elements.reset=@{type='Button';text='Reset';onClick=@{type='state.set';key='n';value=7}}
    $stage=New-LabDraft $draft
    $dynamic=Invoke-WidgetPreviewCase 'dynamic-enable' @{stageId=$stage;steps=@(
        @{op='assert';id='plus';enabled=$true},@{op='click';id='plus'},@{op='assert';state='n';value=9},
        @{op='assert';id='plus';enabled=$false},@{op='click';id='reset'},@{op='assert';id='plus';enabled=$true}
    )}
    Assert-LabResult $dynamic 4 'Dynamic enablement'
    # The same collection and editable fields are insufficient if a new predicate hides all rows.
    $records=@{schemaVersion=1;id='custom.lab-table';name='Ledger';root='rows';state=@{query=''}
        collections=@{entries=@{maxItems=50}}
        elements=@{rows=@{type='Table';collection='entries';allowAdd=$true;columns=@(
            @{key='title';header='Title';editable=$true},@{key='amount';header='Price';type='number';editable=$true;aggregate='sum'}
        )}}}
    $stage=New-LabDraft $records
    Assert-RegressionBlocked @{
        baseStageId=$stage;request='再加一个搜索框'
        upsertElements=@{rows=@{searchable=$true;filter='${state.query}'}}
    } 'previously working interaction'
    $searchable=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$stage;request='再加一个搜索框';upsertElements=@{rows=@{searchable=$true}}
    }|ConvertFrom-Json
    if($searchable.priorBehavior -ne 'passed' -or $searchable.priorAssertions -lt 5){
        throw "Previous aggregate was not verified. Inspect $evidence"
    }
    $afterSearch=Invoke-WidgetPreviewCase 'sum-after-search' @{stageId=$searchable.stageId;request='记录每笔支出并合计金额'}
    if($afterSearch.goalReview.checked -notcontains 'computed_total'){throw 'Missing sum evidence after search edit'}
    @{cases=@('filtered-sum-regression','sum-after-search','dynamic-enable','changed-guard','script-handler','time-resume','time-limit','source-0','source-1','source-2','source-3','changed-effect','disabled-control','normalized-title','inner-title','preserved-interactions','deliberate-change')
      priorAssertions=$good.priorAssertions;normalizedBehavior=$normalized.priorBehavior;sourceTransport='fixture';clock='virtual';committed=$false}|ConvertTo-Json|
        Set-Content (Join-Path $evidence 'acceptance.json') -Encoding utf8
    Write-Output "Offline native acceptance passed. Evidence in $evidence"
}
