$ErrorActionPreference='Stop'
# This test deliberately fills only a new bounded VHD on the disposable hosted runner.
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$env:RUNNER_TEMP){throw 'Hosted runner required'}
$principal=[Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if(!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Hosted administrator required'}
foreach($cmd in @('New-VHD','Mount-VHD','Dismount-VHD','Get-Disk','Initialize-Disk','New-Partition','Format-Volume')){if(!(Get-Command $cmd -ErrorAction SilentlyContinue)){throw "Missing hosted VHD capability: $cmd"}}
$base=Join-Path $env:RUNNER_TEMP ('steampatch-ntfs-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $base
$image=Join-Path $base 'acceptance.vhdx'
$mounted=$false
try{
    $null=New-VHD -Path $image -SizeBytes 128MB -Dynamic
    $vhd=Mount-VHD -Path $image -PassThru
    $mounted=$true
    if([IO.Path]::GetFullPath($vhd.Path) -ne [IO.Path]::GetFullPath($image) -or $vhd.Size -ne 128MB -or $null -eq $vhd.DiskNumber){throw 'Virtual disk identity mismatch'}
    $disk=Get-Disk -Number $vhd.DiskNumber
    if($disk.IsBoot -or $disk.IsSystem -or $disk.PartitionStyle -ne 'RAW' -or $disk.Size -ne 128MB -or "$($disk.BusType)" -notin @('File Backed Virtual','Virtual')){throw 'Unsafe disposable disk identity'}
    $null=Initialize-Disk -InputObject $disk -PartitionStyle MBR -PassThru
    $part=New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
    if(!$part.DriveLetter -or $part.DiskNumber -ne $disk.Number){throw 'Disposable partition mismatch'}
    $volume=Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel STEAMPATCHLAB -Confirm:$false
    if($volume.FileSystem -ne 'NTFS' -or $volume.FileSystemLabel -ne 'STEAMPATCHLAB' -or $volume.DriveLetter -ne $part.DriveLetter){throw 'Disposable NTFS volume mismatch'}
    $lab=Join-Path ("$($part.DriveLetter):\") 'fixture'
    $null=New-Item -ItemType Directory $lab
    New-Item -ItemType File (Join-Path $lab '.steampatch-diskfull-fixture')|Out-Null
    & dotnet run --project SteamPatch.Tests -c Release --no-build -- --disk-full-probe $lab
    if($LASTEXITCODE -ne 0){throw 'Physical NTFS acceptance failed'}
}finally{
    if($mounted){Dismount-VHD -Path $image -ErrorAction Stop}
    if(Test-Path -LiteralPath $image){Remove-Item -LiteralPath $image -Force}
    if(Test-Path -LiteralPath $base){Remove-Item -LiteralPath $base -Force}
}
