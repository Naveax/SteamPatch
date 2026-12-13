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
    $denied = Invoke-Engine ($args1+@('-space-limit-mib','128')) 1
    if($denied -notmatch 'Insufficient aggregate free space' -or $denied -notmatch '"Fits":false'){throw 'Expected allocation admission denial'}
    if((Test-Path (Join-Path $lab 'steamclient.dll')) -or (Test-Path (Join-Path $lab '.DepotDownloader/depot.config')) -or
        @(Get-ChildItem (Join-Path $lab '.DepotDownloader') -Filter 'pending-*.json').Count -ne 0){throw 'Denied admission created payload/config/journal'}
    $output = Invoke-Engine ($args1+@('-space-limit-mib','130'))
    $spaceLine=@($output -split '\r?\n' | Where-Object { $_ -like 'STEAMPATCH_SPACE *' })
    if($spaceLine.Count -ne 1){throw 'Expected allocation record'}
    $space=$spaceLine[0].Substring(16)|ConvertFrom-Json
    if(!$space.Fits -or $space.EffectiveFreeBytes -ne 130MB -or $space.AllocationGrowthBytes -lt 67863136 -or
        $space.AllocationGrowthBytes+$space.ReserveBytes -gt $space.EffectiveFreeBytes){throw 'Allocation admission mismatch'}
    Write-Output "CDN_DISK_BUDGET_PASS growth=$($space.AllocationGrowthBytes) unit=$($space.AllocationUnit) cap=$($space.EffectiveFreeBytes)"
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
    # Current handoff has no caller-supplied build or historical target. The old fixture
    # path remains separate. Re-fetch the manifest even if its cached sidecar is damaged.
    $currentOriginal = '"AppState" { "appid" "1007" "name" "Fixture" "installdir" "Fixture" "buildid" "11" "StateFlags" "6" "InstalledDepots" { "1004" { "manifest" "1" "size" "1" } } }'
    [IO.File]::WriteAllText($acf,$currentOriginal)
    $currentHash=(Get-FileHash $acf -Algorithm SHA256).Hash
    $currentArgs=@('-app','1007','-depot','1004','-dir',$lab,'-lab-finalize-current',$currentHash)
    function Assert-Unchanged([string]$hash) {
        if((Get-FileHash $acf -Algorithm SHA256).Hash -ne $hash -or (Test-Path "$acf.$hash.bak")) {throw 'Denied current handoff mutated ACF or backup'}
    }
    $null=Invoke-Engine ($currentArgs+@('-manifest','7604377918839582995')) 1
    Assert-Unchanged $currentHash
    $null=Invoke-Engine ($currentArgs+@('-branch','not-a-real-branch')) 1
    Assert-Unchanged $currentHash
    $null=Invoke-Engine ($currentArgs[0..6]+@(('0'*64))) 1
    Assert-Unchanged $currentHash
    [IO.File]::WriteAllText($pending,'{"App":1007,"Depot":1004,"Target":7604377918839582995,"Previous":7604377918839582995}')
    $null=Invoke-Engine $currentArgs 1
    Assert-Unchanged $currentHash
    Remove-Item -LiteralPath $pending
    $duplicate=$currentOriginal.Replace('"buildid" "11"','"buildid" "11" "BuildID" "12"')
    [IO.File]::WriteAllText($acf,$duplicate)
    $duplicateHash=(Get-FileHash $acf -Algorithm SHA256).Hash
    $null=Invoke-Engine ($currentArgs[0..6]+@($duplicateHash)) 1
    Assert-Unchanged $duplicateHash
    [IO.File]::WriteAllText($acf,$currentOriginal.Replace('"1004" {','"1005" {'))
    $wrongSetHash=(Get-FileHash $acf -Algorithm SHA256).Hash
    $null=Invoke-Engine ($currentArgs[0..6]+@($wrongSetHash)) 1
    Assert-Unchanged $wrongSetHash
    [IO.File]::WriteAllText($acf,$currentOriginal)
    $stream=[IO.File]::Open($dll,'Open','ReadWrite','None')
    try{$stream.Position=12345;$originalByte=$stream.ReadByte();$stream.Position=12345;$stream.WriteByte([byte]($originalByte -bxor 255));$stream.Flush($true)}finally{$stream.Dispose()}
    $null=Invoke-Engine $currentArgs 1
    Assert-Unchanged $currentHash
    $stream=[IO.File]::Open($dll,'Open','ReadWrite','None')
    try{$stream.Position=12345;$stream.WriteByte([byte]$originalByte);$stream.Flush($true)}finally{$stream.Dispose()}
    $sidecar=Join-Path $meta '1004_7604377918839582995.manifest.sha'
    [IO.File]::WriteAllBytes($sidecar,(New-Object byte[] 20))
    $before=@(Get-ChildItem $lab -File -Recurse|Where-Object {$_.FullName -notlike "$meta\*" -and $_.Name -ne '.steampatch-lock'}|Get-FileHash -Algorithm SHA256|Sort-Object Path)
    $configBefore=(Get-FileHash (Join-Path $meta 'depot.config') -Algorithm SHA256).Hash
    $output=Invoke-Engine $currentArgs
    if($output -notmatch 'CURRENT_LAB_HANDOFF_PASS app=1007 build=([0-9]+) depots=1 bytes=67863136'){throw 'Current handoff proof missing'}
    $serverBuild=$Matches[1]
    if($serverBuild -eq '11' -or $output -notmatch 'Downloading depot 1004 manifest' -or ([regex]::Matches($output,'Got AppInfo for 1007')).Count -lt 3){throw 'Fresh correspondence missing'}
    if((Get-Content $acf -Raw) -notmatch ('"buildid"\s+"'+$serverBuild+'"')){throw 'Server build not committed'}
    if((Get-FileHash "$acf.$currentHash.bak" -Algorithm SHA256).Hash -ne $currentHash){throw 'Current backup mismatch'}
    $after=@(Get-ChildItem $lab -File -Recurse|Where-Object {$_.FullName -notlike "$meta\*" -and $_.Name -ne '.steampatch-lock'}|Get-FileHash -Algorithm SHA256|Sort-Object Path)
    if(Compare-Object $before $after -Property Path,Hash){throw 'Current handoff changed payload'}
    if((Get-FileHash (Join-Path $meta 'depot.config') -Algorithm SHA256).Hash -ne $configBefore){throw 'Current handoff changed depot config'}
    if(@([IO.File]::ReadAllBytes($sidecar)|Where-Object {$_ -ne 0}).Count -ne 0){throw 'Current handoff rewrote untrusted cache'}
    Write-Output "CURRENT_HANDOFF_ACCEPTANCE_PASS denied=7 serverBuild=$serverBuild"
    Write-Output 'CDN_ACCEPTANCE_PASS'
} finally {
    Set-Location $original
    if (Test-Path -LiteralPath $lab) { Remove-Item -LiteralPath $lab -Force -Recurse }
}
