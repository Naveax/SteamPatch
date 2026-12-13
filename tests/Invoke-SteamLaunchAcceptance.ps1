param(
    [Parameter(Mandatory=$true)][string]$Engine,
    [switch]$Apply
)
$ErrorActionPreference='Stop'
if(!$Apply){throw 'Explicit -Apply required for Steam launch acceptance.'}
if(!(Test-Path -LiteralPath $Engine -PathType Leaf)){throw 'Engine missing.'}
$games=@((& $Engine --list-installed|Out-String|ConvertFrom-Json)|Where-Object{$_ -and (Test-Path -LiteralPath $_.Directory)})
if($LASTEXITCODE -ne 0){throw 'Installed inventory failed.'}
$target=@($games|Where-Object{$_.AppId -eq 674940})
if($target.Count -ne 1 -or $target[0].StateFlags -ne 4 -or $target[0].UpdateHint -or $target[0].BuildId -ne 24952802){throw 'Exact installed Stick Fight build required.'}
$staging=0
foreach($library in @($games.Library|Sort-Object -Unique)){
    $path=Join-Path $library 'steamapps\downloading'
    if(Test-Path -LiteralPath $path){$staging+=@(Get-ChildItem -LiteralPath $path -Force).Count}
}
$active=@($games|Where-Object{([uint64]$_.StateFlags -band 0x1FC0) -ne 0}).Count
if($active -ne 0 -or $staging -ne 0){
    Write-Output "STEAM_LAUNCH_BLOCKED active=$active staging=$staging"
    exit 2
}
$steam=@(Get-Process steam -ErrorAction SilentlyContinue)
if($steam.Count -ne 1 -or $steam[0].SessionId -ne (Get-Process -Id $PID).SessionId){throw 'Single interactive Steam client required.'}
if(Get-Process StickFight -ErrorAction SilentlyContinue){throw 'Existing game process; refusing to claim new launch.'}
$client=$steam[0].Path
if(!(Test-Path -LiteralPath $client -PathType Leaf)){throw 'Steam executable unavailable.'}
$expected=[IO.Path]::GetFullPath((Join-Path $target[0].Directory 'StickFight.exe'))
$acf=Join-Path $target[0].Library 'steamapps\appmanifest_674940.acf'
$exeHash=(Get-FileHash -LiteralPath $expected -Algorithm SHA256).Hash
$acfBefore=(Get-FileHash -LiteralPath $acf -Algorithm SHA256).Hash
$requested=[DateTime]::UtcNow
Start-Process -FilePath $client -ArgumentList '-applaunch','674940'
$deadline=[DateTime]::UtcNow.AddSeconds(25)
$observed=$null
do {
    $matches=@(Get-CimInstance Win32_Process -Filter "Name='StickFight.exe'"|Where-Object{$_.ExecutablePath -and [IO.Path]::GetFullPath($_.ExecutablePath) -eq $expected})
    if($matches.Count -gt 1){throw 'Ambiguous game process.'}
    if($matches.Count -eq 1){
        $candidate=Get-Process -Id $matches[0].ProcessId -ErrorAction SilentlyContinue
        if($candidate -and $candidate.StartTime.ToUniversalTime() -ge $requested.AddSeconds(-1) -and $candidate.SessionId -eq $steam[0].SessionId){
            $observed=$candidate;break
        }
    }
    Start-Sleep -Milliseconds 500
}while([DateTime]::UtcNow -lt $deadline)
if(!$observed){throw 'Steam launch did not produce exact game process.'}
# Verify liveness, not a menu/playability claim; leave the launched game to its owner.
Start-Sleep -Seconds 3
$observed.Refresh()
if($observed.HasExited){throw 'Game exited during short readiness observation.'}
if((Get-FileHash -LiteralPath $expected -Algorithm SHA256).Hash -ne $exeHash){throw 'Game executable changed.'}
[pscustomobject]@{
    AppId=674940;Build=24952802;SteamLaunchRequested=$true;ExactProcessObserved=$true
    ProcessId=$observed.Id;AliveAfter3Seconds=$true;MainWindowObserved=($observed.MainWindowHandle -ne 0)
    ExecutableUnchanged=$true;AcfUnchanged=((Get-FileHash -LiteralPath $acf -Algorithm SHA256).Hash -eq $acfBefore)
    PostDelivery=$false
}|ConvertTo-Json -Compress|ForEach-Object{Write-Output "STEAM_BASELINE_LAUNCH_PASS $_"}
