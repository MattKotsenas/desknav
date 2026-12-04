"""Send synthetic OTLP through the sharing config and inspect the forwarded records."""

import contextlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
COLLECTOR = sys.argv[1] if len(sys.argv) > 1 else "otelcol-contrib"
SECRET = "PRIVATE_SENTINEL"
TRACE = "0123456789abcdef0123456789abcdef"
PARENT = "0123456789abcdef"
CHILD = "1111111111111111"
TIMESTAMP = "1796313770932491800"


def attributes(**values):
    types = {str: "stringValue", bool: "boolValue", float: "doubleValue", int: "intValue"}
    return [{"key": key, "value": {types[type(value)]: value}} for key, value in values.items()]


def envelope(signal, scope, records, foreign_record):
    suffix, field = ("Spans", "spans") if signal == "traces" else ("Logs", "logRecords")
    schema = {"schemaUrl": f"urn:{SECRET}"}
    return {f"resource{suffix}": [{
        **schema,
        "resource": {"attributes": attributes(**{"service.name": "desknav", "host.name": SECRET})},
        f"scope{suffix}": [
            {**schema, "scope": {"name": scope, "version": SECRET,
                                 "attributes": attributes(custom=SECRET)}, field: records},
            {"scope": {"name": SECRET}, field: [foreign_record]},
        ],
    }]}


def send(port, signal, payload):
    request = urllib.request.Request(
        f"http://127.0.0.1:{port}/v1/{signal}", json.dumps(payload).encode(),
        {"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(request, timeout=5):
        pass


def ports(count):
    with contextlib.ExitStack() as stack:
        sockets = [stack.enter_context(socket.socket()) for _ in range(count)]
        for sock in sockets:
            sock.bind(("127.0.0.1", 0))
        return [sock.getsockname()[1] for sock in sockets]


@contextlib.contextmanager
def collector(config, log, *options, env=None):
    with log.open("w") as output:
        process = subprocess.Popen(
            [COLLECTOR, "--config", str(config), "--set", "service::telemetry::metrics::level=none", *options],
            stdout=output, stderr=subprocess.STDOUT, env=env,
        )
        try:
            for _ in range(100):
                if process.poll() is not None:
                    break
                if "Everything is ready. Begin running and processing data." in log.read_text():
                    break
                time.sleep(0.05)
            else:
                raise RuntimeError("Collector did not report readiness")
            if process.poll() is not None:
                raise RuntimeError(f"Collector exited: {process.returncode}")
            yield
        except Exception:
            print(log.read_text(), file=sys.stderr)
            raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def verify(ingress, output):
    parent = {"traceId": TRACE, "spanId": PARENT, "name": "desknav.activation",
              "startTimeUnixNano": TIMESTAMP, "endTimeUnixNano": TIMESTAMP}
    child = {**parent, "spanId": CHILD, "parentSpanId": PARENT,
             "name": "desknav.komorebi.command",
             "traceState": f"private={SECRET}", "status": {"code": 2, "message": SECRET},
             "events": [{"name": SECRET, "timeUnixNano": TIMESTAMP}],
             "attributes": attributes(**{"desknav.queue.wait_ms": 0.75, "desknav.action": "focus",
                                         "desknav.phase": SECRET, "window.title": SECRET})}
    linked = {**parent, "spanId": "2222222222222222",
              "links": [{"traceId": TRACE, "spanId": PARENT, "attributes": attributes(custom=SECRET)}]}
    unknown = {**parent, "spanId": "3333333333333333", "name": SECRET}

    def log(name, **fields):
        return {"eventName": name, "timeUnixNano": TIMESTAMP, "severityNumber": 5,
                "severityText": SECRET, "traceId": TRACE, "spanId": CHILD,
                "body": {"stringValue": SECRET}, "attributes": attributes(**fields)}

    key = log("LogKey", Key=65, Down=True, Swallowed=False, ObservedAt=SECRET)
    actor = log("LogActorFailure", Decision="stop_host", Actor=SECRET, ErrorType=SECRET)
    dropped = log("LogDroppedKeys", DroppedCount=42)
    send(ingress, "traces", envelope("traces", "Desknav", [parent, child, linked, unknown], parent))
    send(ingress, "logs", envelope("logs", "Desknav.Diagnostics", [
        key, actor, dropped, log(SECRET), log("LogKey", Down=SECRET),
    ], key))

    for _ in range(100):
        payload = output.read_text().splitlines() if output.exists() else []
        if any('"resourceSpans"' in line for line in payload) and any(
            '"resourceLogs"' in line for line in payload
        ):
            break
        time.sleep(0.05)
    assert SECRET not in "\n".join(payload), "Private sentinel reached the downstream receiver"
    spans, logs = [], []
    for line in payload:
        batch = json.loads(line)
        for resource in batch.get("resourceSpans", []):
            for scope in resource["scopeSpans"]:
                spans.extend(scope["spans"])
        for resource in batch.get("resourceLogs", []):
            for scope in resource["scopeLogs"]:
                logs.extend(scope["logRecords"])
    assert len(spans) == 2, spans
    by_id = {span["spanId"]: span for span in spans}
    assert all(by_id[PARENT].get(key) == value for key, value in parent.items()), spans
    assert by_id[CHILD]["parentSpanId"] == PARENT and by_id[CHILD]["traceId"] == TRACE, spans
    assert by_id[CHILD]["status"]["code"] == 2, spans
    assert by_id[CHILD]["attributes"] == attributes(**{
        "desknav.queue.wait_ms": 0.75, "desknav.action": "focus",
    }), spans
    assert not any(span.get("links") or span.get("events") for span in spans), spans
    expected = [
        ("LogKey", "Keyboard event", attributes(Down=True, Swallowed=False)),
        ("LogActorFailure", "Actor supervision", attributes(Decision="stop_host")),
        ("LogDroppedKeys", "Input capture dropped records",
         [{"key": "DroppedCount", "value": {"intValue": "42"}}]),
        ("LogKey", "Keyboard event", []),
    ]
    actual = [(log["eventName"], log["body"]["stringValue"], log.get("attributes", [])) for log in logs]
    assert len(actual) == len(expected) and all(record in actual for record in expected), logs
    assert all((log["traceId"], log["spanId"], log["timeUnixNano"], log["severityNumber"])
               == (TRACE, CHILD, TIMESTAMP, 5) for log in logs), logs


ingress, grpc, downstream = ports(3)
with tempfile.TemporaryDirectory() as directory:
    directory = Path(directory)
    output = directory / "received.jsonl"
    receiver = directory / "receiver.yaml"
    receiver.write_text(f"""
receivers:
  otlp:
    protocols:
      http:
        endpoint: 127.0.0.1:{downstream}
exporters:
  file:
    path: {output}
service:
  pipelines:
    traces: {{receivers: [otlp], exporters: [file]}}
    logs: {{receivers: [otlp], exporters: [file]}}
""")
    with collector(receiver, directory / "receiver.log"), collector(
        ROOT / "eng/diagnostics/collector-share.yaml", directory / "sharing.log",
        "--set", f"receivers::otlp::protocols::grpc::endpoint=127.0.0.1:{grpc}",
        "--set", f"receivers::otlp::protocols::http::endpoint=127.0.0.1:{ingress}",
        env={**os.environ, "DESKNAV_SHARE_OTLP_ENDPOINT": f"http://127.0.0.1:{downstream}"},
    ):
        verify(ingress, output)
print("Shared spans and logs retain correlation and exclude private fields.")
