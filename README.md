# desknav

desknav is a keyboard-first Windows desktop navigation system. The repository
provides a native Kanata pointer layer and tested boundary components for
translating stock-Kanata TCP input into control-plane work. Its architecture
defines the Desknav UI, Komorebi, and UI Automation boundaries that compose
the complete system.

## Repository guide

- [ARCHITECTURE.md](ARCHITECTURE.md) defines the system values, principles,
  components, interaction paths, recovery, and verification.
- [BACKLOG.md](BACKLOG.md) records future work in priority order and the
  evidence required to complete each item.
- [CONTRIBUTING.md](CONTRIBUTING.md) defines contribution practices,
  verification, and pull-request requirements.

## Run the target overlay

Start stock Kanata with its TCP server bound to loopback:

```powershell
kanata --cfg src\Desknav.Kanata\desknav.kbd --port 127.0.0.1:5829
```

In another terminal, start Desknav against that endpoint:

```powershell
dotnet run --project src\Desknav.App -- Kanata:Endpoint=127.0.0.1:5829
```

`CAP Space f` discovers the foreground window's eligible controls and displays
their labels. Escape hides the overlay. Labels are display-only; Desknav does
not accept label input or perform actions. Press Ctrl+C, or stop Kanata, to
exit Desknav.

## Try the Windows keyboard hook

Keep Komorebi running and make sure `komorebic.exe` is on PATH. Stop
EventListeners, Kanata, and Mousemaster through their service manager so they
don't restart while Desknav is running. Keep the old configuration for
rollback. In a PowerShell window, run:

```powershell
dotnet run --project src\Desknav.App -- Keyboard:UseSharpHook=true
```

This selects SharpHook instead of Kanata ingress. With `komorebic.exe` on
PATH, use Caps for one-shot window commands or tap Caps twice for sticky
window mode. The focus, move, stack, resize, and workspace bindings use the
existing keys. Desknav can send the existing key sequences for Windows
Terminal (psmux), Edge, Teams, and CodeFlow if the original window is still
foreground. It won't send a sequence that requires its own modifiers while
you're holding a modifier. In Teams, `Caps → x` can invoke the hang-up button
in a background call window. Desknav leaves the controls alone if it finds
hang-up buttons under different window titles. It treats matching titles as
one call, as the old bridge did. `Caps → a → j` tries to join an identifiable
meeting. If several rows are available in the identified calendar, Desknav
lets Teams use its selection, but only after confirming the calendar is
foreground. An incomplete scan or an ambiguous meeting or role can make
Desknav take no action. It does not send the old toast shortcut when no
meeting is identified. `Caps → a → r` sweeps for untracked app windows and
asks Komorebi to manage them, then retiles. As in EventListeners, the sweep
temporarily changes focus. It stops if it notices focus move elsewhere, and
declines new Komorebi shortcuts while it holds temporary focus.

`Caps → Space` enters pointer mode. Hold `h`, `j`, `k`, or `l` to move; hold
`d` or `s` to slow down. Use comma and `m` to scroll up and down, and `u`
and `o` to scroll left and right. Release semicolon or apostrophe to click
left or right. Press `f` to open hints. Typing a label moves the pointer and
dismisses the overlay without clicking. Escape or Caps leaves pointer mode.

`Caps → /` opens the [keymap](src/Desknav.App/KEYMAP.md). `Caps → a → h` and
`Caps → a → o` play your local `hiyo.wav` and `horns.wav`. For sound parity,
copy those two files once from your old EventListeners `Sounds` folder to
`%LOCALAPPDATA%\Desknav\Sounds`. Desknav doesn't read the old installation.
On the SharpHook path, Desknav also colours the Komorebi border during window
mode, places new Teams windows, and dismisses the native Serena Dashboard.

For the first run, verify ordinary typing, one window shortcut, and a hint
followed by a separate click. Try real Teams and psmux in your usual workflow,
and check pointer feel and process CPU after leaving Desknav idle with the
hints dismissed. Grid hints are not available, and the Kanata-backed overlay
remains the default.

To roll back, press Escape to leave capture, then Ctrl+C in the launching
console. If the hook is unresponsive, end Desknav in Task Manager. Confirm
Desknav has exited before restarting Mousemaster, Kanata, and EventListeners
in that order. Komorebi stays running. If you stopped Desknav while Komorebi
was paused, or forced Desknav to exit, the green border may remain. Resume
Komorebi if needed, then run `komorebic replace-configuration` with the path
to your current `komorebi.json` to restore the theme.

## Inspect UI Automation targets

The target dump scans the foreground window after a short delay and writes
the captured UI Automation control tree as JSON:

```powershell
dotnet run --project src\Desknav.TargetDump -- --delay 2000
```

Switch focus to the window to inspect before the delay expires. The dump marks
eligible controls, exclusions, and unavailable properties according to the
[UI Automation capture contract](ARCHITECTURE.md#ui-automation).

For automation, bypass foreground-window selection with a decimal or
hexadecimal window handle:

```powershell
dotnet run --project src\Desknav.TargetDump -- --window-handle 0x12345
```
