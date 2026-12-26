# Checks only the Glide Rust process, its own framebuffers and an isolated profile.
param([string]$Exe = "$PSScriptRoot\target\release\glide-rust.exe")
$ErrorActionPreference = "Stop"
$exePath = (Resolve-Path -LiteralPath $Exe).Path
$out = Join-Path $PSScriptRoot ("checks\ui-" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$desk = Join-Path $out "Desktop"
New-Item -ItemType Directory -Path $desk | Out-Null
foreach ($name in "Проекты","Снимки","Наброски","Материалы") {
    New-Item -ItemType Directory -Path (Join-Path $desk $name) | Out-Null
}
foreach ($name in "Список дел.txt","Встреча.md","Проект.txt","Планы.csv") {
    Set-Content -LiteralPath (Join-Path $desk $name) -Value "Проверка" -Encoding utf8
}
$tab = @{id=1;name="Проекты";folder=$desk;sort="Name";descending=$false;list=$false;order=@()}
$tab2 = $tab.Clone()
$tab2.id=2
$tab2.name="Материалы"
$tab2.folder=Join-Path $desk "Материалы"
$panel = @{id=3;tabs=@($tab,$tab2);active=0;x=45;y=80;w=510;h=350;collapsed=$false;locked=$false;visible=$true}
$extra = @{
    tasks=@(@{text="Подготовить проект";important=$true;date=(Get-Date -Format yyyy-MM-dd);time="17:00"},@{text="Проверить отчёт";done=$true},@{text="Встреча с командой";date=(Get-Date).AddDays(1).ToString("yyyy-MM-dd")})
    notes=@(("План проекта"+[Environment]::NewLine+"Обсудить материалы и собрать первую версию."), "Идеи для оформления")
    weather=@{city=@{name="Казань";latitude=55.79;longitude=49.12};received=1;data=@{
        current=@{time="2026-09-07T12:30";temperature_2m=12.2;weather_code=2;wind_speed_10m=3.1;is_day=1}
        daily=@{time=@("2026-09-07","2026-09-08","2026-09-09");temperature_2m_max=@(17,18,16);temperature_2m_min=@(6,8,7);weather_code=@(0,3,61)}
    }}
}
$days = @(7..13 | ForEach-Object { "2026-09-{0:00}" -f $_ })
$extra.weather.data.current.relative_humidity_2m=62
$extra.weather.data.current.apparent_temperature=11
$extra.weather.data.daily=@{time=$days;temperature_2m_max=@(17,18,16,16,15,14,12);temperature_2m_min=@(6,8,7,5,4,3,3);weather_code=@(0,3,61,95,77,1,45)}
$extra.weather.units=@{pack=3}
$extra.weather.data.hourly=@{
    time=@(foreach($day in $days){foreach($h in 0..23){"{0}T{1:00}:00" -f $day,$h}})
    temperature_2m=@(0..167|ForEach-Object{[int](12+4*[math]::Sin(($_-8)*0.262))})
    weather_code=@(2,2,1,1,0,0,2)*24
    precipitation_probability=@(10,15,10,10,5,5,12)*24
    is_day=@(0..167|ForEach-Object{[int](($_%24)-ge 7 -and ($_%24)-lt 19)})
}
$layout = @{panels=@($panel);dark=$true;single_click=$false;icon_size=40;extras=$extra}
$profileFile = Join-Path $out "layout.json"
$extra.weather.data.details=@{pressure=1012;clouds=60;visibility_m=9200;precipitation_mm=0.2;uv=3;sunrise="05:00";sunset="18:12"}
$layout | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $profileFile -Encoding utf8
$previous = $env:GLIDE_RUST_TEST_PROFILE
$env:GLIDE_RUST_TEST_PROFILE = $out
try {
    $p = Start-Process -FilePath $exePath -WorkingDirectory $out -ArgumentList "--check-ui" -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $out "errors.txt")
    if (!$p.WaitForExit(120000)) { throw "Проверка не завершилась. PID $($p.Id)" }
    if ($p.ExitCode -ne 0) { throw "Ошибка запуска $($p.ExitCode)" }
    $testInstall = Join-Path $out 'installation\GlideRust'
    if (!(Test-Path -LiteralPath (Join-Path $testInstall 'release-selection.dpapi')) -or
        (Get-FileHash -LiteralPath (Join-Path $testInstall 'Glide Rust.exe')).Hash -ne (Get-FileHash -LiteralPath $exePath).Hash) {
        throw "Установка в тестовую папку не прошла проверку"
    }
    $frames = Get-ChildItem -LiteralPath (Join-Path $out "frames") -Filter "*.png" -File
    $after = Get-Content -LiteralPath $profileFile -Raw | ConvertFrom-Json
    if ($frames.Count -lt 51 -or $after.panels.Count -ne 1 -or $after.extras.tasks.Count -ne 3 -or $after.extras.notes.Count -ne 2) {
        throw "Сохранено кадров $($frames.Count), панелей $($after.panels.Count), задач $($after.extras.tasks.Count), заметок $($after.extras.notes.Count). Профиль $out"
    }
    foreach ($screen in "studio-world","studio-bin","studio-countdown","studio-focus","studio-system","studio-agenda","studio-feed","studio-forecast") {
        foreach ($suffix in "", "-light") {
            $frame = Join-Path $out "frames\$screen$suffix.png"
            if (!(Test-Path -LiteralPath $frame) -or (Get-Item -LiteralPath $frame).Length -lt 8000) { throw "Нет кадра $frame" }
        }
    }
    $diagnostics = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $out "diagnostics.zip"))
    try{
        if($diagnostics.Entries.Count -ne 6){throw "Неверный состав отчёта"}
        foreach($entry in $diagnostics.Entries){
            $reader = [IO.StreamReader]::new($entry.Open())
            try{$body=$reader.ReadToEnd()}finally{$reader.Dispose()}
            if($body.Contains($out) -or $body.Contains("Встреча с командой") -or $body.Contains("Подготовить проект") -or $body.Contains("Очень длинное название города") -or $body.Contains("Казань")){throw "Личные данные в диагностике"}
        }
    }finally{$diagnostics.Dispose()}
    $manifest = @{schemaVersion=1;id="check";name="Пример";root="a";elements=@{a=@{type="Text";text="Образец"}}} | ConvertTo-Json -Depth 6 -Compress
    $calls = @(
        @{jsonrpc="2.0";id=1;method="initialize";params=@{protocolVersion="2025-06-18"}}
        @{jsonrpc="2.0";id=2;method="tools/list"}
        @{jsonrpc="2.0";id=3;method="tools/call";params=@{name="glide_validate_manifest";arguments=@{manifestJson=$manifest}}}
        @{jsonrpc="2.0";id=4;method="tools/call";params=@{name="glide_stage_widget";arguments=@{manifestJson=$manifest}}}
        @{jsonrpc="2.0";id=5;method="tools/call";params=@{name="glide_stage_widget";arguments=@{manifestJson=$manifest;commit=$true}}}
    )
    $inputFile = Join-Path $out "requests.jsonl"
    $outputFile = Join-Path $out "response.jsonl"
    $lines = $calls | ForEach-Object {ConvertTo-Json $_ -Compress -Depth 10}
    [IO.File]::WriteAllLines($inputFile,[string[]]$lines,[Text.UTF8Encoding]::new($false))
    $hash = (Get-FileHash -LiteralPath $profileFile).Hash
    $server = Start-Process -FilePath $exePath -WorkingDirectory $out -ArgumentList "--mcp" -WindowStyle Hidden -PassThru -RedirectStandardInput $inputFile -RedirectStandardOutput $outputFile
    if (!$server.WaitForExit(10000) -or $server.ExitCode -ne 0) {throw "Ошибка MCP"}
    $replies = @(Get-Content -LiteralPath $outputFile -Encoding utf8 | ForEach-Object {ConvertFrom-Json $_})
    if ($replies.Count -ne 5 -or $replies[0].result.serverInfo.name -ne "glide-rust" -or $replies[1].result.tools.Count -lt 32 -or
        $replies[2].result.isError -ne $false -or $replies[3].result.isError -ne $false -or $replies[4].result.isError -ne $true -or
        @(Get-ChildItem (Join-Path $out "inbox") -File -Filter "*.json").Count -ne 1 -or $hash -ne (Get-FileHash -LiteralPath $profileFile).Hash) {
        throw "Ошибка проверки изоляции MCP в $out"
    }
    foreach ($name in "glide_todo_list","glide_todo_add","glide_note_merge","glide_note_open","glide_todo_note_batch","glide_upsert_widget","glide_push_widget_data") {
        if($name -notin $replies[1].result.tools.name){throw "Нет команды $name"}
    }
    foreach ($name in "preferences","preferences-keys","preferences-applied","reminder-settings","webdav-history","panels-review","restore-review","search-widget","glance","glance-month","glance-editorial","glance-today","glance-week","weather-details","panel","widget","instance","bar","quick"){
        if(!(Test-Path -LiteralPath (Join-Path $out "frames\$name.png"))){throw "Не найден кадр $name"}
    }
    $jsFile = Join-Path $out "script-result.json"
    $worker = Start-Process -FilePath $exePath -WorkingDirectory $out -ArgumentList "--studio","selftest" -WindowStyle Hidden -PassThru -RedirectStandardOutput $jsFile
    if (!$worker.WaitForExit(18000) -or $worker.ExitCode -ne 0){throw "Ошибка изолированного процесса JavaScript"}
    $result = Get-Content -LiteralPath $jsFile -Encoding utf8 -Raw | ConvertFrom-Json
    if ($result.worker -ne 'boa' -or $result.result -ne 42 -or !$result.loopStopped -or !$result.restricted){throw "Неверный ответ JavaScript"}
    $manifestPath=Join-Path $out 'example.json'
    [IO.File]::WriteAllText($manifestPath,$manifest,[Text.UTF8Encoding]::new($false))
    foreach($step in @("preview example.json preview.png","export example.json example.dbxwidget","validate example.dbxwidget","diagnose example.json")){
        $proc=Start-Process -FilePath $exePath -WorkingDirectory $out -ArgumentList "--studio $step" -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $out ($step.Split(" ")[0]+".log"))
        if(!$proc.WaitForExit(15000) -or $proc.ExitCode -ne 0){throw "Ошибка проверки $step"}
    }
    $thumbIn=Join-Path $out "icon-input.txt"
    $thumbOut=Join-Path $out "icon.bin"
    $payload=ConvertTo-Json -InputObject @((Join-Path $out 'preview.png'),$true) -Compress
    [IO.File]::WriteAllText($thumbIn,$payload+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
    $proc=Start-Process -FilePath $exePath -WorkingDirectory $out -ArgumentList "--thumbnail-worker" -PassThru -WindowStyle Hidden -RedirectStandardInput $thumbIn -RedirectStandardOutput $thumbOut
    if(!$proc.WaitForExit(15000) -or $proc.ExitCode -ne 0){throw "Ошибка процесса миниатюр"}
    $pix=[IO.File]::ReadAllBytes($thumbOut)
    if($pix.Length -lt 6 -or [Math]::Max($pix[0],$pix[1]) -ne 96 -or $pix.Length -ne (2+4*[int]$pix[0]*[int]$pix[1])){throw "Ошибка размера миниатюры $($pix.Length)"}
    if ($hash -ne (Get-FileHash -LiteralPath $profileFile).Hash){throw 'Проверка затронула исходный профиль'}
    Write-Output $out
} finally {
    $env:GLIDE_RUST_TEST_PROFILE=$previous
}
