# Starts the finished Parcel.exe as a user would on a PC without WinFsp, with one server and two drives, and uses them from outside.
param([string]$Exe = "dist/Parcel.exe", [string]$Shot = "shots/desktop.png")
$ErrorActionPreference = "Stop"
$root = Join-Path $env:RUNNER_TEMP "smoke"; New-Item -ItemType Directory -Force "$root/files/안쪽", "$root/home" | Out-Null
Expand-Archive vendor/rclone-windows.zip "$root/rclone" -Force
$rclone = (Get-ChildItem "$root/rclone" -Recurse -Filter rclone.exe).FullName
cmd /c "ssh-keygen -q -t ed25519 -N `"`" -f `"$root\key`""
cmd /c "ssh-keygen -q -t ed25519 -N `"`" -f `"$root\host`""
Copy-Item "$root/key.pub" "$root/allowed"
Set-Content "$root/files/hello.txt" "hello" -NoNewline
$server = Start-Process $rclone "serve sftp `"$root\files`" --addr 127.0.0.1:42022 --key `"$root\host`" --authorized-keys `"$root\allowed`" --config NUL --dir-cache-time 0s" -PassThru -WindowStyle Hidden
$host_ = ((Get-Content "$root/host.pub") -split ' ')[0..1] -join ' '
@{ idleSeconds = 20; servers = @(@{ id = "s1"; name = "집 서버"; host = "127.0.0.1"; port = 42022; user = "tester"; keyFile = "$root\key"; hostKeys = $host_
   drives = @(@{ id = "d1"; letter = "X"; name = "사진"; folder = ""; on = $true }, @{ id = "d2"; letter = "Y"; name = ""; folder = "안쪽"; on = $true }) }) } |
  ConvertTo-Json -Depth 6 | Set-Content "$root/home/settings.json" -Encoding utf8NoBOM
