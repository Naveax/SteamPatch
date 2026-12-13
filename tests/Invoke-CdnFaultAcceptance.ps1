param([Parameter(Mandatory=$true)][string]$Engine)
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$lab=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-cdn-fault-'+[guid]::NewGuid().ToString('N'))
$original=Get-Location
$previous=$env:STEAMPATCH_CDN_FAULT_TEST
function Invoke-Engine([string[]]$Arguments,[int]$Expected=0){
    $old=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine @Arguments 2>&1;$rc=$LASTEXITCODE}finally{$ErrorActionPreference=$old}
    $o|ForEach-Object{Write-Host $_}
    if($rc -ne $Expected){throw "Unexpected exit $rc, wanted $Expected"}
    return ($o -join [Environment]::NewLine)
}
try{
    New-Item -ItemType Directory $lab|Out-Null
    New-Item -ItemType File "$lab\.steampatch-lab","$lab\.steampatch-cdn-fault-fixture"|Out-Null
    Set-Location $lab
    Remove-Item Env:STEAMPATCH_CDN_FAULT_TEST -ErrorAction SilentlyContinue
    $args1=@('-app','1007','-depot','1004','-manifest','7604377918839582995','-dir',$lab,'-low-space','-max-downloads','1')
    $null=Invoke-Engine $args1
    $dll=Join-Path $lab 'steamclient.dll'
    $expected=(Get-FileHash $dll -Algorithm SHA1).Hash
    if($expected -ne '196A7C3DFC6018E27FE6552F62416A37BB3E9A31'){throw 'Unexpected baseline'}
    $stream=[IO.File]::Open($dll,'Open','ReadWrite','None')
    try{$stream.Position=12345;$v=$stream.ReadByte();$stream.Position=12345;$stream.WriteByte([byte]($v -bxor 255));$stream.Flush($true)}finally{$stream.Dispose()}
    $damaged=(Get-FileHash $dll -Algorithm SHA256).Hash
    $pending=Join-Path $lab '.DepotDownloader\pending-1004.json'
    $env:STEAMPATCH_CDN_FAULT_TEST='eight'
    $out=Invoke-Engine $args1 1
    if(([regex]::Matches($out,'CDN_ACCEPTANCE_BODY_ABORT attempt=\d+ bytes=64')).Count -ne 8 -or
        $out -notmatch 'Chunk retry budget exhausted'){throw 'Actual CDN fault exhaustion markers missing'}
    if(!(Test-Path $pending) -or (Get-FileHash $dll -Algorithm SHA256).Hash -ne $damaged){throw 'Exhaustion changed payload or lost journal'}
    $p=Get-Content $pending -Raw
    if($p -notmatch '"Target":7604377918839582995'){throw 'Wrong pending manifest'}
    Write-Output 'ACTUAL_CDN_BODY_ABORT_EXHAUSTION_PASS'
    $env:STEAMPATCH_CDN_FAULT_TEST='once'
    $out=Invoke-Engine $args1
    if(([regex]::Matches($out,'CDN_ACCEPTANCE_BODY_ABORT attempt=\d+ bytes=64')).Count -ne 1 -or
        $out -notmatch 'Total downloaded: 443088 bytes \(1048576 bytes uncompressed\)'){throw 'Actual CDN retry repair markers missing'}
    if((Test-Path $pending) -or (Get-FileHash $dll -Algorithm SHA1).Hash -ne $expected){throw 'Recovered data mismatch'}
    Write-Output 'ACTUAL_CDN_BODY_ABORT_RECOVERY_PASS'
    Remove-Item Env:STEAMPATCH_CDN_FAULT_TEST -ErrorAction SilentlyContinue
    $out=Invoke-Engine $args1
    if($out -notmatch 'Total downloaded: 0 bytes'){throw 'No-op mismatch'}
    Write-Output 'CDN_FAULT_ACCEPTANCE_PASS'
}finally{
    if($null -eq $previous){Remove-Item Env:STEAMPATCH_CDN_FAULT_TEST -ErrorAction SilentlyContinue}else{$env:STEAMPATCH_CDN_FAULT_TEST=$previous}
    Set-Location $original
    Remove-Item -LiteralPath $lab -Recurse -Force
}
