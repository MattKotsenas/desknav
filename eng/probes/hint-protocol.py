"""Probe stock Kanata's TCP ordering without injecting physical keyboard input."""

import argparse
from contextlib import ExitStack
import json
from pathlib import Path
import socket
import subprocess
import time
import traceback


def dial(port, process):
    deadline = time.monotonic() + 8
    while True:
        try:
            return socket.create_connection(("127.0.0.1", port), timeout=3)
        except ConnectionRefusedError:
            if process.poll() is not None or time.monotonic() >= deadline:
                raise
            time.sleep(0.05)


def send(sock, message):
    sock.sendall(json.dumps(message).encode() + b"\n")


def receive(reader):
    frame = json.loads(reader.readline())
    if "Error" in frame:
        raise RuntimeError(f"Kanata rejected a probe command: {frame}")
    return frame


def layer(name):
    return {"LayerChange": {"new": name}}


def token(*words):
    return {"MessagePush": {"message": list(words)}}


def until(reader, expected):
    seen = []
    try:
        for _ in range(8):
            frame = receive(reader)
            seen.append(frame)
            if frame == expected:
                return seen
    except (OSError, ValueError) as error:
        raise AssertionError(f"Waiting for {expected}, received {seen}") from error
    raise AssertionError(f"Expected {expected}, received {seen}")


def tap(driver, name):
    send(driver, {"ActOnFakeKey": {"name": name, "action": "Tap"}})


def run(exe, work, observe, log_name):
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    with (work / log_name).open("w", encoding="utf-8") as log:
        with subprocess.Popen(
            [exe, "--cfg", str(Path(__file__).with_suffix(".kbd")),
             "--port", f"127.0.0.1:{port}", "--nodelay", "--debug"],
            stdout=log, stderr=subprocess.STDOUT,
        ) as process:
            try:
                return observe(port, process)
            finally:
                process.terminate()


def capture(port, process):
    with ExitStack() as stack:
        driver = stack.enter_context(dial(port, process))
        observed = stack.enter_context(dial(port, process))
        control = stack.enter_context(driver.makefile("rb"))
        buffered = stack.enter_context(observed.makefile("rb"))
        assert receive(control) == receive(buffered) == layer("base")
        send(observed, {"RequestCurrentLayerName": {}})
        assert receive(buffered) == {"CurrentLayerName": {"name": "base"}}
        live = []

        for slot in ("hint-a", "hint-b", "hint-a"):
            send(driver, {"ChangeLayer": {"new": slot}})
            live += until(control, layer(slot))
            tap(driver, f"pick-{slot[-1]}")
            live += until(control, token("label", slot, "a"))
            tap(driver, "leave")
            exit_frames = [receive(control), receive(control)]
            assert layer("base") in exit_frames and token("escape") in exit_frames, exit_frames
            live += exit_frames

        # A command sent after Escape simulates arming work that arrived late.
        send(driver, {"ChangeLayer": {"new": "hint-a"}})
        late_arm = until(control, layer("hint-a"))
        live += late_arm
        # The observer has read nothing since base. Read after all three rounds.
        replay = [receive(buffered) for _ in live]
        assert replay == live, (replay, live)
        return {"observed_after_reader_stall": replay, "late_arm": late_arm}


def capture_ready(port, process):
    with dial(port, process) as driver, driver.makefile("rb") as wire:
        assert receive(wire) == layer("base")
        # The probe treats each entry as a newly confirmed map. Both rounds reuse
        # the same Kanata layer and label. Only the driver knows why it sent ready.
        tap(driver, "enter-a")
        trace = until(wire, layer("hint-a"))
        tap(driver, "pick-a")
        trace += until(wire, token("label", "hint-a", "a"))
        tap(driver, "leave")
        exit_frames = [receive(wire), receive(wire)]
        assert layer("base") in exit_frames and token("escape") in exit_frames, exit_frames
        trace += exit_frames
        tap(driver, "enter-a")
        trace += until(wire, layer("hint-a"))

        for _ in range(2):
            # First release the delayed request for A, then send B's request.
            tap(driver, "ready")
            assert (ready := receive(wire)) == token("ready"), ready
            trace.append(ready)
            tap(driver, "pick-a")
            trace += until(wire, token("label", "hint-a", "a"))

        send(driver, {"RequestCurrentLayerName": {}})
        assert receive(wire) == {"CurrentLayerName": {"name": "hint-a"}}
        return trace


def replay_ready(trace, *, overwrite_pending):
    """Minimal consumer experiment, not a proposed production state machine."""
    current = None
    pending = None
    armed = None
    next_round = 0
    label_index = -1
    accepted = []
    requested = []
    for frame in trace:
        if frame == layer("hint-a"):
            next_round += 1
            current = next_round
            if pending is None or overwrite_pending:
                pending = current
                requested.append(current)
        elif frame in (layer("base"), token("escape")):
            current = None
            armed = None
        elif frame == token("ready") and pending is not None:
            if current == pending:
                armed = current
            pending = None
            if current is not None and armed != current:
                pending = current
                requested.append(current)
        elif frame == token("label", "hint-a", "a"):
            label_index += 1
            if current is not None and armed == current:
                accepted.append(label_index)
    return {"requested_rounds": requested, "accepted_label_indices": accepted}


def evaluate_ready(trace):
    optimistic = replay_ready(trace, overwrite_pending=True)
    serialized = replay_ready(trace, overwrite_pending=False)
    # Simulate a missing A notification. B's request is never sent in this case,
    # so the successful trace's second notification cannot occur either.
    without_ready = [frame for frame in trace if frame != token("ready")]
    lost = replay_ready(without_ready, overwrite_pending=False)
    assert optimistic["accepted_label_indices"] == [1, 2], optimistic
    assert serialized == {"requested_rounds": [1, 2], "accepted_label_indices": [2]}, serialized
    assert lost == {"requested_rounds": [1], "accepted_label_indices": []}, lost
    return {"frames": trace, "overwrite_pending": optimistic,
            "serialize": serialized, "lost_ready_replay": lost}


if __name__ == "__main__":
    arguments = argparse.ArgumentParser()
    arguments.add_argument("kanata", type=Path)
    arguments.add_argument("output", type=Path)
    args = arguments.parse_args()
    try:
        trace = run(args.kanata, args.output.parent, capture, "kanata.log")
        ready = run(args.kanata, args.output.parent, capture_ready, "kanata-ready.log")
        trace["ready_probe"] = evaluate_ready(ready)
    except Exception:
        message = traceback.format_exc().replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error title=Wire assertion::{message}")
        raise
    args.output.write_text(json.dumps(trace, indent=2) + "\n", encoding="utf-8")
    print("::notice title=Kanata wire trace::" + json.dumps(trace, separators=(",", ":")))
