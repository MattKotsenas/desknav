# Desknav keyboard shortcuts

These shortcuts use Desknav's Windows keyboard hook. Tap and release Caps Lock,
then press the keys in the sequence. A window command normally returns you to
typing. To run several window commands, tap Caps Lock twice at the start.
This makes window mode sticky, so commands leave you in the current mode.
Press Escape to return to typing, or Caps Lock to exit a sticky sub-mode.

## Window mode

Tap Caps Lock first. Use `/` and Tab at the root of window mode or in a sticky
window sub-mode. In those same places, Desknav passes arrow keys through to the
active app; in one-shot mode, the arrow key also ends window mode.

| Key | Action |
| --- | --- |
| `/` | Open this reference |
| Tab | Focus the last workspace |
| `a` | Enter admin mode |
| `d` | Enter move mode |
| `e` | Enter resize mode |
| `f` | Enter focus mode |
| `s` | Enter stack mode |
| `w` | Enter workspace mode |
| Space | Enter pointer mode |

### Window sub-modes

Window management commands use Komorebi. In focus, move, and stack mode,
`h`, `j`, `k`, and `l` mean left, down, up, and right, respectively.

| Mode | Keys | Action |
| --- | --- | --- |
| Focus (`f`) | `h`, `j`, `k`, `l` | Focus a window in that direction |
| | `g` | Cycle to the next window |
| Move (`d`) | `h`, `j`, `k`, `l` | Move the window in that direction |
| | `1` through `8` | Move the window to that workspace |
| | `q` | Promote the window to the primary tile |
| | `t` | Toggle floating |
| | `m` | Toggle monocle layout |
| Resize (`e`) | `h` / `l` | Decrease / increase width |
| | `j` / `k` | Decrease / increase height |
| Stack (`s`) | `h`, `j`, `k`, `l` | Stack with the window in that direction |
| | `n` / `p` | Cycle to the next / previous window in the stack |
| | `u` | Unstack the window |
| Workspace (`w`) | `1` through `8` | Focus that workspace |
| Admin (`a`) | `h` / `o` | Play `hiyo.wav` / `horns.wav` |
| | `j` | Try to join an identifiable Teams meeting |
| | `m` | Ask Komorebi to manage the focused window |
| | `p` | Toggle Komorebi pause |
| | `r` | Find and manage untracked windows, then retile |
| | `x` / `y` | Flip the layout horizontally / vertically |

Sound shortcuts use WAV files you supply in `%LOCALAPPDATA%\Desknav\Sounds`.

## Pointer mode and hints

Tap Caps Lock, then Space. Pointer mode stays active until you press Caps Lock
or Escape, or start a hint round.

In pointer mode, Desknav adds a rainbow outline to the session's normal arrow.
The outline is static if Windows animations are off. Restart Desknav after
changing your cursor or animation settings. Desknav leaves unsupported arrows,
app-owned cursors, and other roles such as the text I-beam alone.

Desknav attempts to restore the arrow on mode exit and orderly shutdown.
If the outline remains after a forced stop, reapply your cursor scheme in
Windows Mouse Properties.

| Keys | Action |
| --- | --- |
| Hold `h`, `j`, `k`, or `l` | Move left, down, up, or right |
| Hold `d` / `s` while moving | Slow down / move at fine speed |
| `,` / `m` | Scroll up / down |
| `u` / `o` | Scroll left / right |
| Press and release `;` / `'` | Left-click / right-click |
| `f` | Show hints for selectable targets |

In a hint round, type the label shown on the target. Desknav moves the pointer
there, closes the hints, and stays in pointer mode without clicking. Press
Escape to close hints and return to typing without moving the pointer.

## App shortcuts

These keys work at the root of window mode. The foreground app when you tap
Caps Lock determines which shortcuts are available. Desknav sends keystrokes
only if that same window is still foreground. Release held modifiers before
using a shortcut that sends its own modifiers.

### Rex

Requires Rex Remote Control. These shortcuts call Rex actions directly; they
do not type into the pane. Desknav skips the action if the foreground changes
before dispatch or it cannot identify the local Rex client. Rex addresses the
app, not the desktop window, so multiple Rex windows or a focus change after
dispatch can still affect another window.

| Key | Action |
| --- | --- |
| `b` / `n` | Previous / next tab |
| `c` | Open a new tab |
| `h` / `j` / `k` / `l` | Focus the split to the left / down / up / right |
| `-` / `\\` | Split below / to the right |
| `v` | Open Rex's tab picker |
| `t` | Open Rex's session switcher |
| `x` | Close the focused pane |
| `z` | Toggle zoom on the focused pane |

Opening either picker exits Desknav window mode so Rex receives typing and Escape.

### Microsoft Edge

| Key | Action |
| --- | --- |
| `[` | Send Ctrl+[ (exit insert mode if configured in Vimium) |
| `t` | Open a new tab (Ctrl+T) |

### Microsoft Teams

| Key | Action |
| --- | --- |
| `1` through `8` | Send Ctrl+1 through Ctrl+8 |
| `c` | Toggle camera (Ctrl+Shift+O) |
| `g` | Search (Ctrl+E) |
| `h` / `l` | Back / forward (Alt+Left / Alt+Right) |
| `j` / `k` | Next / previous section (Alt+Page Down / Alt+Page Up) |
| `m` | Toggle mute (Ctrl+Shift+M) |
| `n` | Join from a meeting notification (Ctrl+Shift+J) |
| `u` | Raise or lower hand (Ctrl+Shift+K) |
| `x` | Try to leave the call, including from a background call window |
| `y` | Accept an incoming call (Ctrl+Shift+A) |

### CodeFlow

| Key | Action |
| --- | --- |
| `b` / `n` | Previous / next comment thread (Ctrl+F11 / Ctrl+F12) |
| `c` | Add a comment at the current line (Alt+C) |
| `g` | Go to line (Ctrl+G) |
| `h` / `l` | Previous / next file (Ctrl+F7 / Ctrl+F8) |
| `j` / `k` | Next / previous difference (F8 / F7) |
| `o` | Focus the comments panel (Alt+Shift+O) |
| `r` | Mark the file reviewed and focus the diff (Alt+Shift+T, Space, Alt+Shift+D) |
| `t` | Focus the file tree (Alt+Shift+T) |
| `u` | Refresh (F5) |
| `v` | Focus the diff view (Alt+Shift+D) |
