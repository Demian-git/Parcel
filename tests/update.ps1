# An old Parcel finds the newest release on GitHub, and becomes it when its button is pressed.
param([string]$Exe = "old/Parcel.exe")
$ErrorActionPreference = "Stop"
Invoke-WebRequest "https://github.com/Demian-git/Parcel/releases/latest/download/update.txt" -OutFile "$env:RUNNER_TEMP\update.txt"
$newest = [Version](Get-Content "$env:RUNNER_TEMP\update.txt")[0]
$env:PARCEL_HOME = Join-Path $env:RUNNER_TEMP "update"
$installed = "$env:LOCALAPPDATA\Programs\Parcel\Parcel.exe"
Start-Process $Exe
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$name = [System.Windows.Automation.AutomationElement]::NameProperty
$root = [System.Windows.Automation.AutomationElement]::RootElement
$button = $null
for ($i = 0; $i -lt 90 -and -not $button; $i++) {
  Start-Sleep 1
  $window = $root.FindFirst("Children", [System.Windows.Automation.PropertyCondition]::new($name, "Parcel"))
  if ($window) { $button = $window.FindFirst("Descendants", [System.Windows.Automation.PropertyCondition]::new($name, "업데이트")) }
}
if (-not $button) { throw "No update was offered" }
$old = (Get-Process Parcel).Id; Write-Host "offered to $((Get-Item $installed).VersionInfo.FileVersion)"
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
for ($i = 0; $i -lt 90; $i++) {
  Start-Sleep 1
  $now = Get-Process Parcel -ErrorAction SilentlyContinue
  if ($now -and $now.Id -ne $old -and [Version](Get-Item $installed).VersionInfo.FileVersion -ge $newest -and -not (Test-Path "$installed.old")) {
    Write-Host "running $newest, and the old file is gone"; $now | Stop-Process -Force; exit 0
  }
}
throw "Still $((Get-Item $installed).VersionInfo.FileVersion)"
