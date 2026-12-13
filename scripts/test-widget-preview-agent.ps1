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
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$evidence = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ("../.artifacts/preview-smoke-" + [guid]::NewGuid().ToString("N"))))
$root = Join-Path $evidence 'data-root'
[void][IO.Directory]::CreateDirectory($root)
$hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))
$scope = [Convert]::ToHexString($hash).Substring(0,16)
$oldRoot = $env:DESKBOX_DEV_DATA_ROOT
$application = $null
$rpc = $null
$sequence = 0

function Invoke-WidgetPreviewTool([string]$Name, [hashtable]$Arguments) {
    $script:sequence++
    $request = @{jsonrpc='2.0'; id=$script:sequence; method='tools/call'; params=@{name=$Name; arguments=$Arguments}}
    $rpc.StandardInput.WriteLine(($request | ConvertTo-Json -Compress -Depth 32))
    $rpc.StandardInput.Flush()
    $line = $rpc.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(25)).GetAwaiter().GetResult()
    if (!$line) { throw "MCP disconnected while calling $Name" }
    $response = $line | ConvertFrom-Json -AsHashtable -Depth 64
    if ($response.id -ne $script:sequence -or $response.error -or $response.result.isError) {
        throw "MCP call failed ($Name) $line"
    }
    return $response.result.content[0].text
}

function Test-WidgetPreviewRoot {
    $spec = Invoke-WidgetPreviewTool deskbox_get_widget_spec @{}
    $expected = Join-Path $root 'data/custom-widgets'
    if (!$spec.Contains("Widgets Workspace Root: $expected", [StringComparison]::OrdinalIgnoreCase)) {
        throw "The build did not honor the isolated root. Use a Debug executable."
    }
    return $spec.Contains('host MCP contract: 4.')
}

function Invoke-WidgetPreviewCase([string]$Name, [hashtable]$Options) {
    $json = Invoke-WidgetPreviewTool deskbox_test_widget $Options
    [IO.File]::WriteAllText((Join-Path $evidence "$Name.json"), $json)
    return $json | ConvertFrom-Json -AsHashtable -Depth 64
}

try {
    $env:DESKBOX_DEV_DATA_ROOT = $root
    $info = [Diagnostics.ProcessStartInfo]::new($exe, '--mcp')
    $info.WorkingDirectory = Split-Path -Parent $exe
    $info.CreateNoWindow = $true
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $rpc = [Diagnostics.Process]::Start($info)
    if (Test-WidgetPreviewRoot) { throw 'Unexpected existing host for fresh test scope.' }
    $application = Start-Process -FilePath $exe -WorkingDirectory $info.WorkingDirectory -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    while (!(Test-WidgetPreviewRoot)) {
        if ($application.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'The isolated UI host did not start.' }
        Start-Sleep -Milliseconds 250
    }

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
    Write-Output "Native preview smoke passed. Evidence in $evidence"
}
finally {
    $env:DESKBOX_DEV_DATA_ROOT = $oldRoot
    if ($null -ne $rpc) {
        if (!$rpc.HasExited) { $rpc.StandardInput.Close(); [void]$rpc.WaitForExit(5000) }
        $rpc.Dispose()
    }
    if ($null -ne $application -and !$application.HasExited) {
        $exitSignal = [Threading.EventWaitHandle]::OpenExisting("DeskBox_GracefulExit_" + $scope + "_" + $application.Id)
        try {
            [void]$exitSignal.Set()
            if (!$application.WaitForExit(10000)) { throw "Test host $($application.Id) did not exit." }
        } finally { $exitSignal.Dispose() }
    }
}
