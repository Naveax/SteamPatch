param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$library=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-library-delivery-'+[guid]::NewGuid().ToString('N'))
$root=Join-Path $library 'common\Fixture'
$parked=Join-Path $library '.steampatch-relocation\payload'
$original=Get-Location
function Invoke-Engine([string[]]$Arguments,[int]$Expected=0){
    $prev=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine @Arguments 2>&1;$rc=$LASTEXITCODE}finally{$ErrorActionPreference=$prev}
    if($rc -ne $Expected){$o|ForEach-Object{Write-Host $_};throw "Unexpected exit $rc expected $Expected"}
    return ($o -join [Environment]::NewLine)
}
function Digest([string]$p){(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash}
function PayloadHashes([string]$path){@(Get-ChildItem -LiteralPath $path -File -Recurse|Where-Object{$_.FullName -notmatch '[\\/]\.DepotDownloader[\\/]' -and $_.Name -notlike '.steampatch-*'}|ForEach-Object{[pscustomobject]@{Relative=$_.FullName.Substring($path.Length);Hash=(Digest $_.FullName)}})}
try{
    New-Item -ItemType Directory $root -Force|Out-Null
    [IO.File]::WriteAllText((Join-Path $library '.steampatch-delivery-fixture'),'SteamPatch-library-fixture-v1')
    New-Item -ItemType File "$root\.steampatch-lab"|Out-Null
    Set-Location $root
    $null=Invoke-Engine @('-app','228980','-depot','228989','-manifest','5753583882400741046','-dir',$root,'-low-space')
    $acf=Join-Path $library 'appmanifest_228980.acf'
    [IO.File]::WriteAllText($acf,'"AppState" { "appid" "228980" "name" "Fixture" "installdir" "Fixture" "buildid" "1" "StateFlags" "4" "InstalledDepots" { "228989" { "manifest" "5753583882400741046" "size" "25674515" } } }')
    Copy-Item -LiteralPath $acf -Destination "$root\.DepotDownloader\appmanifest_228980.acf"
    $old=Digest $acf;$before=PayloadHashes $root
    Set-Location $library
    $rel=@('--library-relocation-fixture',$library,'228980',$old)
    $o=Invoke-Engine ($rel+@('park'))
    if($o -notmatch 'LIBRARY_RELOCATION_PARKED' -or (Test-Path -LiteralPath $root) -or !(Test-Path -LiteralPath $parked) -or
       (Compare-Object $before (PayloadHashes $parked) -Property Relative,Hash)){throw 'Parked payload differs'}
    $null=Invoke-Engine ($rel+@('park'))
    $null=Invoke-Engine ($rel+@('restore')) 1
    if((Test-Path -LiteralPath $root) -or (Digest $acf) -ne $old){throw 'Premature restore changed library'}
    New-Item -ItemType Directory $root|Out-Null
    $o=Invoke-Engine ($rel+@('park')) 1
    if($o -notmatch 'Ambiguous relocation paths'){throw 'Conflicting directory not denied'}
    Remove-Item -LiteralPath $root
    $request=Join-Path $library 'request.json'
    $entry=@{Library=$library;App=228980;Build=27272748;Original=$old;Depots=@{'228989'=[uint64]'2779919052309208394'};SpaceLimitMiB=63}
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $entry -Depth 6 -Compress))
    $o=Invoke-Engine @('--library-relocation-run',$request) 1
    if($o -notmatch 'LIBRARY_RELOCATION_SPACE .*"EffectiveFreeBytes":66060288.*"Fits":false' -or
       (Test-Path -LiteralPath $root) -or !(Test-Path -LiteralPath $parked) -or (Digest $acf) -ne $old -or
       (Compare-Object $before (PayloadHashes $parked) -Property Relative,Hash)){throw 'Insufficient space changed payload'}
    $entry.SpaceLimitMiB=65
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $entry -Depth 6 -Compress))
    $o=Invoke-Engine @('--library-relocation-run',$request)
    if($o -notmatch 'LIBRARY_RELOCATION_SPACE .*"EffectiveFreeBytes":68157440.*"Fits":true' -or
       $o -notmatch 'LIBRARY_RELOCATION_RUN_PASS payloadCopies=0' -or (Test-Path -LiteralPath $parked) -or
       !(Test-Path -LiteralPath $root) -or (Digest $acf) -eq $old -or
       (Digest $acf) -ne (Digest "$root\.DepotDownloader\appmanifest_228980.acf")){throw 'One-command relocation delivery failed'}
    $after=PayloadHashes $root
    $o=Invoke-Engine @('--library-relocation-run',$request)
    if($o -notmatch 'LIBRARY_RELOCATION_RUN_PASS payloadCopies=0' -or (Compare-Object $after (PayloadHashes $root) -Property Relative,Hash)){throw 'Relocation rerun changed payload'}
    $entry.Build=1
    [IO.File]::WriteAllText($request,(ConvertTo-Json -InputObject $entry -Depth 6 -Compress))
    $o=Invoke-Engine @('--library-relocation-run',$request) 1
    if($o -notmatch 'Relocation target changed' -or (Compare-Object $after (PayloadHashes $root) -Property Relative,Hash)){throw 'Changed target accepted'}
    Write-Output 'LIBRARY_RELOCATION_ACCEPTANCE_PASS park=1 parkRerun=1 oneCommand=1 rerun=1 denials=4 capMiB=65 payloadCopies=0 freshDelivery=1'
}finally{Set-Location $original;if(Test-Path -LiteralPath $library){Remove-Item -LiteralPath $library -Recurse -Force}}
