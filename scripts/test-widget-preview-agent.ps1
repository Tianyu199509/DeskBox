#requires -Version 7.2
<#
.SYNOPSIS
  Native WinUI smoke test for DeskBox.exe --mcp. Requires an interactive Windows desktop.
  Uses an isolated Debug root, never commits a widget, and retains test evidence under .artifacts.
#>
[CmdletBinding()]
param(
    [string]$Executable = (Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe')
)
$guidePath = Join-Path $PSScriptRoot '../docs/support/widget-composition-and-refinement.md'
$outputDirectory = Join-Path $PSScriptRoot ("../.artifacts/preview-smoke-" + [guid]::NewGuid().ToString("N"))
& "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $Executable -OutputDirectory $outputDirectory -Check {
    $manifest = @{
        schemaVersion=1; id='custom.smoke'; name='Reader'; root='body'
        defaultSize=@{width=480;height=360}; state=@{count='0'}
        elements=@{
            body=@{type='Stack';children=@('band','summary')}
            band=@{type='Stack';orientation='horizontal';spacing=10;children=@('caption','add')}
            caption=@{type='Text';text='Reading goal';width=196}
            add=@{type='Button';text='Add';width=108;onClick=@{type='state.increment';key='count';value='1'}}
            summary=@{type='Text';text='Pages ${state.count}'}
        }
    }
    $stage = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{manifestJson=($manifest | ConvertTo-Json -Compress -Depth 12)}) | ConvertFrom-Json
    if (!$stage.stageId -or $stage.committed) { throw 'Expected a pending stage.' }
    $steps = @(
        @{op='click';id='add'}
        @{op='assert';state='count';value=1}
        @{op='resize';width=280}
        @{op='assert';id='add';visible=$true}
        @{op='reload'}
        @{op='assert';id='summary';text='Pages 1'}
        @{op='resize';width=480}
    )
    $report = Invoke-WidgetPreviewCase 'before' @{stageId=$stage.stageId;repair=$true;steps=$steps}
    if ($report.status -ne 'review' -or 'layout.clipped' -notin $report.issues.code -or
        $report.repairCheck.status -ne 'passed' -or !$report.suggestedEdit.upsertElements.band.collapseBelow) {
        throw "Expected a measured, replayed patch. See $evidence"
    }
    $wrongCount=Invoke-WidgetPreviewCase 'wrong-increment' @{
        stageId=$stage.stageId; request='点一下加 5 页'; steps=$steps
    }
    if ($wrongCount.status -ne 'failed' -or $wrongCount.goalReview.outcome -ne 'failed' -or
        $wrongCount.goalReview.checked.Count -ne 0) { throw 'A wrong increment passed the user goal.' }
    $restage = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$stage.stageId; upsertElements=$report.suggestedEdit.upsertElements
    }) | ConvertFrom-Json
    if (!$restage.stageId -or $restage.committed) { throw 'Restaging failed.' }
    $wide = Invoke-WidgetPreviewCase 'wide' @{stageId=$restage.stageId;steps=$steps}
    $narrow = Invoke-WidgetPreviewCase 'narrow' @{stageId=$restage.stageId;width=280;theme='dark';steps=$steps[0..5]}
    foreach ($case in @($wide,$narrow)) {
        if ($case.status -ne 'passed') { throw "Native assertions failed. See $evidence" }
        $caption = $case.nodes | Where-Object id -EQ 'caption'
        $button = $case.nodes | Where-Object id -EQ 'add'
        $stacked = $button.y -ge ($caption.y + $caption.height)
        if (!$button -or !$caption -or $stacked -ne ($case.width -eq 280)) { throw 'Wrong breakpoint or lost control.' }
    }
    $fail = Invoke-WidgetPreviewCase 'expected-failure' @{stageId=$restage.stageId;steps=@(@{op='assert';state='count';value=1})}
    if ($fail.failure -ne 'state_mismatch') { throw 'Unexpected state persisted between trials.' }
    # Run the same two-instance example that users receive in the guide.
    $examples = [regex]::Matches((Get-Content -LiteralPath $guidePath -Raw -Encoding utf8),'(?s)```json\s+(.+?)\s+```')
    if ($examples.Count -ne 2) { throw 'Expected a manifest and a test plan in the composition guide.' }
    $instanceStage = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{manifestJson=$examples[0].Groups[1].Value}) | ConvertFrom-Json
    if (!$instanceStage.stageId -or $instanceStage.committed) { throw 'Expected a pending composition stage.' }
    $testPlan = $examples[1].Groups[1].Value | ConvertFrom-Json -AsHashtable
    $testPlan.stageId = $instanceStage.stageId
    $instanceCheck = Invoke-WidgetPreviewCase 'components' $testPlan
    $source = ($instanceCheck.nodes | Where-Object id -EQ 'study__add').componentSource
    if ($instanceCheck.status -ne 'passed' -or $instanceCheck.assertions -ne 8 -or
        $source.instanceId -ne 'study' -or $source.definition -ne 'tracker' -or $source.part -ne 'add') {
        throw "Reusable component, computed or event check failed. See $evidence"
    }
    $updatedStage = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$instanceStage.stageId; upsertElements=@{study=@{props=@{minutes=30}}}
    }) | ConvertFrom-Json
    $checkEdit = Invoke-WidgetPreviewCase 'instance-edit' @{stageId=$updatedStage.stageId; steps=@(
        @{op='click';id='study__add'}
        @{op='assert';computed='minutes';value=30}
        @{op='assert';state='read__n';value=0}
        @{op='assert';id='study__label';text='练习'}
    )}
    if ($checkEdit.status -ne 'passed') { throw 'Editing one instance changed another instance or lost a prop.' }

    $plain = @{
        schemaVersion=1; id='custom.previewrefine'; name='Focus'; root='main'
        defaultSize=@{width=320;height=268}; state=@{n=25}; design=@{accent='violet'}
        elements=@{
            main=@{type='Stack';children=@('label','duration','caption','start')}
            label=@{type='Text';text='Today'}
            duration=@{type='Text';text='${state.n} min'}
            caption=@{type='Text';text='Log a focus session'}
            start=@{type='Button';text='Add 25 minutes';onClick=@{type='state.increment';key='n';value=25}}
        }
    }
    $draft = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{manifestJson=($plain | ConvertTo-Json -Depth 12 -Compress)}) | ConvertFrom-Json
    $verify = @(@{op='click';id='start'},@{op='assert';state='n';value=50},@{op='assert';id='duration';text='50 min'})
    $comparison = Invoke-WidgetPreviewCase 'comparison' @{stageId=$draft.stageId;refine=$true;steps=$verify}
    $choice = $comparison.refinement.variants | Where-Object name -EQ $comparison.refinement.selection
    if (!$choice.accepted -or $choice.viewsPassed -ne 4 -or !$comparison.refinement.edit.upsertElements) {
        throw "No verified visual improvement. Inspect $evidence"
    }
    $newStyle = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$draft.stageId;upsertElements=$comparison.refinement.edit.upsertElements
    }) | ConvertFrom-Json
    $checked = Invoke-WidgetPreviewCase 'comparison-applied' @{stageId=$newStyle.stageId;steps=$verify;reviewMatrix=$true}
    if ($checked.status -ne 'passed' -or $checked.assertions -ne 2 -or $checked.visualMatrix.Count -ne 4) {
        throw "Visual improvement did not preserve the original actions. Inspect $evidence"
    }
    $frame = @{ stageId=$newStyle.stageId; width=320; height=268; theme='light' }
    $png = Invoke-WidgetPreviewTool deskbox_capture_widget_preview $frame -Image
    $profile = Invoke-WidgetPreviewTool deskbox_get_widget_spec @{ detail='reference'; referenceBase64=$png } | ConvertFrom-Json
    if (!$profile.reference.usable -or $profile.reference.bands.Count -lt 2) { throw 'Missing native image structure' }
    $same = Invoke-WidgetPreviewCase 'reference' ($frame + @{ referenceBase64=$png; steps=$verify })
    if (!$same.referenceComparison -or $same.referenceComparison.distance -gt 0.01 -or $same.assertions -ne 2) {
        throw 'A matching reference should compare the initial frame before actions.'
    }
    $timer = @{
        schemaVersion=1; id='custom.replay-clock'; name='Clock'; state=@{n=0}; script=@{tickIntervalMs=1000}
        root='time'; elements=@{time=@{type='Text';text='${state.n}'}}
    }
    $clock = (Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        manifestJson=($timer | ConvertTo-Json -Depth 8 -Compress)
        logicJs='export function onTick(ctx) { ctx.state.n = Number(ctx.state.n)+1; }'
    }) | ConvertFrom-Json
    $run = Invoke-WidgetPreviewCase 'profile' @{stageId=$clock.stageId;steps=@(
        @{op='advance_time';ms=1000}, @{op='advance_time';ms=1000}, @{op='assert';state='n';value=2}
    )}
    if ($run.status -ne 'passed' -or $run.performance.ticks -ne 2 -or $run.performance.fullBuilds -lt 1 -or
        $run.performance.scriptCalls -lt 2 -or $run.performance.Contains('hostProcess')) {
        throw "Unexpected performance evidence. Inspect $evidence"
    }
    $autonomous = Invoke-WidgetPreviewCase 'auto-counter' @{stageId=$newStyle.stageId;autoTest=$true}
    if ($autonomous.status -ne 'passed' -or $autonomous.assertions -lt 1 -or $autonomous.acceptance.source -ne 'inferred') {
        throw "A safe increment was not verified. Inspect $evidence"
    }
    $switch = @{
        schemaVersion=1;id='custom.test-switch';name='Switch';root='choice';state=@{active=$false}
        elements=@{choice=@{type='Toggle';title='Focus';bind='state.active'}}
    }
    $switchStage=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        manifestJson=($switch | ConvertTo-Json -Compress -Depth 12)
    } | ConvertFrom-Json
    $toggled=Invoke-WidgetPreviewCase 'toggle-goal' @{stageId=$switchStage.stageId;request='专注和休息来回切换'}
    if ($toggled.goalReview.checked -notcontains 'toggle_roundtrip') {throw 'Missing toggle roundtrip.'}
    $rows = @{
        schemaVersion=1;id='custom.auto-table';name='Rows';root='entries';collections=@{entries=@{maxItems=10}}
        elements=@{entries=@{type='Table';collection='entries';allowAdd=$true;columns=@(
            @{key='title';header='Title';editable=$true}
            @{key='amount';header='Amount';type='currency';aggregate='sum';editable=$true}
        )}}
    }
    $tableStage=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        manifestJson=($rows | ConvertTo-Json -Compress -Depth 12)
    } | ConvertFrom-Json
    $autoRows=Invoke-WidgetPreviewCase 'auto-rows' @{stageId=$tableStage.stageId;autoTest=$true}
    if ($autoRows.status -ne 'passed' -or $autoRows.assertions -ne 2 -or
        ($autoRows.acceptance.planned.op -join ',') -ne 'table_add,table_edit') {
        throw "Missing autonomous table checks. Inspect $evidence"
    }
    $totals=Invoke-WidgetPreviewCase 'totals-goal' @{stageId=$tableStage.stageId;request='支出能改错，能看到合计金额'}
    if ($totals.goalReview.checked -notcontains 'computed_total' -or $totals.goalReview.checked -notcontains 'record_add_edit') {
        throw "Missing evidence for rendered aggregate. Inspect $evidence"
    }
    $emptyRows=Invoke-WidgetPreviewCase 'untouched-rows' @{stageId=$tableStage.stageId;steps=@(
        @{op='assert';collection='entries';count=0}
    )}
    if ($emptyRows.status -ne 'passed') { throw 'A trial leaked data into the next preview.' }
    $official=Invoke-WidgetPreviewTool deskbox_get_widget_spec @{detail='market'} | ConvertFrom-Json
    if ($official.templates | Where-Object { $_.templateId -in 'project','ledger','schedule' }) { throw 'Retired template in catalog' }
    if (!($official.templates | Where-Object templateId -EQ 'sys-pulse')) { throw 'Missing official system monitor' }
    $copy=Invoke-WidgetPreviewTool deskbox_get_widget_spec @{detail='market';templateId='sys-pulse'} | ConvertFrom-Json
    $copyJson=$copy.manifestJson | ConvertFrom-Json
    if ($copy.committed -or $copyJson.id -notlike 'user.fork-*' -or $copyJson.forkedFromId -ne 'deskbox.sys-pulse') {
        throw 'Market fork lost identity'
    }
    $designs=Invoke-WidgetPreviewCase 'design-options' @{stageId=$newStyle.stageId;designs=$true;steps=$verify}
    $verified=@($designs.designOptions | Where-Object verified)
    if ($verified.Count -lt 2 -or !($verified | Where-Object kind -EQ 'columns')) {
        throw "Too few verified designs. Inspect $evidence"
    }
    $tabs=$verified | Where-Object kind -EQ 'pages'
    if (!$tabs -or $tabs.assertions -lt 3) { throw 'Both tab visibility and original actions must be verified.' }
    $editor=Invoke-WidgetPreviewCase 'visual-editor' @{
        stageId=$newStyle.stageId
        editor=@{id='main';preset='focus';order=@('caption','duration','label','start');properties=@{spacing='sm'}}
        steps=$verify
    }
    if (!$editor.editorEdit -or $editor.assertions -ne 2 -or $editor.visualMatrix.Count -ne 4 -or
        $editor.editorEdit.patchRoot.design.typography -ne 'display' -or $editor.editorEdit.upsertElements.main.children[0] -ne 'caption') {
        throw "Editor check did not preserve the expected controls. Inspect $evidence"
    }
    $edited=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$newStyle.stageId;upsertElements=$editor.editorEdit.upsertElements;patchRoot=$editor.editorEdit.patchRoot
    } | ConvertFrom-Json
    $replayed=Invoke-WidgetPreviewCase 'visual-editor-applied' @{stageId=$edited.stageId;steps=$verify}
    if ($replayed.status -ne 'passed' -or $replayed.assertions -ne 2) { throw 'Restaged edit broke original behavior.' }
    $build = Invoke-WidgetPreviewCase 'builder' @{
        stageId=$edited.stageId; height=520
        editor=@{ operations=@(
            @{op='add';parent='main';type='Card';id='work'}
            @{op='add';parent='work';type='Text';id='minutes'}
            @{op='formula';key='twice';expression='state.n * 2'}
            @{op='bind';id='minutes';kind='computed';key='twice'}
            @{op='move';id='start';parent='work'}
            @{op='copy';id='start';newId='another'}
            @{op='remove';id='start'}
            @{op='action';id='another';kind='state.increment';key='n';value=25}
        )}
        steps=@(@{op='click';id='another'},@{op='assert';state='n';value=50},@{op='assert';id='minutes';text='100'})
    }
    if ($build.status -ne 'passed' -or $build.assertions -ne 2 -or !$build.editorEdit -or
        $build.editorEdit.removeElements[0] -ne 'start') {throw "Builder preview failed. Inspect $evidence"}
    $next=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$edited.stageId;patchRoot=$build.editorEdit.patchRoot;upsertElements=$build.editorEdit.upsertElements
        removeElements=$build.editorEdit.removeElements
    } | ConvertFrom-Json
    $check=Invoke-WidgetPreviewCase 'builder-applied' @{
        stageId=$next.stageId;height=520;steps=@(@{op='click';id='another'},@{op='assert';id='minutes';text='100'})
    }
    if ($check.status -ne 'passed' -or $check.assertions -ne 1) { throw "Builder round trip failed. Inspect $evidence" }
    # The host chooses a presentation only for a fresh, opt-in local draft. Neither path commits.
    $polished=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        request='每次加 25 分钟'; manifestJson=($plain|ConvertTo-Json -Compress -Depth 12)
    } | ConvertFrom-Json
    if ($polished.committed -or !$polished.presentationRefined) { throw "Missing native first-draft review ($($polished.presentationReview)). Inspect $evidence" }
    $result=Invoke-WidgetPreviewCase 'polished' @{
        stageId=$polished.stageId;request='每次加 25 分钟';steps=$verify;reviewMatrix=$true
    }
    if ($result.status -ne 'passed' -or $result.goalReview.checked -notcontains 'increment_by_25' -or
        $result.visualMatrix.Count -ne 4) {throw "A polished draft regressed. Inspect $evidence"}

    # An accidental reset, broken event and static replacement for a binding must all be ignored on a cosmetic turn.
    $revision=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$polished.stageId; request='只改字号，保留原来的功能和分数'
        patchRoot=@{state=@{n=0};design=@{accent='emerald'}}
        upsertElements=@{
            duration=@{type='Text';fontSize=20;text='static'}
            start=@{type='Button';text='Lost';onClick=@{type='state.set';key='n';value='0'}}
        }
    } | ConvertFrom-Json
    if (!$revision.appearanceOnly -or $revision.committed) { throw 'Expected a protected appearance edit' }
    $result=Invoke-WidgetPreviewCase 'appearance-guard' @{stageId=$revision.stageId;steps=$verify;reviewMatrix=$true}
    if (!$result.complete -or $result.failure -or $result.assertions -ne 2) {throw "Lost the original binding or action. Inspect $evidence"}
    $revision2=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$revision.stageId;request='只美化一下，保留原来的数据'
        upsertElements=@{label=@{type='Text';style='caption'}}
    } | ConvertFrom-Json
    $second=Invoke-WidgetPreviewCase 'appearance-again' @{stageId=$revision2.stageId;steps=$verify}
    if (!$second.complete -or $second.failure -or $second.assertions -ne 2) {throw 'Lost behavior after a second edit'}

    # Ordinary functional edits are not frozen by the previous turn.
    $functional=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        baseStageId=$revision2.stageId;request='以后每次加 10 分钟'
        upsertElements=@{start=@{type='Button';text='Add 10';onClick=@{type='state.increment';key='n';value=10}}}
    } | ConvertFrom-Json
    $result=Invoke-WidgetPreviewCase 'functional-again' @{stageId=$functional.stageId;request='以后每次加 10 分钟'}
    if ($result.goalReview.checked -notcontains 'increment_by_10' -or $functional.committed) {throw 'Explicit behavior change was lost'}

    # The mode name must actually follow the native toggle, not just render a static label.
    $switch.root='body'
    $switch.elements.body=@{type='Stack';children=@('mode','choice')}
    $switch.elements.mode=@{type='Text';text="`${state.active ? 'Active' : 'Idle'}";style='hero'}
    $switchStage=Invoke-WidgetPreviewTool deskbox_upsert_widget @{
        manifestJson=($switch|ConvertTo-Json -Compress -Depth 12);request='在两种状态之间来回切换'
    } | ConvertFrom-Json
    $labels=Invoke-WidgetPreviewCase 'bound-toggle' @{
        stageId=$switchStage.stageId;steps=@(
            @{op='assert';id='mode';text='Idle'},@{op='toggle';id='choice'},@{op='assert';id='mode';text='Active'},
            @{op='toggle';id='choice'},@{op='assert';id='mode';text='Idle'}
        )
    }
    if ($labels.failure -or $labels.assertions -ne 3) { throw "Switch label did not follow its state. Inspect $evidence" }
    $target = $labels.nodes | Where-Object id -EQ 'choice'
    if (!$target.hitTestVisible -or $target.visibleHeight -lt 32 -or
        ($labels.visualReview.issues | Where-Object code -EQ 'visual.target')) {
        throw "Native switch target is too small. Inspect $evidence"
    }
    Write-Output "Native preview smoke passed. Evidence in $evidence"
}
