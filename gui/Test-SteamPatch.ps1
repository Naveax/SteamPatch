param(
    [ValidateSet('Menu','Plan','Demo','SelfTest')][string]$Action='Menu',
    [uint32]$AppId=0,
    [switch]$Anonymous
)
$ErrorActionPreference='Stop'
$engine=Join-Path $PSScriptRoot 'SteamPatch.exe'
if(!(Test-Path -LiteralPath $engine -PathType Leaf)){throw 'SteamPatch.exe bulunamadi. ZIP dosyasinin tamamini cikarin.'}
function New-Lab {
    $base=Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-test-'+[guid]::NewGuid().ToString('N'))
    if(($base -split '[\\/]') -contains 'steamapps'){throw 'Gecersiz test klasoru.'}
    New-Item -ItemType Directory -Path $base | Out-Null
    New-Item -ItemType File -Path (Join-Path $base '.steampatch-lab') | Out-Null
    return $base
}
function Get-Inventory {
    $json=(& $engine --list-installed) -join [Environment]::NewLine
    if($LASTEXITCODE -ne 0){throw 'Steam kutuphanesi okunamadi.'}
    return @($json | ConvertFrom-Json | Where-Object {$_ -and (Test-Path -LiteralPath $_.Directory -PathType Container)})
}
function Get-PlanArguments([uint32]$id,[string]$lab,[bool]$anon){
    if($id -eq 0){throw 'Gecerli App ID gerekli.'}
    $a=@('-app',[string]$id,'-dir',$lab,'-plan-installed')
    if(!$anon){$a+='-qr'}
    return $a
}
function Invoke-Plan([uint32]$id){
    $games=@(Get-Inventory | Where-Object {$_.AppId -eq $id})
    if($games.Count -ne 1){throw 'Kurulu oyun bulunamadi veya birden fazla kayit var.'}
    $lab=New-Lab
    try{
        Write-Host 'SALT OKUNUR TARAMA. Oyun dosyalarina ve Steam ACF kaydina yazilmaz.'
        Write-Host 'QR girisi gerekirse kendi telefonunuzdaki Steam uygulamasi ile onaylayin. QR kodunu paylasmayin.'
        $argsPlan=Get-PlanArguments $id $lab ([bool]$Anonymous)
        Push-Location $lab
        try{& $engine @argsPlan; $rc=$LASTEXITCODE}finally{Pop-Location}
        if($rc -ne 0){throw "Tarama tamamlanamadi (kod $rc)."}
        Write-Host 'PLAN_PASS'
        Write-Host 'STEAMPATCH_PLAN satirindaki JSON: DownloadUpperBytes ve AllocationGrowthBytes degerlerini kontrol edin.'
    }finally{Remove-Item -LiteralPath $lab -Recurse -Force}
}
function Invoke-Demo {
    $lab=New-Lab
    $ok=$false
    try{
        Write-Host 'Izole Steamworks CDN testi. Yaklasik 51 MB ag verisi; kurulu oyunlara yazilmaz.'
        $common=@('-app','228980','-depot','228989','-dir',$lab,'-low-space','-memory-budget-mib','64')
        Push-Location $lab
        try{
            & $engine @common -manifest 5753583882400741046
            if($LASTEXITCODE -ne 0){throw 'Eski manifest kurulumu basarisiz.'}
            & $engine @common -manifest 2779919052309208394 -space-limit-mib 65
            if($LASTEXITCODE -ne 0){throw 'Yeni manifest guncellemesi basarisiz.'}
            $output=& $engine -app 228980 -depot 228989 -manifest 2779919052309208394 -dir $lab -plan-only
            if($LASTEXITCODE -ne 0){throw 'Son dogrulama basarisiz.'}
            $output | ForEach-Object {Write-Host $_}
            $line=@($output | Where-Object {$_ -like 'STEAMPATCH_PLAN *'})
            if($line.Count -ne 1){throw 'Plan kaydi yok.'}
            $p=$line[0].Substring(16)|ConvertFrom-Json
            if($p.DownloadUpperBytes -ne 0 -or $p.TargetBytes -ne 25781643 -or $p.SamePositionBytes -ne $p.TargetBytes){throw 'Son veri uyusmazligi.'}
            $ok=$true
            Write-Host 'DEMO_PASS: Eski -> yeni manifest ve sifir indirmeli dogrulama.'
        }finally{Pop-Location}
    }finally{
        if($ok){Remove-Item -LiteralPath $lab -Recurse -Force}
        else{Write-Host "Basarisiz izole test klasoru inceleme icin korundu: $lab"}
    }
}
if($Action -eq 'SelfTest'){
    $lab=New-Lab
    try{
        $p=@(Get-PlanArguments 1007 $lab $false)
        if($p -notcontains '-plan-installed' -or $p -notcontains '-qr' -or $p -contains '-low-space' -or $p -contains '-remember-password'){throw 'Guvenli arguman testi basarisiz.'}
        if((Get-PlanArguments 1007 $lab $true) -contains '-qr'){throw 'Anonim arguman testi basarisiz.'}
        if(!(Test-Path -LiteralPath (Join-Path $lab '.steampatch-lab') -PathType Leaf)){throw 'Test klasoru olusturulamadi.'}
        $version=& $engine --version
        if($LASTEXITCODE -ne 0){throw 'Motor calismiyor.'}
        Write-Host 'FRIEND_LAUNCHER_SELFTEST_PASS'
    }finally{Remove-Item -LiteralPath $lab -Recurse -Force}
    return
}
if($Action -eq 'Demo'){Invoke-Demo;return}
if($Action -eq 'Plan'){Invoke-Plan $AppId;return}
Write-Host 'SteamPatch - deneysel test surumu'
Write-Host '1) Kurulu oyunu tara (Steam QR girisi; salt okunur)'
Write-Host '2) Izole gercek CDN guncelleme demosu'
Write-Host '0) Cikis'
$choice=Read-Host 'Secim'
if($choice -eq '2'){Invoke-Demo;return}
if($choice -ne '1'){return}
$games=@(Get-Inventory)
if($games.Count -eq 0){throw 'Kurulu Steam oyunu bulunamadi.'}
for($i=0;$i -lt $games.Count;$i++){Write-Host ('{0}) {1} [{2}]' -f ($i+1),$games[$i].Name,$games[$i].AppId)}
$selected=0
if(![int]::TryParse((Read-Host 'Oyun numarasi'),[ref]$selected) -or $selected -lt 1 -or $selected -gt $games.Count){throw 'Gecersiz secim.'}
Invoke-Plan ([uint32]$games[$selected-1].AppId)
