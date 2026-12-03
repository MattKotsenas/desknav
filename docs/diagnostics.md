# Desknav diagnostics

## Capture a trace

Start an OTLP receiver first. To view traces locally with the
[standalone Aspire Dashboard](https://aspire.dev/dashboard/standalone/), run:

```powershell
docker run --rm -it -p 127.0.0.1:18888:18888 -p 127.0.0.1:4317:18889 mcr.microsoft.com/dotnet/aspire-dashboard:latest
```

Open the dashboard URL printed by the container. The dashboard UI uses port
18888; Desknav sends OTLP/gRPC to localhost port 4317 by default. Both ports are bound
to loopback in this example. Docker and Aspire are optional: you can point
Desknav at another receiver with the
[standard OTLP exporter environment variables](https://opentelemetry.io/docs/languages/sdk-configuration/otlp-exporter/).

Stop any running Desknav instance, leave Komorebi running, and launch from
the repository:

> [!WARNING]
> **Debug capture exports raw key codes.** They can reveal what you typed,
> including secrets. Reproduce the problem, stop Desknav, and review the
> capture before sharing it. Desknav does not export window titles or UI text.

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
does not export telemetry.

### Read the timeline

Each activation starts when Caps enters command mode and ends when the
keyboard returns to typing. Escape can end an activation without running
any effect. An activation's duration includes the time you spent choosing;
check its child spans for time spent doing work. A one-shot effect can
finish after its activation ends.

- For **hints**, expand the hint round to see discovery, overlay preparation
  and application, and pointer output. Selection moves the pointer but does not click.
  Overlay application describes the renderer operation, not when pixels
  reached the screen.
- For a **window shortcut**, compare the command span's
  `desknav.queue.wait_ms` with the child Komorebi call. Socket EOF
  sequences calls; it does not confirm that a desktop effect happened.

## Instrument a change

Use the existing `Desknav` activity source. Pick the signal that answers the
question:

- **Span:** time an operation or a stage you might diagnose separately. Use a
  stable name, such as `desknav.hints.discover`. Use attributes for details
  such as the resolved action or outcome, not variable text in the name.
- **Activity event:** mark an instant that explains a span. Don't add an event
  to repeat the start, duration, or outcome.
- **Structured log:** record an observation useful on its own, such as a
  swallowed key or a decision to stop the host. Use the debug capture for
  deliberate telemetry; don't export all application logs. Don't add window
  titles or UI text to the capture.
- **Metric:** add one if you need to answer an aggregate question repeatedly.
  Reuse the owning component's meter; don't create one per operation or use
  keys, handles, or request IDs as dimensions. Desknav's debug capture
  currently needs no meter.

The debug actor graph carries context and enqueue time in its local mailbox.
Keep sending ordinary actor messages: don't pass trace IDs as domain data
or emit a span for every delivery. Both the mailbox and the receive hook
participate: the queue stores the original envelope with metadata, and the
receive hook restores the matching context for the handler. Treat detached
work separately: a scheduler timeout does not inherit the operation's
context automatically. Use the context of the operation that actually
timed out, not whichever handler happened to run last. Sends buffered by
Akka before a top-level actor starts can also miss correlation because the
buffer sits in front of the local mailbox.

Record what happened: cancellation is distinct from a timeout, and the
supervision decision to stop the host is not confirmation that shutdown
finished. Keep rendering, actors, and export out of the hook's synchronous
input decision. Capture only the minimum information needed on that path
and do not wait for the exporter.

For API details see [.NET distributed tracing](https://learn.microsoft.com/dotnet/core/diagnostics/distributed-tracing-instrumentation-walkthroughs),
[.NET metrics instrumentation](https://learn.microsoft.com/dotnet/core/diagnostics/metrics-instrumentation),
and [OpenTelemetry semantic conventions](https://opentelemetry.io/docs/specs/semconv/).
