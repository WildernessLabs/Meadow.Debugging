# Windows handoff: Visual Studio extension pass

Read this first. It exists so you do not have to rebuild the context from the code. The work so far was done and device-tested on a Mac (VS Code only). Nothing here has run on Windows or inside Visual Studio yet: that is your job.

## Your task

1. Build everything, and run the adapter tests.
2. Install the Visual Studio extension from branch `dap-vs-reliability` and debug a Meadow app on a real board.
3. Work through the test plan below, fix what fails in the Visual Studio extension (and in the shared adapter if the cause is there), and record results at the end of this file.

## Repositories, branches and layout

All repos must sit side by side in one folder (the VS extension csproj uses `..\..\Meadow.Debugging` and `..\..\Meadow.CLI`).

| Repo | Branch to use | Notes |
|---|---|---|
| Meadow.Debugging | `dap-fixes` | The shared adapter (this repo). `git submodule update --init --recursive` is required. |
| Meadow.CLI | `dap-stability` | Based on `meadow-3.0`, NOT `develop`. Adapter needs commit "Pass the debugger name through to the active client". |
| VS_Win_Meadow_Extension | `dap-vs-reliability` | Based on `origin/dominique-DAPRefactor`. Solution: `VS_Meadow_Extension.sln`. |
| VSCode_Meadow_Extension | `dap-reliability` | Not needed on Windows, reference only. |

`git fetch --all` then `git checkout <branch>` in each. Do not merge or push anything without asking the user. Do not edit Meadow.CLI without asking: if a CLI change looks necessary, say so and why.

Prerequisites: .NET 8 SDK, Visual Studio 2022 with the "Visual Studio extension development" and ".NET desktop development" workloads, a Meadow F7 board (firmware 2.5.2.1 was used) on a COM port.

## Build and test

```
dotnet build Meadow.Debugging.sln -c Debug -p:TargetIDE=none
dotnet test Meadow.Debugging.Tests -p:TargetIDE=none
```

