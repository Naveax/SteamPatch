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
    Write-Output 'INTEGRATED_HISTORICAL_CURRENT_PASS'
}finally{Set-Location $original;Remove-Item -LiteralPath $lab -Recurse -Force}
