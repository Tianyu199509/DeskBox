param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
if (Test-Path "$root\.git" -PathType Container) { throw 'Run in a separate worktree only' }
$app = "$root\src\DeskBox\App.xaml.cs"
$probe = "$root\src\DeskBox\IconBenchProbe.cs"
if (Test-Path $probe) { throw 'Existing probe' }
$original = [IO.File]::ReadAllBytes($app)
$code = [IO.File]::ReadAllText($app)
$constructor = 'DeskBox.Platform.UiDispatch.MarkUiOriginThread();'
$launch = '(protected override async void OnLaunched\(LaunchActivatedEventArgs args\)\s*\{)'
if (!$code.Contains($constructor) -or $code -notmatch $launch) {throw 'Entry points changed'}
$inject = @"
var data = Environment.GetEnvironmentVariable("DESKBOX_DEV_DATA_ROOT");
if (string.IsNullOrEmpty(data) || !Path.GetFullPath(data).StartsWith(Path.Combine(Path.GetTempPath(),"DeskBox-IconBench-"),StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Bench data root required");
DeskBoxDataPathService.TestRootOverride = data;
InitializeComponent();
return;
"@
try {
    Copy-Item $PSScriptRoot\Probe.cs -Destination $probe
    $code = $code.Replace($constructor,$constructor + $inject) -replace $launch,'$1 await MeasureIconsAsync(); return;'
    [IO.File]::WriteAllText($app,$code)
    dotnet build "$root\src\DeskBox" -c Release -p:Platform=x64 -p:NuGetAudit=false -p:RunAnalyzers=false -v:q
    if ($LASTEXITCODE) {throw 'Benchmark build failed'}
    $exe = Get-ChildItem "$root\src\DeskBox\bin\x64\Release" -Filter DeskBox.exe -Recurse | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (!$exe) {throw 'Missing app'}
    New-Item -ItemType Directory -Force $Destination | Out-Null
    Copy-Item "$($exe.DirectoryName)\*" -Destination $Destination -Recurse -Force
} finally {
    [IO.File]::WriteAllBytes($app,$original)
    Remove-Item -LiteralPath $probe
}
