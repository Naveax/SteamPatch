param([switch]$SelfTest)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$standalone = Join-Path $PSScriptRoot 'SteamPatch.exe'
if (Test-Path -LiteralPath $standalone) {
    $launcher = $standalone; $prefix = @()
} else {
    $engine = Join-Path $root 'DepotDownloader\bin\Release\net10.0\SteamPatch.dll'
    if (!(Test-Path -LiteralPath $engine)) { throw 'Build the Release engine first.' }
    $launcher = 'dotnet.exe'; $prefix = @($engine)
}
$json = (& $launcher @prefix --list-installed) -join [Environment]::NewLine
$games = $json | ConvertFrom-Json
$games = @($games | Where-Object { $_ -ne $null })
if ($LASTEXITCODE) { throw 'Steam library discovery failed.' }
$form = New-Object Windows.Forms.Form
$form.Text = 'SteamPatch - experimental lab edition'
$form.Size = New-Object Drawing.Size(790,440)
$form.StartPosition = 'CenterScreen'
$form.MinimumSize = $form.Size
function Label($text,$x,$y,$w) {
    $l=New-Object Windows.Forms.Label
    $l.Text=$text; $l.Location=New-Object Drawing.Point($x,$y); $l.Size=New-Object Drawing.Size($w,24)
    $form.Controls.Add($l)
}
Label 'Installed Steam applications (read-only inventory)' 20 18 730
$picker=New-Object Windows.Forms.ComboBox
$picker.Location=New-Object Drawing.Point(20,45); $picker.Size=New-Object Drawing.Size(730,30)
$picker.DropDownStyle='DropDownList'
foreach($g in $games){
    $hint=if($g.UpdateHint){' [update indicated]'}else{''}
    [void]$picker.Items.Add(('{0} [{1}]{2}' -f $g.Name,$g.AppId,$hint))
}
$form.Controls.Add($picker)
Label 'App ID' 20 90 100
$app=New-Object Windows.Forms.TextBox
$app.Location=New-Object Drawing.Point(20,115); $app.Size=New-Object Drawing.Size(160,26); $app.Text='1007'
$form.Controls.Add($app)
Label 'Depot ID (optional)' 220 90 200
$depot=New-Object Windows.Forms.TextBox
$depot.Location=New-Object Drawing.Point(220,115); $depot.Size=New-Object Drawing.Size(160,26)
$form.Controls.Add($depot)
Label 'Target manifest (optional)' 420 90 300
$manifest=New-Object Windows.Forms.TextBox
$manifest.Location=New-Object Drawing.Point(420,115); $manifest.Size=New-Object Drawing.Size(330,26)
$form.Controls.Add($manifest)
Label 'Isolated lab directory (requires .steampatch-lab marker)' 20 156 730
$directory=New-Object Windows.Forms.TextBox
$directory.Location=New-Object Drawing.Point(20,182); $directory.Size=New-Object Drawing.Size(620,26)
$form.Controls.Add($directory)
$browse=New-Object Windows.Forms.Button
$browse.Text='Browse'; $browse.Location=New-Object Drawing.Point(650,180); $browse.Size=New-Object Drawing.Size(100,30)
$form.Controls.Add($browse)
$browse.Add_Click({
    $dialog=New-Object Windows.Forms.FolderBrowserDialog
    try{if($dialog.ShowDialog() -eq 'OK'){$directory.Text=$dialog.SelectedPath}}finally{$dialog.Dispose()}
})
$qr=New-Object Windows.Forms.CheckBox
$qr.Text='Steam QR login (scan in terminal)'; $qr.Location=New-Object Drawing.Point(20,225); $qr.Size=New-Object Drawing.Size(330,24)
$form.Controls.Add($qr)
$import=New-Object Windows.Forms.CheckBox
$import.Text='Use selected installed app manifest as source'; $import.Location=New-Object Drawing.Point(20,252); $import.Size=New-Object Drawing.Size(440,24)
$form.Controls.Add($import)
$picker.Add_SelectedIndexChanged({
    if($picker.SelectedIndex -ge 0){$app.Text=[string]$games[$picker.SelectedIndex].AppId; $depot.Clear(); $manifest.Clear()}
})
$planOnly=New-Object Windows.Forms.CheckBox
$planOnly.Text='Plan only (no game file writes)'; $planOnly.Checked=$true
$planOnly.Location=New-Object Drawing.Point(470,252); $planOnly.Size=New-Object Drawing.Size(280,24)
$form.Controls.Add($planOnly)
$installedPlan=New-Object Windows.Forms.CheckBox
$installedPlan.Text='Scan installed game (plan only)'; $installedPlan.Location=New-Object Drawing.Point(470,225)
$installedPlan.Size=New-Object Drawing.Size(280,24)
$form.Controls.Add($installedPlan)
$installedPlan.Add_CheckedChanged({if($installedPlan.Checked){$planOnly.Checked=$true;$planOnly.Enabled=$false}else{$planOnly.Enabled=$true}})
Label 'Installed games may be scanned, never written by this experimental build.' 20 288 730
$run=New-Object Windows.Forms.Button
$run.Text='Calculate / run isolated update'; $run.Location=New-Object Drawing.Point(20,322); $run.Size=New-Object Drawing.Size(330,34)
$form.Controls.Add($run)
function QuoteArg([string]$s) {
    if($s.Contains('"') -or $s.EndsWith('\')){throw 'Unsupported quote or trailing backslash in path.'}
    return '"' + $s + '"'
}
$run.Add_Click({
    try{
        if($app.Text -notmatch '^[1-9][0-9]{0,9}$' -or ($depot.Text -and $depot.Text -notmatch '^[1-9][0-9]{0,9}$') -or ($manifest.Text -and ($manifest.Text -notmatch '^[1-9][0-9]{0,19}$' -or !$depot.Text))){throw 'Invalid app, depot, or manifest ID.'}
        $dir=[IO.Path]::GetFullPath($directory.Text)
        if(![IO.Directory]::Exists($dir) -or !(Test-Path -LiteralPath (Join-Path $dir '.steampatch-lab') -PathType Leaf) -or ($dir -split '[\\/]' -contains 'steamapps')){throw 'Choose a marked, isolated directory outside steamapps.'}
        $argv=@($prefix | ForEach-Object { QuoteArg $_ }); $argv+=@('-app',$app.Text,'-dir',(QuoteArg $dir))
        if($installedPlan.Checked){$argv+='-plan-installed'}elseif($planOnly.Checked){$argv+='-plan-only'}else{$argv+='-low-space'}
        if($depot.Text){$argv+=@('-depot',$depot.Text)}
        if($manifest.Text){$argv+=@('-manifest',$manifest.Text)}
        if($qr.Checked){$argv+='-qr'}
        if($import.Checked){
            if($picker.SelectedIndex -lt 0){throw 'Choose a source app.'}
            $argv+=@('-steam-source',[string]$games[$picker.SelectedIndex].AppId)
        }
        Start-Process -FilePath $launcher -ArgumentList ($argv -join ' ') -WorkingDirectory $dir
    }catch{[void][Windows.Forms.MessageBox]::Show($_.Exception.Message,'SteamPatch')}
})
if($SelfTest){
    if($form.Controls.Count -lt 10 -or $picker.Items.Count -ne $games.Count){throw 'GUI self-test failed.'}
    Write-Output "GUI_SELFTEST_PASS controls=$($form.Controls.Count) apps=$($games.Count)"
    $form.Dispose()
}else{[void]$form.ShowDialog(); $form.Dispose()}
