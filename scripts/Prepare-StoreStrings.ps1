[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = (Resolve-Path -LiteralPath $SourceDirectory).ProviderPath
$target = [IO.Path]::GetFullPath($OutputDirectory)
if ($source.TrimEnd('\') -eq $target.TrimEnd('\')) { throw 'Store output must be separate from source.' }
[IO.Directory]::CreateDirectory($target) | Out-Null
$overrides = Get-Content "$PSScriptRoot\StoreChannelStrings.json" -Encoding UTF8 -Raw | ConvertFrom-Json
foreach ($file in Get-ChildItem -LiteralPath $source -Filter '*.json' -File) {
    $culture = $file.BaseName
    $strings = Get-Content -LiteralPath $file.FullName -Encoding UTF8 -Raw | ConvertFrom-Json
    foreach ($key in @($strings.PSObject.Properties.Name)) {
        if ($key -match '^Settings\.(Download\.|About\.(StoreSupport|Wechat)|Dialog\.Support|Search\.Everything\.Download)') {
            $strings.PSObject.Properties.Remove($key)
        }
    }
    # Even error paths that fall back to a generic update key must stay on the Store.
    foreach ($detail in 'ManifestNotFound','AccessDenied','Timeout','NetworkUnavailable','InvalidManifest','HashMissing','HashMismatch','DownloadMissing') {
        $strings."Settings.Update.Detail.$detail" = $strings.'Settings.Update.Detail.StoreUnavailable'
    }
    $strings.'Settings.Update.ManualDownload' = $strings.'Settings.Update.StoreInstall'
    foreach ($key in @($strings.PSObject.Properties.Name)) {
        if ($key -match '^Settings\.Update\.Install.*Body$') {
            $strings.$key = $strings.'Settings.Update.Detail.StoreInstallFailed'
        }
        if ($key -match '^Settings\.Search\.Index\.RustPreview\.|^CustomWidget\.Cap\.local-files-and-commands\.Member\.source-command-') {
            $strings.PSObject.Properties.Remove($key)
        }
    }
    $strings.'Settings.Update.DownloadFailedBody' = '{0} ' + $strings.'Settings.Update.Detail.StoreUnavailable'
    $notice = 'Settings.GlobalHotkey.ElevatedNotice.Description'
    $paragraphs = $strings.$notice -split '\r?\n\r?\n'
    if ($paragraphs.Count -ne 2 -or $paragraphs[0] -match 'Program Files') {
        throw "Review the Direct-only hotkey notice in $culture"
    }
    $strings.$notice = $paragraphs[0]
    foreach ($item in $overrides.$culture.PSObject.Properties) {
        $strings | Add-Member -NotePropertyName $item.Name -NotePropertyValue $item.Value -Force
    }
    $json = ConvertTo-Json -InputObject $strings -Depth 8 -Compress
    if ($json -match 'www\.voidtools\.com|ensure-deskbox\.ps1') { throw "Direct instructions in $culture" }
    [IO.File]::WriteAllText((Join-Path $target $file.Name), $json, [Text.UTF8Encoding]::new($false))
}
