# Installs the PC companion app for the signed-in Windows user. Run from the folder holding PcAgent.exe:
#   powershell -ExecutionPolicy Bypass -File .\install.ps1 -Url https://pc.example -Token <key from the page>
# It copies the app to %LOCALAPPDATA%\PcCompanion, writes its config there, makes it start at every sign-in
# (a scheduled task for this user), and starts it now. To update the app, run it again with no -Url or -Token:
# it keeps the key already there. Give both to change the key.
# It also puts a "PC time" shortcut on the desktop, which opens the app's window.
# -Uninstall removes the task, the shortcut, the app and its config.
# A first install shows what the app sends and to where, and asks before going on; -Yes skips the question.
param([string]$Url, [string]$Token, [switch]$Uninstall, [switch]$Yes)
$ErrorActionPreference = "Stop"
$dir = Join-Path $env:LOCALAPPDATA "PcCompanion"
$task = "PC companion"
$lnk = Join-Path ([Environment]::GetFolderPath("Desktop")) "PC time.lnk"

Get-Process PcAgent -ErrorAction SilentlyContinue | Stop-Process -Force
if ($Uninstall) {
    Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item -Force $lnk -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue
    Write-Host "Removed."
    exit 0
}
$cfg = Join-Path $dir "config.json"
if (-not $Url -and -not $Token -and (Test-Path $cfg)) {
    $old = Get-Content -Raw $cfg | ConvertFrom-Json
    $Url = $old.url; $Token = $old.token
    Write-Host "Updating, with the key already on this PC."
}
if (-not $Url -or -not $Token) { throw "Give -Url and -Token, as the page shows them." }
if (-not (Test-Path $cfg) -and -not $Yes) {
    Write-Host @"
PC time sends to $Url, the parent page you run, and nowhere else:
  - every 15 s: the program in front and its window title, the open programs, seconds since the keyboard, mouse
    or a controller was used, whether the screen is locked, the Windows user name and the app's version;
  - only during a session a parent started: a picture of the screen, when a parent asks for one.
The page only keeps and shows what's in front during a session. It can close programs, lock the PC, sign out,
restart or shut it down, and show messages. Remove it all with: install.ps1 -Uninstall
"@
    if ((Read-Host "Install? (y/n)") -notmatch "^[yY]") { Write-Host "Not installed."; exit 1 }
}

# The app needs the .NET 8 Desktop Runtime (free, from Microsoft).
$rt = & { try { dotnet --list-runtimes 2>$null } catch { "" } }
if (-not ($rt -match "Microsoft\.WindowsDesktop\.App 8\.")) {
    Write-Host "Installing the .NET 8 Desktop Runtime..."
    winget install --id Microsoft.DotNet.DesktopRuntime.8 --exact --silent --accept-package-agreements --accept-source-agreements
}

New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item -Force (Join-Path $PSScriptRoot "PcAgent.exe") $dir
@{ url = $Url.TrimEnd("/"); token = $Token } | ConvertTo-Json | Set-Content -Encoding UTF8 $cfg

$action = New-ScheduledTaskAction -Execute (Join-Path $dir "PcAgent.exe")
$trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
$exe = Join-Path $dir "PcAgent.exe"
$sc = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
$sc.TargetPath = $exe; $sc.Arguments = "--show"; $sc.IconLocation = "$exe,0"; $sc.WorkingDirectory = $dir
$sc.Description = "PC time: how long is left, and the parent controls"
$sc.Save()
Start-ScheduledTask -TaskName $task
Start-Sleep -Seconds 3
if (Get-Process PcAgent -ErrorAction SilentlyContinue) { Write-Host "Installed and running. The page shows this PC within 15 seconds, and the clock icon is in the taskbar's corner (under ^ if Windows hides it), and the PC time shortcut is on the desktop." }
else { Write-Host "Installed, but it isn't running: check that the .NET 8 Desktop Runtime installed, then sign out and back in." }
