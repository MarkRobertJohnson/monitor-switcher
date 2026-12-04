# monitor-switcher

[![Build](https://github.com/MarkRobertJohnson/monitor-switcher/actions/workflows/build.yml/badge.svg)](https://github.com/MarkRobertJohnson/monitor-switcher/actions/workflows/build.yml)

Switch an LG monitor between its inputs (DisplayPort, HDMI 1, HDMI 2) from a Stream Deck key, without reaching for
the joystick under the screen.

Each key asks the monitor which input it is showing before it does anything. If that input is already the key's,
nothing is sent. Otherwise the plugin switches, waits for the monitor to confirm the change, and animates every key
involved: the input being left and the input being selected.

Built for an **LG 27UN650** on an **NVIDIA** GPU under **Windows**, and running entirely on the PC that drives the
monitor. It needs no admin rights, background service or scheduled task.

---

## Contents

- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Build](#build)
- [Install the plugin](#install-the-plugin)
- [Use](#use)
- [Command-line helper](#command-line-helper)
- [Tests and coverage](#tests-and-coverage)
- [Continuous integration](#continuous-integration)
- [Project layout](#project-layout)
- [Troubleshooting](#troubleshooting)

---

## How it works

```
Stream Deck key ──► plugin (Node.js, inside Stream Deck) ──► MonitorInputSwitch.exe ──► nvapi64.dll ──► GPU I2C bus ──► monitor (DDC/CI)
```

**Switching.** LG monitors ignore the standard DDC/CI input command (VCP 0x60) but accept LG's own command: VCP
0xF4 sent with host address 0x50. Windows' monitor API can't send that, so the helper goes through the NVIDIA
driver's I2C interface (`nvapi64.dll`, installed with every NVIDIA driver).

**Querying.** LG monitors don't report which input is selected: VCP 0x60 always reads 0, and 0xF4 reads a
constant. They do report the horizontal frequency of the signal on screen (VCP 0xAC), and each connected source
has its own:

| Input | Source | Signal |
| --- | --- | --- |
| HDMI 1 | this PC | 135.1 kHz |
| DP | laptop dock | 133.3 kHz |
| HDMI 2 | nothing | 0 (no signal) |

The helper learns each input's signal from the switches it confirms and stores it in
`%LOCALAPPDATA%\MonitorInputSwitch\signals-<model>.txt`. A query looks the live signal up in that table.

**Verifying.** After switching, the monitor goes quiet on DDC/CI for a few seconds and may briefly report no
signal while the new source syncs. The helper polls until the reading holds steady. A switch counts as verified
when the signal changes and holds for 1.5 s; "no signal" has to hold for 3 s, and no earlier than 8 s after the
switch. If the signal never moves, the switch failed. If the old and new inputs look identical (both empty), the
switch is reported as *unconfirmed*.

## Requirements

| To | You need |
| --- | --- |
| Run | Windows 10/11, an NVIDIA GPU and driver, an LG monitor with DDC/CI enabled in its menu, Stream Deck 7.1+ |
| Build | Node.js 20.5+ (24 recommended) and npm. The helper compiles with the `csc.exe` that ships with Windows, so no Visual Studio or .NET SDK is needed. |
| Run the helper's unit tests | .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`) |

## Build

```powershell
git clone https://github.com/MarkRobertJohnson/monitor-switcher.git
cd monitor-switcher\streamdeck
npm install
npm run build
```

`npm run build` compiles `native/src/*.cs` into `com.monitorswitcher.input.sdPlugin/bin/MonitorInputSwitch.exe`, then
bundles the TypeScript plugin into `bin/plugin.js`. To build only the helper, run `native/build.ps1`, which writes
`native/bin/MonitorInputSwitch.exe`.

| npm script | Does |
| --- | --- |
| `npm run build` | Build the helper and the plugin |
| `npm run watch` | Rebuild the plugin on change and restart it in Stream Deck (needs developer mode: `npx streamdeck dev`) |
| `npm run typecheck` | Type-check sources and tests |
| `npm test` | Run the plugin's unit tests with coverage |
| `npm run pack` | Validate and package `dist/com.monitorswitcher.input.streamDeckPlugin` |

## Install the plugin

**Option 1: link your build.** Stream Deck runs the plugin straight from the repo, so later builds take effect
once the plugin restarts:

```powershell
cd streamdeck
npx streamdeck link com.monitorswitcher.input.sdPlugin
```

Then restart Stream Deck: quit it from the tray icon and start it again.

**Option 2: install a package.** Double-click a `com.monitorswitcher.input.streamDeckPlugin` file, built with
`npm run pack` or downloaded from a [CI run's](https://github.com/MarkRobertJohnson/monitor-switcher/actions/workflows/build.yml)
artifacts.

## Use

1. In Stream Deck, open the **Monitor Input** category and drag **Select Input** onto a key.
2. In the key's settings, choose an **Input** (DisplayPort, HDMI 1 or HDMI 2) and, optionally, a **Label** such as
   "PC" or "Laptop". The plugin draws the whole key, so Stream Deck's title field is disabled.
3. Repeat for each input you want a key for. Several keys may share an input, even on different pages or devices.

The first time a key appears it shows `?` until the plugin has read the monitor. It then shows the current input.

### What the keys show

| Key | Meaning |
| --- | --- |
| Green ring, check on the screen | This input is on screen |
| Grey | Another input is on screen |
| Grey `?` | Input not known yet (startup, or a signal the plugin hasn't learned) |
| Blue arc spinning | Asking the monitor which input it is showing |
| Green double pulse | Pressed, and this input was already selected, so nothing was sent |
| Amber ring draining | Switching away from this input |
| Blue ring filling, screen pulsing | Switching to this input |
| White flash, then green with a check | Switch confirmed |
| Fades from amber to grey | No longer selected |
| Red shake with a cross | Switch failed. The previous input's key turns green again. |
| Red shake with `!` | The monitor didn't answer, or the result couldn't be read. The plugin reads it again. |
| Yellow `?` | Switched, but both inputs look identical so it can't be confirmed |

While idle, the plugin re-reads the monitor every 20 seconds, so a change made with the monitor's own buttons
shows up on the keys.

### Teaching an input

Inputs are learned automatically the first time each one is switched to and confirmed. If a source changes
resolution or refresh rate, its input reads as unknown (`?`) until it is next selected from a key. Pressing the key
is always safe: at worst it re-selects the input that is already showing. To teach an input by hand while it is on
screen:

```powershell
streamdeck\com.monitorswitcher.input.sdPlugin\bin\MonitorInputSwitch.exe learn --input dp
```

## Command-line helper

`MonitorInputSwitch.exe` also works on its own, for scripts and troubleshooting. Each command prints one JSON
object.

```text
MonitorInputSwitch.exe query                          which input is showing
MonitorInputSwitch.exe switch --input dp --verify 20  switch (no-op if already selected) and wait up to 20 s to confirm
MonitorInputSwitch.exe switch --input hdmi1 --force   always send the command, never wait
MonitorInputSwitch.exe learn --input dp [--hfreq HZ]  record the signal on screen (or HZ) for an input
MonitorInputSwitch.exe list                           NVIDIA-driven monitors
MonitorInputSwitch.exe dump [--codes "AC AE"]         raw VCP values, for diagnostics
```

Add `--display DISPLAY2` when more than one LG monitor is connected.

```json
{"ok":true,"input":"hdmi1","hfreq":135100,"candidates":["hdmi1"],"lastInput":"hdmi1","monitor":{...}}
{"ok":true,"input":"dp","hfreq":133300,"changed":true,"status":"verified","previous":"hdmi1","requested":"dp"}
```

`switch` reports one of these statuses: `already-selected`, `sent`, `verified`, `unconfirmed`, `failed` or
`no-reading`.

| Exit code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Usage error |
| 2 | Monitor or NVIDIA driver unavailable |
| 3 | DDC/CI failure, or another command is still running |
| 4 | Switch failed or could not be confirmed |

`MonitorInput.ps1` is a separate, read-only probe that uses the standard Windows monitor API. It is useful for
checking whether a monitor answers DDC/CI at all.

## Tests and coverage

The hardware-independent logic is unit-tested on both sides. Code that only talks to the GPU or to Stream Deck is
kept thin and tested end to end on real hardware instead.

| Part | Framework | Covers |
| --- | --- | --- |
| Helper (`native/src/Core.cs`) | xUnit + coverlet | Argument parsing, DDC/CI packet encoding and reply parsing (including replies captured from the 27UN650), monitor selection, the learned signal table, and query / learn / switch including verification timing, using a fake monitor and clock |
| Plugin (`streamdeck/src`) | Vitest + V8 coverage | Key rendering, every scene and transition, the frame animator, the helper runner, and the key coordinator through every switch outcome, using a mocked SDK and helper |

```powershell
# Helper
dotnet test native/tests --collect:"XPlat Code Coverage"

# Plugin; HTML coverage report in streamdeck/reports/coverage/index.html
cd streamdeck
npm test
```

The plugin's tests fail if coverage drops below 90% of lines, functions and statements, or 85% of branches.

## Continuous integration

[`.github/workflows/build.yml`](.github/workflows/build.yml) runs on every push and pull request, on
`windows-latest`:

1. Builds the helper with `csc.exe` and runs its xUnit tests with coverage.
2. Installs, type-checks, tests (with coverage), builds, validates and packages the plugin.
3. Writes each suite's test results to the run's summary page.
4. Merges both coverage reports with ReportGenerator into an HTML report, and adds a coverage summary to the same
   page.
5. Uploads these artifacts:

| Artifact | Contains |
| --- | --- |
| `com.monitorswitcher.input.streamDeckPlugin` | The installable plugin |
| `coverage-report` | The merged HTML coverage report and badges |
| `test-results` | xUnit TRX and Vitest JUnit results, Cobertura/LCOV coverage files, and Vitest's own HTML report |

## Project layout

```
native/
  src/Core.cs            Hardware-independent logic: options, DDC/CI packets, signal table, commands
  src/Nvapi.cs           NVIDIA I2C access through nvapi64.dll
  src/Program.cs         Command-line entry point
  build.ps1              Builds MonitorInputSwitch.exe with Windows' csc.exe
  core/                  Core.cs as a library project, for the tests
  tests/                 xUnit tests
streamdeck/
  src/plugin.ts          Registers the action and connects to Stream Deck
  src/actions/select-input.ts   Key coordinator: query, switch, outcomes, polling
  src/monitor.ts         Runs MonitorInputSwitch.exe, one call at a time
  src/scenes.ts          The look of every key state and transition
  src/render.ts          Draws a key as SVG
  src/animator.ts        Plays scenes on a key at 15 fps
  test/                  Vitest tests
  com.monitorswitcher.input.sdPlugin/   Manifest, icons and settings page (bin/ is built)
  build.mjs              Build script (helper + esbuild bundle)
MonitorInput.ps1         Standalone DDC/CI probe (Windows monitor API)
```

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Keys stay on `?` | Run `MonitorInputSwitch.exe query`. `not-found` means no LG monitor on an NVIDIA output; `ddc` means DDC/CI is off in the monitor's menu. |
| Switch shows a red cross, the screen didn't change | Run `MonitorInputSwitch.exe switch --input dp --force` to test the command. Some LG models use different 0xF4 codes. |
| A key shows the wrong input | That input's source changed its signal. Select it from its key once, or run `learn --input <input>` while it is on screen. |
| Plugin doesn't appear after linking | Restart Stream Deck, or enable developer mode with `npx streamdeck dev`. |
| Plugin log | `streamdeck/com.monitorswitcher.input.sdPlugin/logs/` |
