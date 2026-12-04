function Invoke-LgNativeSwitch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('dp', 'hdmi1', 'hdmi2')][string]$InputSource,
        [ValidatePattern('^DISPLAY[0-9]+$')][string]$Display = 'DISPLAY1',
        [string]$ExecutablePath = (Join-Path $PSScriptRoot 'LgNvidiaSwitch.exe')
    )

    $exe = $ExecutablePath
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw "Switcher not found: $exe"
    }

    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $exe
    $start.Arguments = "--display $Display --input $InputSource"
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $start
    try {
        if (-not $process.Start()) { throw 'Could not start the NVIDIA switcher.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(15000)) {
            $process.Kill()
            $process.WaitForExit()
            throw 'The NVIDIA switcher exceeded its 15-second timeout; the input state is unknown.'
        }
        $output = ($stdout.GetAwaiter().GetResult() + "`n" + $stderr.GetAwaiter().GetResult()).Trim()
        if ($process.ExitCode -ne 0) {
            throw "NVIDIA switcher failed (exit $($process.ExitCode)).`n$output"
        }
        if ($output -notmatch 'Command sent\.') {
            throw "Switcher exited without confirming a command was sent.`n$output"
        }
        [pscustomobject]@{
            ComputerName = $env:COMPUTERNAME
            Display      = $Display
            InputSource  = $InputSource
            CommandSent  = $true
            Verified     = $false
            ExitCode     = $process.ExitCode
            Output       = $output
        }
    } finally {
        $process.Dispose()
    }
}

function Invoke-LgRemoteSwitch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('dp', 'hdmi1', 'hdmi2')][string]$InputSource,
        [string]$ComputerName = 'dad-desktop-01',
        [System.Management.Automation.PSCredential]$Credential,
        [ValidatePattern('^DISPLAY[0-9]+$')][string]$Display = 'DISPLAY1'
    )

    if ($null -eq $Credential) {
        . (Join-Path $PSScriptRoot 'MonitorSwitch.CredentialStore.ps1')
        $Credential = Get-LgSavedCredential -ComputerName $ComputerName
    }
    if ($null -eq $Credential) {
        $Credential = Get-Credential -Message "Windows credentials for $ComputerName (password, not PIN)"
        if ($null -eq $Credential) { throw 'Credential entry was cancelled.' }
    }

    $session = $null
    $request = $null
    try {
        $session = New-PSSession -ComputerName $ComputerName -Credential $Credential -ErrorAction Stop
        $request = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {
            $ErrorActionPreference = 'Stop'
            $root = 'C:\dev\monitor-switcher'
            if (-not (Test-Path -LiteralPath (Join-Path $root 'LgNvidiaSwitch.exe') -PathType Leaf)) {
                throw "LgNvidiaSwitch.exe is missing from $root on the desktop."
            }
            $template = Get-ScheduledTask -TaskName 'LG Input dp' -ErrorAction Stop
            if ([string]$template.Principal.LogonType -ne 'Interactive') {
                throw 'The LG Input dp task must use the signed-in desktop account and Interactive logon.'
            }
            $id = [guid]::NewGuid().ToString('N')
            $folder = Join-Path $root "Request-$id"
            New-Item -ItemType Directory -Path $folder -ErrorAction Stop | Out-Null
            $acl = Get-Acl -LiteralPath $folder
            $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
                $template.Principal.UserId, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
            Set-Acl -LiteralPath $folder -AclObject $acl -ErrorAction Stop
            [pscustomobject]@{
                Folder = $folder
                TaskName = "LG Input Request $id"
            }
        }

        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'MonitorSwitch.Common.ps1') `
            -Destination (Join-Path $request.Folder 'MonitorSwitch.Common.ps1') `
            -ToSession $session -ErrorAction Stop
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'MonitorSwitch.Worker.ps1') `
            -Destination (Join-Path $request.Folder 'MonitorSwitch.Worker.ps1') `
            -ToSession $session -ErrorAction Stop

        $result = Invoke-Command -Session $session -ErrorAction Stop `
            -ArgumentList $request.Folder, $request.TaskName, $InputSource, $Display -ScriptBlock {
            param($folder, $taskName, $source, $displayName)
            $ErrorActionPreference = 'Stop'
            $resultPath = Join-Path $folder 'Result.json'
            $worker = Join-Path $folder 'MonitorSwitch.Worker.ps1'
            $template = Get-ScheduledTask -TaskName 'LG Input dp' -ErrorAction Stop
            $powershell = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
            $arguments = '-NoLogo -NoProfile -NonInteractive -File "{0}" -InputSource {1} -Display {2} -ResultPath "{3}"' -f `
                $worker, $source, $displayName, $resultPath
            $action = New-ScheduledTaskAction -Execute $powershell -Argument $arguments `
                -WorkingDirectory 'C:\dev\monitor-switcher'
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries `
                -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 30)
            Register-ScheduledTask -TaskName $taskName -Action $action `
                -Principal $template.Principal -Settings $settings -ErrorAction Stop | Out-Null
            Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
            $deadline = [datetime]::UtcNow.AddSeconds(40)
            do {
                if (Test-Path -LiteralPath $resultPath -PathType Leaf) {
                    return (Get-Content -LiteralPath $resultPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop)
                }
                $info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction Stop
                $state = (Get-ScheduledTask -TaskName $taskName -ErrorAction Stop).State
                if ($info.LastRunTime.Year -gt 2000 -and $state -ne 'Running' -and
                    $state -ne 'Queued' -and $info.LastTaskResult -ne 0) {
                    throw ('Desktop task failed: 0x{0:X8}. Confirm its account is signed in and scripts are permitted by execution policy.' -f $info.LastTaskResult)
                }
                Start-Sleep -Milliseconds 250
            } while ([datetime]::UtcNow -lt $deadline)
            throw "No switch result within 40 seconds. Task state: $state; result: $($info.LastTaskResult). Confirm the desktop account is signed in. Input state is unknown."
        }
        if ($null -eq $result -or $result.Success -ne $true) {
            throw "Desktop switch failed: $($result.Error)"
        }
        if ($null -eq $result.Response -or $result.Response.CommandSent -ne $true -or
            $result.Response.ExitCode -ne 0 -or $result.Response.InputSource -ne $InputSource -or
            $result.Response.Display -ne $Display) {
            throw 'Desktop returned an invalid or mismatched switch response.'
        }
        $result.Response
    } finally {
        if ($null -ne $session) {
            try {
                if ($null -ne $request -and $session.State -eq 'Opened') {
                    Invoke-Command -Session $session -ErrorAction Stop `
                        -ArgumentList $request.Folder, $request.TaskName -ScriptBlock {
                        param($folder, $taskName)
                        $ErrorActionPreference = 'Stop'
                        $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                        if ($null -ne $task) {
                            if ($task.State -eq 'Running' -or $task.State -eq 'Queued') {
                                Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                            }
                            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
                        }
                        foreach ($file in 'MonitorSwitch.Common.ps1', 'MonitorSwitch.Worker.ps1', 'Result.json', 'Result.tmp') {
                            $path = Join-Path $folder $file
                            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -ErrorAction Stop }
                        }
                        Remove-Item -LiteralPath $folder -ErrorAction Stop
                    }
                }
            } catch {
                Write-Warning "Remote cleanup failed: $($_.Exception.Message)"
            } finally {
                Remove-PSSession $session
            }
        }
    }
}
