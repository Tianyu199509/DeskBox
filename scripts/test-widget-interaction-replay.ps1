#requires -Version 7.2
<#
.SYNOPSIS
    Exercise numeric input, legacy scalar args, an intentionally ineffective handler,
    a script with unknown semantics and a dense action grid in a disposable WinUI host.
#>
[CmdletBinding()]
param([string]$Executable=(Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe'))
$ErrorActionPreference='Stop'
$outDir=Join-Path $PSScriptRoot ('../.artifacts/input-replay-'+[guid]::NewGuid().ToString('N'))
Write-Output "Evidence in $outDir"
& "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $outDir -Check {
    function New-InputTestStage([hashtable]$graph,[string]$logic) {
        $stage=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
            manifestJson=($graph|ConvertTo-Json -Compress -Depth 24);logicJs=$logic
        }|ConvertFrom-Json
        if(!$stage.stageId -or $stage.committed){throw 'Only isolated staging is allowed'}
        $stage.stageId
    }
    $graph=@{
        schemaVersion=1;name='Input replay';id='custom.input-replay';defaultSize=@{width=300;height=300}
        root='surface';state=@{n='0';start=0;fresh=$false};script=@{entry='logic.js'}
        elements=@{surface=@{type='Stack';padding=10;spacing=8;children=@('out','keys')}
            out=@{type='Text';text='${state.n}';style='hero'}
            keys=@{type='Grid';columns='*,*,*,*';rows='Auto,Auto,Auto,Auto';rowSpacing=6;columnSpacing=6;children=@()}}
    }
    $chars='789+456-123×C0=÷'
    for($i=0;$i -lt $chars.Length;$i++){
        $id="action$i"
        $graph.elements.keys.children+=$id
        $graph.elements[$id]=@{type='Button';text=[string]$chars[$i];row=[int][math]::Floor($i/4);column=$i%4;minHeight=56;
            fontSize=17;variant=$(if($chars[$i] -eq '='){'accent'}else{'subtle'})
            onClick=@{type='script.run';fn='invoke';arg=[string]$chars[$i]}}
    }
    $logic=@'
export function invoke(ctx){
    const s=ctx.state;
    const input=ctx.event.arg;
    if(input==='C'){s.n='0';s.fresh=false;}
    else if(input==='+'){s.start=Number(s.n);s.fresh=true;}
    else if(input==='='){s.n=String(s.start+Number(s.n));}
    else if(input && /^[0-9]$/.test(input)){s.n=s.fresh||s.n==='0'?input:s.n+input;s.fresh=false;}
}
'@
    $broken=New-InputTestStage $graph ($logic.Replace('ctx.event.arg',"''"))
    $negative=Invoke-WidgetPreviewCase 'noop' @{stageId=$broken;request='做个计算器';autoTest=$true}
    if($negative.status -ne 'failed' -or $negative.effectVerified -or
       $negative.steps[-1].expectedNumber -ne 1 -or $negative.steps[-1].actualNumber -ne 0){throw "Silent handler passed. Inspect $evidence"}
    foreach($read in 'ctx.event.arg','ctx.event.value'){
        $stage=New-InputTestStage $graph ($logic.Replace('ctx.event.arg',$read))
        $test=Invoke-WidgetPreviewCase $read @{stageId=$stage;request='做个计算器';refine=$true}
        if(!$test.effectVerified -or $test.goalReview.checked -notcontains 'arithmetic' -or
            $test.assertions -lt 4 -or $test.refinement.selection -ne 'action_grid'){throw "No verified layout or arithmetic. Inspect $evidence"}
        $fix=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
            baseStageId=$stage;upsertElements=$test.refinement.edit.upsertElements
        }|ConvertFrom-Json
        $final=Invoke-WidgetPreviewCase "final-$read" @{stageId=$fix.stageId;autoTest=$true;reviewMatrix=$true}
        if(!$final.effectVerified -or $final.visualMatrix.Count -ne 4 -or
           ($final.nodes|Where-Object {$_.type -eq 'Button' -and ($_.clipped -or $_.width -lt 40)})){throw 'The last row must fit after the visual repair'}
    }
    $graph.elements.surface.children=@('out','action0')
    $graph.elements=@{surface=$graph.elements.surface;out=$graph.elements.out;action0=$graph.elements.action0}
    $unknown=New-InputTestStage $graph $logic
    $result=Invoke-WidgetPreviewCase 'unsupported' @{stageId=$unknown;request='做个工具';autoTest=$true}
    if($result.effectVerified -or $result.assertions -or $result.goalReview.outcome -ne 'unverified'){throw 'No evidence cannot count as an interaction pass.'}
    Write-Output "Input and grid replay passed. Evidence in $evidence"
}
