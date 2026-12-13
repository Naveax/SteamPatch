param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$lab=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-integrated-'+[guid]::NewGuid().ToString('N'))
$original=Get-Location
function Invoke-Engine([string[]]$Arguments,[int]$Expected=0){
    $prev=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine @Arguments 2>&1;$rc=$LASTEXITCODE}finally{$ErrorActionPreference=$prev}
    $o|ForEach-Object {Write-Host $_}
    if($rc -ne $Expected){throw "Unexpected exit $rc, wanted $Expected"}
    return ($o -join [Environment]::NewLine)
}
try{
    New-Item -ItemType Directory $lab|Out-Null
    New-Item -ItemType File "$lab\.steampatch-lab"|Out-Null
    Set-Location $lab
    $null=Invoke-Engine @('-app','228980','-depot','228989','-manifest','5753583882400741046','-dir',$lab,'-low-space')
    $acf="$lab\.DepotDownloader\appmanifest_228980.acf"
    [IO.File]::WriteAllText($acf,'"AppState" { "appid" "228980" "name" "Fixture" "installdir" "Fixture" "buildid" "1" "StateFlags" "4" "InstalledDepots" { "228989" { "manifest" "5753583882400741046" "size" "25674515" } } }')
    $hash=(Get-FileHash $acf -Algorithm SHA256).Hash
    function PayloadHashes {
        @(Get-ChildItem $lab -File -Recurse|Where-Object {$_.FullName -notlike "$lab\.DepotDownloader\*" -and $_.Name -ne '.steampatch-lock'}|Get-FileHash -Algorithm SHA256|Sort-Object Path)
    }
    $before=PayloadHashes
    $common=@('-app','228980','-depot','228989','-dir',$lab,'-lab-update-current')
    $o=Invoke-Engine ($common+@(('0'*64))) 1
    if($o -notmatch 'Original ACF hash mismatch'){throw 'Wrong digest diagnostic missing'}
    $o=Invoke-Engine @('-app','228980','-depot','228988','-dir',$lab,'-lab-update-current',$hash) 1
    if($o -notmatch 'Complete exact copied depot set required'){throw 'Wrong set diagnostic missing'}
    $o=Invoke-Engine ($common+@($hash,'-space-limit-mib','64')) 1
    if($o -notmatch 'Insufficient aggregate free space'){throw 'Low space diagnostic missing'}
    if((Compare-Object $before (PayloadHashes) -Property Path,Hash) -or (Get-FileHash $acf -Algorithm SHA256).Hash -ne $hash){throw 'Denied transaction changed payload or ACF'}
    if(Test-Path "$acf.$hash.bak"){throw 'Denied transaction created backup'}
    $receipt=Join-Path $lab '.DepotDownloader\current-update.json'
    if(Test-Path $receipt){throw 'Denied preflight created transaction receipt'}
    # Reproduce a persisted pre-commit intent without altering payload.
    $pinned='{"Schema":1,"App":228980,"Build":27272748,"OriginalAcfSHA256":"'+$hash+'","Depots":[{"DepotId":228989,"ManifestId":2779919052309208394}]}'
    $wrong=$pinned.Replace('"Build":27272748','"Build":1')
    [IO.File]::WriteAllText($receipt,$wrong)
    $o=Invoke-Engine ($common+@($hash,'-space-limit-mib','65')) 1
    if($o -notmatch 'Pending current-update binding differs'){throw 'Different target binding not denied'}
    if([IO.File]::ReadAllText($receipt) -cne $wrong){throw 'Denied operation altered receipt'}
    $o=Invoke-Engine @('-app','228980','-depot','228989','-dir',$lab,'-low-space') 1
    if($o -notmatch 'Pending current update'){throw 'Alternate operation not denied'}
    if((Compare-Object $before (PayloadHashes) -Property Path,Hash) -or (Get-FileHash $acf -Algorithm SHA256).Hash -ne $hash){throw 'Receipt denial changed data'}
    [IO.File]::WriteAllText($receipt,$pinned)
    Write-Output 'CURRENT_UPDATE_BINDING_DENIAL_PASS'

    $out=Invoke-Engine ($common+@($hash,'-space-limit-mib','65'))
    if($out -notmatch 'CURRENT_LAB_UPDATE_PASS'){throw 'Combined update marker missing'}
    if(Test-Path $receipt){throw 'Completed transaction receipt remains'}
    Write-Output 'CURRENT_UPDATE_RESUME_PASS'
    if((Get-FileHash "$acf.$hash.bak" -Algorithm SHA256).Hash -ne $hash){throw 'Original ACF backup mismatch'}
    $out=Invoke-Engine @('-app','228980','-depot','228989','-dir',$lab,'-plan-only')
    $lines=@($out -split '\r?\n'|Where-Object {$_ -like 'STEAMPATCH_PLAN *'})
    if($lines.Count -ne 1){throw 'Plan record missing'}
    $p=$lines[0].Substring(16)|ConvertFrom-Json
    if($p.DownloadUpperBytes -ne 0 -or (Get-Content $acf -Raw) -notmatch ('"manifest"\s+"'+$p.Depots[0].ManifestId+'"')){throw 'Post update mismatch'}
    $audit=@('--lab-verify-handoff',$lab,'228980',$hash)
    function AllHashes {
        @(Get-ChildItem -LiteralPath $lab -File -Recurse -Force | Get-FileHash -Algorithm SHA256 | Sort-Object Path)
    }
    $allBefore=AllHashes
    $o=Invoke-Engine $audit
    if($o -notmatch 'LAB_AUDIT_PASS' -or $o -notmatch '"Bytes":25781643'){throw 'Audit result mismatch'}
    if(Compare-Object $allBefore (AllHashes) -Property Path,Hash){throw 'Audit mutated lab'}
    $o=Invoke-Engine @('--lab-verify-handoff',$lab,'228980',('0'*64)) 1
    $target=Get-ChildItem -LiteralPath $lab -File -Recurse | Where-Object {$_.FullName -notlike "$lab\.DepotDownloader\*" -and $_.Name -notlike '.steampatch-*' -and $_.Length -gt 0} | Select-Object -First 1
    $stream=[IO.File]::Open($target.FullName,'Open','ReadWrite','None')
    try{$first=$stream.ReadByte();$stream.Position=0;$stream.WriteByte([byte]($first -bxor 255));$stream.Flush($true)}finally{$stream.Dispose()}
    $bad=AllHashes
    $o=Invoke-Engine $audit 1
    if($o -notmatch 'Audit payload mismatch' -or (Compare-Object $bad (AllHashes) -Property Path,Hash)){throw 'Audit damage denial mismatch'}
    $stream=[IO.File]::Open($target.FullName,'Open','ReadWrite','None')
    try{$stream.WriteByte([byte]$first);$stream.Flush($true)}finally{$stream.Dispose()}
    $manifest=Join-Path $lab ('.DepotDownloader\228989_'+$p.Depots[0].ManifestId+'.manifest.sha')
    $sidecar=[IO.File]::ReadAllBytes($manifest)
    [IO.File]::WriteAllBytes($manifest,[byte[]]::new(20))
    $o=Invoke-Engine $audit 1
    if($o -notmatch 'Cached manifest checksum or size invalid'){throw 'Sidecar denial missing'}
    [IO.File]::WriteAllBytes($manifest,$sidecar)
    $pending=Join-Path $lab '.DepotDownloader\pending-228989.json'
    [IO.File]::WriteAllText($pending,'{}')
    $o=Invoke-Engine $audit 1
    if($o -notmatch 'Pending transaction'){throw 'Pending denial missing'}
    Remove-Item -LiteralPath $pending
    if(Compare-Object $allBefore (AllHashes) -Property Path,Hash){throw 'Restored fixture differs'}
    $o=Invoke-Engine $audit
    if($o -notmatch 'LAB_AUDIT_PASS'){throw 'Restored audit mismatch'}
    Write-Output 'OFFLINE_HANDOFF_AUDIT_ACCEPTANCE_PASS positive=2 denied=4'
    Write-Output 'INTEGRATED_HISTORICAL_CURRENT_PASS'
}finally{Set-Location $original;Remove-Item -LiteralPath $lab -Recurse -Force}
