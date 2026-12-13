param(
    [Parameter(Mandatory=$true)][string]$Engine,
    [Parameter(Mandatory=$true)][string]$LabDirectory,
    [switch]$PreflightOnly
)
$ErrorActionPreference='Stop'
$Engine=[IO.Path]::GetFullPath($Engine)
$lab=[IO.Path]::GetFullPath($LabDirectory)
$meta=Join-Path $lab '.DepotDownloader'
if(($lab -split '[\\/]') -contains 'steamapps' -or !(Test-Path -LiteralPath (Join-Path $lab '.steampatch-lab') -PathType Leaf)){throw 'Izole test kopyasi gerekli.'}
$probe=Get-Content -LiteralPath (Join-Path $meta 'account-probe.json') -Raw | ConvertFrom-Json
$receipt=Get-Content -LiteralPath (Join-Path $meta 'copy-receipt.json') -Raw | ConvertFrom-Json
if($probe.AppId -ne 674940 -or $receipt.AppId -ne 674940 -or $probe.RelativePath -ne 'StickFight.exe' -or $receipt.AcfSHA256 -notmatch '^[A-Fa-f0-9]{64}$'){throw 'Beklenen ticari oyun kopyasi gerekli.'}
$target=Join-Path $lab $probe.RelativePath
$acf=Join-Path $meta 'appmanifest_674940.acf'
$backup=$acf+'.'+$receipt.AcfSHA256.ToUpperInvariant()+'.bak'
$status=Join-Path $meta 'account-acceptance.json'
$lockPath=Join-Path $meta 'account-acceptance.lock'
$held=[IO.File]::Open($lockPath,'OpenOrCreate','ReadWrite','None')
function Write-Status([string]$phase,[int]$code,[bool]$sourceUnchanged,[bool]$probeRestored){
    $obj=[ordered]@{AppId=674940;Phase=$phase;EngineExitCode=$code;SourceFileUnchanged=$sourceUnchanged;OriginalProbeHashRestored=$probeRestored;Utc=[DateTime]::UtcNow.ToString('o')}
    $tmp=$status+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($tmp,($obj|ConvertTo-Json -Compress))
        if(Test-Path -LiteralPath $status){
            $old=$tmp+'.bak'
            try{[IO.File]::Replace($tmp,$status,$old)}finally{if(Test-Path -LiteralPath $old){Remove-Item -LiteralPath $old -Force}}
        }else{[IO.File]::Move($tmp,$status)}
    } finally {if(Test-Path -LiteralPath $tmp){Remove-Item -LiteralPath $tmp -Force}}
}
try{
    if(Test-Path -LiteralPath $backup){throw 'Teslim zaten yapilmis veya kurtarma gerekiyor. Tekrar yazmayin.'}
    $inventory=@((& $Engine --list-installed | Out-String | ConvertFrom-Json) | Where-Object {$_.AppId -eq 674940 -and (Test-Path -LiteralPath $_.Directory -PathType Container)})
    if($LASTEXITCODE -ne 0 -or $inventory.Count -ne 1){throw 'Orijinal kurulum tespit edilemedi.'}
    $source=Join-Path $inventory[0].Directory $probe.RelativePath
    if((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $probe.OriginalSHA256){throw 'Orijinal oyun dosyasi degismis; test durduruldu.'}
    if((Get-FileHash -LiteralPath $acf -Algorithm SHA256).Hash -ne $receipt.AcfSHA256){throw 'Kopya ACF ozeti uyusmuyor.'}
    if((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $probe.DamagedSHA256){throw 'Kontrollu test hasari uyusmuyor; inceleme gerekli.'}
    $a=@('-app','674940','-dir',$lab,'-lab-update-current',[string]$receipt.AcfSHA256,'-steam-source','674940','-qr','-depot')
    $a+=@($receipt.Depots|ForEach-Object{[string]$_})
    if($PreflightOnly){Write-Host 'ACCOUNT_ACCEPTANCE_PREFLIGHT_PASS';return}
    $host.UI.RawUI.WindowTitle='SteamPatch - Stick Fight QR kabul testi'
    Write-Host 'Yalnizca kendi Steam mobil uygulamanizla QR girisini onaylayin.'
    Write-Host 'Orijinal kurulu oyun degistirilmeyecek. QR veya hesap bilgisi kaydedilmeyecek.'
    Write-Status 'AccountSessionStarted' -1 $true $false
    Push-Location $lab
    try{& $Engine @a; $rc=$LASTEXITCODE}finally{Pop-Location}
    $unchanged=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -eq $probe.OriginalSHA256
    $restored=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq $probe.OriginalSHA256
    if($rc -ne 0){Write-Status 'EngineFailed' $rc $unchanged $restored;exit $rc}
    if(!$unchanged -or !(Test-Path -LiteralPath $backup -PathType Leaf) -or (Get-FileHash -LiteralPath $backup -Algorithm SHA256).Hash -ne $receipt.AcfSHA256 -or
        @(Get-ChildItem -LiteralPath $meta -Filter 'pending-*.json' -Force).Count -ne 0 -or
        (Test-Path -LiteralPath (Join-Path $meta 'current-update.json')) -or
        (Test-Path -LiteralPath (Join-Path $meta 'handoff-witness.json'))){Write-Status 'PostcheckFailed' 1 $unchanged $restored;exit 1}
    if(!$restored){Write-Status 'CurrentManifestAcceptedProbeChanged' 0 $unchanged $restored;Write-Host 'Guncel manifest kabul edildi, ancak eski dosya ozeti farkli. Inceleme gerekli.';exit 0}
    Write-Status 'AccountRepairAndHandoffAccepted' 0 $unchanged $restored
    Write-Host 'ACCOUNT_REPAIR_ACCEPTED: Kopya onarildi; orijinal dosya degismedi.'
}finally{$held.Dispose()}
