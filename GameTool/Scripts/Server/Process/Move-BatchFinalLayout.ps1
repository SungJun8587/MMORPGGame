# BAT01-05 final layout migration. Plan by default; archives originals, never deletes them.
[CmdletBinding()]
param([switch]$Apply)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
if (!(Test-Path -LiteralPath (Join-Path $root 'GameServer') -PathType Container)) { throw 'MMORPGGame root not found.' }
$files=@(
    @{ Old='Test-TopologyDeployment.bat'; New='Verify-TopologyDeployment.bat'; SourceHash='1E8604A78FB5E2C12C27428FF68F163D8A02AB7627105F053E8A437DA95D08EE'; TargetHash='A464FA6A9082556E61C19D660D5691B6B2F3028258AA2CB61B1DA38FBE5A1570' }
    @{ Old='Test-TopologyReadiness.bat'; New='Check-TopologyReadiness.bat'; SourceHash='ED9BC38FAABAAA842DDD4DA0FD103F62009FD436AECDDDFAD8116BCF6AD2DEF1'; TargetHash='E9B0D8EDF552C05F4EBCDA16F32D17BFBD3E92B14EF56664F4FB11C00C1FD6C7' }
    @{ Old='Stop-All.bat'; New='Force-Stop-LocalProcesses.bat'; SourceHash='728DA3D1A473FE7D3B5F0A812E1B765456EBAD3AF9958CD391E69752B159B94F'; TargetHash='BB0C00EFDD3F5CE44CCCB05DA4C091755AE085209D22D184686A5F9094F15095' }
    @{ Old='Export_World_Zone1.bat'; New='Export-World-Zone1.bat'; SourceHash='232A3B8CE56F1BA01D9492422017C9E540C621AA419A82BA4947481079AB2A64'; TargetHash='8B51775BD40F647555F1E04E758AC14B66921157D2F9588FDF70ADF3391E25E9' }
    @{ Old='GameTool/Scripts/Server/Diagnostics/Test-TopologyDeployment.py'; New='GameTool/Scripts/Server/Diagnostics/Verify-TopologyDeployment.py'; SourceHash='9BA2572C9E6D7A55DF9EA9BD23BE217D939C6B308952E811DAF8AA40222E8AA7'; TargetHash='9BA2572C9E6D7A55DF9EA9BD23BE217D939C6B308952E811DAF8AA40222E8AA7' }
    @{ Old='GameTool/Scripts/Server/Diagnostics/Test-TopologyReadiness.ps1'; New='GameTool/Scripts/Server/Diagnostics/Check-TopologyReadiness.ps1'; SourceHash='24F8AB7571867507B3516F13D67610501C60EE73E6456D83D370D6D208EE075C'; TargetHash='24F8AB7571867507B3516F13D67610501C60EE73E6456D83D370D6D208EE075C' }
    @{ Old='GameTool/Scripts/Tool/Tests/Test-GameToolBuild.ps1'; New='GameTool/Scripts/Tool/Build/Build-GameTool.ps1'; SourceHash='09E101585D05CA36FBA9D1D3163F1FC25DE5279FE9377DF9A5419C567C82CDD0'; TargetHash='09E101585D05CA36FBA9D1D3163F1FC25DE5279FE9377DF9A5419C567C82CDD0' }
    @{ Old='GameTool/Scripts/Server/Process/Emergency/Force-Stop-LocalProcesses.bat'; New='Force-Stop-LocalProcesses.bat'; SourceHash='EE9C7AA0B338599FD67D023826EE60E669D79AE8949170D7DEDBA28D74E0238C'; TargetHash='BB0C00EFDD3F5CE44CCCB05DA4C091755AE085209D22D184686A5F9094F15095' }
    @{ Old='GameTool/Scripts/Server/Data/Clean-Generated.bat'; New='Clean-Generated.bat'; SourceHash='C711856AE004EB53C34E3BCD42C8BF326CCB82A8901C156C78414AD76C27E248'; TargetHash='CB8DBDBE3FCDD8CD0D666A936806603E417A8C5BD8B3E2E94350248F706A1559' }
    @{ Old='GameTool/Scripts/Client/Map/Export-World-Zone1.bat'; New='Export-World-Zone1.bat'; SourceHash='E72660E64E3A9DE1CE6C716DF3E07CBA02A1F1736761153632EAB70E3608001A'; TargetHash='8B51775BD40F647555F1E04E758AC14B66921157D2F9588FDF70ADF3391E25E9' }
    @{ Old='GameTool/Scripts/Client/Diagnostics/Start-Client-Direct.bat'; New='Start-Client-Direct.bat'; SourceHash='2C5C8C3BD520ADE31E901ABC59C6D1A5499E1220FAEE545856B463DC46914D23'; TargetHash='83BF43CC90E97F3992B7F254B39502921C27CA80421E4EC6E635FC9287BD221C' }
    @{ Old='GameTool/Scripts/Client/Diagnostics/Start-Client-Demo.bat'; New='Start-Client-Demo.bat'; SourceHash='820523A649D453173506F844629257E6BDE095E3FA8541E40A79DD81EB1A5E84'; TargetHash='50F78AE76D7929AA6B23BCB2AD41BB06E9DD7426EAB36D26A2950084812CF1DE' }
    @{ Old='GameTool/Scripts/Client/Diagnostics/Build-Start-Client-Direct.bat'; New='Build-Start-Client-Direct.bat'; SourceHash='1A3379496E31F5CEA7C7836E49C4737834A341D37C2525E83B467BC3496EE83E'; TargetHash='0447B9A3498C9CD4A9601EEC679A7956D37CD5906911BCB5E9BF9C7988186C6B' }
    @{ Old='GameTool/Scripts/Client/Deployment/Start-GameViewerLauncher.bat'; New='Start-Client-Launcher.bat'; SourceHash='E5A9FBF6D814CD2A10467A51A216AF63495794AD34A80A9B4F1B1F82BFC7EE80'; TargetHash='2671CA02795A1D03343A95CC23B3A78394D3AED4CDD1D2FAD1AAB242D19DB429' }
)
$pending=@()
foreach($entry in $files) {
    $old=Join-Path $root $entry.Old
    $new=Join-Path $root $entry.New
    if (!(Test-Path -LiteralPath $new -PathType Leaf)) { throw "Install final integrated patch first: $new" }
    if (!(Test-Path -LiteralPath $old -PathType Leaf)) {
        if (Test-Path -LiteralPath $old) { throw "Unexpected non-file: $old" }
        continue
    }
    if ((Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash -ne $entry.TargetHash) { throw "Replacement differs from final patch; review manually: $new" }
    if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -ne $entry.SourceHash) { throw "Old file differs from supplied baseline; review manually: $old" }
    $pending+=@($entry)
    Write-Host "[ARCHIVE] $($entry.Old) -> $($entry.New)"
}
# Alter only the known GameTool source reference, not the rest of the user's C# code.
$dialog=Join-Path $root 'GameTool/App/ServerTopologyDialog.cs'
$dialogText=$null; $dialogUpdated=$null; $encoding=$null
if (Test-Path -LiteralPath $dialog -PathType Leaf) {
    $bytes=[IO.File]::ReadAllBytes($dialog)
    $bom=($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191)
    $encoding=[Text.UTF8Encoding]::new($bom,$true)
    $dialogText=[IO.File]::ReadAllText($dialog,$encoding)
    $dialogUpdated=$dialogText.Replace('Test-TopologyReadiness.ps1','Check-TopologyReadiness.ps1')
    if ($dialogUpdated -cne $dialogText) { Write-Host '[UPDATE] GameTool/App/ServerTopologyDialog.cs (script reference only)' }
}
# Detect unexpected code callers before retiring old operational names.
$retired=@('Test-TopologyDeployment.py','Test-TopologyReadiness.ps1','Test-GameToolBuild.ps1','Test-TopologyDeployment.bat','Test-TopologyReadiness.bat','Stop-All.bat','Export_World_Zone1.bat','Start-GameViewerLauncher.bat')
$ignore=[System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach($entry in $files){[void]$ignore.Add([IO.Path]::GetFullPath((Join-Path $root $entry.Old)))}
[void]$ignore.Add([IO.Path]::GetFullPath($PSCommandPath))
[void]$ignore.Add([IO.Path]::GetFullPath($dialog))
$publisher=Join-Path $root 'GameTool/Scripts/Client/Deployment/Publish-GameViewerLauncher.ps1'
$publisherText=[IO.File]::ReadAllText($publisher)
if ($publisherText.IndexOf('Join-Path $root ''Start-Client-Launcher.bat''',[StringComparison]::Ordinal) -lt 0 -or
    $publisherText.IndexOf('Copy-Item -LiteralPath $launcherBat -Destination $launcherBatOutput',[StringComparison]::Ordinal) -lt 0) {
    throw 'Publisher has not been updated to use the single root launcher.'
}
foreach($scan in @('GameTool/App','GameTool/Services','GameTool/Editors','GameTool/Scripts')) {
    $dir=Join-Path $root $scan
    if (!(Test-Path -LiteralPath $dir -PathType Container)) { continue }
    foreach($file in @(Get-ChildItem -LiteralPath $dir -File -Recurse | Where-Object { $_.Extension -in @('.cs','.ps1','.py','.bat') })) {
        if ($ignore.Contains($file.FullName)) { continue }
        $body=[IO.File]::ReadAllText($file.FullName)
        foreach($name in $retired) {
            if ($name -eq 'Start-GameViewerLauncher.bat' -and $file.FullName -eq $publisher) {
                # Only the explicit fail-closed legacy-package guard is expected here.
                $body=$body.Replace('if (Test-Path -LiteralPath (Join-Path $game ''Start-GameViewerLauncher.bat'')) { throw ''Unexpected legacy launcher BAT in package.'' }','')
            }
            if ($body.IndexOf($name,[StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "Unexpected retired-name reference in $($file.FullName): $name. Review before archiving old files."
            }
        }
    }
}
if (!$Apply) { Write-Host '[PLAN ONLY] No files moved or edited. Rerun with -Apply.'; return }
if ($pending.Count -eq 0 -and $dialogUpdated -ceq $dialogText) { Write-Host '[OK] Already migrated.'; return }
$backup=Join-Path $root ('Tools/Backup/BatchFinalLayout/{0}_{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'),[guid]::NewGuid().ToString('N').Substring(0,8))
[void][IO.Directory]::CreateDirectory($backup)
if ($null -ne $dialogUpdated -and $dialogUpdated -cne $dialogText) {
    if ([IO.File]::ReadAllText($dialog,$encoding) -cne $dialogText) { throw 'GameTool source changed during migration.' }
    $save=Join-Path $backup 'GameTool/App/ServerTopologyDialog.cs.bak'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($save))
    Copy-Item -LiteralPath $dialog -Destination $save
    # Encoding and all other source text are kept.
    [IO.File]::WriteAllText($dialog,$dialogUpdated,$encoding)
}
foreach($entry in $pending) {
    $old=Join-Path $root $entry.Old
    $new=Join-Path $root $entry.New
    if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -ne $entry.SourceHash -or
        (Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash -ne $entry.TargetHash) { throw "File changed: $old" }
    $save=Join-Path $backup ($entry.Old+'.bak')
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($save))
    Move-Item -LiteralPath $old -Destination $save
}
Write-Host "[OK] Original files archived at $backup. Rebuild GameTool to use renamed readiness script."
