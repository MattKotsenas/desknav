# Architecture

Desknav provides keyboard-first Windows desktop navigation. It keeps each
input path, state transition, and recovery action small enough to understand
and test without loading the whole desktop stack into memory.

This document defines the durable system shape. See [BACKLOG.md](BACKLOG.md)
for implementation work.

The Kanata path described below is still the default. The opt-in SharpHook
path is described separately under [Windows keyboard hook](#windows-keyboard-hook).

## Windows keyboard hook

On the opt-in path, one hook thread owns keyboard mode and the disposition of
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
Keyboard shortcuts and desktop rules use the same cancellable Komorebi CLI
client; an effect already delivered to Komorebi cannot be recalled.

The Windows hook publishes only changes in window-mode activity to a border
worker. It coalesces changes, checks the reported colours, and reapplies them
after Komorebi resumes. It attempts to restore the legacy colours on orderly
shutdown; Komorebi ignores colour changes while paused. `KomorebiWindowRules`
routes named-pipe notifications to the Teams placement and Serena dismissal
rules, and refreshes the border when Komorebi resumes. Neither worker owns
keyboard state, and neither runs on the default Kanata path.

In pointer mode, the hook publishes the latest held controls to a pointer
worker. Release, mode exit, and hint entry clear controls before the next
tick reads them. An OS event already in flight can still finish. The worker
uses a timer only while movement or scrolling is held and does not wait for
Komorebi. Clicks, initial wheel notches, and confirmed hint points run in
order on the same worker.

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

A physical gesture whose Windows effect is fully determined by the gesture
takes a direct path through Kanata. Held pointer movement, wheel input, and
physical button taps do not wait for control-plane routing.

### Gesture recognition and command meaning have separate owners

Kanata decides which physical gesture occurred, including tap, hold,
double-tap, chord, and layer behavior. While command input is delegated, it
forwards the recognized gesture to the control plane. The control plane
decides what that gesture means in the current navigation and desktop
context.

### Workflows and boundaries each have one owner

One local control-plane coordinator owns the logical navigation workflow. The
target-discovery, overlay, one-shot-action, keyboard-layer, and Komorebi
boundaries each have one owner. The coordinator creates and supervises the
target-discovery owner.

When Kanata is in passthrough, control-plane and boundary work never delays
ordinary keyboard input. Unfinished work may delay only a later operation
that conflicts on the same boundary. A boundary owner may cancel, overlap,
queue, or fence its own work; it does not infer which workflow supersedes
another.

### Facts fan out and commands have one recipient

A committed state change may be published when several components
intentionally react to the same fact. A request to perform work is directed
to the one owner of that boundary. Publishing a fact does not transfer
workflow ownership to its subscribers.

### External state is reconciled

Komorebi, UI Automation, Kanata, and the Windows desktop remain authoritative
for their observable state. Desknav reads that state after failures, restarts,
and contradictory events instead of extending an invalid in-memory
assumption.

Desired state carries a newer-wins revision. Boundary owners serialize or
coalesce their effects and reconcile after completion so an older operation
cannot define the current state after a newer one. A newer user mode
supersedes an older keyboard-layer request.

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

### Kanata

On the default path, Kanata is the only keyboard hook. It owns layers, continuous pointer
movement, wheel input, physical button taps, and physical gesture timing.
No other Desknav component acquires raw physical input or polls key, button, or
device state. The control plane accepts physical-gesture ingress only through
Kanata's newline-delimited JSON TCP protocol. Passthrough gestures produce no
control-plane-observable event.

Kanata uses `base` for ordinary input, `command` for delegated gesture tokens,
and `pointer` for direct held movement and wheel input. Prefixes, target
selection, and one-shot or sticky lifetime are not Kanata layers. While input
is delegated, stock Kanata reports actual layer changes and config-authored
gesture tokens over its newline-delimited JSON TCP protocol. Gesture tokens
report configuration-recognized input for coordinator interpretation.

### Kanata TCP ingress

The TCP ingress owns the loopback socket and newline framing. It assigns a
connection lifetime and strictly increasing frame sequence to each frame read
from that socket. It does not interpret semantic meaning.

### Local Kanata actor

The local Kanata actor owns the keyboard-layer boundary. It accepts only the
current connection's increasing frames and emits layer and gesture
observations to the coordinator. It is the sole recipient of keyboard-layer
commands, but it does not activate label input while no capture-safe binding
exists. A capture-safe binding proves that each accepted label gesture was
captured while its exact presentation revision was the current confirmed
target map. A newer presentation, mode exit, or disconnect invalidates the
binding. The actor does not own observed-mode presentation.

### Control plane

The control plane owns focus-context routing, navigation workflow state,
outcomes, and desired external state. One local coordinator serializes
workflow decisions. It owns command-prefix progress and one-shot or sticky
semantic lifetime. It rejects obsolete input and results before they can affect
the current workflow. A gesture token's context establishes its input grammar;
prefix recognition does not require a matching layer observation.

The coordinator allocates a workflow generation whenever it starts a logical
navigation workflow. That coordinator-local identity scopes workflow state.
Boundary request and operation identities map results back to a workflow
generation but do not substitute for it.

### Desknav application

`Desknav.App` is the outer composition root. Microsoft Generic Host owns the
application lifetime and runs Kanata ingress as a background service.
Akka.Hosting owns the actor system and creates one runtime guardian, which
owns the local Kanata actor, control-plane coordinator, target-discovery
owner, and overlay owner. Dependency injection supplies the configured
loopback endpoint from validated host configuration, TCP parser and ingress,
Windows UI Automation discovery, WPF dispatcher, and overlay renderer.

Clean Kanata ingress completion requests host shutdown. Unexpected ingress or
critical actor failure records the host's first fatal runtime outcome and
requests the same shutdown path. Generic Host requests ingress shutdown before
Akka.Hosting runs coordinated actor-system shutdown, which terminates the actor
tree through Akka's lifecycle. Resource-owning actors initiate cancellation and
release of outstanding work from `PostStop` and log eventual cleanup failure.
The Host does not wait for that asynchronous cleanup or make its result part of
the process exit code. Managed cleanup is best effort and is not a
hard-process-termination guarantee.

Actor restart is not a recovery policy by itself. The current runtime treats
unexpected actor failure or permanent critical-child loss as fatal until that
actor has an explicit reconstruction contract for connection identity,
presentation ordering, outstanding work, and external resources. Expected UI
Automation inability remains a typed discovery failure rather than a process
failure. Later runtime recovery work is tracked in the backlog.

The application can display the current discovered target map, but it does not
accept label input until the local Kanata actor can establish the
[capture-safe binding](#local-kanata-actor).

### Desknav UI

Desknav UI hosts presentation and one-shot-action boundaries. Its overlay
owner atomically replaces older presentation with the current labeled scene.
Visible scenes and hidden overlay state share one newer-wins presentation
revision. The owner confirms the revision it makes active; completion of older
render or cleanup work cannot replace newer desired state. Discovery
generations advance past intervening presentation revisions.
Framework-neutral overlay ownership and revision policy live in
`Desknav.UI.Core`. `Desknav.UI.Wpf` owns the WPF dispatcher and creates one
overlay window per physical monitor. Preparing a visible scene snapshots the
monitor topology. Activating it replaces every monitor surface in one
dispatcher operation. Dedicated physical geometry types remain distinct from
WPF device-independent geometry until `MonitorProjection` converts a target
into monitor-local coordinates. CsWin32 supplies the native Windows handles
and API signatures at that boundary.
Desknav UI's one-shot-action owner serializes explicitly requested point, UIA
activation, or foreground coordinate-activation operations. Neither boundary
captures the keyboard or owns the navigation workflow.

### Komorebi

Komorebi is an external window manager. Desknav requests defined window
effects through one Komorebi owner. That owner serializes effects, observes
Komorebi state, and reconciles external state to the latest desired-state
revision accepted from the coordinator after completion, reconnect, and
restart. It reports observations and operation outcomes to the coordinator,
which alone decides their workflow meaning.

### UI Automation

UI Automation is an external Windows interface for observing and acting on
accessible desktop elements. The target-discovery owner schedules and cancels
read-only UIA work, reports snapshots with their request identity, and never
sends discovery results directly to presentation. Explicit UIA actions belong
to the one-shot-action owner and carry an operation identity.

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

### Continuous physical input

Physical movement, wheel, and button input flows from the keyboard through
Kanata to Windows. Its lifetime is the physical key state.

### Target-selection workflow

The coordinator directs boundary work from its current workflow state. The
diagram covers the capture-safe ingress-to-presentation portion.
[TCP ingress](#kanata-tcp-ingress) is transport plumbing and is omitted from
the lifelines.

```mermaid
sequenceDiagram
    participant K as External Kanata
    participant KA as Local Kanata actor
    participant C as Control plane
    participant D as Target discovery owner
    participant O as Overlay owner

    K-->>KA: Layer-change frame: command via TCP ingress
    KA-->>C: Observed keyboard layer
    K-->>KA: Command Space token via TCP ingress
    KA-->>C: Gesture observed (command, Space)
    C->>C: Pointer prefix active
    K-->>KA: Layer-change frame: pointer via TCP ingress
    KA-->>C: Observed keyboard layer
    K-->>KA: Pointer F token via TCP ingress
    KA-->>C: Gesture observed (pointer, F)
    C->>C: Recognize pointer target command
    C->>D: Discover targets (request ID)
    K-->>KA: Layer-change frame: command via TCP ingress
    KA-->>C: Observed keyboard layer
    D-->>C: Target snapshot (request ID)
    C->>O: Present labeled scene (presentation revision)
    O-->>C: Scene active (presentation revision)
```

Escape changes external Kanata to `base` locally and emits a cancellation
gesture independently of the control plane. The coordinator ends its current
command session when it observes either fact.

A received `command` layer observation resets any incomplete pointer prefix
without invalidating active discovery. When a new pointer-target command
completes, the coordinator allocates a target-discovery request ID, makes any
prior discovery obsolete, sends its cancellation before the new request, and
does not wait for cancellation completion. Command-session exit makes active
discovery obsolete and dispatches its cancellation.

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
surface for that revision is rendered, label activation follows the
[capture-safe input contract](#local-kanata-actor). A stale scene must never
select from a newer one.

Overlay, Komorebi, and other cleanup follow command-mode exit independently.
A later workflow may begin while old cleanup remains in flight; boundary
owners keep the newer desired state authoritative.

### Identity and ordering

Each protocol owns typed identities for its lifetime and ordering. Workflow
generations, request and operation identities, desired-state revisions, and
process and connection lifetimes are not interchangeable. Each logical state
has one writer, and each boundary rejects stale work using its protocol's
identities.

Cross-process messages identify the sender process lifetime, connection
lifetime, and a monotonic connection-local sequence when transport order
matters. A transport sequence restarts only with a new connection identity and
never identifies semantic work. Boundary owners reject prior-lifetime and
out-of-order messages before semantic identities are evaluated.

Stock Kanata does not provide a process lifetime or transport sequence. The
[Kanata TCP ingress](#kanata-tcp-ingress) supplies receive-side connection and
sequence identities. Those identities order received frames but cannot prove
that external Kanata emitted every notification. A disconnect invalidates the
observed mode; reconnect begins with unknown mode until external Kanata reports
its current layer.

## Failure and recovery

Boundary owners translate expected timeouts, refusals, disconnects, and
restarts of Kanata, UI Automation, Desknav UI, or Komorebi into observations
and operation outcomes. The coordinator handles their workflow meaning. Each
expected failure has an explicit outcome and recovery path.

A refusal, or a cancellation confirmed before dispatch, is known not to have
produced its requested effect. If a one-shot operation may have occurred but
its result is lost, its outcome is unknown.

Retry policy belongs to the operation. Read-only work and current desired
state may be repeated. A dispatched one-shot action whose outcome is unknown
is never redispatched. Reconciliation of current desired state is not a replay
of that action.

The one-shot-action owner fences ambiguous or still-running work before
accepting a conflicting operation. Its operation policy has a bounded recovery
path: establish a safe fence and dispatch the conflict, or explicitly refuse
it. Other boundary owners retain the latest desired-state revision accepted
from the coordinator and reconcile external state to that replica after
completion, cancellation, reconnect, and restart. They do not author desired
state.

An unexpected failure of ingress, the coordinator, or a boundary owner stops
the application through Generic Host. The runtime guardian owns critical
actor supervision and fatal actor policy. Restarting must reconcile observable
state and must not replay an ambiguous one-shot operation.

## Verification

Verification exercises message ordering and the observable desktop result at
the lowest boundary that can prove each contract.

Ordinary-key passthrough acceptance holds conflicting boundary work unfinished
and requires delivery within the VM latency bound established by direct
Kanata-to-Windows passthrough. Artifact inspection proves ordinary passthrough
mappings do not route through the control plane, and VM acceptance proves
delivery while control-plane IPC is unavailable.

Hardware input, live desktop state, UI Automation, and visual overlays require
acceptance testing in an isolated Windows VM because simulators cannot prove
those effects and the tests can take control of the keyboard or pointer.
