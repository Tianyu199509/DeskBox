# Build an x64 portable binary, without embedding local source or account paths.
param([ValidateRange(1,64)][int]$Jobs = 4,[switch]$Offline)
$ErrorActionPreference = "Stop"
$oldFlags = $env:CARGO_ENCODED_RUSTFLAGS
Push-Location -LiteralPath $PSScriptRoot
try {
    $flags = @("-Ctarget-feature=+crt-static","-Clink-arg=/PDBALTPATH:%_PDB%","-Clink-arg=/Brepro")
    $cargoRoot = if ($env:CARGO_HOME) { $env:CARGO_HOME } else {Join-Path $HOME ".cargo"}
    foreach ($entry in @(@($HOME, "home"),@($cargoRoot,"cargo"),@($PSScriptRoot,"glide"))) {
        $root = $entry[0]
        $aliasName = $entry[1]
        $flags += "--remap-path-prefix=$root=$aliasName"
        $flags += "--remap-path-prefix=$($root.Replace('\','/'))=$aliasName"
    }
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    $extra = @()
    if ($Offline) { $extra += "--offline" }
    cargo build --release --locked --target x86_64-pc-windows-msvc -j $Jobs @extra
    if ($LASTEXITCODE -ne 0) { throw "Ошибка сборки Glide Rust" }
    $exe = Join-Path $PSScriptRoot "target\x86_64-pc-windows-msvc\release\glide-rust.exe"
    $content = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe))
    if ($content.Contains($HOME) -or $content.Contains($PSScriptRoot)) {
        throw "В исполняемом файле остались локальные пути"
    }
    & (Join-Path $PSScriptRoot "check.ps1") -Exe $exe
    Get-FileHash -LiteralPath $exe -Algorithm SHA256
} finally {
    Pop-Location
    $env:CARGO_ENCODED_RUSTFLAGS = $oldFlags
}
