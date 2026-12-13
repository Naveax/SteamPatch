param([string]$Engine = (Join-Path (Split-Path -Parent $PSScriptRoot) 'DepotDownloader/bin/Release/net10.0/SteamPatch.dll'))
$ErrorActionPreference = 'Stop'
$Engine = [IO.Path]::GetFullPath($Engine)
if (!(Test-Path -LiteralPath $Engine)) { throw 'Build Release first.' }
$lab = Join-Path ([IO.Path]::GetTempPath()) ('SteamPatch-cdn-' + [Guid]::NewGuid().ToString('N'))
$original = Get-Location
function Invoke-Engine([string[]]$Arguments, [int]$Expected=0) {
    $savedPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $lines = & dotnet $Engine @Arguments 2>&1
        $rc = $LASTEXITCODE
    } finally { $ErrorActionPreference = $savedPreference }
    $lines | ForEach-Object { Write-Host $_ }
    if ($rc -ne $Expected) { throw "Unexpected engine exit code $rc, wanted $Expected" }
    return ($lines -join [Environment]::NewLine)
}
try {
    New-Item -ItemType Directory -Path $lab | Out-Null
    New-Item -ItemType File -Path (Join-Path $lab '.steampatch-lab') | Out-Null
    Set-Location $lab
    $args1 = @('-app','1007','-depot','1004','-manifest','7604377918839582995','-dir',$lab,'-low-space','-max-downloads','4')
    $null = Invoke-Engine $args1
    $meta = Join-Path $lab '.DepotDownloader'
    $acf = Join-Path $meta 'appmanifest_1007.acf'
    [IO.File]::WriteAllText($acf,'"AppState" { "appid" "1007" "name" "Fixture" "installdir" "Fixture" "buildid" "10" "StateFlags" "6" "InstalledDepots" { "1004" { "manifest" "1" "size" "1" } } }')
    $digest = (Get-FileHash $acf -Algorithm SHA256).Hash
    $pending = Join-Path $meta 'pending-1004.json'
    [IO.File]::WriteAllText($pending,'{"App":1007,"Depot":1004,"Target":7604377918839582995,"Previous":7604377918839582995}')
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',$digest) 1
    $dll = Join-Path $lab 'steamclient.dll'
    $stream = [IO.File]::Open($dll,'Open','ReadWrite','None')
    try {
        $stream.Position=12345; $b=$stream.ReadByte(); $stream.Position=12345
        $stream.WriteByte([byte]($b -bxor 255)); $stream.Flush($true)
    } finally { $stream.Dispose() }
    $output = Invoke-Engine $args1
    if ($output -notmatch 'Downloaded 443088 bytes \(1048576 bytes uncompressed\)' -or (Test-Path $pending)) { throw 'Repair did not meet exact acceptance' }
    if ((Get-FileHash $dll -Algorithm SHA1).Hash -ne '196A7C3DFC6018E27FE6552F62416A37BB3E9A31') { throw 'Repair hash mismatch' }
    $output = Invoke-Engine $args1
    if ($output -notmatch 'Total downloaded: 0 bytes') { throw 'No-op fetched data' }
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',('0'*64)) 1
    if ((Get-FileHash $acf -Algorithm SHA256).Hash -ne $digest) { throw 'Failed handoff mutated original' }
    $null = Invoke-Engine @('--lab-finalize',$lab,'1007','20',$digest)
    if ((Get-FileHash "$acf.$digest.bak" -Algorithm SHA256).Hash -ne $digest) { throw 'Backup mismatch' }
    if ((Get-Content $acf -Raw) -notmatch '"manifest"\s+"7604377918839582995"') { throw 'Handoff target missing' }
    Write-Output 'CDN_ACCEPTANCE_PASS'
} finally {
    Set-Location $original
    if (Test-Path -LiteralPath $lab) { Remove-Item -LiteralPath $lab -Force -Recurse }
}
