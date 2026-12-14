param([string]$Engine=(Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'),[switch]$Automatic)
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$library=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-library-delivery-'+[guid]::NewGuid().ToString('N'))
$root=Join-Path $library 'common\Fixture'
$original=Get-Location
function Invoke-Engine([string[]]$Arguments,[int]$Expected=0){
    $prev=$ErrorActionPreference
    try{$ErrorActionPreference='Continue';$o=& dotnet $Engine @Arguments 2>&1;$rc=$LASTEXITCODE}finally{$ErrorActionPreference=$prev}
    if($rc -ne $Expected){$o|ForEach-Object{Write-Host $_};throw "Unexpected exit $rc wanted $Expected"}
    return ($o -join [Environment]::NewLine)
}
function Digest([string]$p){(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash}
try{
    New-Item -ItemType Directory $root -Force|Out-Null
    [IO.File]::WriteAllText((Join-Path $library '.steampatch-delivery-fixture'),'SteamPatch-library-fixture-v1')
    New-Item -ItemType File "$root\.steampatch-lab"|Out-Null
    Set-Location $root
    $null=Invoke-Engine @('-app','228980','-depot','228989','-manifest','5753583882400741046','-dir',$root,'-low-space')
    $meta=Join-Path $root '.DepotDownloader';$acf=Join-Path $library 'appmanifest_228980.acf';$internal=Join-Path $meta 'appmanifest_228980.acf'
    [IO.File]::WriteAllText($acf,'"AppState" { "appid" "228980" "name" "Fixture" "installdir" "Fixture" "buildid" "1" "StateFlags" "4" "InstalledDepots" { "228989" { "manifest" "5753583882400741046" "size" "25674515" } } }')
    Copy-Item -LiteralPath $acf -Destination $internal
    $old=Digest $acf;$delivery=@('--library-delivery-fixture',$library,'228980',$old)
    $null=Invoke-Engine $delivery 1
    if((Digest $acf) -ne $old){throw 'Premature delivery changed library metadata'}
    Write-Output 'PREMATURE_DELIVERY_DENIED'
    if($Automatic){
        $args2=@('-app','228980','-depot','228989','-dir',$root,'-lab-update-current',$old,'-space-limit-mib','65','-fixture-library-delivery',$library)
        $originalBytes=[IO.File]::ReadAllBytes($acf)
        [IO.File]::WriteAllText($acf,'unexpected')
        $before=@(Get-ChildItem -LiteralPath $root -Recurse -File|Get-FileHash -Algorithm SHA256)
        $o=Invoke-Engine $args2 1
        if($o -notmatch 'External original ACF differs' -or (Compare-Object $before @(Get-ChildItem -LiteralPath $root -Recurse -File|Get-FileHash -Algorithm SHA256) -Property Path,Hash)){throw 'Automatic preflight denial mutated payload'}
        [IO.File]::WriteAllBytes($acf,$originalBytes)
        $o=Invoke-Engine $args2
        if($o -notmatch 'CURRENT_LAB_UPDATE_PASS' -or $o -notmatch 'LIBRARY_DELIVERY_FIXTURE_PASS' -or (Digest $acf) -ne (Digest $internal) -or (Digest $acf) -eq $old){throw 'Automatic same-session delivery failed'}
        $o -split '\r?\n'|Where-Object{$_ -like 'LIBRARY_DELIVERY_FIXTURE_PASS*'}
        if((Digest "$library\.steampatch-delivery\original.acf") -ne $old){throw 'Original backup mismatch'}
        $o=Invoke-Engine $delivery
        if($o -notmatch 'LIBRARY_DELIVERY_ALREADY_COMMITTED'){throw 'Automatic delivery audit failed'}
        function PayloadDigests {
            @(Get-ChildItem -LiteralPath $root -Recurse -File|Where-Object{$_.FullName -notlike "$meta\*" -and $_.Name -notlike '.steampatch-*'}|Get-FileHash -Algorithm SHA256)
        }
        $payloadBefore=PayloadDigests
        $o=Invoke-Engine $args2
        if($o -notmatch 'LIBRARY_DELIVERY_RESUME_PASS payloadDownloads=0' -or $o -notmatch 'LIBRARY_DELIVERY_ALREADY_COMMITTED' -or (Compare-Object $payloadBefore (PayloadDigests) -Property Path,Hash)){throw 'Completed update rerun did not skip payload'}
        $work=Join-Path $library '.steampatch-delivery'
        Remove-Item -LiteralPath "$work\complete.json"
        $o=Invoke-Engine $args2
        if($o -notmatch 'LIBRARY_DELIVERY_RESUME_PASS payloadDownloads=0' -or !(Test-Path "$work\complete.json") -or (Compare-Object $payloadBefore (PayloadDigests) -Property Path,Hash)){throw 'Automatic completion recovery failed'}
        $payload=Get-ChildItem -LiteralPath $root -File -Recurse|Where-Object{$_.FullName -notlike "$meta\*" -and $_.Length -gt 0 -and $_.Name -notlike '.steampatch-*'}|Select-Object -First 1
        $f=[IO.File]::Open($payload.FullName,'Open','ReadWrite','None')
        try{$first=$f.ReadByte();$f.Position=0;$f.WriteByte([byte]($first -bxor 255));$f.Flush($true)}finally{$f.Dispose()}
        $damaged=PayloadDigests
        $acfHash=Digest $acf
        $o=Invoke-Engine $args2 1
        if($o -notmatch 'Audit payload mismatch' -or (Digest $acf) -ne $acfHash -or (Compare-Object $damaged (PayloadDigests) -Property Path,Hash)){throw 'Damaged resume was accepted or mutated'}
        $f=[IO.File]::Open($payload.FullName,'Open','ReadWrite','None')
        try{$f.WriteByte([byte]$first);$f.Flush($true)}finally{$f.Dispose()}
        if(Compare-Object $payloadBefore (PayloadDigests) -Property Path,Hash){throw 'Fixture restore differs'}
        Write-Output 'AUTOMATIC_DELIVERY_RESUME_ACCEPTANCE_PASS completedRerun=1 recoveredReceipt=1 damagedDenied=1 payloadDownloads=0'
        Write-Output 'AUTOMATIC_LIBRARY_DELIVERY_PASS oneCommand=1 freshBinding=1 payloadCopies=0'
        return
    }
    # The historical payload already occupies its final fixture path. No second payload tree is created.
    $o=Invoke-Engine @('-app','228980','-depot','228989','-dir',$root,'-lab-update-current',$old,'-space-limit-mib','65')
    if($o -notmatch 'CURRENT_LAB_UPDATE_PASS' -or (Digest $acf) -ne $old){throw 'In-place historical update or original external ACF mismatch'}
    $new=Digest $internal
    if($new -eq $old){throw 'Expected distinct cross-build target'}
    $payload=Get-ChildItem -LiteralPath $root -File -Recurse|Where-Object{$_.FullName -notlike "$meta\*" -and $_.Length -gt 0 -and $_.Name -notlike '.steampatch-*'}|Select-Object -First 1
    $f=[IO.File]::Open($payload.FullName,'Open','ReadWrite','None')
    try{$first=$f.ReadByte();$f.Position=0;$f.WriteByte([byte]($first -bxor 255));$f.Flush($true)}finally{$f.Dispose()}
    $o=Invoke-Engine $delivery 1
    if($o -notmatch 'Audit payload mismatch' -or (Digest $acf) -ne $old){throw 'Damaged payload delivery not denied'}
    $f=[IO.File]::Open($payload.FullName,'Open','ReadWrite','None')
    try{$f.WriteByte([byte]$first);$f.Flush($true)}finally{$f.Dispose()}
    $o=Invoke-Engine @('--library-delivery-fixture',$library,'228980',('0'*64)) 1
    if((Digest $acf) -ne $old){throw 'Wrong digest changed library metadata'}
    $work=Join-Path $library '.steampatch-delivery'
    $boundary=@('--library-delivery-boundary-test',$library,'228980',$old)
    $o=Invoke-Engine ($boundary+@('before-replace')) 86
    if($o -notmatch 'LIBRARY_DELIVERY_BOUNDARY before-replace' -or (Digest $acf) -ne $old -or
        !(Test-Path "$work\intent.json") -or !(Test-Path "$work\prepared.acf") -or
        (Test-Path "$work\original.acf") -or (Test-Path "$work\complete.json")){throw 'Before replace evidence differs'}
    $o=Invoke-Engine ($boundary+@('after-replace')) 86
    if($o -notmatch 'LIBRARY_DELIVERY_BOUNDARY after-replace' -or (Digest $acf) -ne $new -or
        (Digest "$work\original.acf") -ne $old -or (Test-Path "$work\prepared.acf") -or
        (Test-Path "$work\complete.json")){throw 'After replace evidence differs'}
    $o=Invoke-Engine $delivery
    if($o -notmatch 'LIBRARY_DELIVERY_FIXTURE_PASS' -or (Digest $acf) -ne $new){throw 'External ACF delivery recovery failed'}
    Write-Output 'LIBRARY_DELIVERY_ABRUPT_EXIT_PASS before=1 after=1 recovery=1'
    $o -split '\r?\n'|Where-Object{$_ -like 'LIBRARY_DELIVERY_FIXTURE_PASS*'}
    $work=Join-Path $library '.steampatch-delivery'
    if((Digest "$work\original.acf") -ne $old -or !(Test-Path -LiteralPath "$work\complete.json")){throw 'Backup or completion mismatch'}
    $o=Invoke-Engine $delivery
    if($o -notmatch 'LIBRARY_DELIVERY_ALREADY_COMMITTED'){throw 'Idempotent receipt failed'}
    # Emulate interrupted final receipt after actual File.Replace (not a process kill).
    Remove-Item -LiteralPath "$work\complete.json"
    $o=Invoke-Engine $delivery
    if($o -notmatch 'LIBRARY_DELIVERY_FIXTURE_PASS' -or (Digest $acf) -ne $new -or (Digest "$work\original.acf") -ne $old){throw 'Committed recovery mismatch'}
    $proof=[IO.File]::ReadAllBytes("$work\intent.json")
    [IO.File]::WriteAllText("$work\intent.json",'{}')
    $o=Invoke-Engine $delivery 1
    if($o -notmatch 'Delivery intent differs' -or (Digest $acf) -ne $new){throw 'Altered intent accepted'}
    [IO.File]::WriteAllBytes("$work\intent.json",$proof)
    $prepared=[IO.File]::ReadAllBytes($acf)
    [IO.File]::WriteAllText($acf,'unexpected')
    $bad=Digest $acf;$o=Invoke-Engine $delivery 1
    if($o -notmatch 'Completed delivery evidence differs' -or (Digest $acf) -ne $bad){throw 'Unexpected external ACF overwritten'}
    [IO.File]::WriteAllBytes($acf,$prepared)
    $o=Invoke-Engine $delivery
    if($o -notmatch 'LIBRARY_DELIVERY_ALREADY_COMMITTED'){throw 'Final audit failed'}
    Write-Output 'LIBRARY_DELIVERY_ACCEPTANCE_PASS newCommit=1 recovery=1 idempotent=2 denials=5 payloadCopies=0'
}finally{Set-Location $original;if(Test-Path -LiteralPath $library){Remove-Item -LiteralPath $library -Recurse -Force}}
