#requires -Version 7.2
param([string]$Executable, [string]$OutputDirectory, [scriptblock]$Check)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$evidence = [IO.Path]::GetFullPath($OutputDirectory)
$root = Join-Path $evidence 'data-root'
[void][IO.Directory]::CreateDirectory($root)
$hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))
$scope = [Convert]::ToHexString($hash).Substring(0,16)
$oldRoot = $env:DESKBOX_DEV_DATA_ROOT
$application = $null
$rpc = $null
$sequence = 0

function Invoke-WidgetPreviewTool([string]$Name, [hashtable]$Arguments, [switch]$Image) {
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
    if ($Image) {
        $imagePart = $response.result.content | Where-Object type -EQ 'image' | Select-Object -First 1
        if (!$imagePart.data) { throw "No image in $Name response" }
        return $imagePart.data
    }
    return $response.result.content[0].text
}

function Test-WidgetPreviewRoot {
    $spec = Invoke-WidgetPreviewTool deskbox_get_widget_spec @{}
    $expected = Join-Path $root 'data/custom-widgets'
    if (!$spec.Contains("Widgets Workspace Root: $expected", [StringComparison]::OrdinalIgnoreCase)) {
        throw "The build did not honor the isolated root. Use a Debug executable."
    }
    $contract = [regex]::Match($spec, 'MCP contract (\d+); manifest schema')
    if (!$contract.Success) { throw 'The preview executable did not report its MCP contract.' }
    return $spec.Contains("host MCP contract: $($contract.Groups[1].Value).")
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
    # A new preview profile should not add a file widget or claim desktop hotkeys.
    $settingsPath = Join-Path $root 'data/settings.json'
    if (!(Test-Path -LiteralPath $settingsPath)) {
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $settingsPath))
        $settings = @{
            hasCompletedOnboarding=$true; hasResolvedInitialFileWidgetSetup=$true
            silentStartup=$true; autoStart=$false; autoStartDefaultApplied=$true
            globalHotkeyEnabled=$false; clipboardHotkeyEnabled=$false; searchHotkeyEnabled=$false
        }
        [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Compress))
    }
    $application = Start-Process -FilePath $exe -WorkingDirectory $info.WorkingDirectory -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    while (!(Test-WidgetPreviewRoot)) {
        if ($application.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'The isolated UI host did not start.' }
        Start-Sleep -Milliseconds 250
    }

    & $Check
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
