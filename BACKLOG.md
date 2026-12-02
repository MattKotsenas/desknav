# Backlog

This file records future work in priority order. Delete an item when its
outcome is complete. [ARCHITECTURE.md](ARCHITECTURE.md) remains the source of
truth for system shape.

## Reassess window reacquisition after cutover

Check whether `Caps → a → r` still solves a recurring problem. If it does,
compare ordinary activation with the legacy Alt tap and temporary input-thread
attachment on the windows that need reacquiring, including minimized windows.
Remove the workaround if ordinary activation covers those cases. If Komorebi
adds a manage-by-handle command, check whether the sweep can stop changing
focus altogether.

## Refine hint readability after daily use

Evaluate badge typography, padding, placement, and DPI scaling with
screenshots from representative apps and display layouts. Keep the fixed
round and move-only selection unless trial evidence calls for a change.

## Exercise runtime recovery on Windows

Cover restart, connection loss, and ambiguous external outcomes without
replaying one-shot actions. Include typing while a boundary is unavailable,
and verify that obsolete discovery and overlay work cannot displace a newer
round. Extend the automated fixtures where they can observe the outcome.

## Publish a dogfoodable artifact

Produce a deterministic, versioned artifact whose contents can be verified
against tested source. The deployment consumer owns process exclusion and
cutover. Verify startup, restart, and rollback between distinct artifacts.
Check that no competing input provider or earlier Desknav process is running,
then verify ordinary typing, Komorebi shortcuts, pointer controls, and hint
selection on the deployed artifact.
