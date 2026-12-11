# Design note: scanning unsaved editor buffers (Phase 6, item 1)

## Problem

Until 0.2.0 the extension rescanned on save, and the CLI only ever read files from disk. A developer who types a new command
type, or moves a `Send` call, sees the Noctua views describe the file as it was at the last save. The goal: the extension
scans what the developer sees (dirty buffers overlaid on the disk files), rescans as they type (debounced), and keeps working
through the one-shot CLI fallback when `--serve` is not available.

## Model

An **overlay** is a map of absolute path → buffer text. For one scan, an overlaid file's content replaces its disk content.
Nothing is written to disk and no file is created or removed by an overlay.

- Only existing `.cs` files under the scan root are overlaid (`SourceOverlays.Create`). An entry for a file that does not exist
  on disk, a non-`.cs` file (`.razor`, `.cshtml`, `.csproj`, ...) or a path outside the root is ignored. Rationale: project
  discovery, compile-item ownership and markup discovery read other inputs on their own paths; overlaying only the C# source
  set keeps one well-defined substitution point (`SourceWorkspace.Build`) and gives exactly the result a scan of the saved
  buffer would give. A new unsaved file (untitled or not yet on disk) is not scanned until it is saved.
- A leading BOM in the buffer is stripped, as `ReadFileTextFast` strips it from disk files.
- Conditional compilation and every later phase see the overlaid text exactly as they would see the saved file. Roslyn mode
  builds its syntax trees from `SourceFile.Code`, so it needs nothing extra.

## Cache identity

The analysis cache (P5) keys a result on the build options plus a stat walk of every tracked input. An overlaid file's stat
entry is replaced by `(length -1, mtime 0, SHA-256 of the UTF-8 buffer)`. Consequences:

- Disk → overlay → disk transitions always miss and rescan the affected file: the overlay identity never equals a disk stat,
  and a later disk entry never equals the overlay identity.
- Two runs with the same buffer are a whole-result hit; typing changes the hash and only the edited file is re-parsed (the
  per-file reuse lookup compares the same entries).
- The BuildKey does not include overlays, so a disk scan and an overlay scan share one cache slot per root and options. That is
  deliberate: the extension alternates between them and the slot holds the latest workspace for per-file reuse.

## Surfaces

| Surface | How overlays are passed |
|---|---|
| Library | `AnalysisOptions.SourceOverlays` |
| CLI | `--overlays FILE`: a JSON object `{ "<path>": "<text>" }`; relative paths resolve against the working directory. Unreadable or malformed files exit with the usage code. |
| `--serve` | `run` params gain optional `"overlays": { "<abs path>": "<text>" }`; a non-object or non-string value is `-32602`. `initialize` advertises `capabilities.overlays = true`. Protocol stays 1: the change is additive and older clients never send the field. |
| Extension, serve backend | overlays go in the `run` request. |
| Extension, one-shot fallback | the overlays are written to a private temp file (`mkdtemp`, mode 0600) passed as `--overlays`, and removed after the run. |

## Extension behaviour

- Before each scan the extension collects every open, dirty `file:` document whose path ends in `.cs` and lies under the scan
  root. The same overlay is passed to the scan and to the hotspot run that follows, so the second run is a cache hit.
- `noctua.rescanOnChange` (default on) debounces `onDidChangeTextDocument` for those documents by
  `noctua.rescanOnChangeDelayMs` (default 1500 ms); a newer change restarts the timer and a newer scan cancels a running one
  (serve `$/cancelRequest`, or killing the one-shot process). Revert and close-without-saving of a dirty document also schedule
  a rescan, so the views fall back to the disk content.
- Saving keeps its own, shorter debounce (`rescanOnSaveDelayMs`).

## Tests

- `SourceOverlayTests`: overlay output is byte-identical to a cold scan of the saved buffer, in text and Roslyn mode, across
  disk → overlay → overlay → disk cache transitions; ignored entries (missing, non-C#, outside the root); BOM stripping;
  `--overlays` parsing and usage errors.
- `ServeModeTests`: the capability, overlays reaching the executor, malformed overlays rejected, and a real serve session that
  scans a buffer and then the disk again.
- Extension unit tests: overlay collection filters and the one-shot temp file. Integration test: edit a buffer without saving
  and check the next scan sees it, then revert and check it is gone.
