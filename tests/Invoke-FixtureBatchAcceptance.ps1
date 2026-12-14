param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$original=Get-Location
$libs=@()
$request=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-batch-'+[guid]::NewGuid().ToString('N')+'.json')
function Invoke-Engine([string[]]$Arguments,[int]$Expected=0){
    $prev=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine @Arguments 2>&1;$rc=$LASTEXITCODE}finally{$ErrorActionPreference=$prev}
    if($rc -ne $Expected){$o|ForEach-Object{Write-Host $_};throw "Unexpected exit $rc expected $Expected"}
    return ($o -join [Environment]::NewLine)
}
function Digest([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
function Snapshot([string]$root){@(Get-ChildItem -LiteralPath $root -Recurse -Force -File | Where-Object{$_.FullName -notmatch '[\\/]\.DepotDownloader[\\/]' -and $_.Name -notlike '.steampatch-*'} | Get-FileHash -Algorithm SHA256)}
try{
    $fixtures=@(
        @{App=228980;Depot=228989;Old='5753583882400741046';New='2779919052309208394';Build=27272748;Size=25674515},
        @{App=1007;Depot=1004;Old='7604377918839582995';New='7604377918839582995';Build=25329704;Size=67863136}
    )
    $entries=@()
    foreach($f in $fixtures){
        $lib=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-library-delivery-'+[guid]::NewGuid().ToString('N'));$libs+=@($lib)
        $root=Join-Path $lib 'common\Fixture';New-Item -ItemType Directory $root -Force|Out-Null
        [IO.File]::WriteAllText((Join-Path $lib '.steampatch-delivery-fixture'),'SteamPatch-library-fixture-v1')
        New-Item -ItemType File (Join-Path $root '.steampatch-lab')|Out-Null
        Set-Location $root
        $null=Invoke-Engine @('-app',"$($f.App)",'-depot',"$($f.Depot)",'-manifest',$f.Old,'-dir',$root,'-low-space')
        $acf=Join-Path $lib "appmanifest_$($f.App).acf"
        [IO.File]::WriteAllText($acf,('"AppState" { "appid" "{0}" "name" "Fixture" "installdir" "Fixture" "buildid" "1" "StateFlags" "4" "InstalledDepots" {{DEPOT}} }' -replace '\{0\}',"$($f.App)" -replace '\{\{DEPOT\}\}',('{ "'+$f.Depot+'" { "manifest" "'+$f.Old+'" "size" "'+$f.Size+'" } }')))
        Copy-Item -LiteralPath $acf -Destination (Join-Path $root ".DepotDownloader\appmanifest_$($f.App).acf")
        $depots=@{};$depots["$($f.Depot)"]=[uint64]$f.New
        $entries+=@(@{Library=$lib;App=$f.App;Build=$f.Build;Original=(Digest $acf);Depots=$depots;SpaceLimitMiB=65})
    }
    $first=Join-Path $libs[0] 'common\Fixture';$second=Join-Path $libs[1] 'common\Fixture'
    $before1=Snapshot $first;$before2=Snapshot $second
    $bad=@($entries[0].Clone(),$entries[1]);$bad[0].Build=1
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $bad -Depth 6 -Compress))
    $o=Invoke-Engine @('--fixture-batch',$request) 1
    if($o -notmatch 'FIXTURE_BATCH_START 228980' -or $o -match 'FIXTURE_BATCH_START 1007' -or $o -notmatch 'RecoveryRequired' -or (Compare-Object $before1 (Snapshot $first) -Property Path,Hash) -or (Compare-Object $before2 (Snapshot $second) -Property Path,Hash)){throw 'Target mismatch did not fail closed'}
    foreach($e in $entries){if((Digest (Join-Path $e.Library "appmanifest_$($e.App).acf")) -ne $e.Original){throw 'Unexpected ACF mutation'}}
    Write-Output 'FIXTURE_BATCH_STALE_TARGET_DENIED nextAppStarted=0'
    $small=@($entries[0].Clone(),$entries[1]);$small[0].SpaceLimitMiB=63
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $small -Depth 6 -Compress))
    $o=Invoke-Engine @('--fixture-batch',$request) 1
    if($o -notmatch 'FIXTURE_BATCH_SPACE .*"App":228980.*"EffectiveFreeBytes":66060288.*"Fits":false' -or
       $o -match 'FIXTURE_BATCH_START 1007' -or (Compare-Object $before1 (Snapshot $first) -Property Path,Hash) -or
       (Compare-Object $before2 (Snapshot $second) -Property Path,Hash)){throw 'Low budget rejection differs'}
    foreach($e in $entries){if((Digest (Join-Path $e.Library "appmanifest_$($e.App).acf")) -ne $e.Original){throw 'Unexpected ACF mutation after budget denial'}}
    Write-Output 'FIXTURE_BATCH_SPACE_DENIED capMiB=63 nextAppStarted=0'
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $entries -Depth 6 -Compress))
    $o=Invoke-Engine @('--fixture-batch',$request)
    $o|Write-Output
    if(@($o -split '\r?\n'|Where-Object{$_ -match 'FIXTURE_BATCH_SPACE .*"EffectiveFreeBytes":68157440.*"Fits":true'}).Count -ne 2){throw 'Both capped jobs must provide space evidence'}
    if($o -notmatch '(?s)FIXTURE_BATCH_START 228980.*FIXTURE_BATCH_VERIFIED 228980.*FIXTURE_BATCH_START 1007.*FIXTURE_BATCH_VERIFIED 1007'){throw 'Batch order differs'}
    foreach($e in $entries){$acf=Join-Path $e.Library "appmanifest_$($e.App).acf";$meta=Join-Path $e.Library "common\Fixture\.DepotDownloader\appmanifest_$($e.App).acf";if((Digest $acf) -eq $e.Original -or (Digest $acf) -ne (Digest $meta)){throw 'External commit mismatch'}}
    $after1=Snapshot $first;$after2=Snapshot $second
    $o=Invoke-Engine @('--fixture-batch',$request)
    if($o -notmatch '(?s)FIXTURE_BATCH_VERIFIED 228980.*FIXTURE_BATCH_VERIFIED 1007' -or (Compare-Object $after1 (Snapshot $first) -Property Path,Hash) -or (Compare-Object $after2 (Snapshot $second) -Property Path,Hash)){throw 'Batch rerun changed payload'}
    Write-Output 'FIXTURE_BATCH_ACCEPTANCE_PASS verified=2 staleTargetDenied=1 insufficientSpaceDenied=1 capMiB=65 rerun=2 payloadCopies=0'
}finally{Set-Location $original;foreach($lib in $libs){if(Test-Path -LiteralPath $lib){Remove-Item -LiteralPath $lib -Recurse -Force}};if(Test-Path -LiteralPath $request){Remove-Item -LiteralPath $request -Force}}
