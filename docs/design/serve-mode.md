# Design note: warm rescans with `cqrslens --serve` (Phase 5, item 1)

Status: accepted, December 2026.

## Problem

The VS Code extension starts a new `cqrslens` process for every scan. Each run pays .NET startup and JIT, re-reads and
re-parses every source file, and redoes every phase. Measured cold one-shot runs (text mode, this box): jt-clean 1.2 s,
eShop 2.3 s, ABP 10.2 s. A rescan after one saved file should not cost that.

## What already exists

`Analyzer` keeps an in-process cache (`AnalysisWorkspaceCache`, property-tested in `AnalysisCacheSoundnessPropertyTests`):

- **Whole-result cache.** Keyed on root, scanner and every analysis option that changes output (markers, include/exclude, project
  scope, layer overrides, rule severities, custom rules, metric thresholds). Reused only when a stat walk of the tracked inputs
  matches: the same paths, sizes and write times.
- **Per-file parse reuse.** When the result cache misses, files whose size and write time are unchanged reuse their earlier parse.
  Only the changed files are read and parsed again; the whole-program phases always rerun.
- **Content hashes for racy writes.** A file written within 2 s of the stat walk is also identified by its SHA-256, so a
  same-size edit inside one timestamp tick is still noticed. This is the rule git uses for its index. Hashing every file on
  every rescan would re-read the whole tree (about 1 s on ABP) and erase most of the gain.

A one-shot process throws this cache away when it exits. The MCP server keeps it, but cannot serve the extension: it handles one
message at a time, has no cancellation, and returns agent-sized answers rather than the report.

## Options

| Option | Verdict |
|---|---|
| Add concurrency and `notifications/cancelled` to the MCP server, plus a report tool | Rejected. It changes the agent-facing contract (the catalog is counted in docs and tests) for a client that is not an agent, and the MCP tools do not produce the CLI's outputs, so the extension would get a second, divergent code path. |
| Persist the parse cache to disk for one-shot runs | Rejected for now. It needs a versioned on-disk format for the parse model and corruption handling, and it still pays startup and JIT on every run. |
| **A dedicated `--serve` mode that runs ordinary CLI invocations in one long-lived process** | **Chosen.** |

## `cqrslens --serve`

Line-delimited JSON-RPC 2.0 over stdin/stdout: one JSON object per line, UTF-8.

| Method | Params | Result |
|---|---|---|
| `initialize` | none | `{ "protocol": 1, "version": "<tool version>", "methods": [...] }` |
| `run` | `{ "args": ["<path>", "--format", "json", "-o", "<file>", ...], "overlays"?: { "<abs path>": "<buffer text>" } }` | `{ "exitCode", "stdout", "stderr", "elapsedMs" }` |
| `$/cancelRequest` | `{ "id": <request id> }` | notification; the cancelled request answers with error `-32800` |
| `shutdown` | none | `null`; the process then exits. It also exits when stdin closes. |

`initialize` also returns `capabilities: { "overlays": true }` (added in P6, additive to protocol 1): `run` then accepts unsaved
editor buffers, see [unsaved-buffers.md](unsaved-buffers.md).

`run` takes exactly the arguments a one-shot invocation takes and executes them through `CliRunner.Run` with captured writers.
That makes parity with the one-shot path true by construction: the same parser, the same commands, the same report writers. Only
the in-process cache differs, and the invalidation tests compare warm output with a cache-disabled scan byte for byte.
`--mcp`, `--serve`, `--help` and `--version` are rejected inside `run`. `run` reports no cache status: whether a scan was warm
is visible in `elapsedMs` and is not part of the contract.

### Concurrency and cancellation

- The reader loop never blocks on work. Each `run` is queued, and runs execute one at a time (the analyzer's static caches are
  not designed for concurrent scans of one root). `$/cancelRequest`, `initialize` and `shutdown` are answered immediately, even
  while a scan runs.
- Cancellation is cooperative and real. `CliRunner.Run` gains a `CancellationToken`, which flows through `PreparedScan` into
  `AnalysisOptions.CancellationToken`. The analyzer checks it at every phase boundary and inside the parallel read and parse
  loops. A cancelled run stores nothing in the cache. A queued run that is cancelled never starts. Latency is at most one
  phase; the longest phase measured on ABP is under 2 s.
- Process stdout is the protocol channel. While serving, `Console.Out` is redirected to stderr, so stray console writes cannot
  corrupt the stream.

### Invalidation

The stat walk tracks `.cs`, `.razor`, `.cshtml`, `.csproj`, `.props`, `.targets`, the `Directory.*` build files up the tree and,
new in this phase, `.sln`, `.slnx`, `.slnf` and `.cqrslens.json`/`cqrslens.json`. An added, deleted, renamed or edited input changes the
walk, so the result cache misses. Configuration also enters the key through the options derived from it.

Per-file parse reuse also has to notice project-level changes that alter how an unchanged file is parsed. A file's parse depends
on its project's preprocessor symbols (`DefineConstants`, target frameworks), so reuse now also requires the same symbol set.
The tests below found this gap.

### Tests

The invalidation tests drive the server in-process and compare every warm answer with a cache-disabled cold scan, byte for byte:

- an edited handler, including a same-size edit with the write time restored
- an added file and a deleted file
- a csproj change (a `DefineConstants` edit that switches an `#if` block)
- a `.cqrslens.json` change (a rule severity and a metric threshold)

Protocol tests cover cancelling a running scan and a queued one, answers while a scan runs, the rejected arguments, and malformed
input.

## Extension

- A server client starts `cqrslens --serve` on the first scan and reuses it. If the CLI does not know `--serve` (an older
  version exits with a usage error), or the server crashes or breaks the protocol, the extension falls back to the one-shot path
  and logs why. The one-shot path is unchanged.
- Cancel sends `$/cancelRequest`. If no answer arrives within 5 s, the client kills the server and the next scan starts a new one.
- Rescan on save: after a first scan, saving a tracked file (`.cs`, `.csproj`, `.props`, `.targets`, `.sln`/`.slnx`/`.slnf`,
  `.cqrslens.json`) under the scanned root schedules a rescan, debounced (`noctua.rescanOnSaveDelayMs`, default 600 ms). A save
  during a scan cancels it and starts again, so the latest state wins. `noctua.rescanOnSave` turns this off.
- Only files on disk are scanned. Unsaved editor changes are not, which is why the trigger is save rather than typing.

## Measurement

Measured on jt-clean, eShop and ABP: a cold one-shot process, the first `run` in a fresh server, a repeat `run` with nothing changed,
and a `run` after editing one handler. The script is `benchmarks/serve-bench.py`. The results are in `docs/hardening-2026-12.md`.
