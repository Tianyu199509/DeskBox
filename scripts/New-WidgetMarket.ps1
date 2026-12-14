#requires -Version 7.2
<#
.SYNOPSIS
  Prepare immutable widget packages and an offline signing input, or attach an external DER signature.
  Does not access a private key, publish, upload, or modify the source templates.
#>
[CmdletBinding(DefaultParameterSetName='Prepare')]
param(
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$Source,
    [Parameter(Mandatory,ParameterSetName='Attach')][string]$SignatureFile,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(ParameterSetName='Attach')][string]$AssertionsFile,
    [string]$Executable=(Join-Path $PSScriptRoot '../src/DeskBox/bin/x64/Debug/net10.0-windows10.0.22621.0/DeskBox.exe')
)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $Executable).Path
$dest=[IO.Path]::GetFullPath($OutputDirectory)
$payload=Join-Path $dest 'payload.json'
$signingInput=Join-Path $dest 'index.signing-input'
$prefix="DeskBox.WidgetMarket.v2`n"
function Test-DeskBoxMarketPackageSet([string]$File,[switch]$Draft) {
    $arguments=@('widget','validate-market','--file',$File)
    if ($Draft) { $arguments+='--draft' }
    $report=& $exe @arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "DeskBox validation failed. $report" }
    Write-Host $report
}
if ($PSCmdlet.ParameterSetName -eq 'Attach') {
    $json=[IO.File]::ReadAllText($payload)
    $bytes=[Text.Encoding]::UTF8.GetBytes($prefix+$json)
    $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    if ((Get-FileHash -LiteralPath $signingInput).Hash -ne $digest) { throw 'Signing input changed.' }
    $signature=[Convert]::ToHexString([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $SignatureFile).Path))
    $envelope='{"signed":'+$json+',"contentSha256":"'+$digest+'","signature":"'+$signature+'"}'
    $temporary=Join-Path $dest ("verify-"+[guid]::NewGuid().ToString('N')+".json")
    try {
        [IO.File]::WriteAllText($temporary,$envelope)
        # The native review validates the signed envelope and tests the exact packages it references.
        & "$PSScriptRoot/Test-WidgetCatalog.ps1" -MarketIndex $temporary -Executable $exe -AssertionsFile $AssertionsFile
        $site=Join-Path $dest 'catalog.v2.json'
        $mirror=Join-Path $dest 'widgets.v2.json'
        if ((Test-Path -LiteralPath $site) -or (Test-Path -LiteralPath $mirror)) { throw 'Use a fresh output directory.' }
        [IO.File]::Copy($temporary,$site,$false)
        [IO.File]::Copy($temporary,$mirror,$false)
        Write-Output "Verified local indexes and packages in $dest"
    } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
    return
}
if (Test-Path -LiteralPath $dest) { throw 'Use a new output directory.' }
[void][IO.Directory]::CreateDirectory($dest)
$sourcePath=(Resolve-Path -LiteralPath $Source).Path
$inputDoc=[IO.File]::ReadAllText($sourcePath) | ConvertFrom-Json -AsHashtable -Depth 16
$rows=[Collections.Generic.List[object]]::new()
foreach ($record in $inputDoc.templates) {
    $id=$record.id
    if ($id -cnotmatch '^[a-z0-9][a-z0-9_.-]{0,63}$' -or $id.Contains('..')) { throw "Invalid short ID $id" }
    if ($record.deprecated) { $rows.Add([ordered]@{id=$id;deprecated=$true}); continue }
    $folder=if ($record.folder) {
        [IO.Path]::GetFullPath($record.folder,[IO.Path]::GetDirectoryName($sourcePath))
    } else { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../src/DeskBox/Assets/CustomWidgets/Templates/$id")) }
    $manifestPath=Join-Path $folder 'manifest.json'
    $manifest=[IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json -AsHashtable -Depth 64
    $version=$manifest.version
    if ($version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.id -cne "deskbox.$id") { throw "Mismatched release $id" }
    $route="packages/$id/$version.dbxwidget"
    $file=Join-Path $dest $route
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    $names=[ordered]@{}
    $descriptions=[ordered]@{}
    $parts=@('manifest.json')
    if (Test-Path -LiteralPath (Join-Path $folder 'logic.js')) { $parts+='logic.js' }
    $localeDir=Join-Path $folder 'locales'
    if (Test-Path -LiteralPath $localeDir) {
        foreach ($entry in Get-ChildItem -LiteralPath $localeDir -File -Filter '*.json' | Sort-Object Name) {
            if ($entry.Name -notmatch '^(_meta|[a-z]{2,3}(-[A-Za-z0-9]{2,8})*)\.json$') { continue }
            $parts+="locales/$($entry.Name)"
            if ($entry.BaseName -eq '_meta') { continue }
            $translations=[IO.File]::ReadAllText($entry.FullName) | ConvertFrom-Json -AsHashtable
            foreach ($key in 'meta.name','widgetName','name') {
                if (![string]::IsNullOrWhiteSpace($translations[$key])) { $names[$entry.BaseName]=$translations[$key]; break }
            }
            foreach ($key in 'meta.description','widgetDescription','description') {
                if (![string]::IsNullOrWhiteSpace($translations[$key])) { $descriptions[$entry.BaseName]=$translations[$key]; break }
            }
        }
    }
    if (!$names.Count) {
        if ([string]::IsNullOrWhiteSpace($manifest.name) -or $manifest.name.Contains('$i18n.')) {
            throw "$id requires a localized name or a literal manifest name."
        }
        $names['en-US']=$manifest.name
    }
    if (!$descriptions.Count) {
        if ([string]::IsNullOrWhiteSpace($manifest.description) -or $manifest.description.Contains('$i18n.')) {
            throw "$id requires a localized description or a literal manifest description."
        }
        $descriptions['en-US']=$manifest.description
    }
    $zip=[IO.Compression.ZipFile]::Open($file,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($part in $parts) {
            $item=$zip.CreateEntry($part)
            $item.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $stream=$item.Open()
            try { $stream.Write([IO.File]::ReadAllBytes((Join-Path $folder $part))) }
            finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    $meta=[ordered]@{ id=$id;version=$version; minAppVersion=($record.minAppVersion ?? $manifest.minAppVersion ?? '1.6.0')
        category=($record.category ?? 'tools'); featured=[bool]$record.featured; sortOrder=[int]($record.sortOrder ?? 1000)
        tags=@($record.tags | Where-Object { $_ }); icon=($manifest.icon ?? '✨'); names=$names; descriptions=$descriptions
        bundlePath=$route; sha256=(Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant() }
    if ($record.maxAppVersion) { $meta.maxAppVersion=$record.maxAppVersion }
    $rows.Add($meta)
}
$json=[ordered]@{schemaVersion=3;revision=[long]$inputDoc.revision;keyId='official';templates=$rows} | ConvertTo-Json -Depth 12 -Compress
[IO.File]::WriteAllText($payload,$json)
Test-DeskBoxMarketPackageSet $payload -Draft
[IO.File]::WriteAllBytes($signingInput,[Text.Encoding]::UTF8.GetBytes($prefix+$json))
Write-Output "Draft checked. Offline signing input in $signingInput"