`TargetIDE=none` stops the Host project copying its output into the sibling IDE repos. Expect 50 passing tests. Then open `VS_Win_Meadow_Extension\VS_Meadow_Extension.sln` in VS 2022 and build; its csproj builds the adapter itself (`BuildDapAdapter` target) and copies it into `DapAdapter\` inside the VSIX. Run the extension with F5 into the Experimental Instance, or install the built `.vsix`.

## How the pieces fit

- The IDE never talks to the device. `meadow-debugging.exe` (the Host, `Meadow.Debugging.Host`) is the DAP adapter: it deploys, starts the runtime, connects the Mono soft debugger and translates to DAP over stdin/stdout.
- Visual Studio launches it through its built-in Debug Adapter Host, registered in `VS_Meadow_Extension\MeadowDebugAdapter.pkgdef` (engine GUID `17F23ACB-...`, args in `AdapterArgs`). `MeadowDebuggerLaunchProvider.QueryDebugTargetsAsync` builds the launch JSON (project path, serial port, property file, `debugPort`, `debuggerName`).
- Device list and port probing: `MeadowDeviceDiscovery`, refreshed by a 2 second timer and a `launchSettings.json` watcher in `MeadowDebuggerLaunchProvider`.

## Logs (read these before guessing)

- Adapter log, one file per session: `%LOCALAPPDATA%\WildernessLabs\DebugAdapterLogs\meadow-adapter-<time>.log` (newest 10 kept). It is written via the `--log-dir` option added on this branch. If the folder stays empty, the Debug Adapter Host did not expand or pass the argument: try the literal path via `--log-file=`.
- The last lines of a good session look like: `C disconnect`, `E terminated`, `[host] ...` lines, `cleanup finished`, `[host] process exit`. A log that ends at `C disconnect` means the process was killed before cleanup (the device is then left with its runtime ENABLED).
- Each line starts with the time. `C <cmd>` is a request from VS, `E <event>` is an event sent to VS.
- VS side: `%LOCALAPPDATA%\WildernessLabs\extension.log` and the Output pane.

## What changed on `dap-vs-reliability` (untested, no way to build on the Mac)

1. `MeadowDebugAdapter.pkgdef`: `AdapterArgs` is now `--trace --log-dir=%LOCALAPPDATA%\\WildernessLabs\\DebugAdapterLogs`.
2. `MeadowDebuggerLaunchProvider`: the launch JSON includes `"debuggerName": "Visual Studio"`; records `Globals.ActiveDebugPort`.
3. `MeadowDeviceDiscovery`: does not open the COM port of an active debug session to probe it. `MeadowPackage.OnEnterDesignMode` clears `Globals.ActiveDebugPort` when the session ends.
4. `readme.md`: log section updated.

Check these compile and behave; fix freely if not.

## What the adapter already does (all device-tested on a Mac with VS Code)

- `launch` flow: deploy (skips unchanged files by CRC), enable runtime, connect, `configurationDone` before the debugger attaches so startup breakpoints are not missed.
- `skipDeploy: true` restarts the runtime so breakpoints work without redeploying.
- Breakpoints: `setBreakpoints` answers `verified:false` until bound, then sends `breakpoint` events (changed) with the real line. Blank lines never bind and say so. Needs the client to handle `breakpoint` events.
- `stackTrace` honours `startFrame` and `levels`; `supportsDelayedStackTraceLoading` is advertised.
- Method calls, property getters and `ToString` are NOT evaluated unless the launch JSON has `"allowMethodEvaluation": true` (Meadow runtime is only partly suspended at a stop).
- `pause` is refused with an error on 2.x (it wedges the Meadow runtime); it is allowed on 3.x. Stack requests for non-stopped threads return empty.
- Shutdown: `disconnect` answers at once and cleans up in the background. The Host also handles SIGTERM/SIGHUP/SIGINT and stdin closing, finishing cleanup (about 4 s) before exiting. A hard kill (SIGKILL / TerminateProcess) cannot be handled. VS Code ends the adapter with SIGTERM right after the `disconnect` reply.
- A clean disconnect leaves the runtime DISABLED (blue LED).
- IDE name: taken from `clientName` in `initialize`, else `clientID`, else the launch property `debuggerName`.
- Adapter needs .NET 8 runtime; `RollForward=Major` lets it run on newer runtimes.

## Device facts that look like bugs but are not ours

- Adding a breakpoint while the app runs stalls the Meadow runtime about 2 s (reported to Wilderness Labs). The adapter prints a one-time note.
- Rarely (about 1 run in 10 with VS Code, skipDeploy) the runtime stops answering the debugger when a breakpoint is hit: breakpoints verify, no `stopped` event, device halted. If you see it, keep the adapter log and tell the user; do not reset the board first.
- `meadow-debugging` apphost needs no extra install if .NET 8+ is present.

## Windows test plan

For each, note pass/fail and what the log shows.

1. **Install and start**: VSIX installs in VS 2022; open a Meadow app (e.g. Blinky); the device appears in the Debug Launch Targets dropdown as `Meadow [COMn]`.
2. **Launch and deploy**: F5. Deployment output appears (Output pane). App runs on the board.
3. **Adapter log exists** in `%LOCALAPPDATA%\WildernessLabs\DebugAdapterLogs`, and `initialize` shows what `clientID`/`clientName` VS sends (record both values).
4. **Breakpoints**: set one on a real statement and one on a blank line before F5. Real one hits. Does VS show the blank one as unbound/warning? Does it react to `breakpoint` events (a hollow breakpoint turning solid after load)? Record what VS shows.
5. **Call stack and variables** at a stop (expand `this`). Evaluate `this.ToString()` in Watch: should be refused unless `allowMethodEvaluation` is set.
6. **Stop**: Shift+F5 at a breakpoint. Read the log tail. Is there a `[host] received ...` line, or does it end at `C disconnect`? Is the board's runtime DISABLED afterwards (`meadow runtime state`)? This decides whether VS kills the adapter hard.
7. **Relaunch immediately** after stopping, three times in a row. Each must deploy and hit the breakpoint.
8. **Stop while running** (no breakpoint hit), then relaunch.
9. **Device idle polling**: leave VS open with the debugger stopped for a minute, watch for the status probe disturbing a running session: debug a session and let the app run 2 minutes; the session must not drop.
10. **Unplug the cable** during a session: expect an error message and a clean end, not a hang.
11. **`NoDebug`** (Ctrl+F5): deploys and runs without the debugger (goes through `MeadowDeployProvider`, not the adapter).
12. **Project detection**: `IsProjectAMeadowApp` only accepts `AssemblyName == "App"`. Note what happens for a project with another assembly name.

## Known weak spots to look at

- `MeadowDebuggerLaunchProvider.OnAfterLaunchAsync` clears `DebugOrDeployInProgress` as soon as the launch is done, while the session continues. The 2 second device poll and `launchSettings.json` rewrites then run during debugging. Consider whether they should wait for the session to end (`OnEnterDesignMode`).
- The property file written to `%TEMP%\meadow_debug_<guid>.props` is never deleted.
- A fixed `DebugPort = 55555`; the adapter now falls back to a free port by itself, so this is only informational.
- If VS ends the adapter by killing it, the cleanup cannot run: consider closing the adapter's stdin and waiting a few seconds, if the Debug Adapter Host allows it.
- Compiler warnings in the adapter solution are mostly in external projects (see `Meadow.CLI`); leave them.

## Decision: stabilise first, rewrite only if the tests say so

Do NOT rewrite the extension up front. Finish the test plan with the small fixes first, then decide:

- If tests 1 to 8 are stable, leave the extension alone and report.
- If device polling or the dropdown cause flakiness (stale devices, a session that drops, relaunch failures), propose a rewrite of the device-selection layer only, on a new branch off `dap-vs-reliability` named `dap-vs-simplify`, and ask the user before starting.

What the rewrite would be (device selection only; the adapter does the rest):

1. Build the device list when the dropdown opens or on a USB arrival event, not on a 2 second timer.
2. Enumerate COM ports by name and USB vendor/product ID without opening them, so nothing can disturb a running session.
3. Keep the selected device in one place: no `launchSettings.json` rewrites and no file watcher.
4. Replace the flags (`DebugOrDeployInProgress`, `DapDebugPending`, suppress and ignore windows) with one state: idle, launching, debugging, stopped, driven by the debugger mode change.
5. Keep `DapDeploymentHelper`, the launch JSON and the `.pkgdef` registration as they are.

The goal the user set: Visual Studio must become as stable as VS Code is with the shared adapter. Build and test each step on the board before the next.

## Rules for the user's repos

- Never use the em dash character anywhere (code, comments, docs, commits, chat). Use commas, colons, parentheses or hyphens.
- Every git commit message is exactly one sentence on one line, about the change only. No body, no trailers, no `Co-Authored-By`, no session links.
- Do not push, merge or open PRs without asking. Do not touch Meadow.CLI without asking.
- Keep replies short. Number questions uniquely across a reply.
- Treat the user's personal details as private; do not put them in anything that leaves the machine.
- Tests: add a unit test for any adapter change (`Meadow.Debugging.Tests`, xunit). Device behaviour is checked by hand.

## Backlog

- ~~Deployment progress in VS Code.~~ Resolved: VS Code declares `supportsProgressReporting` and shows the adapter's standard progress events as a bar at the bottom right with the file name (checked on Windows, 14 files, every start matched by an end). No extension change was needed.

- ~~F5 froze Visual Studio when the solution held several projects.~~ Fixed (`VS_Win_Meadow_Extension` `b17114f`). A dump of the hung `devenv` showed 118 threads waiting on one lock in `MeadowConnectionManager.GetSerialPorts`: every Meadow project ran a 2 second device poll, the Windows device query takes seconds, and the poll started from `SupportsProfile` ran on the UI thread. Now only one poll runs at a time across the solution and the F5 poll runs off the UI thread. Checked in VS 2022 and VS 2026 on `Blinky.sln`.
- ~~The Debug Console came to the front late in VS Code.~~ Fixed (`VSCode_Meadow_Extension` `c932cac`). VS Code reports a session as started only after the adapter answers `launch`, which is after the deploy (minutes when files changed). The extension now focuses the console when the launch request is sent. It also writes `meadow-extension-timeline.log` next to the adapter log.
- **Package bumps in Meadow.CLI to clear vulnerability warnings (not started, needs its own branch and a build and test).** These were in an old stash that has been dropped, so they are recorded here. `Meadow.Cloud.Client.csproj`: `Newtonsoft.Json` 13.0.3 to 13.0.4, `System.IO.Hashing` 7.0.0 to 8.0.0, `System.Net.Http.Json` 7.0.1 to 8.0.1. `Meadow.Linker.csproj`: `Mono.Cecil` 0.11.5 to 0.11.6. `Meadow.Linker.Rider.csproj`: `Mono.Cecil` 0.11.3 to 0.11.6. `Meadow.Tooling.Core.csproj`: `Microsoft.ApplicationInsights` 2.22.0 to 3.1.2, which is a major version and `MeadowTelemetry` uses its API, so check it builds and still sends telemetry. The same stash also removed the `#if DEBUG` developer-mode lines in `MeadowTelemetry.cs` (reason not recorded). It also changed `net10.0` to `net9.0` in `Meadow.Tooling.Core`, which must not be repeated: the conditional target on `dap-stability` is the fix for building under VS 2022.
- **Unplugging the board during a session does not end it (Visual Studio 2022 and VS Code, Windows).** Reproduced in both with the session stopped at a breakpoint: pull the USB cable, press F5, and nothing happens. The IDE shows no error and the session does not end; it only ends when the user stops it. Both adapter logs show `C continue` and then no `Meadow device on ... was disconnected, ending the debug session` line, so `DevicePortWatcher` (1 second interval, 8 misses) never reported the loss, and no `terminated` event was sent. Not yet known why: check how the watcher decides the port is gone on Windows (the COM port may still be listed after unplugging), and whether it is running while the target is stopped. Expected behaviour: an error message and a clean end of the session within about 10 seconds. Not tested while the app is running. Tester caveat for now.
- **"Debugging ended unexpectedly" on Stop (Visual Studio).** Seen once, with `meadow-debugging.exe has exited with code 0xffffffff` in the Output window. Not reproduced since. The Debug Adapter Host log (`DebugAdapterHost.Logging /On /OutputWindow`) shows a clean protocol end: `disconnect` answered `success:true` in 5 ms, the adapter exits, no failed responses. The only host warning is our `terminated` event arriving after the session had ended (it could be skipped after a requested disconnect). The board ends DISABLED. Revisit only if a tester reproduces it; first suspect is the launch settings in `MeadowDebuggerLaunchProvider` (`Executable` is the adapter itself).
- **Ctrl+F5 (run without debugging) does nothing visible in Visual Studio.** No output in the Meadow pane and the runtime stays disabled. `DapDeploymentHelper` has a 30 second timeout, an uncancellable stdout read and no `--log-dir`; `DeployAsync` returns silently in several cases. Behaves the same in VS 2022 and VS 2026.
- Minor: support `setVariable` (variables are read-only now; needs a live board to test, and writes into a partly suspended runtime). Done since this list was written: `Language`/`LanguageId` in the `.pkgdef`, no `terminated` after a requested disconnect, deleting the `%TEMP%\meadow_debug_*.props` files.

