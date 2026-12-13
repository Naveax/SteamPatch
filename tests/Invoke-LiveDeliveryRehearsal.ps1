param(
    [Parameter(Mandatory=$true)][ValidateSet('SelfTest','AcceptedCopy','Rehearse','CrashChild','CrashSelfTest','RecoverRehearsal')][string]$Action,
    [string]$Engine,
    [string]$LabDirectory,
    [switch]$Apply,
    [int]$CrashAfter=0,
    [string]$WorkDirectory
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
function Get-PairRecords([object[]]$pairs,[string]$work){
    $records=@()
    foreach($pair in $pairs){
        $records+= [pscustomobject][ordered]@{
            Name=$pair.Name;Target=$pair.Target;OldHash=$pair.OldHash;NewHash=$pair.NewHash
            Stage=(Join-Path $work ($pair.Name+'.stage'));Backup=(Join-Path $work ($pair.Name+'.original'))
            Replaced=(Join-Path $work ($pair.Name+'.replaced'))
        }
    }
    return $records
}
function Get-PairState($r){
    foreach($p in @($r.Target,$r.Stage,$r.Backup,$r.Replaced)){RequirePlain $p;if(Test-Path -LiteralPath $p -PathType Container){throw 'Unexpected directory in recovery.'}}
    $stage=Test-Path -LiteralPath $r.Stage -PathType Leaf
    $backup=Test-Path -LiteralPath $r.Backup -PathType Leaf
    $replaced=Test-Path -LiteralPath $r.Replaced -PathType Leaf
    $actual=Hash $r.Target
    if($stage -and !$backup -and !$replaced -and $actual -eq $r.OldHash -and (Hash $r.Stage) -eq $r.NewHash){return 'Untouched'}
    if(!$stage -and $backup -and !$replaced -and $actual -eq $r.NewHash -and (Hash $r.Backup) -eq $r.OldHash){return 'Committed'}
    if(!$stage -and !$backup -and $replaced -and $actual -eq $r.OldHash -and (Hash $r.Replaced) -eq $r.NewHash){return 'Restored'}
    throw "Unknown recovery state for $($r.Name); retained $work"
}
function Restore-Pairs([object[]]$pairs,[string]$work,[scriptblock]$checkpoint){
    RequirePlain $work
    $records=@(Get-PairRecords $pairs $work)
    $intent=Join-Path $work 'rehearsal-intent.json';$complete=Join-Path $work 'rollback-complete.json'
    RequirePlain $intent;RequirePlain $complete
    if([IO.File]::ReadAllText($intent) -cne ($records|ConvertTo-Json -Depth 4 -Compress)){throw 'Recovery intent binding mismatch.'}
    & $checkpoint
    # Classify every record before restoring any file. Do not trust paths from disk.
    $states=@($records|ForEach-Object{Get-PairState $_})
    if(Test-Path -LiteralPath $complete){
        if([IO.File]::ReadAllText($complete) -cne '{"Restored":true}' -or $states -contains 'Committed'){throw 'Inconsistent completion record.'}
        Write-Output 'ROLLBACK_ALREADY_COMPLETE_PASS'
        return
    }
    for($i=$records.Count-1;$i -ge 0;$i--){
        $r=$records[$i];& $checkpoint
        if((Get-PairState $r) -ne $states[$i]){throw 'Recovery state changed.'}
        if($states[$i] -eq 'Committed'){
            [IO.File]::Replace($r.Backup,$r.Target,$r.Replaced)
            if((Get-PairState $r) -ne 'Restored'){throw 'Rollback verification failed.'}
            Write-Output ('REHEARSAL_ROLLBACK_PASS '+$r.Name)
        }
    }
    & $checkpoint
    if(@($records|Where-Object{(Get-PairState $_) -eq 'Committed'}).Count){throw 'Incomplete rollback.'}
    WriteDurable $complete ([Text.Encoding]::UTF8.GetBytes('{"Restored":true}'))
}

function Invoke-PairRehearsal([object[]]$pairs,[string]$work,[scriptblock]$checkpoint,[switch]$FailAfterFirst,[int]$HoldAfter=0){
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
    $replacements=0
    try{
        foreach($r in $records){
            & $checkpoint
            RequirePlain $r.Target
            if((Hash $r.Target) -ne $r.OldHash -or (Hash $r.Stage) -ne $r.NewHash){throw 'Target or stage changed before replacement.'}
            [IO.File]::Replace($r.Stage,$r.Target,$r.Backup)
            if((Hash $r.Target) -ne $r.NewHash -or (Hash $r.Backup) -ne $r.OldHash){throw 'Replacement verification failed.'}
            Write-Output ('REHEARSAL_REPLACE_PASS '+$r.Name)
            $replacements++
            if($HoldAfter -eq $replacements){
                WriteDurable (Join-Path $work 'crash-boundary') ([Text.Encoding]::UTF8.GetBytes([string]$replacements))
                Start-Sleep -Seconds 30
                throw 'Crash boundary timeout.'
            }
            if($FailAfterFirst){throw 'CONTROLLED_FAILURE_AFTER_FIRST'}
        }
        & $checkpoint
        $success=$true
    }finally{
        Restore-Pairs $pairs $work $checkpoint
    }
    if($success){Write-Output 'PAIR_REHEARSAL_PASS'}
}
function Get-CrashFixture([string]$path){
    $path=[IO.Path]::GetFullPath($path)
    $parent=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if([IO.Path]::GetDirectoryName($path) -ne $parent -or [IO.Path]::GetFileName($path) -notmatch '^SteamPatch-delivery-crash-[a-f0-9]{32}$'){
        throw 'Only a unique temporary crash fixture is supported.'
    }
    RequirePlain $path
    if([IO.File]::ReadAllText((Join-Path $path 'fixture.marker')) -cne 'SteamPatch-delivery-crash-v1'){throw 'Fixture marker mismatch.'}
    $pairs=@()
    foreach($name in @('payload','acf')){
        $old=[Text.Encoding]::UTF8.GetBytes("old-$name");$new=[Text.Encoding]::UTF8.GetBytes("new-$name")
        $sha=[Security.Cryptography.SHA256]::Create()
        try{$oldHash=[BitConverter]::ToString($sha.ComputeHash($old)).Replace('-','');$newHash=[BitConverter]::ToString($sha.ComputeHash($new)).Replace('-','')}finally{$sha.Dispose()}
        $pairs+=@{Name=$name;Target=(Join-Path $path $name);Prepared=(Join-Path $path ($name+'.new'));OldHash=$oldHash;NewHash=$newHash}
    }
    return $pairs
}
if($Action -eq 'CrashChild'){
    if($CrashAfter -notin @(1,2)){throw 'Invalid crash boundary.'}
    $pairs=@(Get-CrashFixture $LabDirectory)
    Invoke-PairRehearsal $pairs (Join-Path $LabDirectory 'work') {} -HoldAfter $CrashAfter
    throw 'Crash child was not terminated at its boundary.'
}
if($Action -eq 'CrashSelfTest'){
    foreach($boundary in @(1,2)){
        $base=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-delivery-crash-'+[guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $base|Out-Null
        $proc=$null
        try{
            WriteDurable (Join-Path $base 'fixture.marker') ([Text.Encoding]::UTF8.GetBytes('SteamPatch-delivery-crash-v1'))
            $work=Join-Path $base 'work';New-Item -ItemType Directory $work|Out-Null
            $pairs=@(Get-CrashFixture $base)
            foreach($p in $pairs){
                WriteDurable $p.Target ([Text.Encoding]::UTF8.GetBytes("old-$($p.Name)"))
                WriteDurable $p.Prepared ([Text.Encoding]::UTF8.GetBytes("new-$($p.Name)"))
            }
            $childArgs=@('-NoProfile','-File',('"'+$PSCommandPath+'"'),'-Action','CrashChild','-LabDirectory',('"'+$base+'"'),'-CrashAfter',[string]$boundary)
            $proc=Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList $childArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $base 'child.out') -RedirectStandardError (Join-Path $base 'child.err')
            $deadline=[DateTime]::UtcNow.AddSeconds(15)
            while(!(Test-Path -LiteralPath (Join-Path $work 'crash-boundary')) -and !$proc.HasExited -and [DateTime]::UtcNow -lt $deadline){Start-Sleep -Milliseconds 50}
            if($proc.HasExited -or !(Test-Path -LiteralPath (Join-Path $work 'crash-boundary'))){throw 'Child did not reach replacement boundary.'}
            $proc.Kill();if(!$proc.WaitForExit(5000)){throw 'Child termination failed.'}
            if(Test-Path -LiteralPath (Join-Path $work 'rollback-complete.json')){throw 'Child unexpectedly rolled back.'}
            $records=@(Get-PairRecords $pairs $work)
            if(@($records|Where-Object{(Get-PairState $_) -eq 'Committed'}).Count -ne $boundary){throw 'Unexpected crash boundary state.'}
            # Reject changed intent and unknown payload before any restore, then restore exact test bytes.
            if($boundary -eq 2){
                $intent=Join-Path $work 'rehearsal-intent.json';$saved=[IO.File]::ReadAllBytes($intent)
                [IO.File]::WriteAllText($intent,'[]')
                $denied=$false;try{Restore-Pairs $pairs $work {}}catch{if($_.Exception.Message -ne 'Recovery intent binding mismatch.'){throw};$denied=$true}
                if(!$denied -or @($records|Where-Object{(Get-PairState $_) -eq 'Committed'}).Count -ne 2){throw 'Tampered intent not denied.'}
                [IO.File]::WriteAllBytes($intent,$saved)
                $target=$pairs[0].Target;$original=[IO.File]::ReadAllBytes($target)
                [IO.File]::WriteAllText($target,'unexpected')
                $denied=$false;try{Restore-Pairs $pairs $work {}}catch{if($_.Exception.Message -notlike 'Unknown recovery state*'){throw};$denied=$true}
                if(!$denied -or (Get-PairState $records[1]) -ne 'Committed' -or (Hash $target) -eq $pairs[0].NewHash){throw 'Unknown target not denied.'}
                [IO.File]::WriteAllBytes($target,$original)
                Write-Output 'CRASH_RECOVERY_TAMPER_DENIAL_PASS cases=2'
            }
            Restore-Pairs $pairs $work {}
            Restore-Pairs $pairs $work {}
            foreach($p in $pairs){if((Hash $p.Target) -ne $p.OldHash){throw 'Recovered original bytes mismatch.'}}
            Write-Output "DELIVERY_PROCESS_KILL_RECOVERY_PASS boundary=$boundary"
        }finally{
            if($proc -and !$proc.HasExited){$proc.Kill();$proc.WaitForExit()}
            Remove-Item -LiteralPath $base -Recurse -Force
        }
    }
    return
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
if($Action -in @('Rehearse','RecoverRehearsal') -and !$Apply){throw 'Explicit -Apply required for the bounded same-build live rehearsal.'}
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
if($Action -eq 'RecoverRehearsal'){
    Idle
    $g=@((& $Engine --list-installed|Out-String|ConvertFrom-Json)|Where-Object{$_.AppId -eq 674940 -and (Test-Path -LiteralPath $_.Directory -PathType Container)})
    if($LASTEXITCODE -ne 0 -or $g.Count -ne 1 -or $g[0].StateFlags -ne 4 -or $g[0].UpdateHint -or $g[0].BuildId -ne 24952802){throw 'Exact completed build required for recovery.'}
    $work=[IO.Path]::GetFullPath($WorkDirectory)
    RequirePlain $work
    if([IO.Path]::GetDirectoryName($work) -ne [IO.Path]::GetFullPath($g[0].Library).TrimEnd('\') -or
       [IO.Path]::GetFileName($work) -notmatch '^SteamPatch-rehearsal-[a-f0-9]{32}$'){throw 'Recovery workspace identity mismatch.'}
    $pre=& $Engine --live-preflight 674940
    if($LASTEXITCODE){throw 'Live recovery preflight denied.'}
    $pre|Write-Output
    $data=($pre|Where-Object{$_ -like 'STEAMPATCH_LIVE_PREFLIGHT *'}).Substring(26)|ConvertFrom-Json
    if(!$data.ReadOnly -or $data.MutationAuthorized -or $data.ProbedFiles -ne $receipt.Files -or $data.ProbedBytes -ne $receipt.Bytes){throw 'Recovery inventory mismatch.'}
    $liveAcf=Join-Path $g[0].Library 'steamapps\appmanifest_674940.acf';$liveExe=Join-Path $g[0].Directory 'StickFight.exe'
    $labAcf=Join-Path $meta 'appmanifest_674940.acf';$labExe=Join-Path $lab 'StickFight.exe'
    $originalAcf=Join-Path $meta ("appmanifest_674940.acf."+$receipt.AcfSHA256+".bak")
    if((Hash $originalAcf) -ne $receipt.AcfSHA256 -or (Hash $labExe) -ne $probe.OriginalSHA256){throw 'Recovery reference digest mismatch.'}
    $pairs=@(
      @{Name='payload';Target=$liveExe;Prepared=$labExe;OldHash=$probe.OriginalSHA256;NewHash=$probe.OriginalSHA256},
      @{Name='acf';Target=$liveAcf;Prepared=$labAcf;OldHash=$receipt.AcfSHA256;NewHash=Hash $labAcf}
    )
    Restore-Pairs $pairs $work {Idle}
    & $Engine --lab-verify-handoff $lab 674940 $receipt.AcfSHA256
    if($LASTEXITCODE){throw 'Post-recovery audit denied.'}
    Write-Output 'LIVE_REHEARSAL_RECOVERY_PASS'
    return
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
