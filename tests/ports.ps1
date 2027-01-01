# The finished Parcel.exe brings a port of an SSH server, here the one of this Windows, to localhost.
param([string]$Exe = "dist/Parcel.exe")
$ErrorActionPreference = "Stop"
$root = Join-Path $env:RUNNER_TEMP "ports"; New-Item -ItemType Directory -Force "$root/web", "$root/home" | Out-Null
cmd /c "ssh-keygen -q -t ed25519 -N `"`" -f `"$root\key`""
$list = "C:\ProgramData\ssh\administrators_authorized_keys"
Get-Content "$root/key.pub" | Add-Content $list; icacls $list /inheritance:r /grant "*S-1-5-32-544:F" "*S-1-5-18:F" | Out-Null
$hostKey = ((Get-Content C:\ProgramData\ssh\ssh_host_ed25519_key.pub) -split ' ')[0..1] -join ' '
$big = New-Object byte[] 50MB; [Random]::new(1).NextBytes($big); [IO.File]::WriteAllBytes("$root\web\big", $big)
$web = Start-Process python "-m http.server 18080 --bind 127.0.0.1 --directory `"$root\web`"" -PassThru -WindowStyle Hidden
# 5985 is kept by Windows itself: the app has to live with a port it cannot get.
@{ idleSeconds = 20; servers = @(@{ id = "s1"; name = "이 PC"; host = "127.0.0.1"; port = 22; user = $env:USERNAME; keyFile = "$root\key"; hostKeys = $hostKey; drives = @()
   forwards = @(@{ id = "f1"; name = "웹"; remote = 18080; local = 28080; on = $true }, @{ id = "f2"; name = ""; remote = 18080; local = 5985; on = $true }) }) } |
  ConvertTo-Json -Depth 6 | Set-Content "$root/home/settings.json" -Encoding utf8NoBOM
$env:PARCEL_HOME = "$root\home"
function Wait-For($what, [scriptblock]$test, $seconds = 30) {
  for ($i = 0; $i -lt $seconds * 5; $i++) { if (& $test) { Write-Host "ok: $what"; return }; Start-Sleep -Milliseconds 200 }
  Get-NetTCPConnection -LocalPort 28080 -ErrorAction SilentlyContinue | Out-Host; throw "Not in time: $what"
}
function Links { @(Get-NetTCPConnection -RemotePort 22 -State Established -ErrorAction SilentlyContinue | Where-Object { (Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).Name -eq 'Parcel' }).Count }
function Fetch { $t = Measure-Command { Invoke-WebRequest http://localhost:28080/big -OutFile "$root\back" -TimeoutSec 30 }; if ((Get-FileHash "$root\back").Hash -ne (Get-FileHash "$root\web\big").Hash) { throw "It came back different" }; Write-Host ("50 MB in {0:0.0}s" -f $t.TotalSeconds) }
try {
  Start-Process $Exe "--tray"
  Wait-For "the port is there" { @(Get-NetTCPConnection -LocalPort 28080 -State Listen -ErrorAction SilentlyContinue).Count -eq 2 } 60
  Get-NetTCPConnection -LocalPort 28080 -State Listen | Format-Table LocalAddress, LocalPort | Out-Host
  if (Get-NetTCPConnection -LocalPort 28080 -State Listen | Where-Object LocalAddress -notin '127.0.0.1', '::1') { throw "Others on the network can reach it" }
  if (Links) { throw "It connected before anybody asked" }
  Fetch
  if ((Links) -ne 1) { throw "Connections: $(Links)" }
  foreach ($at in '127.0.0.1', '[::1]') { if ((Invoke-WebRequest "http://${at}:28080/" -TimeoutSec 15).StatusCode -ne 200) { throw "No answer at $at" } }
  $t = [Diagnostics.Stopwatch]::StartNew()
  Wait-For "the connection ends when nobody uses it" { -not (Links) } 60
  Write-Host ("after {0:0}s" -f $t.Elapsed.TotalSeconds); if ($t.Elapsed.TotalSeconds -lt 12) { throw "Too early" }
  Fetch
  if (-not (Get-Process Parcel -ErrorAction SilentlyContinue)) { throw "Parcel ended" }
  Get-Process Parcel | Stop-Process -Force
  Wait-For "the port goes with the app" { -not (Get-NetTCPConnection -LocalPort 28080 -State Listen -ErrorAction SilentlyContinue) }
} finally { Get-Process Parcel -ErrorAction SilentlyContinue | Stop-Process -Force; Stop-Process $web -Force -ErrorAction SilentlyContinue }
