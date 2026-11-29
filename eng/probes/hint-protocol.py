"""Probe stock Kanata's TCP ordering without injecting physical keyboard input."""

import argparse
from contextlib import ExitStack
import json
from pathlib import Path
import socket
import subprocess
import time
import traceback


def dial(port, process, *, receive_buffer=None):
    deadline = time.monotonic() + 8
    while True:
        sock = socket.socket()
        try:
            if receive_buffer is not None:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, receive_buffer)
            sock.settimeout(3)
            sock.connect(("127.0.0.1", port))
            return sock
        except OSError as error:
            sock.close()
            if not isinstance(error, ConnectionRefusedError) or process.poll() is not None or time.monotonic() >= deadline:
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


def run(exe, work, observe, log_name, *, config=None, debug=True):
    if config is None:
        config = Path(__file__).with_suffix(".kbd")
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    with (work / log_name).open("w", encoding="utf-8") as log:
        with subprocess.Popen(
            [exe, "--cfg", str(config), "--port", f"127.0.0.1:{port}",
             "--nodelay", *(["--debug"] if debug else [])],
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


def capture_loss(port, process, log_path):
    """Force backpressure, then check for a gap in the stock notification stream."""
    def drop_counts():
        log = log_path.read_text(encoding="utf-8", errors="replace")
        return (log.count("could not send push-msg event notification"),
                log.count("could not send event notification"))

    with dial(port, process, receive_buffer=4096) as driver, driver.makefile("rb") as wire:
        assert receive(wire) == layer("base")
        tap(driver, "enter-a")
        assert until(wire, layer("hint-a")) == [layer("hint-a")]
        tap(driver, "ready")
        assert until(wire, token("ready")) == [token("ready")]

        # Artificial load, not a claim about ordinary keyboard traffic.
        for _ in range(300):
            tap(driver, "fill")
            time.sleep(0.012)
            if drop_counts()[0]:
                break
        else:
            raise AssertionError("Failed to saturate Kanata's notification queue")

        # While the observer is stalled, require evidence the transitions
        # executed and were dropped before allowing any reads again.
        push_drops, layer_drops = drop_counts()
        tap(driver, "leave")
        deadline = time.monotonic() + 3
        while drop_counts()[1] < layer_drops + 1:
            assert time.monotonic() < deadline, "Escape did not drop its base notification"
            time.sleep(0.015)
        tap(driver, "enter-a")
        while drop_counts()[1] < layer_drops + 2:
            assert time.monotonic() < deadline, "Reopen did not drop its layer notification"
            time.sleep(0.015)
        assert drop_counts()[0] >= push_drops + 1, "Escape gesture was not dropped"

        driver.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 20)
        driver.settimeout(15)
        filler_count = 0
        while filler_count < 320:
            frame = receive(wire)
            if frame == token("label", "hint-a", "a"):
                break
            message = frame.get("MessagePush", {}).get("message")
            assert message and message[0] == "filler", str(frame)[:160]
            filler_count += 1
            if filler_count == 8:
                tap(driver, "pick-a")
        else:
            raise AssertionError("Did not recover the label on the same connection")
        return {"drained_filler_frames": filler_count, "next_non_filler_frame": frame,
                "dropped_transition_notifications_in_log": drop_counts()[1] - layer_drops,
                "dropped_escape_notification_in_log": True}


if __name__ == "__main__":
    arguments = argparse.ArgumentParser()
    arguments.add_argument("kanata", type=Path)
    arguments.add_argument("output", type=Path)
    args = arguments.parse_args()
    try:
        trace = run(args.kanata, args.output.parent, capture, "kanata.log")
        ready = run(args.kanata, args.output.parent, capture_ready, "kanata-ready.log")
        trace["ready_probe"] = evaluate_ready(ready)
        work = args.output.parent
        loss_config = work / "kanata-backpressure.kbd"
        original = Path(__file__).with_suffix(".kbd").read_text(encoding="utf-8")
        payload = "x" * 65536
        loss_config.write_text(
            original + f'\n(defvirtualkeys fill (push-msg filler "{payload}"))\n',
            encoding="utf-8",
        )
        trace["backpressure_probe"] = run(
            args.kanata, work, lambda port, proc: capture_loss(port, proc, work / "kanata-loss.log"),
            "kanata-loss.log", config=loss_config, debug=False)
    except Exception:
        message = traceback.format_exc().replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error title=Wire assertion::{message}")
        raise
    args.output.write_text(json.dumps(trace, indent=2) + "\n", encoding="utf-8")
    print("::notice title=Kanata wire trace::" + json.dumps(trace, separators=(",", ":")))
