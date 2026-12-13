param(
    [Parameter(Mandatory=$true)][ValidateSet('SelfTest','AcceptedCopy','Rehearse')][string]$Action,
    [string]$Engine,
    [string]$LabDirectory,
    [switch]$Apply
)
$ErrorActionPreference='Stop'
function Hash([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
function RequirePlain([string]$path){
    $p=[IO.Path]::GetFullPath($path)
    while($p){
        if(Test-Path -LiteralPath $p){
            if((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse path denied.'}
        }
        $p=[IO.Path]::GetDirectoryName($p)
    }
}
function WriteDurable([string]$path,[byte[]]$bytes){
    $f=[IO.File]::Open($path,'CreateNew','Write','None')
    try{$f.Write($bytes,0,$bytes.Length);$f.Flush($true)}finally{$f.Dispose()}
}
function Invoke-PairRehearsal([object[]]$pairs,[string]$work,[scriptblock]$checkpoint,[switch]$FailAfterFirst){
    $records=@()
    foreach($pair in $pairs){
        RequirePlain $pair.Target;RequirePlain $pair.Prepared
        if(!(Test-Path -LiteralPath $pair.Target -PathType Leaf) -or !(Test-Path -LiteralPath $pair.Prepared -PathType Leaf)){throw 'Missing exact file.'}
        $old=Hash $pair.Target;$new=Hash $pair.Prepared
        if($old -ne $pair.OldHash -or $new -ne $pair.NewHash){throw 'Pair digest mismatch.'}
        $stage=Join-Path $work ($pair.Name+'.stage');$backup=Join-Path $work ($pair.Name+'.original')
        $discard=Join-Path $work ($pair.Name+'.replaced')
        if([IO.Path]::GetPathRoot($stage) -ne [IO.Path]::GetPathRoot($pair.Target)){throw 'Same-volume replacement required.'}
        WriteDurable $stage ([IO.File]::ReadAllBytes($pair.Prepared))
        if((Hash $stage) -ne $new){throw 'Stage hash mismatch.'}
        $records+= [pscustomobject]@{Name=$pair.Name;Target=$pair.Target;OldHash=$old;NewHash=$new;Stage=$stage;Backup=$backup;Replaced=$discard}
    }
    WriteDurable (Join-Path $work 'rehearsal-intent.json') ([Text.Encoding]::UTF8.GetBytes(($records|ConvertTo-Json -Depth 4 -Compress)))
    $success=$false
    try{
        foreach($r in $records){
            & $checkpoint
            RequirePlain $r.Target
            if((Hash $r.Target) -ne $r.OldHash -or (Hash $r.Stage) -ne $r.NewHash){throw 'Target or stage changed before replacement.'}
            [IO.File]::Replace($r.Stage,$r.Target,$r.Backup)
            if((Hash $r.Target) -ne $r.NewHash -or (Hash $r.Backup) -ne $r.OldHash){throw 'Replacement verification failed.'}
            Write-Output ('REHEARSAL_REPLACE_PASS '+$r.Name)
            if($FailAfterFirst){throw 'CONTROLLED_FAILURE_AFTER_FIRST'}
        }
        & $checkpoint
        $success=$true
    }finally{
        # Only restore exact old bytes if the destination is still our exact replacement.
        # An unexpected client restart or unknown file state preserves all recovery evidence.
        for($i=$records.Count-1;$i -ge 0;$i--){
            $r=$records[$i]
            if(Test-Path -LiteralPath $r.Backup -PathType Leaf){
                & $checkpoint
                RequirePlain $r.Target;RequirePlain $r.Backup
                if((Hash $r.Backup) -ne $r.OldHash -or (Hash $r.Target) -ne $r.NewHash){throw "Manual recovery required; retained $work"}
                [IO.File]::Replace($r.Backup,$r.Target,$r.Replaced)
                if((Hash $r.Target) -ne $r.OldHash){throw "Rollback verification failed; retained $work"}
                Write-Output ('REHEARSAL_ROLLBACK_PASS '+$r.Name)
            }elseif((Hash $r.Target) -ne $r.OldHash){throw "Unexpected original state; retained $work"}
        }
        WriteDurable (Join-Path $work 'rollback-complete.json') ([Text.Encoding]::UTF8.GetBytes('{"Restored":true}'))
    }
    if($success){Write-Output 'PAIR_REHEARSAL_PASS'}
}
if($Action -eq 'SelfTest'){
    $base=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-delivery-fixture-'+[guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $base|Out-Null
    try{
        foreach($fault in @($false,$true)){
            $root=Join-Path $base ([string]$fault);New-Item -ItemType Directory $root|Out-Null
            $work=Join-Path $root 'work';New-Item -ItemType Directory $work|Out-Null
            $pairs=@()
            foreach($name in @('payload','acf')){
                $target=Join-Path $root $name;$prepared=Join-Path $root ($name+'.new')
                WriteDurable $target ([Text.Encoding]::UTF8.GetBytes("old-$name"))
                WriteDurable $prepared ([Text.Encoding]::UTF8.GetBytes("new-$name"))
                $pairs+=@{Name=$name;Target=$target;Prepared=$prepared;OldHash=Hash $target;NewHash=Hash $prepared}
            }
            $expectedFault=$false
            try{Invoke-PairRehearsal $pairs $work {} -FailAfterFirst:$fault}catch{if(!$fault -or $_.Exception.Message -ne 'CONTROLLED_FAILURE_AFTER_FIRST'){throw};$expectedFault=$true}
            if($expectedFault -ne $fault -or !(Test-Path -LiteralPath (Join-Path $work 'rollback-complete.json'))){throw 'Fixture rollback failed.'}
            foreach($pair in $pairs){if((Hash $pair.Target) -ne $pair.OldHash){throw 'Fixture original mismatch.'}}
        }
        Write-Output 'DELIVERY_REHEARSAL_SELFTEST_PASS positive=1 injectedFailure=1'
    }finally{Remove-Item -LiteralPath $base -Recurse -Force}
    return
}
if($Action -eq 'Rehearse' -and !$Apply){throw 'Explicit -Apply required for the bounded same-build live rehearsal.'}
if(!(Test-Path -LiteralPath $Engine -PathType Leaf)){throw 'Engine missing.'}
$lab=[IO.Path]::GetFullPath($LabDirectory);$meta=Join-Path $lab '.DepotDownloader'
RequirePlain $lab
if(($lab -split '[\\/]') -contains 'steamapps' -or !(Test-Path -LiteralPath (Join-Path $lab '.steampatch-lab') -PathType Leaf)){throw 'Marked isolated lab required.'}
$receipt=Get-Content -LiteralPath (Join-Path $meta 'copy-receipt.json') -Raw|ConvertFrom-Json
$probe=Get-Content -LiteralPath (Join-Path $meta 'account-probe.json') -Raw|ConvertFrom-Json
$account=Get-Content -LiteralPath (Join-Path $meta 'account-acceptance.json') -Raw|ConvertFrom-Json
if($receipt.AppId -ne 674940 -or $probe.AppId -ne 674940 -or $probe.RelativePath -ne 'StickFight.exe' -or
   $account.Phase -ne 'AccountRepairAndHandoffAccepted' -or $account.EngineExitCode -ne 0 -or !$account.SourceFileUnchanged -or !$account.OriginalProbeHashRestored){throw 'Exact accepted Stick Fight fixture required.'}
if($Action -eq 'AcceptedCopy'){
    & $Engine --lab-verify-handoff $lab 674940 $receipt.AcfSHA256
    if($LASTEXITCODE){throw 'Accepted copy audit denied.'}
    $g=@((& $Engine --list-installed|Out-String|ConvertFrom-Json)|Where-Object{$_.AppId -eq 674940 -and (Test-Path -LiteralPath $_.Directory -PathType Container)})
    if($LASTEXITCODE -ne 0 -or $g.Count -ne 1){throw 'Unique library required.'}
    $originalAcf=Join-Path $meta ("appmanifest_674940.acf."+$receipt.AcfSHA256+".bak")
    $labAcf=Join-Path $meta 'appmanifest_674940.acf';$labExe=Join-Path $lab 'StickFight.exe'
    if((Hash $originalAcf) -ne $receipt.AcfSHA256 -or (Hash $labExe) -ne $probe.OriginalSHA256 -or (Get-Item -LiteralPath $labExe).Length -gt 64MB){throw 'Accepted copy binding mismatch.'}
    RequirePlain $g[0].Library
    $fixture=Join-Path $g[0].Library ('SteamPatch-accepted-copy-'+[guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $fixture|Out-Null
    try{
        foreach($fault in @($false,$true)){
            $case=Join-Path $fixture ([string]$fault);New-Item -ItemType Directory $case|Out-Null
            $work=Join-Path $case 'work';New-Item -ItemType Directory $work|Out-Null
            $target=Join-Path $case 'StickFight.exe';$acf=Join-Path $case 'appmanifest_674940.acf'
            WriteDurable $target ([IO.File]::ReadAllBytes($labExe))
            WriteDurable $acf ([IO.File]::ReadAllBytes($originalAcf))
            $pairs=@(
             @{Name='payload';Target=$target;Prepared=$labExe;OldHash=$probe.OriginalSHA256;NewHash=$probe.OriginalSHA256},
             @{Name='acf';Target=$acf;Prepared=$labAcf;OldHash=$receipt.AcfSHA256;NewHash=Hash $labAcf}
            )
            $expectedFault=$false
            try{Invoke-PairRehearsal $pairs $work {} -FailAfterFirst:$fault}catch{if(!$fault -or $_.Exception.Message -ne 'CONTROLLED_FAILURE_AFTER_FIRST'){throw};$expectedFault=$true}
            if($expectedFault -ne $fault -or !(Test-Path -LiteralPath (Join-Path $work 'rollback-complete.json')) -or
                (Hash $target) -ne $probe.OriginalSHA256 -or (Hash $acf) -ne $receipt.AcfSHA256){throw 'Accepted copy rehearsal mismatch.'}
        }
        Write-Output 'ACCEPTED_COMMERCIAL_COPY_DELIVERY_REHEARSAL_PASS positive=1 injectedFailure=1 liveWrites=0'
    }finally{Remove-Item -LiteralPath $fixture -Recurse -Force}
    return
}
function Idle {
    if(Get-Process steam,steamwebhelper,steamcmd,StickFight -ErrorAction SilentlyContinue){throw 'Client/game active; no further mutation. Preserve rehearsal evidence.'}
}
Idle
$g=@((& $Engine --list-installed|Out-String|ConvertFrom-Json)|Where-Object{$_.AppId -eq 674940 -and (Test-Path -LiteralPath $_.Directory -PathType Container)})
if($LASTEXITCODE -ne 0 -or $g.Count -ne 1 -or $g[0].StateFlags -ne 4 -or $g[0].UpdateHint -or $g[0].BuildId -ne 24952802){throw 'Unique completed exact build required.'}
$pre=& $Engine --live-preflight 674940
if($LASTEXITCODE){throw 'Live preflight denied.'}
$pre|Write-Output
$data=($pre|Where-Object{$_ -like 'STEAMPATCH_LIVE_PREFLIGHT *'}).Substring(26)|ConvertFrom-Json
if(!$data.ReadOnly -or $data.MutationAuthorized -or $data.AcfSHA256 -ne $receipt.AcfSHA256 -or $data.ProbedFiles -ne $receipt.Files -or $data.ProbedBytes -ne $receipt.Bytes){throw 'Exact preflight mismatch.'}
& $Engine --lab-verify-handoff $lab 674940 $receipt.AcfSHA256
if($LASTEXITCODE){throw 'Lab audit denied.'}
$liveAcf=Join-Path $g[0].Library 'steamapps\appmanifest_674940.acf';$liveExe=Join-Path $g[0].Directory 'StickFight.exe'
$labAcf=Join-Path $meta 'appmanifest_674940.acf';$labExe=Join-Path $lab 'StickFight.exe'
if((Hash $liveAcf) -ne $receipt.AcfSHA256 -or (Hash $liveExe) -ne $probe.OriginalSHA256 -or (Hash $labExe) -ne $probe.OriginalSHA256){throw 'Exact original bytes mismatch.'}
if((Get-Item -LiteralPath $labExe).Length -gt 64MB -or (Get-Item -LiteralPath $labAcf).Length -gt 4MB){throw 'Rehearsal limit exceeded.'}
$work=Join-Path $g[0].Library ('SteamPatch-rehearsal-'+[guid]::NewGuid().ToString('N'))
RequirePlain $g[0].Library
New-Item -ItemType Directory $work|Out-Null
Write-Output ('RECOVERY_WORKSPACE='+$work)
$pairs=@(
 @{Name='payload';Target=$liveExe;Prepared=$labExe;OldHash=$probe.OriginalSHA256;NewHash=$probe.OriginalSHA256},
 @{Name='acf';Target=$liveAcf;Prepared=$labAcf;OldHash=$receipt.AcfSHA256;NewHash=Hash $labAcf}
)
Invoke-PairRehearsal $pairs $work {Idle}
Idle
& $Engine --lab-verify-handoff $lab 674940 $receipt.AcfSHA256
if($LASTEXITCODE){throw 'Post-rollback audit denied.'}
Write-Output 'ACTUAL_SAME_BUILD_LIVE_REHEARSAL_PASS'
