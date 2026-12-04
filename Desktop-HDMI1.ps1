[CmdletBinding()]
param([ValidatePattern('^DISPLAY[0-9]+$')][string]$Display = 'DISPLAY1')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitorSwitch.Common.ps1')
Invoke-LgNativeSwitch -InputSource hdmi1 -Display $Display
