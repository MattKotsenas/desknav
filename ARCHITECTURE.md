# Architecture

Desknav provides keyboard-first Windows desktop navigation. It keeps each
input path, state transition, and recovery action small enough to understand
and test without loading the whole desktop stack into memory.

This document defines the durable system shape. See [BACKLOG.md](BACKLOG.md)
for implementation work.

## Windows keyboard hook

One SharpHook keyboard hook thread owns keyboard mode and the disposition of
each held key. It commits pass or swallow and the next mode before returning
to Windows. Komorebi calls, app shortcut emission, and pointer moves happen
afterward. There is no actor-to-hook reply to end a one-shot.

The keyboard machine classifies the foreground app at command entry. The
output boundary checks the captured window again before emitting keys. This check
rejects known focus changes; it is not atomic with Windows input injection.

Window reacquisition runs one sweep at a time. While the sweep reads state,
ordinary Komorebi shortcuts can still run. During temporary sweep focus, Desknav
declines those shortcuts rather than dispatching them against the sweep's
foreground window. After requesting restoration, the sweep gives Windows a
bounded interval to return focus. If the original window is gone or Windows
refuses restoration, later shortcuts act on the current foreground. The sweep
checks focus before each `manage` request, but
Komorebi resolves the foreground when it handles the request. Without a
usable state snapshot, Desknav retiles without trying to manage windows.
Keyboard shortcuts and desktop rules use the same cancellable Komorebi
socket client; an effect already delivered to Komorebi cannot be recalled.

The Windows hook publishes only changes in window-mode activity to a border
worker. It coalesces changes, checks the reported colours, and reapplies them
after Komorebi resumes. It attempts to restore the legacy colours on orderly
shutdown; Komorebi ignores colour changes while paused. `KomorebiWindowRules`
routes named-pipe notifications to the window rules and refreshes the border
when Komorebi resumes. Neither worker owns keyboard state.

In pointer mode, the hook publishes the latest held controls to a pointer
worker. Release, mode exit, and hint entry clear controls before the next
tick reads them. An OS event already in flight can still finish. The worker
uses a timer only while movement or scrolling is held and does not wait for
Komorebi. Clicks, initial wheel notches, and confirmed hint points run in
order on the same worker.

A separate worker prepares the pointer-mode cue from the normal Windows arrow
in memory at startup. No cursor files or scheme settings are written. The hook
publishes only mode changes to the worker. Windows displays and animates the
replacement normal cursor; Desknav doesn't poll or draw frames
in use. The worker attempts to restore only the arrow it replaced on mode exit
(including hint entry) and on orderly shutdown. The normal-cursor role is
session-wide. Desknav skips restoration if it sees a different arrow, but
Windows cannot make that check and swap atomic with other cursor tools.
Applications with their own cursors may not show the cue. A preparation
failure leaves keyboard and pointer controls usable.

For hints, the hook starts a round with a request ID. The navigation
coordinator publishes an immutable map only after the overlay acknowledges it.
The hook accepts labels only against a map with the active request ID, and
returns to typing when it accepts a point command. The pointer worker
requests dismissal of that round after the move attempt. Escape dismisses
the overlay independently; it does not cancel an already accepted move.
Neither path clicks.

## Values

- **Speed:** Hints appear quickly, and navigation responds without perceptible
  delay. The desktop navigation stack should use near-zero CPU at idle,
  including after a hint round ends.
- **Predictability:** A command keeps the meaning it had when the user issued
  it. Reusing a label in a new overlay must not give old input a new target.
  An unrelated state change is not a reason to cancel a command. If Desknav
  can no longer establish the command's meaning, report that outcome explicitly.
- **Extensibility:** Adding, removing, or replacing a desktop tool or workflow
  step should leave unrelated behavior intact. Add a new extension mechanism
  when a concrete integration needs one.
- **Akka.NET craft:** Desknav should be a useful example of Akka.NET
  programming. Use actors where they clarify who owns state, what can run
  concurrently, or how failures are handled. Keep logic in ordinary .NET code
  when that makes the behavior easier to read and test.
- **Recoverability:** Handled failures return control without guessing whether
  an external action occurred; unexpected owner failure stops the
  application.

## Principles

### Direct physical input stays local

Ordinary keys pass directly to Windows from the hook. Held pointer movement,
wheel input, and release-clicks go to the pointer worker without an actor
round trip. Neither path waits for UI Automation, rendering, or Komorebi.

### Workflows and boundaries each have one owner

The keyboard machine owns command-prefix progress and one-shot or sticky mode.
The navigation coordinator owns hint discovery and desired presentation. It
creates and supervises the discovery actor. Pointer and shortcut effects run
outside the hook; a worker may cancel, overlap, queue, or fence its own work
without interpreting raw keys or deciding which hint round supersedes another.

