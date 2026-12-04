#requires -Version 5.1
<#
.SYNOPSIS
Probes HDMI/DisplayPort monitors using DDC/CI and optionally switches inputs.
.DESCRIPTION
With no arguments, performs read-only queries and returns one object per physical
monitor. Uses Windows APIs; no installation, USB cable, or administrator access
is normally required. Enable DDC/CI in the monitor menu if available.

Monitor IDs identify Windows display paths, not permanent hardware identities.
Probe again after reconnecting displays. Docks/adapters and some LG models do
not support standard VCP 0x60 input selection. This tool does not send proprietary
LG commands or cycle inputs to discover them.

An accepted write is not proof of a physical input change. Switching away may
disconnect this computer from DDC/CI, preventing verification or switching back.
Have the monitor's physical controls available.
.EXAMPLE
.\MonitorInput.ps1 | Format-List
.EXAMPLE
.\MonitorInput.ps1 -Interactive
.EXAMPLE
.\MonitorInput.ps1 -Monitor '\\.\DISPLAY1:0' -Input HDMI1 -WhatIf
.EXAMPLE
.\MonitorInput.ps1 -Monitor '\\.\DISPLAY1:0' -Input DisplayPort1
.EXAMPLE
.\MonitorInput.ps1 -Monitor '\\.\DISPLAY1:0' -Input 17 -Confirm:$false
.EXAMPLE
.\MonitorInput.ps1 -Monitor '\\.\DISPLAY1:0' -Input 17 -ForceInput
Attempts a value missing from the monitor's advertised list. Use only a known
value, for example one observed by probing after a manual input change.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High', DefaultParameterSetName = 'Probe')]
param(
    [Parameter(ParameterSetName = 'Probe')]
    [Parameter(Mandatory = $true, ParameterSetName = 'Set')]
    [ValidateNotNullOrEmpty()]
    [string] $Monitor,

    [Parameter(Mandatory = $true, ParameterSetName = 'Set')]
    [ValidateNotNullOrEmpty()]
    [Alias('Input')]
    [string] $InputSource,

    [Parameter(Mandatory = $true, ParameterSetName = 'Interactive')]
    [switch] $Interactive,

    [Parameter(ParameterSetName = 'Set')]
    [Parameter(ParameterSetName = 'Interactive')]
    [switch] $ForceInput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') {
    throw 'MonitorInput.ps1 requires Windows and a local interactive display session.'
}

if (-not ('MonitorInput.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace MonitorInput
{
    public sealed class Display : IDisposable
    {
        public string Id;
        public string Description;
        public string EnumerationError;
        internal IntPtr Handle;
        public void Dispose()
        {
            if (Handle == IntPtr.Zero) return;
            IntPtr handle = Handle;
            Handle = IntPtr.Zero;
            if (!Native.DestroyPhysicalMonitor(handle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DestroyPhysicalMonitor failed");
        }
    }

    public static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfo
        {
            public uint Size;
            public int Left, Top, Right, Bottom;
            public int WorkLeft, WorkTop, WorkRight, WorkBottom;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string Device;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PhysicalMonitor
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
        }
        private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr rect, MonitorCallback callback, IntPtr data);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
        [DllImport("dxva2.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count,
            [Out] PhysicalMonitor[] physicalMonitors);
        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyPhysicalMonitor(IntPtr monitor);
        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code,
            out uint type, out uint current, out uint maximum);
        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);
        [DllImport("dxva2.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, StringBuilder text, uint length);

        private static Win32Exception Error(string operation)
        {
            int code = Marshal.GetLastWin32Error();
            return new Win32Exception(code, operation + " failed (Win32 " + code + ")");
        }
        public static Display[] Open()
        {
            var result = new List<Display>();
            bool ok = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data)
            {
                var info = new MonitorInfo();
                info.Size = (uint)Marshal.SizeOf(typeof(MonitorInfo));
                if (!GetMonitorInfo(monitor, ref info))
                {
                    result.Add(new Display { Id = "Unknown", EnumerationError = Error("GetMonitorInfo").Message });
                    return true;
                }
                uint count;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out count))
                {
                    result.Add(new Display { Id = info.Device, EnumerationError = Error("GetNumberOfPhysicalMonitorsFromHMONITOR").Message });
                    return true;
                }
                if (count == 0)
                {
                    result.Add(new Display { Id = info.Device, EnumerationError = "No physical monitors exposed by this display driver." });
                    return true;
                }
                var physical = new PhysicalMonitor[count];
                if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physical))
                {
                    var error = Error("GetPhysicalMonitorsFromHMONITOR");
                    foreach (var item in physical)
                        if (item.Handle != IntPtr.Zero && !DestroyPhysicalMonitor(item.Handle))
                            error = new Win32Exception(error.Message + "; cleanup: " + Error("DestroyPhysicalMonitor").Message);
                    result.Add(new Display { Id = info.Device, EnumerationError = error.Message });
                    return true;
                }
                for (int i = 0; i < physical.Length; i++)
                    result.Add(new Display { Id = info.Device + ":" + i,
                        Description = physical[i].Description, Handle = physical[i].Handle });
                return true;
            }, IntPtr.Zero);
            if (!ok)
            {
                var error = Error("EnumDisplayMonitors");
                foreach (var display in result)
                {
                    try { display.Dispose(); }
                    catch (Win32Exception cleanup) { error = new Win32Exception(error.Message + "; cleanup: " + cleanup.Message); }
                }
                throw error;
            }
            return result.ToArray();
        }
        public static uint ReadInput(Display display)
        {
            uint type, current, maximum;
            if (!GetVCPFeatureAndVCPFeatureReply(display.Handle, 0x60, out type, out current, out maximum))
                throw Error("Read input VCP 0x60");
            return current;
        }
        public static string Capabilities(Display display)
        {
            uint length;
            if (!GetCapabilitiesStringLength(display.Handle, out length))
                throw Error("GetCapabilitiesStringLength");
            if (length == 0 || length > 65536)
                throw new InvalidOperationException("Invalid capabilities string length: " + length);
            var text = new StringBuilder((int)length);
            if (!CapabilitiesRequestAndCapabilitiesReply(display.Handle, text, length))
                throw Error("CapabilitiesRequestAndCapabilitiesReply");
            return text.ToString();
        }
        public static void SetInput(Display display, uint value)
        {
            if (!SetVCPFeature(display.Handle, 0x60, value))
                throw Error("Set input VCP 0x60");
        }
    }
}
'@
}

