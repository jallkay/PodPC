# Installs, upgrades and uninstalls PodPC for real. Meant for a throwaway machine (GitHub's runners):
# it refuses to run anywhere else, because it would replace your own PodPC.
param([string]$Setup = "$PSScriptRoot\..\PodPCSetup.exe")
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Only for a throwaway CI machine.' }
$Setup = (Resolve-Path $Setup).Path
$app = "$env:USERPROFILE\.airpods-autoswitch\app"; $pf = "$env:ProgramFiles\PodPC"
$startup = [Environment]::GetFolderPath('Startup'); $programs = [Environment]::GetFolderPath('Programs')
$arp = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PodPC'
$script:bad = 0
function Check($what, $ok) { if ($ok) { "  ok    $what" } else { "  FAIL  $what"; $script:bad++ } }
# the real download, unattended; its exit code is the setup program's own
function Invoke-Setup($a, $ms = 120000) { $p = Start-Process $Setup -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /ARGS=`"$a`"" -PassThru; if (-not $p.WaitForExit($ms)) { $p.Kill(); throw "setup hung: $a" }; $p.ExitCode }
function Test-Task($t) { $ErrorActionPreference = 'Continue'; schtasks.exe /query /tn $t 2>$null | Out-Null; $LASTEXITCODE -eq 0 }

'== lay down the old AirPodsBar'
New-Item -ItemType Directory -Force $app, "$env:ProgramFiles\AirPodsBar" | Out-Null
Copy-Item "$env:WINDIR\System32\where.exe" "$app\AirPodsBar.exe"
Set-Content "$app\settings.txt" "auto=1`r`near_pause=0"
Set-Content "$startup\AirPods.lnk" 'old'
schtasks.exe /create /f /tn '\AirPodsBar\HandsFree On' /tr 'cmd /c exit' /sc once /st 00:00 | Out-Null
Check 'old task is there to begin with' (Test-Task '\AirPodsBar\HandsFree On')

'== an old service that can not be removed: nothing may change'
sc.exe create AirPodsBarHci binPath= "$env:WINDIR\System32\where.exe" | Out-Null
$rc = Invoke-Setup '--install --mac 001122334455 --handover'
Check "setup stops with code 40 (got $rc)" ($rc -eq 40)
Check 'old app still in place, new one not installed' ((Test-Path "$app\AirPodsBar.exe") -and -not (Test-Path "$app\PodPC.exe"))
Check 'old startup entry still there' (Test-Path "$startup\AirPods.lnk")
sc.exe delete AirPodsBarHci | Out-Null; Start-Sleep 2

'== upgrade to PodPC'
$rc = Invoke-Setup '--install --mac 001122334455 --model 202D --colour red --mic'
Check "setup exit code 0 (got $rc)" ($rc -eq 0)
Check 'PodPC.exe installed' (Test-Path "$app\PodPC.exe")
Check 'the app says what it is' ((Get-Item "$app\PodPC.exe").VersionInfo.CompanyName -eq 'jallkay' -and (Get-Item "$app\PodPC.exe").VersionInfo.FileVersion -eq (Get-ItemProperty $arp).DisplayVersion + '.0')
Check 'old AirPodsBar.exe removed' (-not (Test-Path "$app\AirPodsBar.exe"))
Check 'old startup entry replaced' ((Test-Path "$startup\PodPC.lnk") -and -not (Test-Path "$startup\AirPods.lnk"))
Check 'start menu entry' (Test-Path "$programs\PodPC.lnk")
Check 'listed in Installed apps' (Test-Path $arp)
Check 'old settings kept' ((Get-Content "$app\settings.txt") -contains 'ear_pause=0')
# setup writes it for that pair (colour_for); once the app has taken it over and saved, it's plain colour=
function Test-Colour { $s = Get-Content "$app\settings.txt"; $s -contains 'colour_for=001122334455,red' -or $s -contains 'colour=red' }
Check 'colour saved' (Test-Colour)
Check 'microphone tasks added' ((Test-Task '\PodPC\HandsFree On') -and (Test-Task '\PodPC\HandsFree Off'))
Check 'old tasks and folder removed' (-not (Test-Task '\AirPodsBar\HandsFree On') -and -not (Test-Path "$env:ProgramFiles\AirPodsBar"))
Start-Sleep 12
$p = Get-Process PodPC -ErrorAction SilentlyContinue
Check 'app is running 12 s after setup, with no Bluetooth on this PC' ($null -ne $p)
if (Test-Path "$app\podpc.log") { Get-Content "$app\podpc.log" -Tail 15 | ForEach-Object { "        $_" } }

'== install again over the top'
$rc = Invoke-Setup '--install --mac 001122334455 --no-launch'
Check "second install exit code 0 (got $rc)" ($rc -eq 0)
Check 'colour still there, after the app has run' (Test-Colour)

'== the decoder for the AirPods microphone'
$rc = Invoke-Setup '--install --mac 001122334455 --no-launch --ffmpeg' 600000
Check "setup with FFmpeg exit code 0 (got $rc)" ($rc -eq 0)
if (Test-Path "$app\ffmpeg-setup.txt") { '        ' + (Get-Content "$app\ffmpeg-setup.txt" -Raw) }
$p = Start-Process "$app\PodPC.exe" -ArgumentList '--decoder-check', "`"$env:TEMP\decoder.txt`"" -PassThru; [void]$p.WaitForExit(60000)
$d = if (Test-Path "$env:TEMP\decoder.txt") { (Get-Content "$env:TEMP\decoder.txt") -join ' ' } else { 'nothing' }
Check "PodPC finds it and it decodes the AirPods' format ($d)" ($d -like 'works*')

'== uninstall'
$p = Start-Process "$app\PodPCSetup.exe" -ArgumentList '--uninstall --quiet' -PassThru; [void]$p.WaitForExit(120000)
Check "uninstall exit code 0 (got $($p.ExitCode))" ($p.ExitCode -eq 0)
for ($i = 0; $i -lt 20 -and (Test-Path $app); $i++) { Start-Sleep 1 }
Check 'app folder gone' (-not (Test-Path $app))
Check 'not running' ($null -eq (Get-Process PodPC -ErrorAction SilentlyContinue))
Check 'shortcuts gone' (-not (Test-Path "$startup\PodPC.lnk") -and -not (Test-Path "$programs\PodPC.lnk"))
Check 'not listed in Installed apps' (-not (Test-Path $arp))
Check 'microphone tasks gone' (-not (Test-Task '\PodPC\HandsFree On') -and -not (Test-Task '\PodPC\HandsFree Off'))
if (Test-Path $pf) { "        left in Program Files: $((Get-ChildItem $pf).Name -join ', ')" }

if ($script:bad) { throw "$($script:bad) check(s) failed" }
'All installer checks passed.'
exit 0      # not schtasks' last exit code