### Facts fan out and commands have one recipient

A committed state change may be published when several components
intentionally react to the same fact. A request to perform work is directed
to the one owner of that boundary. Publishing a fact does not transfer
workflow ownership to its subscribers.

### External state is reconciled

Komorebi, UI Automation, and the Windows desktop remain authoritative
for their observable state. Desknav reads that state after failures, restarts,
and contradictory events instead of extending an invalid in-memory
assumption.

Desired state carries a newer-wins revision. Boundary owners serialize or
coalesce their effects and reconcile after completion so an older operation
cannot define the current state after a newer one.

### Outcomes describe knowledge, not permanent desktop truth

Target discovery and target positions are point-in-time observations. A
successful one-shot pointer result means the executor reported success for
the requested Windows effect; it does not mean the pointer or target remains
there afterward.

### Policy is pure and effects stay at the boundary

State transitions and routing policy do not depend on Windows, UI Automation,
pipes, or process APIs. Adapters perform effects and report observations to
the policy that decides what they mean. Integration code uses native APIs
directly; an adapter exists only to isolate a process or operating-system
boundary from policy.

### Artifact production and deployment have separate owners

Desknav owns deterministic artifact identity, exact contents, and
source-to-artifact verification. A deployment consumer owns provisioning,
version retention, process exclusion, activation, production cutover,
rollback between distinct artifacts, and acceptance for those guarantees.
Desknav does not prescribe or duplicate the consumer's deployment lifecycle.

## Components

### Desknav application

`Desknav.App` composes the Windows keyboard hook, pointer output, overlay,
UI Automation, and Komorebi integrations. Generic Host owns the application
lifetime. Akka.Hosting runs one runtime guardian, which supervises the
navigation coordinator, overlay owner, shortcut effects, Teams call
operations, and window reacquisition. The coordinator supervises discovery.

An unexpected hook or critical actor failure records the first fatal runtime
outcome and stops the host. On orderly shutdown, the hook stops taking input
and pending effects observe cancellation. The actor tree terminates through
Akka's lifecycle. Resource-owning actors initiate cancellation and release
outstanding work from `PostStop`; the host does not wait for that cleanup or
make its result part of the exit code. Managed cleanup is best effort.

### Desknav UI

The overlay owner replaces older presentation with the current labeled scene.
Visible scenes and hidden overlay state share one newer-wins presentation
revision. The owner confirms the revision it makes active; completion of older
render or cleanup work cannot replace newer desired state.
Framework-neutral overlay ownership and revision policy live in
`Desknav.UI.Core`. `Desknav.UI.Wpf` owns the WPF dispatcher and creates one
overlay window per physical monitor. Preparing a visible scene snapshots the
monitor topology. Activating it replaces every monitor surface in one
dispatcher operation. Dedicated physical geometry types remain distinct from
WPF device-independent geometry until `MonitorProjection` converts a target
into monitor-local coordinates. CsWin32 supplies the native Windows handles
and API signatures at that boundary.

### Komorebi

Komorebi remains the external window manager. Desktop effects share a
cancellable client but do not all share a queue. The client uses a fresh local
socket connection for each newline-terminated request. A single deadline covers
the asynchronous connect, send, and receive operations. The newline lets Komorebi
process the request even if its socket read misses EOF from the write-side shutdown.
The keyboard command actor waits for EOF before dispatching its next command.
EOF does not acknowledge a desktop effect, and the client does not replay
commands with uncertain outcomes. The window rule service sends its
subscription without waiting for EOF so it can drain the initial state from
the notification pipe. Rules query live state where their policy needs it.

The Rex SSH workaround hides a Windows Terminal window titled
`Rex SSH transport` after a show or title-change notification. The SSH
host's shell profile supplies the title for Rex's no-PTY transport. Desknav
checks the executable and title again before queuing the hide. The title
is a best-effort marker: the rule assumes a dedicated transport window.
If Terminal shares that window with other tabs, the request hides the whole
window. The check and the hide aren't atomic. Hiding doesn't close the
window or terminate SSH. Retire the workaround after creating and using Rex
panes against the target OpenSSH build with the rule disabled and observing
no extra visible consoles on the signed-in SSH host.

### UI Automation

UI Automation is an external Windows interface for observing and acting on
accessible desktop elements. The target-discovery owner schedules and cancels
read-only UIA work, reports snapshots with their request identity, and never
sends discovery results directly to presentation. The Teams call worker owns
its separate UI Automation scan and invocation.

