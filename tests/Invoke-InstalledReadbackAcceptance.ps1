param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$base=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-metadata-readback-'+[guid]::NewGuid().ToString('N'))
$apps=Join-Path $base 'steamapps'
$payload=Join-Path $apps 'common\Fixture'
$acf=Join-Path $apps 'appmanifest_1007.acf'
$initial='"AppState" { "appid" "1007" "name" "Fixture" "installdir" "Fixture" "buildid" "42" "TargetBuildID" "42" "StateFlags" "4" "BytesToDownload" "128" "BytesDownloaded" "128" "BytesToStage" "256" "BytesStaged" "256" "StagingSize" "0" "UpdateResult" "0" "InstalledDepots" { "1004" { "manifest" "123" "size" "8" } } }'
$passed=0;$denied=0
function Inventory { @(Get-ChildItem -LiteralPath $base -Recurse -Force -File|Get-FileHash -Algorithm SHA256|Sort-Object Path) }
function Invoke-Check([string]$name,[int]$expected,[string[]]$binding=@('1007','42','1004:123')){
    $before=Inventory
    $previous=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine --verify-installed-metadata $base @binding 2>&1;$code=$LASTEXITCODE}finally{$ErrorActionPreference=$previous}
    if($code -ne $expected){$o|ForEach-Object{Write-Host $_};throw "Unexpected result $name exit=$code"}
    if(Compare-Object $before (Inventory) -Property Path,Hash){throw "Readback mutated fixture $name"}
    if($expected -eq 0){
        $line=@($o|Where-Object{"$_" -like 'STEAMPATCH_INSTALLED_METADATA_PASS *'})
        if($line.Count -ne 1){throw 'Missing proof'}
        $p=("$($line[0])").Substring('STEAMPATCH_INSTALLED_METADATA_PASS '.Length)|ConvertFrom-Json
        if(!$p.LocalMetadataMatches -or $p.PayloadVerified -or $p.ClientRecognitionVerified -or $p.AcfSHA256 -ne (Get-FileHash $acf -Algorithm SHA256).Hash){throw 'Misleading proof'}
        $script:passed++
    }else{$script:denied++}
    Write-Output "READBACK_CASE_PASS $name"
}
try{
    New-Item -ItemType Directory $payload -Force|Out-Null
    [IO.File]::WriteAllText((Join-Path $payload 'game.bin'),'fixture')
    [IO.File]::WriteAllText($acf,$initial)
    Invoke-Check 'completed-historical-counters' 0
    Invoke-Check 'wrong-build' 1 @('1007','43','1004:123')
    Invoke-Check 'wrong-manifest' 1 @('1007','42','1004:124')
    Invoke-Check 'incomplete-depot-set' 1 @('1007','42','1004:123','1005:456')
    foreach($case in @(
        @{Name='state';Old='"StateFlags" "4"';New='"StateFlags" "6"'},
        @{Name='target-build';Old='"TargetBuildID" "42"';New='"TargetBuildID" "43"'},
        @{Name='download-counter';Old='"BytesDownloaded" "128"';New='"BytesDownloaded" "127"'},
        @{Name='stage-counter';Old='"BytesStaged" "256"';New='"BytesStaged" "255"'},
        @{Name='staging-size';Old='"StagingSize" "0"';New='"StagingSize" "1"'},
        @{Name='update-error';Old='"UpdateResult" "0"';New='"UpdateResult" "1"'},
        @{Name='duplicate-field';Old='"buildid" "42"';New='"buildid" "42" "buildid" "42"'},
        @{Name='duplicate-depot';Old='"1004" { "manifest" "123" "size" "8" }';New='"1004" { "manifest" "123" "size" "8" } "1004" { "manifest" "123" "size" "8" }'}
    )){
        [IO.File]::WriteAllText($acf,$initial.Replace($case.Old,$case.New))
        Invoke-Check $case.Name 1
    }
    [IO.File]::WriteAllText($acf,$initial)
    foreach($parent in @('downloading','temp','staging')){
        $path=Join-Path $apps "$parent\1007";New-Item -ItemType Directory $path -Force|Out-Null
        Invoke-Check "target-$parent" 1
        Remove-Item -LiteralPath $path
    }
    $unrelated=Join-Path $apps 'downloading\9999';New-Item -ItemType Directory $unrelated -Force|Out-Null
    Invoke-Check 'unrelated-staging-preserved' 0
    $meta=Join-Path $payload '.DepotDownloader';New-Item -ItemType Directory $meta|Out-Null
    foreach($name in @('pending-1004.json','current-update.json','handoff-witness.json')){
        $p=Join-Path $meta $name;[IO.File]::WriteAllText($p,'{}')
        Invoke-Check $name 1
        Remove-Item -LiteralPath $p
    }
    Invoke-Check 'final-completed' 0
    Write-Output "STEAM_INSTALLED_READBACK_ACCEPTANCE_PASS positive=$passed denied=$denied"
}finally{if(Test-Path -LiteralPath $base){Remove-Item -LiteralPath $base -Recurse -Force}}
