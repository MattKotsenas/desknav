# Desknav diagnostics

## Capture a trace

Start an OTLP receiver first. To view traces locally with the
[standalone Aspire Dashboard](https://aspire.dev/dashboard/standalone/), run:

```powershell
docker run --rm -it -p 127.0.0.1:18888:18888 -p 127.0.0.1:4317:18889 mcr.microsoft.com/aspire/dashboard:latest
```

Open the dashboard URL printed by the container. The dashboard UI uses port
18888; Desknav sends OTLP/gRPC to localhost port 4317 by default. Both ports are bound
to loopback in this example. Docker and Aspire are optional: you can point
Desknav at another receiver with the
[standard OTLP exporter environment variables](https://opentelemetry.io/docs/languages/sdk-configuration/otlp-exporter/).

Stop any running Desknav instance, leave Komorebi running, and launch from
the repository:

> [!WARNING]
> **The OTLP receiver may receive secrets.** Debug captures include raw key
> codes that can reveal what you typed. Send captures to a receiver you trust.

```powershell
dotnet run --project src\Desknav.App -- --trace
```

Reproduce a slow hint or shortcut, then stop with Ctrl+C. In the dashboard,
look for the `desknav` service under **Traces** and look for key events under
**Structured logs**. Key events during an activation carry that trace ID.
The key log can also show typing that did not start an activation. If the
dashboard is empty, check that you started Desknav with `--trace`, that
the receiver is running, and that the OTLP endpoint and protocol agree.
Desknav does not need a receiver for ordinary use. Without `--trace`, it
does not export telemetry. With `--trace`, OTLP exports host logs according
to the configured logging filters. Those logs can include exception details.
Key records use the
`Desknav.App.SharpHookKeyboardService` category at Debug level. Desknav
enables these records for OTLP when no logging rule covers that category.
For a spans-only capture, set
`Logging__OpenTelemetry__LogLevel__Default=None`. Other providers keep
their filters.

### Read the timeline

Each activation starts when Caps enters command mode and ends when the
keyboard returns to typing. Escape can end an activation without running
any effect. An activation's duration includes the time you spent choosing;
check its child spans for time spent doing work. A one-shot effect can
finish after its activation ends.

- For **hints**, expand the hint round to see discovery, overlay preparation
  and application, and the pointer move. Overlay application measures the
  renderer operation; pixels can reach the screen later.
- For a **window shortcut**, compare the command span's
  `desknav.queue.wait_ms` with the child Komorebi call. Socket EOF
  sequences calls. Check the desktop separately to confirm the effect.
- For a **Rex shortcut**, compare the queue wait on `desknav.rex.route` and
  `desknav.rex.command` with the `desknav.rex.client_lookup` and
  `desknav.rex.action` spans. The action span measures the CLI round trip,
  not the start of Rex's on-screen animation.

### Send scrubbed diagnostics to a shared receiver

Run the OpenTelemetry Collector locally and send Desknav's raw capture to
it. The Collector forwards known spans and logs to a shared OTLP/HTTP
receiver. It keeps timings, trace and span IDs, and selected diagnostic
fields. A key observation keeps the down/up and swallowed flags; the
Collector removes the key code. It also removes raw log bodies, exception
text, and resource and scope attributes other than the service name. It
drops span events and skips spans with links.

The Collector receives the raw capture on `127.0.0.1:4317`. Use this
configuration only for Desknav captures. Other producers may include
fields the example leaves untouched, such as OTLP resource entity
references. Timing and command names can still reveal what you were
doing. Check the output at a private receiver before forwarding to a
shared receiver.

Download and extract the Windows build of
[Collector Contrib 0.166.0](https://github.com/open-telemetry/opentelemetry-collector-releases/releases/tag/v0.166.0)
and put `otelcol-contrib.exe` on your PATH. Stop any raw receiver using
port 4317. In PowerShell, from the repository root, start the Collector:

```powershell
$env:DESKNAV_SHARE_OTLP_ENDPOINT = Read-Host 'Shared OTLP/HTTP base URL'
otelcol-contrib.exe --config eng/diagnostics/collector-share.yaml
```

Use the receiver's base URL; the exporter appends `/v1/traces` and
`/v1/logs`. For a remote receiver, supply an HTTPS URL and configure any
required authentication under `exporters.otlp_http` in the Collector
config. The example leaves destination and credentials up to you.

In a second PowerShell window, point Desknav at the local Collector:

```powershell
$env:OTEL_EXPORTER_OTLP_ENDPOINT = 'http://127.0.0.1:4317'
$env:OTEL_EXPORTER_OTLP_PROTOCOL = 'grpc'
dotnet run --project src\Desknav.App -- --trace
```

Reproduce the interaction, stop Desknav with Ctrl+C, and check for the
`desknav` traces and correlated logs at the shared receiver. Then stop the
Collector.

## Instrument a change

Use the existing `Desknav` activity source. Pick the signal that answers the
question:

- **Span:** time an operation or a stage you might diagnose separately. Use a
  stable name, such as `desknav.hints.discover`. Use attributes for details
  such as the resolved action or outcome.
- **Activity event:** mark an instant that explains what happened within a span.
- **Structured log:** record an observation useful on its own, such as a
  swallowed key or a decision to stop the host. Use the debug capture for
  selected observations. Leave window titles and UI text out of captures.
- **Metric:** add one if you need to answer an aggregate question repeatedly.
  Reuse the owning component's meter and choose dimensions with few
  possible values. Keep keys, handles, and request IDs out of dimensions.
  Desknav's debug capture currently needs no meter.

The debug actor graph carries context and enqueue time in its local mailbox.
Keep sending ordinary actor messages; instrument the operations you need
to diagnose. Both the mailbox and the receive hook
participate: the queue stores the original envelope with metadata, and the
receive hook restores the matching context for the handler. Treat detached
work separately: a scheduler timeout does not inherit the operation's
context automatically. Save the operation's context when scheduling the
timeout. Restore that context before recording the timeout. Sends buffered by
Akka before a top-level actor starts can also miss correlation because the
buffer sits in front of the local mailbox.

Record what happened: cancellation is distinct from a timeout, and the
supervision log records the decision to stop the host. Check shutdown
separately. Keep rendering and actor work off the keyboard hook. The hook
logs key observations after deciding whether to swallow the key. The OTLP
batch processor exports them in the background and drops incoming records
when its queue fills. Providers enabled for these records run on the hook
thread until their log calls return.

For API details see [.NET distributed tracing](https://learn.microsoft.com/dotnet/core/diagnostics/distributed-tracing-instrumentation-walkthroughs),
[.NET metrics instrumentation](https://learn.microsoft.com/dotnet/core/diagnostics/metrics-instrumentation),
and [OpenTelemetry semantic conventions](https://opentelemetry.io/docs/specs/semconv/).
