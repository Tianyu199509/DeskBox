param(
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Study = 'Performance',
    [int]$Rounds = 3,
    [string[]]$Cases = @('folders','links','mixed1000','managed1000','managed3000','mixed3000','folders1000','mixed5000')
)
$ErrorActionPreference = 'Stop'
if (Test-Path $OutputDirectory) {throw 'Choose a new output directory'}
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
foreach ($repeat in 1..$Rounds) {
    foreach ($case in $Cases) {
        $order = if ($repeat % 2) { @('before','after') } else { @('after','before') }
        foreach ($version in $order) {
            $bin = if ($version -eq 'before') { $Before } else { $After }
            $results = & "$PSScriptRoot\Run.ps1" -Bin $bin -Study $Study -Rounds 1 -Cases @($case)
            foreach ($line in $results) {
                $item = $line | ConvertFrom-Json
                $item.round = $repeat
                $item | ConvertTo-Json -Compress | Add-Content "$OutputDirectory\$version.jsonl" -Encoding UTF8
                if ($item.phase -in 'open','jump') {
                    Write-Host "$version $case round=$repeat $($item.phase) list=$($item.list) available=$($item.usable) full=$($item.full)"
                }
            }
        }
    }
}
