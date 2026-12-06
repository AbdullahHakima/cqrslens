# Hotspots (R9)

Status: implemented on `hardening/2026-12` (design written first, f86bc13). Roadmap item R9 in
`docs/hardening-2026-12.md`.

## Goal

"Which slices change most and are biggest?" Code that is both large and frequently changed is where defects and
review cost concentrate (Tornhill, *Your Code as a Crime Scene*; CodeScene; code-maat). CqrsLens already knows each
slice's files and, since R3, its handler size. Git knows how often those files change. `--hotspots` joins the two.

## Command

```
cqrslens <path> --hotspots [--since <when>] [--format json|md] [-o file]
```

- A modeling command like `--impact`: JSON on stdout by default, Markdown with `--format md` or an `.md` output path.
- `--since` is passed to `git log --since` (`"12 months ago"`, `2026-01-01`). Default: `12 months ago`. Only letters,
  digits, spaces and `.:-+/` are accepted, and the value is passed as one argument (`--since=<value>`), never through a
  shell.

## Model

One row per production request (test-project requests are fixtures):

| Field | Meaning |
|---|---|
| `request`, `fullName`, `kind` | The slice. |
| `handlerLines` | Sum of the R3 `lines` of the request's handlers. |
| `files` | The slice's files: request, handlers, validators (scan-root relative). |
| `commits` | Distinct commits in the window that touched any slice file. A commit that touches the handler and its validator counts once. Null when git history is unavailable. |
| `authors` | Distinct author emails across those commits. Null when unavailable. |
| `score` | `commits × handlerLines`. Null when unavailable. |

Rows are ordered by score, then handler lines, then name. The report header carries:

- `churnSource`: `git` or `unavailable`.
- `reason`: why history is unavailable (git not installed, not a repository, git error, timeout).
- `shallow`: true for a shallow clone, with a note that churn is truncated to the fetched history.
- `since`, and the number of commits read.

## Reading history

One `git log` per run, with the scan root as working directory:

```
git -c core.quotepath=off log --no-merges --no-renames --since=<since> --format=<marker>%H%x1f%aE --name-only -- .
```

- The pathspec `.` with `--relative` limits history to the scanned folder and prints paths relative to it, which are
  the scan-root relative paths the slices already use. (Implementation note: this replaced the planned
  `--show-toplevel` mapping; it is simpler and cannot mis-map.) A shallow clone is detected with
  `git rev-parse --is-shallow-repository`, which also doubles as the "is this a repository" probe.
- Merges are skipped so a merged branch is not counted twice. Renames are not followed: CodeMaat's default, and
  following them needs a per-file `--follow`.
- `GIT_TERMINAL_PROMPT=0` and `GIT_OPTIONAL_LOCKS=0` are set; the process has a timeout (2 minutes). Standard output is
  read as a stream.

## Degrading without git

Never an error. When git is missing, the folder is not a repository, git refuses it (for example `safe.directory`), or
the log times out, the command still exits 0 with `churnSource: unavailable`, the reason, null churn fields, and rows
ranked by handler size. A shallow clone is used as-is, with `shallow: true` and a note.

## Out of scope

- Line-level churn (added/removed lines) and temporal coupling between slices: possible follow-ups on the same log.
- Complexity-weighted scores: `handlerLines` is the size proxy the roadmap asked for; R3's complexity is reported
  next to it but not multiplied in.
- An MCP tool: the CLI covers the roadmap item; MCP clients can run the CLI. Possible follow-up.
- A solution or project file as the path: churn runs on the scan root (the solution's folder), so history outside it is
  not included.
