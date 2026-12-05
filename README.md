# desknav

desknav is a keyboard-first Windows desktop navigation system. The repository
uses one global keyboard hook through SharpHook for shortcuts, pointer
control, and target hints. Komorebi remains the window manager.

## Repository guide

- [ARCHITECTURE.md](ARCHITECTURE.md) defines the system values, principles,
  components, interaction paths, recovery, and verification.
- [BACKLOG.md](BACKLOG.md) records future work in priority order and the
  evidence required to complete each item.
- [CONTRIBUTING.md](CONTRIBUTING.md) defines contribution practices,
  verification, and pull-request requirements.

## Run Desknav

Keep Komorebi running. Desknav uses its local command socket and does not
need `komorebic.exe` on PATH. Stop other keyboard remappers, pointer tools,
and desktop automation that handles the same shortcuts or rules. In a PowerShell window, run:

```powershell
dotnet run --project src\Desknav.App
```

Tap Caps for one-shot window commands or twice for sticky window mode. The
focus, move, stack, resize, and workspace bindings use the existing keys. Desknav can send the existing key sequences for Windows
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
Desknav also colours the Komorebi border during window mode, places new
Teams windows, and dismisses the native Serena Dashboard.

On the first run, verify ordinary typing, one window shortcut, and a hint
followed by a separate click. Try real Teams and psmux in your usual workflow,
and check pointer feel and process CPU after leaving Desknav idle with the
hints dismissed.

To stop Desknav, press Escape to leave capture, then Ctrl+C in the launching
console. If the hook is unresponsive, end Desknav in Task Manager. Leave
Komorebi running. If the green border remains after a forced exit or a
shutdown while Komorebi was paused, resume Komorebi and run
`komorebic replace-configuration` with the path to your current
`komorebi.json` to restore the theme.

## Capture a performance trace

See [Desknav diagnostics](docs/diagnostics.md#capture-a-trace) for the opt-in
trace command and a local Aspire Dashboard example.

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