The Windows UI Automation scanner reads a selected window's Control View. By
default, the selected window is the foreground window. It records every
observed control and treats one as eligible when it is
enabled, on screen, has finite positive bounds, and supports Invoke, Toggle,
SelectionItem, or ExpandCollapse. Its target dump is a thin diagnostic
projection of that same capture, including exclusions and unavailable
properties. UI Automation bounds remain physical screen pixels. The UI
Automation discovery adapter maps each eligible bound outward to an integer
`PhysicalRect`, assigns snapshot-local target identities, and fails the whole
discovery when it cannot produce a complete target set.

If the first hint scan finds a visible Chromium renderer child window but no
UIA document, discovery scans the same window once more within the original
operation budget. It uses the second capture only if it finds a document.
Labels are allocated after discovery returns; TargetDump still takes one raw
capture.

Controls in a minimized captured window are not eligible, even when their
provider reports them as on screen. Bounds must intersect a physical display.
A scan fails instead of returning a partial capture when its Control View
exceeds 10,000 elements or 128 levels.

Target discovery bounds concurrent enumeration while allowing a replacement
to overlap a canceled predecessor. At capacity, the owner retains only the
newest pending request, reports an expected failure for pending work it
replaces, and starts the retained request when running work ends.

The owner becomes unavailable if an enumeration exceeds its configured
operation timeout, or if every operation slot remains occupied after
cancellation unwind budgets expire. It reports expected failure for running
and pending requests, and the same outcome for each new request until process
restart. A canceled operation receives a fresh unwind budget; one predecessor
may retain its slot after that budget expires while other work continues. The
coordinator sees only request-identified outcomes, never the concurrency bound
or pending request.

## Interaction paths

### Target-selection workflow

The keyboard hook opens a hint round with a request ID. The coordinator makes
any previous discovery obsolete, sends its cancellation before the new
request, and does not wait for cancellation to finish. Escape closes the
current round without waiting for discovery, rendering, or pointer output.
A close for an earlier round cannot hide a later one.

A target result or expected failure maps to the current workflow only when its
request ID matches the active discovery. Obsolete and duplicate outcomes do
not affect presentation. A current expected failure ends discovery without
producing a presentation request.

When it accepts a non-empty current result, the coordinator orders targets by
top, left, width, height, and target identity, then assigns fixed-length labels
from the home-row-first `a s d f g h j k l q w e r t u i o p x c v b n m`
alphabet. It allocates and owns the next presentation revision and sends that
labeled target map to the overlay owner. An empty result ends discovery
without presenting an empty scene. A `PhysicalRect` keeps desktop target and
monitor geometry in physical screen pixels. The physical desktop assigns each
target to the monitor containing its top-left point, or to the monitor with
the largest intersection when that point is off-screen. A monitor projection
converts the target origin into local WPF coordinates using the DPI of that
monitor's overlay window. After the overlay owner confirms that every monitor
surface for that revision is rendered, the coordinator publishes the confirmed
map to the keyboard hook. The hook accepts a complete label only if that map
matches its active round. It then returns to typing and sends the point to
the pointer worker. The worker attempts the move before closing the matching
round and does not click.

### Identity and ordering

A request ID links discovery, the confirmed target map, and dismissal to one
hint round. A presentation revision orders visible and hidden overlay
updates. The coordinator matches both at their boundaries; neither identity
stands in for the other.

## Failure and recovery

The keyboard state machine does not wait for deferred effects to complete.
Discovery reports expected inability as a typed failure; the coordinator
ignores obsolete results. Command workers log failures and do not replay a
one-shot effect whose outcome may be unknown. When the notification reader
loses its connection, it attempts to resubscribe; it does not replay desktop
commands. Unexpected loss of the keyboard hook or a critical actor stops
the host rather than restarting an owner with lost state.

### Rex navigation supervision decision

Rex shortcuts are optional; losing them must not stop desktop navigation.
The Rex worker logs and skips expected failures such as an ambiguous
window, an unavailable client, or a timeout. Its supervisor allows three
worker restarts in one minute. It does not replay the failed shortcut: Rex
may already have applied it. If the worker stops, the supervisor logs that
Rex shortcuts are disabled until Desknav restarts. The host keeps running,
and critical actors retain their existing shutdown policy.

## Verification

Verification exercises message ordering and the observable desktop result at
the lowest boundary that can prove each contract.

Windows smoke tests drive the real hook with simulated input and hold effects
open while checking that typing reaches the foreground fixture. They also
observe real pointer movement, overlay rendering, and label dismissal.
Physical typing, pointer feel, actual app behavior, and idle CPU still need
acceptance on a real desktop.
