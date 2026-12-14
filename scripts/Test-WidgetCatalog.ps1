#requires -Version 7.2
<#
  Verify a local inline catalog using the client verifier plus detached WinUI previews.
  No upload, signing, or desktop commit. Only signed, verified bytes can be copied to -OutputFile.
#>
[CmdletBinding(DefaultParameterSetName='Catalog')]
param(
    [Parameter(ParameterSetName='Catalog')][string]$Catalog = (Join-Path $PSScriptRoot '../catalog/widgets.v1.json'),
    [Parameter(ParameterSetName='Catalog')][switch]$Draft,
    [Parameter(ParameterSetName='Catalog')][string]$OutputFile,
    [Parameter(Mandatory,ParameterSetName='BuiltIn')][string[]]$BuiltIn,
    [string]$AssertionsFile,
    [string]$Executable = (Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe')
)
$ErrorActionPreference='Stop'
$binary = (Resolve-Path -LiteralPath $Executable).Path
$outDir = Join-Path $PSScriptRoot ("../.artifacts/catalog-review-" + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($outDir)
$checks = if ($AssertionsFile) { Get-Content -Raw -LiteralPath $AssertionsFile | ConvertFrom-Json -AsHashtable -Depth 64 } else { @{} }
if ($Draft -and $OutputFile) { throw 'Drafts cannot be exported as a verified catalog.' }
if ($BuiltIn) {
    $entries = foreach ($key in $BuiltIn) {
        if ($key -notmatch '^[a-z0-9][a-z0-9_-]*$') { throw "Invalid template ID $key" }
        $templatePath = Join-Path $PSScriptRoot "../src/DeskBox/Assets/CustomWidgets/Templates/$key"
        $manifest = Get-Content -LiteralPath (Join-Path $templatePath 'manifest.json') -Raw | ConvertFrom-Json -Depth 64 -AsHashtable
        $locales = @{}
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $templatePath 'locales') -Filter '*.json' -File) {
            if ($file.Name -ne '_meta.json') {
                $locales[$file.BaseName] = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
            }
        }
        $item = @{ id=$key; manifestId=$manifest.id; version=$manifest.version; manifest=$manifest; locales=$locales; minAppVersion=$manifest.minAppVersion }
        $logic=Join-Path $templatePath 'logic.js'
        if (Test-Path -LiteralPath $logic) { $item.logicJs=Get-Content -Raw -LiteralPath $logic }
        $item
    }
    $Draft=$true
    $snapshot=Join-Path $outDir 'builtin-draft.json'
    @{schemaVersion=2;widgets=@($entries)} | ConvertTo-Json -Compress -Depth 80 | Set-Content -LiteralPath $snapshot -Encoding utf8NoBOM
} else {
    $snapshot=Join-Path $outDir 'candidate.json'
    Copy-Item -LiteralPath $Catalog -Destination $snapshot
}
$initialHash=(Get-FileHash -LiteralPath $snapshot).Hash
$arguments=@('widget','validate-catalog','--file',$snapshot)
if ($Draft) { $arguments+='--draft' }
$validation=& $binary @arguments | Out-String
if ($LASTEXITCODE -ne 0) { throw "Catalog validation failed. $validation" }
Write-Host $validation
$entries=(Get-Content -Raw -LiteralPath $snapshot | ConvertFrom-Json -Depth 80 -AsHashtable).widgets
$results=[Collections.Generic.List[object]]::new()
$active=@($entries | Where-Object { !$_.deprecated })
if ($active.Count) {
    & "$PSScriptRoot/Invoke-WidgetPreviewHost.ps1" -Executable $binary -OutputDirectory $outDir -Check {
        foreach ($entry in $active) {
            $key=$entry.id
            if ($key -notmatch '^[a-z0-9][a-z0-9._-]*$') { throw "Invalid template ID $key" }
            $proposal=@{manifestJson=$entry.manifestJson}
            if ($entry.manifest) { $proposal.manifestJson=$entry.manifest | ConvertTo-Json -Compress -Depth 80 }
            if ($entry.logicJs) { $proposal.logicJs=$entry.logicJs }
            if ($entry.locales) { $proposal.locales=$entry.locales }
            $stage=Invoke-WidgetPreviewTool deskbox_upsert_widget $proposal | ConvertFrom-Json -AsHashtable
            if (!$stage.stageId -or $stage.committed) { throw "Invalid preview stage for $key" }
            foreach ($width in 280,480) {
                foreach ($theme in 'light','dark') {
                    $plan=@{ stageId=$stage.stageId; width=$width; theme=$theme; autoTest=$true }
                    if ($checks[$key]) {
                        $plan.steps=$checks[$key].steps
                        if ($checks[$key].sampleData) { $plan.sampleData=$checks[$key].sampleData }
                    }
                    $report=Invoke-WidgetPreviewCase "$key-$width-$theme" $plan
                    $blocking=@($report.issues | Where-Object blocking)
                    $ok=$report.measured -and $report.complete -and !$report.failure -and !$blocking.Count -and
                        (!$checks[$key] -or $report.assertions -gt 0)
                    $results.Add([ordered]@{id=$key;width=$width;theme=$theme;passed=[bool]$ok;assertions=$report.assertions
                        coverage=$report.acceptance.source;visual=$report.visualReview.issueCount;diagnostics=$report.performance.issues})
                }
            }
        }
    }
}
$results | ConvertTo-Json -AsArray -Depth 12 | Set-Content -LiteralPath (Join-Path $outDir 'report.json')
if (($results | Where-Object { !$_.passed }) -or $results.Count -ne $active.Count*4) {
    throw "At least one native check failed or was incomplete. Inspect $outDir"
}
if ((Get-FileHash -LiteralPath $snapshot).Hash -ne $initialHash) { throw 'Catalog changed during review.' }
if ($OutputFile) {
    [IO.File]::Copy($snapshot,[IO.Path]::GetFullPath($OutputFile),$false)
}
Write-Output "Verified $($results.Count) native views. SHA256 $initialHash. Evidence in $outDir"