## Results (fill in)

| Test | Result | Notes |
|---|---|---|
| 1 Install and start | Pass | VS 2022 and VS 2026 (needed the manifest range widened to 19.0, and a stale duplicate of the extension removed from the VS 2026 Exp hive). |
| 2 Launch and deploy | Pass | F5 deploys and debugs. Ctrl+F5 is separate, see test 11. |
| 3 Adapter log, clientID/clientName | Pass | `clientID` is `visualstudio`, `clientName` is `Visual Studio`; VS Code sends `vscode` / `Visual Studio Code`. |
| 4 Breakpoints | Pass | Real breakpoint hits and goes solid after load (VS reacts to `breakpoint` events). Visual Studio does not let you set a breakpoint on a blank line, so the adapter never sees one there. |
| 5 Stack, variables, evaluate | Pass | Call stack and Locals work, `this` expands. Watch `this.ToString()` is refused; set `<MeadowAllowMethodEvaluation>true</MeadowAllowMethodEvaluation>` in the app csproj to allow it. |
| 6 Stop and log tail | Pass, one oddity | `disconnect` answered at once; VS closes stdin right after and ends the process before the `cleanup finished` lines are logged. The runtime is DISABLED afterwards. "Debugging ended unexpectedly" and exit code 0xffffffff were seen once and not reproduced (see Backlog). |
| 7 Relaunch x3 | Not run in VS | Back-to-back sessions worked; VS Code relaunched four times in a row, each hit its breakpoint. |
| 8 Stop while running | Not run in VS | Passed in VS Code on Windows. |
| 9 Idle polling | Partly | A session of about 2 minutes was not dropped. Idle polling not tested specifically. Note: `MeadowPackage` never loads during debugging, so the end-of-session handler now lives in the launch provider. |
| 10 Unplug | Not run | |
| 11 NoDebug | Fail | Ctrl+F5 shows nothing in the Meadow output pane and the runtime stays disabled (blue LED), in VS 2022 and VS 2026. See Backlog. |
| 12 Project detection | Not run | |

VS Code on Windows (dap-reliability): launch, deploy with progress bar, breakpoints, stack and variables, `ToString()` refusal, stop at a breakpoint, stop while running and four relaunches in a row all worked. Stopping ends the adapter before its last cleanup lines are logged (no signal on Windows), the runtime is DISABLED afterwards. Unplugging the cable is not tested.
