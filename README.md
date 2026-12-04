# monitor-switcher

Switches the input of an LG monitor (built for the 27UN650) from a Stream Deck key. It runs directly on the PC
that drives the monitor through an NVIDIA GPU, with no scheduled tasks, remoting or admin rights.

| Path | What it is |
| --- | --- |
| `native/MonitorInputSwitch.cs` | Command-line helper that queries and switches the input over DDC/CI. It compiles with the C# compiler built into Windows. |
| `streamdeck/` | Stream Deck plugin (`com.monitorswitcher.input`) that drives the helper and animates the keys. |
| `MonitorInput.ps1` | Standalone DDC/CI probe that uses the standard Windows API, kept for diagnostics. |

## Install

Requires Windows 10/11, an NVIDIA driver, Node.js 20.5 or later, and Stream Deck 7.1 or later.

```powershell
cd streamdeck
npm install
npm run build                                     # compiles the helper EXE and bundles the plugin
npx streamdeck link com.monitorswitcher.input.sdPlugin
npx streamdeck restart com.monitorswitcher.input
```

In Stream Deck, drag **Monitor Input › Select Input** onto a key for each input. In the key's settings, choose
the input and an optional label such as "PC" or "Laptop". The plugin draws the whole key, so the title field
is disabled.

## What a key press does

1. The pressed key spins blue while the monitor is asked what it is showing.
2. If that is already the key's input, nothing is sent. The key pulses green and stays selected.
3. Otherwise, every key for the current input turns amber and drains, and every key for the target input fills
   blue. The input is switched, and the helper waits up to 20 s for the monitor's picture to change and settle.
4. When the change is confirmed, the target keys flash and turn green, and the previous input's keys fade to
   grey. When the monitor is still showing the old input, the target keys shake red and the old input's keys
   refill green.
   When the change can't be confirmed, the keys show a yellow `?`. This happens when both inputs look identical,
   for example both have nothing connected.

While idle, the plugin re-reads the input every 20 s, so changes made with the monitor's own buttons show up
on the keys.

## How the input is detected

LG monitors don't report the selected input. VCP 0x60 reads 0, and LG's own VCP 0xF4 reads a constant. What
they do report is the horizontal frequency of the signal on screen (VCP 0xAC), and each connected source
has its own. On the reference setup:

| Input | Source | Signal |
| --- | --- | --- |
| HDMI 1 | this PC | 135.1 kHz |
| DP | laptop dock | 133.3 kHz |
| HDMI 2 | nothing | 0 |

Every verified switch records the signal it ends on for that input, in
`%LOCALAPPDATA%\MonitorInputSwitch\signals-<model>.txt`, and a query maps the live signal back to an input. If
a source changes resolution or refresh rate, its input reads as unknown until it is next switched to. To teach
an input by hand while it is on screen, run `MonitorInputSwitch.exe learn --input dp`.

Switching uses LG's proprietary VCP 0xF4 command with host address 0x50, sent over the GPU's I2C bus through
`nvapi64.dll`.

## Helper CLI

`streamdeck/com.monitorswitcher.input.sdPlugin/bin/MonitorInputSwitch.exe`, or `native/bin/` after running
`native/build.ps1`:

```text
MonitorInputSwitch.exe query                                   # {"ok":true,"input":"hdmi1","hfreq":135100,...}
MonitorInputSwitch.exe switch --input dp --verify 20           # does nothing if DP is already selected
MonitorInputSwitch.exe switch --input dp --force               # always sends the command
MonitorInputSwitch.exe learn  --input dp [--hfreq 133300]
MonitorInputSwitch.exe list | dump
```

Exit codes: 0 ok, 1 usage, 2 monitor/driver unavailable, 3 DDC/CI failure, 4 switch failed or unconfirmed.
