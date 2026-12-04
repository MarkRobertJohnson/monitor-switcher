[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('dp', 'hdmi1', 'hdmi2')][string]$InputSource,
    [ValidatePattern('^DISPLAY[0-9]+$')][string]$Display = 'DISPLAY1',
    [Parameter(Mandatory)][string]$ResultPath
)

$ErrorActionPreference = 'Stop'
try {
    . (Join-Path $PSScriptRoot 'MonitorSwitch.Common.ps1')
    $exe = Join-Path (Split-Path -Parent $PSScriptRoot) 'LgNvidiaSwitch.exe'
    $response = Invoke-LgNativeSwitch -InputSource $InputSource -Display $Display -ExecutablePath $exe
    $result = @{ Success = $true; Response = $response; Error = $null }
} catch {
    $result = @{ Success = $false; Response = $null; Error = $_.Exception.Message }
}
$temporary = Join-Path (Split-Path -Parent $ResultPath) 'Result.tmp'
$result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $temporary -Encoding UTF8
Move-Item -LiteralPath $temporary -Destination $ResultPath -ErrorAction Stop
if (-not $result.Success) { exit 1 }
