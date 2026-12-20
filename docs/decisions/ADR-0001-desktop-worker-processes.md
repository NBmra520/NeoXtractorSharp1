# ADR: Desktop archive and export worker processes

## Context

Opening large archives currently performs path restoration and content scans
inside the desktop process. Export holds the same session and prevents
switching archives. File selection is tied to the visible list.

## Decision

The desktop executable supports a private headless `--archive-worker` mode.
The worker starts without initializing Avalonia. The parent redirects the
child’s standard streams for length-prefixed messages and separate binary
payloads. Worker logs go to standard error. The desktop
uses a remote reader facade; only index/scan metadata and requested preview
or dependency bytes cross the pipe. A worker owns the actual Core reader,
plugins, payload caches and mounted package handles.

Each archive has its own worker. Index snapshots are paged and scans return
metadata in bounded batches; Wwise index replacement remains exclusive.
Each queued export has a separate worker, an immutable open/config snapshot,
entry selections, output options and the necessary mapping replay steps.
For stateful or Wwise archives the export worker replays scans needed by
the original workflow. Ordinary random-access archives skip scan replay.
Before writing files, the worker checks the index version and each selected
row's metadata. The source must remain available and unchanged.

A separate headless `--export-queue-worker` process owns the task queue,
cancellation sources and job state. It runs one export job at a time in an
independent archive worker. The GUI submits immutable recipes and polls
snapshots; extraction, conversion, writes and queue scheduling remain outside
the desktop process. Closing an archive does
not cancel independent tasks. Closing the desktop prompts before cancelling
active work. The first implementation does not persist jobs across restarts
or implement running-task pause/resume.

File check states are independent of list selection, search, and category
filters. Folder checks apply to all descendants, including hidden files.
Check Filtered applies to the current matching result; Clear Checked resets
all checks. Replacing the index resets checks to avoid stale positional IDs.

## Consequences

- No additional runtime executable or plugin copy is needed for distribution.
- Core and CLI project dependencies and format contracts remain unchanged.
- Separate export workers may duplicate path indexes and, for Wwise or
  stateful formats, initial scan work. Scans and exports still compete for
  machine CPU, disk and memory. Existing export jobs and batch budgets apply.
- Manual Wwise mapping uses the worker mapping facade. Desktop extensions
  must not call arbitrary index replacement on the remote reader; index
  replacement is a worker-side mapping operation.
- GUI rows, tree projection, filters, and requested preview bytes still
  occupy desktop memory. Worker processes do not guarantee a particular
  speed or memory improvement without benchmarks.

## Validation

Build the solution on Windows, Linux and macOS; verify worker launch from
normal build and self-contained GUI publish. Open NPK/IDX/WPK packages,
compare indexed names and extraction bytes to CLI, check Wwise expansion
and Cocos dependency reads, cancel during scan and export, enqueue multiple
jobs, change archive and game configuration during a job, verify errors and
worker termination, and toggle file/folder checks across filtering.
