param([string]$Engine = (Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference = 'Stop'
$Engine = [IO.Path]::GetFullPath($Engine)
if (!(Test-Path -LiteralPath $Engine)) { throw 'Build Release first.' }
$lab = Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-cdn-' + [Guid]::NewGuid().ToString('N'))
$original = Get-Location
function Invoke-Engine([string[]]$Arguments, [int]$Expected=0) {
    $savedPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $lines = & dotnet $Engine @Arguments 2>&1
        $rc = $LASTEXITCODE
    } finally { $ErrorActionPreference = $savedPreference }
    $lines | ForEach-Object { Write-Host $_ }
    if ($rc -ne $Expected) { throw "Unexpected engine exit code $rc, wanted $Expected" }
    return ($lines -join [Environment]::NewLine)
}
try {
    New-Item -ItemType Directory -Path $lab | Out-Null
    New-Item -ItemType File -Path (Join-Path $lab '.steampatch-lab') | Out-Null
    Set-Location $lab
    $args1 = @('-app','1007','-depot','1004','-manifest','7604377918839582995','-dir',$lab,'-low-space','-max-downloads','8','-memory-budget-mib','64')
    $planArgs = @('-app','1007','-depot','1004','-manifest','7604377918839582995','-dir',$lab,'-plan-only')
    function Read-Plan {
        $output = Invoke-Engine $planArgs
        $line = @($output -split '?
' | Where-Object { $_ -like 'STEAMPATCH_PLAN *' })
        if ($line.Count -ne 1) { throw 'Expected one plan' }
        return ($line[0].Substring(16) | ConvertFrom-Json)
    }
    $plan = Read-Plan
    if ($plan.Depots[0].ManifestId -ne '7604377918839582995' -or $plan.TargetBytes -ne 67863136 -or
        $plan.DownloadUpperBytes -ne 67863136 -or $plan.CompressedUpperBytes -ne 24251776 -or $plan.GrowthBytes -ne 67863136) { throw 'Empty plan mismatch' }
    if (Test-Path (Join-Path $lab 'steamclient.dll')) { throw 'Plan created payload' }
    if (Test-Path (Join-Path $lab '.DepotDownloader/depot.config')) { throw 'Plan changed installed config' }
    $output = Invoke-Engine $args1
    $budgetLine = @($output -split '\r?\n' | Where-Object { $_ -like 'STEAMPATCH_BUDGET *' })
    if ($budgetLine.Count -ne 1) { throw 'Expected transfer budget record' }
    $budget = $budgetLine[0].Substring(18) | ConvertFrom-Json
    if ($budget.BudgetMiB -ne 64 -or $budget.RequestedWorkers -ne 8 -or $budget.Workers -ne 6 -or $budget.EstimatedActiveBytes -gt 64MB) { throw 'Unexpected low memory budget plan' }
    Write-Output 'CDN_TRANSFER_BUDGET_PASS'
    $ioLine = @($output -split '\r?\n' | Where-Object { $_ -like 'STEAMPATCH_IO *' })
    if ($ioLine.Count -ne 1) { throw 'Expected scoped IO record' }
    $io = $ioLine[0].Substring(14) | ConvertFrom-Json
    if ($io.BatchFiles -ne 16 -or $io.PeakQueuedChunks -ne 69 -or $io.PeakWriteHandles -lt 1 -or $io.PeakWriteHandles -gt $budget.Workers -or $io.ActiveWriteHandles -ne 0) { throw 'Scoped IO mismatch' }
    Write-Output 'CDN_SCOPED_IO_PASS'
    $configHash = (Get-FileHash (Join-Path $lab '.DepotDownloader/depot.config') -Algorithm SHA256).Hash
    $plan = Read-Plan
    if ($plan.DownloadUpperBytes -ne 0 -or $plan.GrowthBytes -ne 0 -or $plan.SamePositionBytes -ne 67863136) { throw 'No-op plan mismatch' }
    if ((Get-FileHash (Join-Path $lab '.DepotDownloader/depot.config') -Algorithm SHA256).Hash -ne $configHash) { throw 'Plan changed config' }
    $meta = Join-Path $lab '.DepotDownloader'
    $acf = Join-Path $meta 'appmanifest_1007.acf'
    [IO.File]::WriteAllText($acf,'"AppState" { "appid" "1007" "name" "Fixture" "installdir" "Fixture" "buildid" "10" "StateFlags" "6" "InstalledDepots" { "1004" { "manifest" "1" "size" "1" } } }')
    $digest = (Get-FileHash $acf -Algorithm SHA256).Hash
    $pending = Join-Path $meta 'pending-1004.json'
    [IO.File]::WriteAllText($pending,'{"App":1007,"Depot":1004,"Target":7604377918839582995,"Previous":7604377918839582995}')
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',$digest) 1
    $dll = Join-Path $lab 'steamclient.dll'
    $stream = [IO.File]::Open($dll,'Open','ReadWrite','None')
    try {
        $stream.Position=12345; $b=$stream.ReadByte(); $stream.Position=12345
        $stream.WriteByte([byte]($b -bxor 255)); $stream.Flush($true)
    } finally { $stream.Dispose() }
    $damagedHash = (Get-FileHash $dll -Algorithm SHA256).Hash
    $plan = Read-Plan
    if ($plan.DownloadUpperBytes -ne 1048576 -or $plan.CompressedUpperBytes -ne 443088 -or $plan.GrowthBytes -ne 0) { throw 'Repair plan mismatch' }
    if ((Get-FileHash $dll -Algorithm SHA256).Hash -ne $damagedHash -or !(Test-Path $pending)) { throw 'Plan mutated file or journal' }
    Write-Output 'THREE_PLAN_SCENARIOS_PASS'
    $output = Invoke-Engine $args1
    if ($output -notmatch 'Downloaded 443088 bytes \(1048576 bytes uncompressed\)' -or (Test-Path $pending)) { throw 'Repair did not meet exact acceptance' }
    if ((Get-FileHash $dll -Algorithm SHA1).Hash -ne '196A7C3DFC6018E27FE6552F62416A37BB3E9A31') { throw 'Repair hash mismatch' }
    $output = Invoke-Engine $args1
    if ($output -notmatch 'Total downloaded: 0 bytes') { throw 'No-op fetched data' }
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',('0'*64)) 1
    if ((Get-FileHash $acf -Algorithm SHA256).Hash -ne $digest) { throw 'Failed handoff mutated original' }
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',$digest)
    if ((Get-FileHash "$acf.$digest.bak" -Algorithm SHA256).Hash -ne $digest) { throw 'Backup mismatch' }
    if ((Get-Content $acf -Raw) -notmatch '"manifest"\s+"7604377918839582995"') { throw 'Handoff target missing' }
    Write-Output 'CDN_ACCEPTANCE_PASS'
} finally {
    Set-Location $original
    if (Test-Path -LiteralPath $lab) { Remove-Item -LiteralPath $lab -Force -Recurse }
}
