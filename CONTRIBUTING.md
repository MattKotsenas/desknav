# Contributing

Read [ARCHITECTURE.md](ARCHITECTURE.md) before changing a system boundary.

## Where decisions live

Track planned work in [GitHub Issues](https://github.com/MattKotsenas/desknav/issues),
not in a separate roadmap. Describe the problem, desired outcome, and how to
verify it. Keep evidence, alternatives, open questions, and tentative decisions
in the issue. Update the issue description when the intended outcome or
our understanding of the problem changes.

Use the pull request to explain the chosen approach and show how you verified
it. Update lasting guidance in that same change:

- Keep system principles, ownership, dependency direction, action semantics,
  and recovery guarantees in [ARCHITECTURE.md](ARCHITECTURE.md).
- Keep contributor practices here and operating instructions in the README
  or the relevant guide.
- Encode enforceable rules in types, analyzers, or tests so a future change
  can't silently break them.

## Making changes

Use `dotnet` commands to add, remove, or update NuGet packages.

When a change replaces a production mechanism, remove the superseded
mechanism or keep it behind an explicit feature flag.

## Pull requests

Each pull request contains exactly one logical idea. Its description states:

1. The user-visible outcome, if any.
2. Why the change matters and why it has this shape.
3. The evidence that the issue is fixed, preferably an automated test.

Every change in the pull request must be necessary and sufficient for that
single idea.

A pull request that intentionally changes rendered UI includes a screenshot in
its description. Show before and after when changing existing UI; show the
result when introducing new UI.

## Diagnostics

Follow [Desknav diagnostics](docs/diagnostics.md#instrument-a-change) when
adding spans, logs, or metrics.

## Verification

Run the repository verification for code or configuration changes:

```powershell
dotnet run --project eng\build.csproj
```

Verification writes a TRX report in each test project's
`artifacts/bin/<project>/release/TestResults/` directory.
In GitHub Actions, open the job summary for test counts and failure details.
Download the `artifacts` bundle for full reports and build outputs.
CI uploads `artifacts/` except for the intermediate `obj/` directory.

For documentation-only changes, inspect links and rendered Markdown.

### Interactive Windows smoke tests

Run these tests in an isolated, logged-in Windows session. They bring a
fixture window to the foreground and send keystrokes to it. Close competing
input tools and leave the session unlocked and undisturbed for the run.

```powershell
dotnet run --project eng/build.csproj -- --target=DesktopSmoke
```

Use `[DesktopFact]` in `Desknav.App.Tests` for tests that drive the desktop.
This marks them explicit and puts them in the suite that Cake runs serially.
Regular repository verification does not run these tests. Windows CI opts in
after the standard suite and reuses its build.

The keyboard and overlay smoke tests start the real Desknav host without
keyboard configuration. They send simulated keystrokes to a fixture through
the real hook and observe typing, cursor position, and on-screen labels. They
do not measure physical keyboard input, pixel-perfect rendering, or
production performance. Start with the failed assertion in the Actions
summary or in `artifacts/test-results/desktop-smoke/`. The hint tests write
their screenshot filenames to test output. The PNGs sit next to the desktop
TRX in the same artifact bundle.
