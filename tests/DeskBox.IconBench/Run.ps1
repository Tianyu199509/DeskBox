param([Parameter(Mandatory)][string]$Bin,[Parameter(Mandatory)][string]$Study,
    [string[]]$Cases=@('folders','links','mixed1000','mixed3000','folders1000'),[int]$Rounds=3)
$ErrorActionPreference='Stop'
if ($Study -notmatch '^[a-zA-Z0-9-]+$') {throw 'Invalid study name'}
$exe=(Resolve-Path "$Bin\DeskBox.exe").Path
$fixtures=Join-Path $env:TEMP "DeskBox-IconBench-$Study"
New-Item -ItemType Directory -Force $fixtures | Out-Null
$wsh = New-Object -ComObject WScript.Shell
foreach ($case in $Cases) {
    if ($case -notmatch '^(folders|links|mixed1000|mixed3000|mixed5000|managed1000|managed3000|folders1000)$') {throw 'Invalid fixture'}
    $dir=Join-Path $fixtures $case
    if (!(Test-Path $dir)) {
        New-Item -ItemType Directory $dir | Out-Null
        $size=switch($case){ 'folders' {24} 'links' {34} 'mixed1000' {1000} 'mixed3000' {3000} 'folders1000' {1000} 'mixed5000' {5000} 'managed1000' {1000} 'managed3000' {3000} default {throw 'Unknown case'} }
        for ($i=0;$i -lt $size;$i++) {
            $path=Join-Path $dir ('item-{0:D5}' -f $i)
            if ($case -like 'folders*' -or ($i -eq 0 -and $case -ne 'links')) {
                [void][IO.Directory]::CreateDirectory($path)
                if ($i -eq 0) {for ($j=1;$j -le 20;$j++){[IO.File]::WriteAllText("$path\$j.txt","test")}}
            } elseif ($case -eq 'links' -or $i%5 -eq 0) {
                $lnk = $wsh.CreateShortcut("$path.lnk")
                $lnk.TargetPath = "$env:WINDIR\System32\"+@('cmd','notepad','mspaint','regedit','whoami','findstr','tasklist','where','charmap','calc','winver','conhost','dxdiag')[$i%13]+'.exe'
                if (!(Test-Path $lnk.TargetPath)) { $lnk.TargetPath="$env:WINDIR\explorer.exe" }
                $lnk.Save()
            } else {
                $ext=@("txt","log","ini","csv","xml","md","json")[$i%7]
                [IO.File]::WriteAllText("$path.$ext","sample $i")
            }
        }
    }
}
foreach ($round in 1..$Rounds) {
    foreach ($case in $Cases) {
        $run=Join-Path $fixtures ("{0}-$case-$round-{1}" -f (Split-Path $Bin -Leaf),[guid]::NewGuid().ToString('N'))
        $start=[Diagnostics.ProcessStartInfo]::new($exe)
        $start.UseShellExecute=$false
        $start.CreateNoWindow=$true
        $start.WindowStyle='Hidden'
        $start.WorkingDirectory=Split-Path $exe
        $start.Environment['DESKBOX_DEV_DATA_ROOT']=$run
        $start.Environment['DESKBOX_ICON_BENCH']=Join-Path $fixtures $case
        $process=[Diagnostics.Process]::Start($start)
        $timeout = if ($env:BENCH_WALK -eq '1') {300000} else {75000}
        if (!$process.WaitForExit($timeout)) { $process.Kill($true); throw "Bench timeout $run" }
        Write-Host "Exit $($process.ExitCode) $run"; $metrics=Get-Content "$run\metrics.jsonl" -Encoding UTF8
        if ($process.ExitCode) {throw "Failed $run $metrics"}
        foreach ($line in $metrics) {
            $item=$line|ConvertFrom-Json
            $item|Add-Member case $case
            $item|Add-Member round $round
            $item|ConvertTo-Json -Compress | Tee-Object -FilePath "$Bin\results.jsonl" -Append
        }
    }
}
