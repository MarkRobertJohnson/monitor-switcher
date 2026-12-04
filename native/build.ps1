#requires -Version 5.1
<#
.SYNOPSIS
Compiles MonitorInputSwitch.exe with the C# compiler that ships with the .NET Framework.
No Visual Studio, .NET SDK or NVIDIA SDK is needed; NVAPI is loaded from the installed driver.
#>
[CmdletBinding()]
param(
    [string] $OutputPath = (Join-Path $PSScriptRoot 'bin\MonitorInputSwitch.exe')
)
$ErrorActionPreference = 'Stop'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "C# compiler not found: $csc" }

$outputDirectory = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null

$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | ForEach-Object FullName
& $csc /nologo /optimize+ /platform:x64 /target:exe "/out:$OutputPath" $sources
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Get-Item -LiteralPath $OutputPath