$inputNames = @{
    15 = 'DisplayPort1'; 16 = 'DisplayPort2'
    17 = 'HDMI1'; 18 = 'HDMI2'
    1 = 'VGA1'; 3 = 'DVI1'; 4 = 'DVI2'
}

function Format-InputValue([uint32] $Value) {
    $name = $inputNames[[int]$Value]
    if (-not $name) { $name = 'Model-specific/other' }
    '{0} ({1}, 0x{1:X2})' -f $name, $Value
}

function ConvertTo-InputValue([string] $Text) {
    foreach ($entry in $inputNames.GetEnumerator()) {
        if ($Text -eq $entry.Value) { return [uint32]$entry.Key }
    }
    [uint32] $value = 0
    if ($Text -match '^0[xX]([0-9a-fA-F]{1,4})$') {
        $value = [Convert]::ToUInt32($Matches[1], 16)
    }
    elseif (-not [uint32]::TryParse($Text, [ref]$value)) {
        throw "Unknown input '$Text'. Use HDMI1, HDMI2, DisplayPort1, DisplayPort2, or a numeric value."
    }
    if ($value -eq 0 -or $value -gt 65535) { throw 'Input value must be between 1 and 65535.' }
    return $value
}

# Parse the vcp section, not unrelated occurrences of "60" in model names/metadata.
function Get-AdvertisedInputs([string] $Capabilities) {
    $vcp = [regex]::Match($Capabilities, '(?i)\bvcp\s*\(')
    if (-not $vcp.Success) { return }
    $start = $vcp.Index + $vcp.Length
    $depth = 1
    $end = $start
    while ($end -lt $Capabilities.Length -and $depth -gt 0) {
        if ($Capabilities[$end] -eq '(') { $depth++ }
        elseif ($Capabilities[$end] -eq ')') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw 'Monitor returned an unbalanced vcp capabilities section.' }
    $section = $Capabilities.Substring($start, $end - $start - 1)
    $tokens = [regex]::Matches($section, '(?i)(?<code>[0-9a-f]{2})(?:\s*\((?<values>[^()]*)\))?')
    foreach ($token in $tokens) {
        if ($token.Groups['code'].Value -ne '60') { continue }
        $values = $token.Groups['values'].Value.Trim()
        if (-not $values) { return }
        foreach ($hex in ($values -split '\s+')) {
            if ($hex -notmatch '^[0-9a-fA-F]{1,4}$') {
                throw "Monitor returned an invalid input capability value '$hex'."
            }
            [Convert]::ToUInt32($hex, 16)
        }
        return
    }
}

