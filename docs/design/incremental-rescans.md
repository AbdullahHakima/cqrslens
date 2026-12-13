# Incremental rescans (P6.2)

Status: implemented on `hardening/2026-12`. Applies to every warm scan in one process: `cqrslens --serve`, the VS Code
extension behind it, and the MCP server.

## Problem

P5 added a whole-result cache: an unchanged tree returns the previous result, and an edited tree reuses the parse of every
unchanged file. Everything after parsing still ran from scratch. On ABP (about 9,800 C# files) a rescan after a one-line edit
took 3,720 ms in text mode and 8,705 ms in Roslyn mode, almost all of it in phases that recompute the same per-file facts.

## Rule: memoize on the parse objects, never on paths

The analysis cache hands the next scan the *same* `SourceFile`, `SourceMask` and `CSharpScanner.ClassDecl` instances for a file
whose content (or unsaved buffer) and parse context (project, defines, global usings) are unchanged, and new instances otherwise.
So a value computed only from one of those objects and its own file is valid exactly as long as the object is alive. A
`FileMemo<TKey,TValue>` (a `ConditionalWeakTable`) stores such values. There is no invalidation code: an edit makes new keys,
the old entries become unreachable and are collected.

The contract for a memoized function: it reads only its key's file, never another file, an option or a global index; its value
is never mutated by callers. Everything that depends on more than one file is split into a memoized per-file part (syntax facts:
declarations, members, constructor parameters, referenced names, failure mappings) and a cheap per-scan completion that joins
those parts with the current global indexes. That completion always runs, so a change in file A that affects the meaning of file
B (a renamed base type, a new handler) is seen through the join, not through a stale cached answer.

Handler metrics keep a weak cache per `SourceFile` with a second key: the handler name and line used to select a
declaration. This lets a scan measure only the handlers it finds, even when another scan of the same file uses different
markers. The cache retains syntax measurements, not syntax trees. Each scan counts fan-out against the current set of
source types and recomputes partial handlers across their files. `CQRSLENS_DISABLE_CACHE=1` bypasses this cache too.

## Inputs that are not source files

| Input | Reuse rule |
| --- | --- |
| Project evaluation (`ProjectDiscoveryMemo`) | Reused when (1) every project-level stat entry (all tracked files except .cs/.razor/.cshtml) is unchanged, (2) every MSBuild file the evaluation read has the same length and write time, (3) every build-file probe (`Directory.Build.props/targets`, `packages.config`) still finds the same file: a directory with an unchanged write time had no entry added or removed, a changed one is probed again. Inputs written within the last two seconds are never stored. Callers get deep copies because later phases set `ProjectInfo.Layer`. |
| File listings (`ScanFiles`) | Filtered from the scan's own stat walk, which uses the same folder rules as the walks it replaces. Each listing reproduces that walk's sort; if the sort would have to break a tie it cannot reproduce (two paths equal ignoring case), or the extension is not tracked, the original walk runs. |
| Markup text (.razor/.cshtml) | Kept between scans keyed by the stat walk's identity (length, write time, and content hash for recent files). |
| Compile-item globs | Pure function of (glob, path); a bounded process-wide dictionary. |

`packages.config` is now part of the stat walk. Before P6.2 an added `packages.config` alone did not invalidate the
whole-result cache (found by the new equivalence test).

## Escape hatch

`CQRSLENS_DISABLE_CACHE=1` disables the result cache, every `FileMemo`, the project memo and the stat-walk listings; that is
the "cold" side of every equivalence test.

## Verification

* `IncrementalRescanTests` (xunit): disk edits on a copy of SampleShop in text and Roslyn mode (comment, member, rename, new
  file, emptied file, csproj edit, new Directory.Build.props, new packages.config, deletion), each compared byte for byte with a
  cold scan in JSON, Markdown and agent formats, both right after the edit and after the tree settles; unsaved-buffer edits on
  the jt-clean, ardalis and eShop testbeds (skipped when absent); the project memo is reused when nothing changed and reloads for
  each build-input change; `Clone` copies every property (reflection, so a new property fails the test); listings equal the
  walks; `FileMemo` is bypassed with the cache off.
* `benchmarks/incremental-equivalence.py`: the same idea end to end through `--serve` against a fresh process on real repos,
  including ABP.

## Measurements

See docs/hardening-2026-12.md, P6.2.
