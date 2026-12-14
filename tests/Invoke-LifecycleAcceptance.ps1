param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$root=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-lifecycle-'+[guid]::NewGuid().ToString('N'))
$apps=Join-Path $root 'steamapps';$payload=Join-Path $apps 'common\Fixture'
$acf=Join-Path $apps 'appmanifest_1007.acf'
$initial='"AppState" { "appid" "1007" "installdir" "Fixture" "StateFlags" "4" "BytesToDownload" "100" "BytesDownloaded" "100" "BytesToStage" "200" "BytesStaged" "200" "StagingSize" "0" }'
$script:passed=0
function Check([string]$name,[bool]$certain,[int]$pending,[int]$staging,[int]$recovery,[int]$unreadable){
    $before=@(Get-ChildItem -LiteralPath $root -File -Recurse -Force|Get-FileHash -Algorithm SHA256)
    $o=@(& dotnet $Engine --steam-lifecycle-fixture $root)
    if($LASTEXITCODE -ne 0 -or $o.Count -ne 1 -or $o[0] -notlike 'STEAMPATCH_LIFECYCLE *'){throw 'Missing lifecycle record'}
    $p=$o[0].Substring('STEAMPATCH_LIFECYCLE '.Length)|ConvertFrom-Json
    if($p.InventoryCertain -ne $certain -or $p.PendingTransfers -ne $pending -or $p.StagingEntries -ne $staging -or
       $p.RecoveryEntries -ne $recovery -or $p.UnreadableEntries -ne $unreadable -or $p.MutationAuthorized -or
       $p.MayRequestShutdown -ne ($certain -and $pending -eq 0 -and $staging -eq 0 -and $recovery -eq 0)){throw "$name : $($o[0])"}
    if(Compare-Object $before @(Get-ChildItem -LiteralPath $root -File -Recurse -Force|Get-FileHash -Algorithm SHA256) -Property Path,Hash){throw 'Lifecycle probe mutated fixture'}
    if($pending -gt 0 -and @($p.Blockers|Where-Object Kind -eq 'pending').Count -ne $pending){throw 'Missing pending detail'}
    if($unreadable -gt 0 -and @($p.Blockers|Where-Object Kind -in @('invalid-manifest','access-denied','read-error')).Count -ne $unreadable){throw 'Missing unreadable detail'}
    $script:passed++
    Write-Output "LIFECYCLE_CASE_PASS $name"
}
try{
    New-Item -ItemType Directory $payload -Force|Out-Null
    [IO.File]::WriteAllText($acf,$initial)
    Check 'idle' $true 0 0 0 0
    [IO.File]::WriteAllText($acf,$initial.Replace('"StateFlags" "4"','"StateFlags" "1026"'))
    Check 'active' $true 1 0 0 0
    [IO.File]::WriteAllText($acf,$initial.Replace('"BytesStaged" "200"','"BytesStaged" "199"'))
    Check 'stage-counter' $true 1 0 0 0
    [IO.File]::WriteAllText($acf,$initial)
    $staging=Join-Path $apps 'downloading\9999';New-Item -ItemType Directory $staging -Force|Out-Null
    Check 'unrelated-staging' $true 0 1 0 0
    Remove-Item -LiteralPath $staging
    $recovery=Join-Path $payload '.steampatch-lock';New-Item -ItemType File $recovery|Out-Null
    Check 'recovery' $true 0 0 1 0
    Remove-Item -LiteralPath $recovery
    [IO.File]::WriteAllText($acf,$initial.Replace('"StateFlags" "4"','"StateFlags" "invalid"'))
    Check 'malformed' $false 0 0 0 1
    [IO.File]::WriteAllText($acf,$initial)
    [IO.File]::WriteAllText((Join-Path $apps 'appmanifest_1008.acf'),$initial)
    Check 'duplicate-identity' $false 0 0 0 1
    Remove-Item -LiteralPath (Join-Path $apps 'appmanifest_1008.acf')
    $other=Join-Path $root 'other-library'
    $otherApps=Join-Path $other 'steamapps'
    New-Item -ItemType Directory $otherApps -Force|Out-Null
    $idx=Join-Path $apps 'libraryfolders.vdf'
    $escaped=$other.Replace('\','\\')
    [IO.File]::WriteAllText($idx,('"libraryfolders" { "1" { "path" "'+$escaped+'" } }'))
    $old=Join-Path $otherApps 'appmanifest_1007.acf'
    [IO.File]::WriteAllText($old,$initial)
    Check 'historical-duplicate' $false 0 0 0 0
    $p=((& dotnet $Engine --steam-lifecycle-fixture $root).Substring('STEAMPATCH_LIFECYCLE '.Length)|ConvertFrom-Json)
    if($p.MissingPayloadRecords -ne 1 -or $p.DuplicateInstalledApps -ne 0 -or !($p.Blockers.Kind -contains 'historical-duplicate')){throw 'Historical classification differs'}
    New-Item -ItemType Directory (Join-Path $otherApps 'common\Fixture') -Force|Out-Null
    Check 'two-installed-duplicates' $false 0 0 0 0
    $p=((& dotnet $Engine --steam-lifecycle-fixture $root).Substring('STEAMPATCH_LIFECYCLE '.Length)|ConvertFrom-Json)
    if($p.MissingPayloadRecords -ne 0 -or $p.DuplicateInstalledApps -ne 1 -or !($p.Blockers.Kind -contains 'duplicate-installed')){throw 'Duplicate classification differs'}
    Remove-Item -LiteralPath (Join-Path $otherApps 'common\Fixture')
    [IO.File]::WriteAllText($old,$initial.Replace('"StateFlags" "4"','"StateFlags" "6"').Replace('"BytesDownloaded" "100"','"BytesDownloaded" "99"'))
    Check 'pending-orphan' $false 1 0 0 0
    $p=((& dotnet $Engine --steam-lifecycle-fixture $root).Substring('STEAMPATCH_LIFECYCLE '.Length)|ConvertFrom-Json)
    if($p.QueuedUpdates -ne 1 -or $p.ActiveOrUncertainTransfers -ne 0 -or !($p.Blockers.Kind -contains 'ambiguous-duplicate')){throw 'Pending orphan classification differs'}
    Write-Output "STEAMPATCH_LIFECYCLE_ACCEPTANCE_PASS cases=$passed"
}finally{if(Test-Path -LiteralPath $root){Remove-Item -LiteralPath $root -Recurse -Force}}