$displays = @([MonitorInput.Native]::Open())
try {
    if ($displays.Count -eq 0) {
        throw 'No monitors found. Run locally in an interactive Windows desktop session, not through Remote Desktop.'
    }
    if ($Monitor) {
        $displaysToProbe = @($displays | Where-Object { $_.Id -eq $Monitor })
        if ($displaysToProbe.Count -ne 1) {
            throw "Monitor ID '$Monitor' is not uniquely available. Run without arguments to list current IDs."
        }
    }
    else { $displaysToProbe = $displays }

    $records = @(foreach ($display in $displaysToProbe) {
        $errors = [System.Collections.Generic.List[string]]::new()
        $current = $null
        $capabilities = $null
        $advertised = @()
        if ($display.EnumerationError) { $errors.Add($display.EnumerationError) }
        else {
            try { $current = [MonitorInput.Native]::ReadInput($display) }
            catch { $errors.Add($_.Exception.Message) }
            try {
                $capabilities = [MonitorInput.Native]::Capabilities($display)
                $advertised = @(Get-AdvertisedInputs $capabilities | Sort-Object -Unique)
            }
            catch { $errors.Add($_.Exception.Message) }
        }
        [pscustomobject]@{
            Monitor = $display.Id
            Description = $display.Description
            CurrentValue = $current
            CurrentInput = $(if ($null -ne $current) { Format-InputValue $current } else { 'Unavailable' })
            AdvertisedValues = $advertised
            AdvertisedInputs = (($advertised | ForEach-Object { Format-InputValue $_ }) -join '; ')
            Readable = ($null -ne $current)
            Errors = ($errors -join '; ')
            Capabilities = $capabilities
        }
    })

    if ($PSCmdlet.ParameterSetName -eq 'Probe') {
        $records
        return
    }
    if ($Interactive) {
        $records | Format-Table Monitor, Description, CurrentInput, AdvertisedInputs -Wrap | Out-Host
        foreach ($record in $records) {
            if ($record.Errors) { Write-Warning "$($record.Monitor): $($record.Errors)" }
        }
        $Monitor = Read-Host 'Enter the exact Monitor ID (blank cancels)'
        if ([string]::IsNullOrWhiteSpace($Monitor)) { return }
        $InputSource = Read-Host 'Input name or numeric value (blank cancels)'
        if ([string]::IsNullOrWhiteSpace($InputSource)) { return }
    }
    $selected = @($records | Where-Object { $_.Monitor -eq $Monitor })
    if ($selected.Count -ne 1) { throw "Monitor ID '$Monitor' is not uniquely available." }
    $target = @($displays | Where-Object { $_.Id -eq $Monitor })[0]
    if ($target.EnumerationError) { throw $target.EnumerationError }
    $value = ConvertTo-InputValue $InputSource
    if ($selected[0].Errors) { Write-Warning $selected[0].Errors }
    if ($selected[0].AdvertisedValues.Count -eq 0) {
        Write-Warning 'No input values advertised. Standard names are only guesses; use a value verified for your monitor.'
    }
    elseif ($value -notin $selected[0].AdvertisedValues -and -not $ForceInput) {
        throw "Input $value is not advertised by this monitor. Use -ForceInput only for a known model-specific value."
    }
    $action = "Set input VCP 0x60 to $(Format-InputValue $value). This may disconnect this PC; switching back may require physical controls"
    if ($PSCmdlet.ShouldProcess("$Monitor ($($target.Description))", $action)) {
        [MonitorInput.Native]::SetInput($target, $value)
        Start-Sleep -Milliseconds 1000
        $actual = $null
        $verified = $false
        try {
            $actual = [MonitorInput.Native]::ReadInput($target)
            $verified = ($actual -eq $value)
            if (-not $verified) {
                Write-Warning "Write accepted, but monitor reports $(Format-InputValue $actual), not the requested input."
            }
        }
        catch {
            Write-Warning "Write accepted but input change could not be verified; the display may have switched away. $($_.Exception.Message)"
        }
        [pscustomobject]@{
            Monitor = $Monitor
            RequestedInput = Format-InputValue $value
            CommandAccepted = $true
            Verified = $verified
            ReadBackValue = $actual
        }
    }
}
finally {
    foreach ($display in $displays) {
        try { $display.Dispose() }
        catch { Write-Warning "Monitor handle cleanup failed: $($_.Exception.Message)" }
    }
}