$env:PARCEL_HOME = "$root\home"
# Files an older version kept of what was read.
New-Item -ItemType Directory -Force "$root/home/cache/vfs/parcel-d1", "$root/home/cache/vfsMeta/parcel-d1" | Out-Null
Set-Content "$root/home/cache/vfs/parcel-d1/old.bin" "old"; Set-Content "$root/home/cache/vfsMeta/parcel-d1/old.bin" '{"Size":3,"Dirty":false}'
function Wait-For($what, [scriptblock]$test, $seconds = 60) {
  for ($i = 0; $i -lt $seconds * 5; $i++) { if (& $test) { Write-Host "ok: $what"; return }; Start-Sleep -Milliseconds 200 }
  Write-Host "On this PC: $((Kept) -join ', ')"
  Get-Process | Where-Object Name -match 'parcel|rclone' | Format-Table Id, Name, Path | Out-Host; net use | Out-Host
  throw "Not in time: $what"
}
function Shoot($file) {
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $p = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($p).CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null; $p.Save((Join-Path $PWD $file))
}
function Kept { @(Get-ChildItem "$root/home/cache/vfs" -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { "$($_.FullName.Substring("$root/home/cache/vfs".Length)) ($($_.Length) bytes)" }) }
if (Test-Path "HKLM:\SOFTWARE\WOW6432Node\WinFsp") { throw "WinFsp is already here" }
try {
  Start-Process $Exe
  # Nothing is pressed: the app gets what it needs by itself.
  Wait-For "X: and Y: are there" { (Test-Path X:\) -and (Test-Path Y:\) } 120
  if ((Get-Content X:\hello.txt) -ne "hello") { throw "X: shows something else" }
  net use | Out-Host
  Get-PSDrive X, Y | Format-Table Name, Used, Free, DisplayRoot | Out-Host
  Set-Content Y:\새글.txt "from windows" -NoNewline
  Wait-For "a new file reaches the server" { (Test-Path "$root/files/안쪽/새글.txt") -and (Get-Content "$root/files/안쪽/새글.txt") -eq "from windows" }
  # A program on the drive must start, and a big file must come back the same.
  Copy-Item C:\Windows\System32\where.exe X:\where.exe
  $big = New-Object byte[] 200MB; [Random]::new(1).NextBytes($big); [IO.File]::WriteAllBytes("$root\big", $big)
  $t = Measure-Command { Copy-Item "$root\big" X:\big; }; Wait-For "200 MB reach the server" { (Test-Path "$root/files/big") -and (Get-Item "$root/files/big").Length -eq 200MB } 
  if ((Get-FileHash "$root/files/big").Hash -ne (Get-FileHash "$root\big").Hash) { throw "The big file changed" }
  Write-Host ("copied in {0:0.0}s" -f $t.TotalSeconds)
  Wait-For "nothing is kept on this PC once it is on the server" { -not (Kept) }
  # Started only now: Windows holds on to a program that was started before its upload, and its copy stays until the drive is turned off.
  & X:\where.exe cmd.exe | Out-Host; if ($LASTEXITCODE) { throw "A program on the drive did not start" }
  $t = Measure-Command { $script:back = (Get-FileHash X:\big).Hash }; if ($back -ne (Get-FileHash "$root\big").Hash) { throw "The big file reads differently" }
  Write-Host ("200 MB read in {0:0.0}s" -f $t.TotalSeconds)
  if (Kept) { throw "Reading left a copy on this PC: $(Kept)" }
  explorer.exe X:\; Start-Sleep 4; Shoot $Shot
  # Explorer stays open on X:, and still the connection has to end.
  $mine = { Get-NetTCPConnection -RemotePort 42022 -State Established -ErrorAction SilentlyContinue }
  Wait-For "the server may rest with an Explorer window open" { -not (& $mine) } 90
  $woke = 0; for ($i = 0; $i -lt 60; $i++) { if (& $mine) { $woke++ }; Start-Sleep 1 }
  Write-Host "connected in $woke of 60 seconds of doing nothing"; if ($woke -gt 0) { throw "Something kept waking the server" }
  # Somebody else puts a file on the server; refreshing the open window, as F5 does, shows it.
  Set-Content "$root/files/밖에서.txt" "from elsewhere" -NoNewline
  Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
  $window = (New-Object -ComObject Shell.Application).Windows() | Where-Object { $_.LocationURL -like "*X:*" } | Select-Object -First 1
  if (-not $window) { throw "No Explorer window on X:" }
  $seen = {
    $view = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$window.HWND)
    $items = $view.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    @($items | ForEach-Object { $_.Current.Name }) -like "밖에서*"
  }
  Write-Host "shown before the refresh: $([bool](& $seen))"
  $window.Refresh()
  Wait-For "a refresh in Explorer shows what others put there" { & $seen } 20
  Shoot "shots/refreshed.png"
  if ((Get-Content X:\밖에서.txt) -ne "from elsewhere") { throw "The new file reads differently" }
  if (Kept) { throw "Kept on this PC: $(Kept)" }
  $app = Get-Process Parcel; if ($app.Path -notlike "*\Programs\Parcel\*") { throw "Not installed: $($app.Path)" }
  if (-not (Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run).Parcel) { throw "Does not start with Windows" }
  # A click on the icon in the tray, as Windows tells the app of it, opens the switches.
  Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title); [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr w, System.Text.StringBuilder name, int most); [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr w, out int id); [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr w, uint message, IntPtr a, IntPtr b); [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);'
  $ear = [IntPtr]::Zero; $w = [IntPtr]::Zero
  while (($w = [W.U]::FindWindowEx([IntPtr]::Zero, $w, [NullString]::Value, [NullString]::Value)) -ne [IntPtr]::Zero) {
    $owner = 0; [void][W.U]::GetWindowThreadProcessId($w, [ref]$owner); $name = [Text.StringBuilder]::new(200); [void][W.U]::GetClassName($w, $name, 200)
    if ($owner -eq $app.Id -and "$name" -like "AvaloniaMessageWindow*") { $ear = $w }
  }
  if ($ear -eq [IntPtr]::Zero) { throw "The app has no ear for its tray icon" }
  $A = [System.Windows.Automation.AutomationElement]; $byName = { param($n) New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $n) }
  $screen = [System.Windows.Forms.Screen]::PrimaryScreen; [void][W.U]::SetCursorPos($screen.Bounds.Right - 60, $screen.Bounds.Bottom - 10)
  [void][W.U]::PostMessage($ear, 0x800, [IntPtr]1, [IntPtr]0x202)
  Wait-For "a click in the tray opens the switches" { $script:panel = $A::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, (& $byName "Parcel 드라이브")); $panel } 15
  function Flip { $panel.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (& $byName "Y: 켜기")).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
  Start-Sleep 1; Shoot "shots/tray.png"
  $at = $panel.Current.BoundingRectangle; $area = $screen.WorkingArea; Write-Host "panel $at in $area"
  if ($at.Left -lt $area.Left -or $at.Top -lt $area.Top -or $at.Right -gt $area.Right -or $at.Bottom -gt $area.Bottom) { throw "The panel is not wholly on the screen" }
  Flip; Wait-For "the tray turns Y: off" { -not (Test-Path Y:\) } 20
  if (-not (Test-Path X:\)) { throw "X: went too" }
  Flip; Wait-For "the tray turns Y: on" { Test-Path Y:\ } 30
  if (-not (Select-String -Path "$root/home/run/d2.conf" -Pattern "idle_timeout = 600s" -Quiet)) { throw "Not ten minutes: $(Get-Content "$root/home/run/d2.conf" | Select-String idle)" }
  Start-Sleep 1; Shoot "shots/tray-on.png"
  # However it ends, no drive stays behind.
  $app | Stop-Process -Force
  Wait-For "the drives go with the app" { -not (Test-Path X:\) -and -not (Get-Process rclone -ErrorAction SilentlyContinue | Where-Object Id -ne $server.Id) }
} finally { Get-Process Parcel -ErrorAction SilentlyContinue | Stop-Process -Force; Stop-Process $server -Force -ErrorAction SilentlyContinue }
